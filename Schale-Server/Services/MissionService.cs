using AutoMapper;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.Excel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;

namespace Schale_Server.Services;

public class MissionService
{
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;

    public MissionService(ExcelTableService excelService, IMapper mapper)
    {
        _excelService = excelService;
        _mapper = mapper;
    }

    public List<MissionProgressDB> UpdateMissionProgress(
        SchaleDataContext context,
        AccountDBServer account,
        MissionCompleteConditionType conditionType,
        long amount = 1,
        long? parameter = null)
    {
        var missionExcels = _excelService.GetTable<MissionExcelT>();
        var battlePassMissionExcels = _excelService.GetTable<BattlePassMissionExcelT>();
        var updatedMissions = new List<MissionProgressDB>();

        var relevantMissions = missionExcels
            .Where(m => m.CompleteConditionType == conditionType)
            .Where(m => m.Category == MissionCategory.Daily ||
                       // the day's sudden task ("Purchase an item at a shop") and the fixed "complete N dailies" bonus live in their own categories
                       m.Category == MissionCategory.DailySudden ||
                       m.Category == MissionCategory.DailyFixed ||
                       m.Category == MissionCategory.Weekly ||
                       m.Category == MissionCategory.Achievement ||
                       // Challenge is the per-stage "clear it in N turns" mission. Official sends these in MissionProgressDBs like any other (30150 on the campaign clear), and Mission_List serves them from the same storage. Every Reset_CompleteCampaignStageMinimumTurn row is Challenge.
                       m.Category == MissionCategory.Challenge)
            .Select(m => new { m.Id, m.CompleteConditionParameter, m.CompleteConditionCount, IsBattlePass = false, m.ResetType })
            .ToList();

        // BattlePass missions share the MissionProgresses storage (BattlePass_MissionList serves them from it), but they must never reach the returned list: handlers attach it to client responses as MissionProgressDBs,
        // and the client's mission screen cannot resolve a BattlePassMissionExcel id (2000001+) against MissionExcel - unresolvable ids break the screen.
        // Progress is still persisted for both kinds below.
        var relevantBpMissions = battlePassMissionExcels
            .Where(m => m.CompleteConditionType == conditionType)
            .Select(m => new { m.Id, m.CompleteConditionParameter, m.CompleteConditionCount, IsBattlePass = true, m.ResetType })
            .ToList();

        relevantMissions.AddRange(relevantBpMissions);

        var lowerIsBetter = IsLowerBetter(conditionType);
        var now = account.GameSettings.ServerDateTime();

        foreach (var mission in relevantMissions)
        {
            // A mission that names its subject only moves for that subject.
            // Letting a caller with no parameter tick every parameterised row of the condition type means one campaign clear satisfies all 259 "clear stage X" missions at once.
            var declared = mission.CompleteConditionParameter;
            var hasDeclared = declared is { Count: > 0 };
            if (hasDeclared && (!parameter.HasValue || !declared!.Contains(parameter.Value)))
                continue;

            // Official keys ProgressParameters by the parameter the mission matched on, not by 0: its campaign clear reports {"1161101": 1} for the stage-specific mission and {"0": 16} for the ones with no parameter.
            // The client reads the count out by that key.
            var key = hasDeclared ? parameter!.Value : 0L;

            // Don't re-open any mission (regular or Battle Pass) that was already claimed in the current reset window.
            if (IsAlreadyClaimedInWindow(context, account.ServerId, mission.Id, mission.ResetType, now))
                continue;

            var existingMission = context.MissionProgresses.Local
                .FirstOrDefault(m => m.AccountServerId == account.ServerId &&
                                     m.MissionUniqueId == mission.Id)
                ?? context.MissionProgresses
                .FirstOrDefault(m => m.AccountServerId == account.ServerId &&
                                     m.MissionUniqueId == mission.Id);

            // Daily/weekly rows are reused across days: a row started before the current window is stale progress, start it over
            // (otherwise a task done yesterday stays "complete" and never counts again).
            if (existingMission != null && IsStale(mission.ResetType, existingMission.StartTime, now))
            {
                existingMission.StartTime = now;
                existingMission.ProgressParameters = new Dictionary<long, long>();
                existingMission.Complete = false;
            }

            if (existingMission != null && existingMission.Complete)
                continue;

            if (existingMission == null)
            {
                existingMission = new MissionProgressDBServer
                {
                    AccountServerId = account.ServerId,
                    MissionUniqueId = mission.Id,
                    StartTime = account.GameSettings.ServerDateTime(),
                    ProgressParameters = new Dictionary<long, long>(),
                    Complete = false
                };
                context.MissionProgresses.Add(existingMission);
            }

            existingMission.ProgressParameters ??= new Dictionary<long, long>();
            var current = existingMission.ProgressParameters.GetValueOrDefault(key);

            if (lowerIsBetter)
            {
                // Here `amount` is a result to beat, not a tally: the turn count the stage was cleared in. Keeping the best run is what makes the mission completable at all - accumulating would walk the number away from the target on every replay.
                existingMission.ProgressParameters[key] = current == 0 ? amount : Math.Min(current, amount);
                existingMission.Complete = existingMission.ProgressParameters[key] <= mission.CompleteConditionCount;
            }
            else
            {
                existingMission.ProgressParameters[key] = current + amount;
                existingMission.Complete = existingMission.ProgressParameters[key] >= mission.CompleteConditionCount;
            }

            MissionChangeLog.Record(context, existingMission);
            if (!mission.IsBattlePass)
                updatedMissions.Add(existingMission.ToMap(_mapper));
        }

        return updatedMissions;
    }

    // Same windows as MissionHandler.CurrentWindowClaims: the game day rolls at 04:00 and weeks start on Monday.
    internal static (DateTime Day, DateTime Week) WindowStarts(DateTime now)
    {
        var day = (now.TimeOfDay < TimeSpan.FromHours(4) ? now.AddDays(-1) : now).Date.AddHours(4);
        return (day, day.AddDays(-(((int)day.DayOfWeek + 6) % 7)));
    }

    private static bool IsStale(MissionResetType resetType, DateTime startTime, DateTime now)
    {
        var (day, week) = WindowStarts(now);
        return resetType switch
        {
            MissionResetType.Daily => startTime < day,
            MissionResetType.Weekly => startTime < week,
            _ => false,
        };
    }

    /// <summary>
    /// "Complete N or more daily/weekly tasks": the row lists exactly which tasks count, and the client reads the progress as the number of
    /// entries in ProgressParameters, so each claimed task is one entry. Derived from the claims of the current window rather than
    /// ticked, so an account whose claims were not counted at the time catches up on the next mission sync.
    /// </summary>
    public List<MissionProgressDB> SyncCompleteMissionTasks(SchaleDataContext context, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var updated = new List<MissionProgressDB>();
        var metas = _excelService.GetTable<MissionExcelT>()
            .Where(m => m.CompleteConditionType == MissionCompleteConditionType.Reset_CompleteMission
                && m.CompleteConditionParameter is { Count: > 0 }
                && ExcelDate(m.StartDate, DateTime.MinValue) <= now && now < ExcelDate(m.EndDate, DateTime.MaxValue))
            .ToList();
        if (metas.Count == 0)
            return updated;

        // Claims made by this very request may still be unsaved.
        var claims = context.MissionHistories.Where(h => h.AccountServerId == account.ServerId).ToList()
            .Concat(context.MissionHistories.Local.Where(h => h.AccountServerId == account.ServerId))
            .ToList();

        foreach (var meta in metas)
        {
            var claimed = claims.Where(h => !IsStale(meta.ResetType, h.CompleteTime, now)).Select(h => h.MissionUniqueId).ToHashSet();
            if (claimed.Contains(meta.Id))
                continue;

            var done = meta.CompleteConditionParameter!.Where(claimed.Contains).Distinct().ToDictionary(id => id, _ => 1L);
            var row = context.MissionProgresses.Local.FirstOrDefault(m => m.AccountServerId == account.ServerId && m.MissionUniqueId == meta.Id)
                ?? context.MissionProgresses.FirstOrDefault(m => m.AccountServerId == account.ServerId && m.MissionUniqueId == meta.Id);
            if (row == null && done.Count == 0)
                continue;

            if (row == null)
            {
                row = new MissionProgressDBServer { AccountServerId = account.ServerId, MissionUniqueId = meta.Id, StartTime = now };
                context.MissionProgresses.Add(row);
            }
            else if (IsStale(meta.ResetType, row.StartTime, now))
                row.StartTime = now;
            else if (row.ProgressParameters != null && done.Keys.ToHashSet().SetEquals(row.ProgressParameters.Keys))
                continue;

            row.ProgressParameters = done;
            row.Complete = done.Count >= Math.Max(1, meta.CompleteConditionCount);
            MissionChangeLog.Record(context, row);
            updated.Add(row.ToMap(_mapper));
        }

        return updated;
    }

    private static DateTime ExcelDate(string? value, DateTime fallback)
        => DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : fallback;

    /// <summary>"Clear N Normal/Hard stages" tasks: the difficulty is not on the stage row, the chapter lists which ids are Hard.</summary>
    public List<MissionProgressDB> TickCampaignStageDifficulty(SchaleDataContext context, AccountDBServer account, long stageId, long count = 1)
    {
        var hard = _excelService.GetTable<CampaignChapterExcelT>().Any(c => c.HardCampaignStageId?.Contains(stageId) == true);
        var normal = !hard && _excelService.GetTable<CampaignChapterExcelT>().Any(c => c.NormalCampaignStageId?.Contains(stageId) == true);
        if (hard) return UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_ClearCampaignStageDifficultyHard, count);
        if (normal) return UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_ClearCampaignStageDifficultyNormal, count);
        return [];
    }

    /// <summary>Tag-filtered "obtain" tasks: an obtained item/equipment counts for a mission when it carries one of the mission's tags.</summary>
    public int TickObtainedWithTags(SchaleDataContext context, AccountDBServer account, IEnumerable<ParcelResult> parcels)
    {
        var missions = _excelService.GetTable<MissionExcelT>()
            .Where(m => m.CompleteConditionType is MissionCompleteConditionType.Reset_GetItemWithTagCount or MissionCompleteConditionType.Reset_GetEquipmentWithTagCount)
            .ToList();
        if (missions.Count == 0) return 0;
        var itemTags = _excelService.GetTable<ItemExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Tags ?? []);
        var equipTags = _excelService.GetTable<EquipmentExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Tags ?? []);
        var ticked = 0;
        foreach (var parcel in parcels.Where(p => p.Amount > 0))
        {
            List<Tag>? tags = null;
            var condition = MissionCompleteConditionType.None;
            if (parcel.Type == ParcelType.Item) { condition = MissionCompleteConditionType.Reset_GetItemWithTagCount; tags = itemTags.GetValueOrDefault(parcel.Id); }
            else if (parcel.Type == ParcelType.Equipment) { condition = MissionCompleteConditionType.Reset_GetEquipmentWithTagCount; tags = equipTags.GetValueOrDefault(parcel.Id); }
            if (tags == null || tags.Count == 0) continue;
            foreach (var mission in missions.Where(m => m.CompleteConditionType == condition && (m.CompleteConditionParameterTag ?? []).Intersect(tags).Any()))
                ticked += TickOne(context, account, mission, parcel.Amount);
        }
        return ticked;
    }

    /// <summary>Tag-filtered "defeat N enemies with tag X": called with the tags of every enemy killed in a battle.</summary>
    public int TickKilledWithTags(SchaleDataContext context, AccountDBServer account, IEnumerable<IReadOnlyCollection<Tag>> killedEnemyTags)
    {
        var missions = _excelService.GetTable<MissionExcelT>()
            .Where(m => m.CompleteConditionType == MissionCompleteConditionType.Reset_KillEnemyWithTagCount).ToList();
        var ticked = 0;
        foreach (var tags in killedEnemyTags)
            foreach (var mission in missions.Where(m => (m.CompleteConditionParameterTag ?? []).Intersect(tags).Any()))
                ticked += TickOne(context, account, mission, 1);
        return ticked;
    }

    /// <summary>Feeds the enemies a battle killed (the Group02 side of the summary) to the tag-filtered kill tasks.</summary>
    public int TickKills(SchaleDataContext context, AccountDBServer account, Schale.MX.Logic.Battles.Summary.BattleSummary? summary)
    {
        var enemies = summary?.Group02Summary?.Heroes;
        if (enemies == null || enemies.Count == 0) return 0;
        var tagsById = _excelService.GetTable<CharacterExcelT>().GroupBy(c => c.Id).ToDictionary(g => g.Key, g => (IReadOnlyCollection<Tag>)(g.First().Tags ?? []));
        var killed = enemies.Where(e => e.IsDead || e.DeadFrame > 0)
            .Select(e => tagsById.GetValueOrDefault(e.CharacterId))
            .Where(t => t is { Count: > 0 })
            .Select(t => t!);
        return TickKilledWithTags(context, account, killed);
    }

    private static bool IsAlreadyClaimedInWindow(
        SchaleDataContext context,
        long accountServerId,
        long missionId,
        MissionResetType resetType,
        DateTime now)
    {
        if (context.MissionHistories.Local.Any(h =>
                h.AccountServerId == accountServerId &&
                h.MissionUniqueId == missionId &&
                !IsStale(resetType, h.CompleteTime, now)))
            return true;

        return context.MissionHistories
            .Where(h => h.AccountServerId == accountServerId && h.MissionUniqueId == missionId)
            .Select(h => h.CompleteTime)
            .ToList()
            .Any(t => !IsStale(resetType, t, now));
    }

    private int TickOne(SchaleDataContext context, AccountDBServer account, MissionExcelT mission, long amount)
    {
        var now = account.GameSettings.ServerDateTime();
        if (IsAlreadyClaimedInWindow(context, account.ServerId, mission.Id, mission.ResetType, now))
            return 0;

        var row = context.MissionProgresses.Local.FirstOrDefault(m => m.AccountServerId == account.ServerId && m.MissionUniqueId == mission.Id)
            ?? context.MissionProgresses.FirstOrDefault(m => m.AccountServerId == account.ServerId && m.MissionUniqueId == mission.Id);
        if (row != null && IsStale(mission.ResetType, row.StartTime, now))
        {
            row.StartTime = now;
            row.ProgressParameters = new Dictionary<long, long>();
            row.Complete = false;
        }
        if (row is { Complete: true }) return 0;
        if (row == null)
        {
            row = new MissionProgressDBServer { AccountServerId = account.ServerId, MissionUniqueId = mission.Id, StartTime = now, ProgressParameters = new Dictionary<long, long>(), Complete = false };
            context.MissionProgresses.Add(row);
        }
        var value = (row.ProgressParameters?.GetValueOrDefault(0) ?? 0) + amount;
        row.ProgressParameters = new Dictionary<long, long>(row.ProgressParameters ?? new Dictionary<long, long>()) { [0] = value };
        row.Complete = value >= mission.CompleteConditionCount;
        MissionChangeLog.Record(context, row);
        return 1;
    }

    /// <summary>Login-driven tasks: daily login, logins-per-week (once per game day) and "log in between HHMM and HHMM".</summary>
    public List<MissionProgressDB> TickLogin(SchaleDataContext context, AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();
        var (day, _) = WindowStarts(now);
        var dailyLoginIds = _excelService.GetTable<MissionExcelT>()
            .Where(m => m.CompleteConditionType == MissionCompleteConditionType.Reset_DailyLogin)
            .Select(m => m.Id).ToHashSet();
        var alreadyToday = context.MissionProgresses.Any(m => m.AccountServerId == account.ServerId
            && dailyLoginIds.Contains(m.MissionUniqueId) && m.Complete && m.StartTime >= day);

        var result = UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_DailyLogin, 1);
        if (!alreadyToday)
        {
            result.AddRange(UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_DailyLoginCount, 1));
            result.AddRange(UpdateMissionProgress(context, account, MissionCompleteConditionType.Achieve_TotalLoginCount, 1));
        }

        // Parameters are a [from, to] window as HHMM on a 04:00-based day (2800 = 04:00 next morning).
        var hhmm = now.Hour * 100 + now.Minute;
        if (hhmm < 400) hhmm += 2400;
        foreach (var m in _excelService.GetTable<MissionExcelT>().Where(m => m.CompleteConditionType == MissionCompleteConditionType.Reset_LoginAtSpecificTime))
        {
            var p = m.CompleteConditionParameter;
            if (p is { Count: >= 2 } && hhmm >= p[0] && hhmm < p[1])
                result.AddRange(UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_LoginAtSpecificTime, 1, p[0]));
        }
        return result;
    }

    // Conditions whose progress is a personal best rather than a running total - the target is a ceiling to get under, so a smaller number is further along.
    // Official's capture shows the per-stage turn mission sitting at {"1161101": 5} against a count of 4 and NOT complete.
    private static bool IsLowerBetter(MissionCompleteConditionType conditionType)
        => conditionType is MissionCompleteConditionType.Reset_CompleteCampaignStageMinimumTurn
            or MissionCompleteConditionType.Reset_EventCompleteCampaignStageMinimumTurn;
}
