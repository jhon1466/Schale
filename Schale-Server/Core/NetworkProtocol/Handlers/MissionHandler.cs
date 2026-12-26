using AutoMapper;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.MX.Core.Math;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Schale.FlatData;
using Schale_Server.Core;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class MissionHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly IMapper _mapper;
    private readonly ExcelTableService _excelService;
    private readonly ParcelHandler _parcelHandler;
    private readonly MissionService _missionService;

    private readonly MissionStateEvaluator _stateEvaluator;

    public MissionHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        IMapper mapper,
        ExcelTableService excelService,
        ParcelHandler parcelHandler,
        MissionService missionService,
        MissionStateEvaluator stateEvaluator) : base(registry)
    {
        _stateEvaluator = stateEvaluator;
        _sessionService = sessionService;
        _mapper = mapper;
        _excelService = excelService;
        _parcelHandler = parcelHandler;
        _missionService = missionService;
    }

    [ProtocolHandler(Protocol.Mission_Sync)]
    public async Task<MissionSyncResponse> Sync(
        SchaleDataContext db,
        MissionSyncRequest request,
        MissionSyncResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        _stateEvaluator.Sync(db, account);
        _missionService.SyncCompleteMissionTasks(db, account);
        await db.SaveChangesAsync();
        var missionProgresses = db.GetAccountMissionProgresses(account.ServerId).ToList();

        response.MissionProgressDBs = _mapper.Map<List<MissionProgressDB>>(
            FilterToMissionScreenIds(missionProgresses));

        return response;
    }

    [ProtocolHandler(Protocol.Mission_List)]
    public async Task<MissionListResponse> List(
        SchaleDataContext db,
        MissionListRequest request,
        MissionListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // Official's MissionHistoryUniqueIds carries claimed-mission ids only - never campaign stage data. In the 2026-07-28 capture pair the account-wide list is every claim once, plus a second copy of exactly the claims whose id is NOT in MissionExcel (its 78 guide-mission claims, ids 1000200-1000375 in GuideMissionExcel's range), and the event-scoped list is exactly that non-MissionExcel subset.
        // An id the client cannot resolve against an excel kills the mission screen outright - it renders from this login-cached response without any further request, so nothing loads and no error reaches the wire.
        // CampaignStageHistory.StoryUniqueId is 0 on every row written here, so campaign history must not be folded in.
        // Daily/weekly claims must not survive their reset window: the client has no time axis on MissionHistoryUniqueIds and treats membership as claimed-forever, so a stale daily claim leaves that task permanently unclaimable. Official's 875-claim capture list is achievements for the same reason.
        var missionExcels = _excelService.GetTable<MissionExcelT>();
        var claims = CurrentWindowClaims(
            db.GetAccountMissionHistories(account.ServerId).AsEnumerable()
                .Select(x => (x.MissionUniqueId, x.CompleteTime)),
            missionExcels.ToDictionary(x => x.Id, x => x.ResetType),
            account.GameSettings.ServerDateTime())
            .Distinct()
            .ToList();

        var missionExcelIds = missionExcels.Select(x => x.Id).ToHashSet();
        var guideOrEventIds = _excelService.GetTable<GuideMissionExcelT>().Select(x => x.Id)
            .Concat(_excelService.GetTable<EventContentMissionExcelT>().Select(x => x.Id))
            .ToHashSet();

        response.MissionHistoryUniqueIds = BuildMissionHistoryIds(
            claims, missionExcelIds, guideOrEventIds, eventScoped: request.EventContentId != null);

        if (request.EventContentId == null)
        {
            _stateEvaluator.Sync(db, account);
            _missionService.SyncCompleteMissionTasks(db, account);
            await db.SaveChangesAsync();
            // Official's account-wide ProgressDBs holds mission + guide-mission rows only. Battle-pass rows (shared MissionProgresses storage, served by BattlePass_MissionList) and event rows never appear here.
            var claimedSet = claims.ToHashSet();
            var missionProgresses = db.GetAccountMissionProgresses(account.ServerId)
                .Where(p => !claimedSet.Contains(p.MissionUniqueId))
                .GroupBy(p => p.MissionUniqueId)
                .Select(g => g.OrderByDescending(p => p.Complete).ThenByDescending(p => p.StartTime).First())
                .ToList();
            response.ProgressDBs = _mapper.Map<List<MissionProgressDB>>(
                FilterToMissionScreenIds(missionProgresses));
        }
        else
        {
            var eventId = request.EventContentId.Value;
            var eventMissions = _excelService.GetTable<EventContentMissionExcelT>()
                .Where(x => x.EventContentId == eventId)
                .ToList();
            var eventMissionIds = eventMissions.Select(x => x.Id).ToHashSet();
            var claimedSet = claims.ToHashSet();

            // Backfill stage-clear and meta-mission progress from existing stage/mission histories so
            // already-cleared event stages and missions always show up accurately.
            if (eventMissions.Count > 0)
            {
                var clearedStageIds = db.GetAccountCampaignStageHistories(account.ServerId)
                    .Where(h => h.IsClearedEver)
                    .Select(h => h.StageUniqueId)
                    .ToHashSet();

                var existingProgresses = db.GetAccountMissionProgresses(account.ServerId)
                    .Where(p => eventMissionIds.Contains(p.MissionUniqueId))
                    .ToList();
                var progressById = existingProgresses
                    .GroupBy(p => p.MissionUniqueId)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(p => p.Complete).ThenByDescending(p => p.StartTime).First());

                var now = account.GameSettings.ServerDateTime();
                var dirty = false;

                foreach (var em in eventMissions)
                {
                    if (claimedSet.Contains(em.Id))
                        continue;

                    if (em.CompleteConditionType == MissionCompleteConditionType.Reset_CompleteStage &&
                        em.CompleteConditionParameter is { Count: > 0 })
                    {
                        var matched = em.CompleteConditionParameter.Where(clearedStageIds.Contains).ToList();
                        if (matched.Count > 0)
                        {
                            if (!progressById.TryGetValue(em.Id, out var prog))
                            {
                                prog = new MissionProgressDBServer
                                {
                                    AccountServerId = account.ServerId,
                                    MissionUniqueId = em.Id,
                                    StartTime = now,
                                    ProgressParameters = new Dictionary<long, long>()
                                };
                                db.MissionProgresses.Add(prog);
                                progressById[em.Id] = prog;
                                dirty = true;
                            }
                            prog.ProgressParameters ??= new Dictionary<long, long>();
                            foreach (var sid in matched)
                            {
                                if (!prog.ProgressParameters.TryGetValue(sid, out var v) || v < 1)
                                {
                                    prog.ProgressParameters[sid] = 1;
                                    dirty = true;
                                }
                            }
                            if (!prog.Complete && prog.ProgressParameters.Values.Sum() >= Math.Max(1, em.CompleteConditionCount))
                            {
                                prog.Complete = true;
                                dirty = true;
                            }
                        }
                    }
                }

                // Evaluate Reset_CompleteMission meta-missions for this event
                foreach (var em in eventMissions)
                {
                    if (claimedSet.Contains(em.Id))
                        continue;

                    if (em.CompleteConditionType == MissionCompleteConditionType.Reset_CompleteMission &&
                        em.CompleteConditionParameter is { Count: > 0 })
                    {
                        var completedIds = em.CompleteConditionParameter
                            .Where(mid => claimedSet.Contains(mid) || (progressById.TryGetValue(mid, out var p) && p.Complete))
                            .ToList();
                        if (completedIds.Count > 0)
                        {
                            if (!progressById.TryGetValue(em.Id, out var prog))
                            {
                                prog = new MissionProgressDBServer
                                {
                                    AccountServerId = account.ServerId,
                                    MissionUniqueId = em.Id,
                                    StartTime = now,
                                    ProgressParameters = new Dictionary<long, long>()
                                };
                                db.MissionProgresses.Add(prog);
                                progressById[em.Id] = prog;
                                dirty = true;
                            }
                            prog.ProgressParameters ??= new Dictionary<long, long>();
                            foreach (var mid in completedIds)
                            {
                                if (!prog.ProgressParameters.TryGetValue(mid, out var v) || v < 1)
                                {
                                    prog.ProgressParameters[mid] = 1;
                                    dirty = true;
                                }
                            }
                            if (!prog.Complete && prog.ProgressParameters.Values.Sum() >= Math.Max(1, em.CompleteConditionCount))
                            {
                                prog.Complete = true;
                                dirty = true;
                            }
                        }
                    }
                }

                if (dirty)
                    await db.SaveChangesAsync();

                var eventProgresses = progressById.Values
                    .Where(p => !claimedSet.Contains(p.MissionUniqueId))
                    .ToList();
                response.ProgressDBs = eventProgresses.Count > 0
                    ? _mapper.Map<List<MissionProgressDB>>(eventProgresses)
                    : [];
            }
            else
            {
                response.ProgressDBs = [];
            }
        }

        // Mission_List always carries today's sudden-mission definition, never {}.
        response.DailySuddenMissionInfo = BuildDailySuddenMissionInfo(account);
        response.ClearedOrignalMissionIds = BuildClearedOriginalMissionIds(db, account, request.EventContentId);

        return response;
    }

    // The game day rolls at 04:00 and weeks start Monday, same windows as ShopManager.PeriodStart. Ids outside MissionExcel (guide/event claims) have no reset type and always survive.
    internal static List<long> CurrentWindowClaims(
        IEnumerable<(long MissionUniqueId, DateTime CompleteTime)> histories,
        Dictionary<long, MissionResetType> resetTypeById,
        DateTime now)
    {
        var dayStart = (now.TimeOfDay < TimeSpan.FromHours(4) ? now.AddDays(-1) : now).Date.AddHours(4);
        var weekStart = dayStart.AddDays(-(((int)dayStart.DayOfWeek + 6) % 7));

        return histories
            .Where(h => resetTypeById.GetValueOrDefault(h.MissionUniqueId) switch
            {
                MissionResetType.Daily => h.CompleteTime >= dayStart,
                MissionResetType.Weekly => h.CompleteTime >= weekStart,
                _ => true,
            })
            .Select(h => h.MissionUniqueId)
            .ToList();
    }

    // Official's account-wide list is every resolvable claim once plus a second copy of the non-MissionExcel claims, and the event-scoped list is only that non-MissionExcel subset (verified against the 2026-07-28 capture: 953 = 875 distinct claims + the 78 guide claims repeated; the event call returns exactly those 78).
    // Ids no excel can resolve are dropped outright.
    internal static List<long> BuildMissionHistoryIds(
        IEnumerable<long> claims,
        HashSet<long> missionExcelIds,
        HashSet<long> guideOrEventIds,
        bool eventScoped)
    {
        if (missionExcelIds.Count == 0 && guideOrEventIds.Count == 0)
            return eventScoped ? [] : claims.ToList();

        var resolvable = claims
            .Where(id => missionExcelIds.Contains(id) || guideOrEventIds.Contains(id))
            .ToList();
        var outsideMissionExcel = resolvable.Where(id => !missionExcelIds.Contains(id)).ToList();

        return eventScoped
            ? outsideMissionExcel
            : outsideMissionExcel.Concat(resolvable).ToList();
    }

    // The ids the client's mission screen can resolve: MissionExcel plus GuideMissionExcel. MissionProgresses also stores battle-pass rows (BattlePassMissionExcel ids 2000001+) and event-content rows (856xxx...), and an unresolvable id in a mission-screen payload breaks the screen.
    // When both tables degrade to empty (dump/schema failure) the filter passes everything through rather than blanking the screen.
    internal static List<MissionProgressDBServer> FilterMissionScreenProgresses(
        List<MissionProgressDBServer> progresses, ExcelTableService excelService)
    {
        var validIds = excelService.GetTable<MissionExcelT>().Select(x => x.Id)
            .Concat(excelService.GetTable<GuideMissionExcelT>().Select(x => x.Id))
            .ToHashSet();

        return FilterMissionScreenProgresses(progresses, validIds);
    }

    internal static List<MissionProgressDBServer> FilterMissionScreenProgresses(
        List<MissionProgressDBServer> progresses, HashSet<long> validIds)
    {
        return validIds.Count == 0
            ? progresses
            : progresses.Where(p => validIds.Contains(p.MissionUniqueId)).ToList();
    }

    private List<MissionProgressDBServer> FilterToMissionScreenIds(List<MissionProgressDBServer> progresses)
        => FilterMissionScreenProgresses(progresses, _excelService);

    // Official sends ClearedOrignalMissionIds only when the queried event is a rerun (a "return" event), so the client can mark the missions the account already cleared during the original run; for every other scope the key is omitted rather than sent as []. Both captures agree: EventContentId null -> absent, 856 (a normal event) -> absent, 10842 -> present and empty.
    // 10842 is a rerun of 842 and that account, despite 950 cleared missions, had never played 842, so empty is the correct content and not an omission.
    private List<long>? BuildClearedOriginalMissionIds(
        SchaleDataContext db,
        AccountDBServer account,
        long? eventContentId)
    {
        if (eventContentId is not long queriedEventId)
            return null;

        var season = _excelService.GetTable<EventContentSeasonExcelT>()
            .FirstOrDefault(x => x.EventContentId == queriedEventId);

        if (season is not { IsReturn: true })
            return null;

        // Past this point the key is present even when it resolves to nothing.
        if (season.OriginalEventContentId <= 0)
            return [];

        var originalIdPrefix = season.OriginalEventContentId.ToString();

        return db.GetAccountMissionProgresses(account.ServerId)
            .Where(x => x.Complete)
            .Select(x => x.MissionUniqueId)
            .ToList()
            .Where(x => x.ToString().StartsWith(originalIdPrefix, StringComparison.Ordinal))
            .ToList();
    }

    // Official Mission_List always includes a fully-populated DailySuddenMissionInfo (the MissionExcel row of the day's DailySudden mission projected to the client MissionInfo shape).
    // Pick deterministically per day among the currently-active DailySudden rows.
    private object BuildDailySuddenMissionInfo(AccountDBServer account)
    {
        var now = account.GameSettings.ServerDateTime();

        var candidates = _excelService.GetTable<MissionExcelT>()
            .Where(x => x.Category == MissionCategory.DailySudden)
            .Where(x => ParseExcelDate(x.StartDate, DateTime.MinValue) <= now
                     && now < ParseExcelDate(x.StartableEndDate, DateTime.MaxValue)
                     && now < ParseExcelDate(x.EndDate, DateTime.MaxValue))
            .OrderBy(x => x.Id)
            .ToList();

        if (candidates.Count == 0)
            return new { };

        var pick = candidates[(int)((now.Date.Ticks / TimeSpan.TicksPerDay) % candidates.Count)];

        var rewards = new List<ParcelInfo>();
        for (int i = 0; i < pick.MissionRewardParcelType.Count; i++)
        {
            rewards.Add(new ParcelInfo
            {
                Key = new ParcelKeyPair { Type = pick.MissionRewardParcelType[i], Id = pick.MissionRewardParcelId[i] },
                Amount = pick.MissionRewardAmount[i],
                Multiplier = BasisPoint.One,
                Probability = BasisPoint.One
            });
        }

        return new MissionInfo
        {
            Id = pick.Id,
            Category = pick.Category,
            ResetType = pick.ResetType,
            Description = pick.Description,
            IsVisible = pick.ViewFlag,
            StartDate = ParseExcelDate(pick.StartDate, DateTime.MinValue),
            StartableEndDate = ParseExcelDate(pick.StartableEndDate, DateTime.MaxValue),
            EndDate = ParseExcelDate(pick.EndDate, DateTime.MaxValue),
            Rewards = rewards,
            CompleteConditionType = pick.CompleteConditionType,
            CompleteConditionCount = pick.CompleteConditionCount,
            CompleteConditionParameters = pick.CompleteConditionParameter ?? [],
            PreMissionIds = pick.PreMissionId ?? [],
            AccountLevel = Math.Max(1, pick.AccountLevel),
            TargetGroup = 1,
            SuddenMissionContentTypes = pick.ContentTags ?? []
        };
    }

    private static DateTime ParseExcelDate(string? value, DateTime fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : fallback;
    }

    [ProtocolHandler(Protocol.Mission_GuideMissionSeasonList)]
    public async Task<GuideMissionSeasonListResponse> GuideMissionSeasonList(
        SchaleDataContext db,
        GuideMissionSeasonListRequest request,
        GuideMissionSeasonListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // Official always sends both collections; they are empty for an account that has not started a guide-mission season yet.
        response.GuideMissionSeasonDBs = [];
        response.MissionProgressDBs = [];

        return response;
    }

    [ProtocolHandler(Protocol.Mission_Reward)]
    public async Task<MissionRewardResponse> Reward(
        SchaleDataContext db,
        MissionRewardRequest request,
        MissionRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var matchingProgresses = await db.MissionProgresses
            .Where(x => x.AccountServerId == account.ServerId && x.MissionUniqueId == request.MissionUniqueId)
            .ToListAsync();
        var missionProgress = matchingProgresses.FirstOrDefault(x => x.Complete) ?? matchingProgresses.FirstOrDefault();

        if (missionProgress == null)
        {
            throw new WebAPIException(WebAPIErrorCode.MissionRewardInvalid,
                $"Mission {request.MissionUniqueId} has no progress row for this account");
        }

        // The client only offers the claim button once the mission is complete, so a request for an incomplete one is either a desync or a crafted packet. Without this guard the reward is handed out and the progress row consumed for a mission the player never finished.
        if (!missionProgress.Complete)
        {
            throw new WebAPIException(WebAPIErrorCode.MissionCannotComplete,
                $"Mission {request.MissionUniqueId} is not complete");
        }

        // Look up in MissionExcel first, then fall back to EventContentMissionExcel and GuideMissionExcel.
        var missionExcel = _excelService.GetTable<MissionExcelT>().FirstOrDefault(x => x.Id == request.MissionUniqueId);
        List<ParcelType> rewardTypes;
        List<long> rewardIds;
        List<int> rewardAmounts;
        MissionCategory category;
        long eventContentId = 0;

        if (missionExcel != null)
        {
            rewardTypes = missionExcel.MissionRewardParcelType;
            rewardIds = missionExcel.MissionRewardParcelId;
            rewardAmounts = missionExcel.MissionRewardAmount;
            category = missionExcel.Category;
        }
        else
        {
            var eventMissionExcel = _excelService.GetTable<EventContentMissionExcelT>()
                .FirstOrDefault(x => x.Id == request.MissionUniqueId);
            if (eventMissionExcel != null)
            {
                rewardTypes = eventMissionExcel.MissionRewardParcelType;
                rewardIds = eventMissionExcel.MissionRewardParcelId;
                rewardAmounts = eventMissionExcel.MissionRewardAmount;
                category = eventMissionExcel.Category;
                eventContentId = eventMissionExcel.EventContentId;
            }
            else
            {
                var guideMissionExcel = _excelService.GetTable<GuideMissionExcelT>()
                    .FirstOrDefault(x => x.Id == request.MissionUniqueId)
                    ?? throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound,
                        $"Mission excel {request.MissionUniqueId} not found");
                rewardTypes = guideMissionExcel.MissionRewardParcelType;
                rewardIds = guideMissionExcel.MissionRewardParcelId;
                rewardAmounts = guideMissionExcel.MissionRewardAmount;
                category = guideMissionExcel.Category;
            }
        }

        response.MissionProgressDBs = new List<MissionProgressDB>();

        var parcelResultList = ParcelResult.ConvertParcelResult(
            rewardTypes,
            rewardIds,
            rewardAmounts
        );

        var parcelResolver = await _parcelHandler.BuildParcel(db, account, parcelResultList);
        response.ParcelResultDB = parcelResolver.ParcelResult;

        // Delete all progress rows for this mission id (cleans up any legacy duplicates too)
        db.MissionProgresses.RemoveRange(matchingProgresses);

        var completeTime = account.GameSettings.ServerDateTime();

        // official's account-wide Mission_List returns the claim forever after
        db.MissionHistories.Add(new MissionHistoryDBServer
        {
            AccountServerId = account.ServerId,
            MissionUniqueId = missionProgress.MissionUniqueId,
            CompleteTime = completeTime
        });

        // Official's wire history carries only these two members - the detailed capture shows ServerId and AccountServerId omitted.
        response.AddedHistoryDB = new MissionHistoryDB
        {
            MissionUniqueId = missionProgress.MissionUniqueId,
            CompleteTime = completeTime
        };

        await db.SaveChangesAsync();

        if (category == MissionCategory.Daily)
        {
            var updatedMetaMissions = _missionService.UpdateMissionProgress(
                db, 
                account, 
                MissionCompleteConditionType.Reset_DailyMissionFulfill, 
                1
            );
            updatedMetaMissions.AddRange(_missionService.UpdateMissionProgress(
                db,
                account,
                MissionCompleteConditionType.Reset_DayCompleteMission,
                1
            ));
            
            // so the client sees the meta-mission progress bar move
            response.MissionProgressDBs = updatedMetaMissions;
            await db.SaveChangesAsync();
        }
        else if (category == MissionCategory.Weekly)
        {
            var updatedMetaMissions = _missionService.UpdateMissionProgress(
                db,
                account,
                MissionCompleteConditionType.Reset_CompleteMission,
                1
            );
            response.MissionProgressDBs = updatedMetaMissions;
            if (updatedMetaMissions.Count > 0)
                await db.SaveChangesAsync();
        }
        else if (eventContentId > 0)
        {
            var updatedEventMeta = UpdateEventCompleteMissionMeta(db, account, eventContentId, [request.MissionUniqueId]);
            if (updatedEventMeta.Count > 0)
                await db.SaveChangesAsync();
            response.MissionProgressDBs = updatedEventMeta;
        }
        else
        {
            response.MissionProgressDBs = new List<MissionProgressDB>();
        }

        // Sudden and limited tasks count here too, so this runs for every category.
        if (eventContentId == 0)
        {
            response.MissionProgressDBs.AddRange(_missionService.SyncCompleteMissionTasks(db, account));
            await db.SaveChangesAsync();
        }

        return response;
    }

    [ProtocolHandler(Protocol.Mission_MultipleReward)]
    public async Task<MissionMultipleRewardResponse> MultipleReward(
        SchaleDataContext db,
        MissionMultipleRewardRequest request,
        MissionMultipleRewardResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // Event missions live in their own table keyed by event; MissionExcel holds not one row in any event category, so nothing an id prefix picks out of it belongs to an event tab.
        var missionExcels = request.EventContentId.GetValueOrDefault() == 0
            ? _excelService.GetTable<MissionExcelT>()
            : _excelService.GetTable<EventContentMissionExcelT>()
                .Where(x => x.EventContentId == request.EventContentId!.Value)
                .Select(x => new MissionExcelT
                {
                    Id = x.Id,
                    Category = x.Category,
                    MissionRewardParcelType = x.MissionRewardParcelType,
                    MissionRewardParcelId = x.MissionRewardParcelId,
                    MissionRewardAmount = x.MissionRewardAmount
                })
                .ToList();
        var missionExcelById = missionExcels.ToDictionary(x => x.Id, x => x);

        var progresses = db.MissionProgresses
            .Where(x => x.AccountServerId == account.ServerId && x.Complete)
            .ToList();

        // MissionCategory.All is the client's "claim everything" tab value; no excel row ever carries it, so it must bypass the category filter rather than match against it.
        // The Daily tab displays Daily, DailySudden, and DailyFixed tasks together.
        var targetProgresses = progresses
            .Where(p => missionExcelById.TryGetValue(p.MissionUniqueId, out var missionExcel)
                && (request.MissionCategory == MissionCategory.All
                    || missionExcel.Category == request.MissionCategory
                    || (request.MissionCategory == MissionCategory.Daily
                        && missionExcel.Category is MissionCategory.DailySudden or MissionCategory.DailyFixed)))
            .ToList();

        if (targetProgresses.Count == 0)
        {
            response.AddedHistoryDBs = [];
            response.ParcelResultDB = new ParcelResultDB
            {
                AccountDB = account.ToMap(_mapper),
                AccountCurrencyDB = db.GetAccountCurrencies(account.ServerId).FirstOrDefaultMapTo(_mapper)
            };
            return response;
        }

        // Deduplicate by MissionUniqueId so duplicate progress rows never emit duplicate AddedHistoryDBs entries
        // (duplicate keys in AddedHistoryDBs crash the client's Mission_MultipleReward handler, suppressing the reward modal and leaving missions stuck).
        var distinctTargets = targetProgresses
            .GroupBy(p => p.MissionUniqueId)
            .Select(g => g.First())
            .ToList();

        var rewardParcels = new List<ParcelResult>();
        var addedHistory = new List<MissionHistoryDB>();
        var completeTime = account.GameSettings.ServerDateTime();

        foreach (var missionProgress in distinctTargets)
        {
            if (!missionExcelById.TryGetValue(missionProgress.MissionUniqueId, out var missionExcel))
                continue;

            rewardParcels.AddRange(ParcelResult.ConvertParcelResult(
                missionExcel.MissionRewardParcelType,
                missionExcel.MissionRewardParcelId,
                missionExcel.MissionRewardAmount));

            // Persist the claim for the account-wide MissionHistoryUniqueIds; the wire copy carries only the two members official emits.
            db.MissionHistories.Add(new MissionHistoryDBServer
            {
                AccountServerId = account.ServerId,
                MissionUniqueId = missionProgress.MissionUniqueId,
                CompleteTime = completeTime
            });

            addedHistory.Add(new MissionHistoryDB
            {
                MissionUniqueId = missionProgress.MissionUniqueId,
                CompleteTime = completeTime
            });
        }

        db.MissionProgresses.RemoveRange(targetProgresses);

        if (rewardParcels.Count > 0)
        {
            var parcelResolver = await _parcelHandler.BuildParcel(db, account, rewardParcels);
            response.ParcelResultDB = parcelResolver.ParcelResult;
        }

        response.AddedHistoryDBs = addedHistory;

        // Count only the distinct rows that actually were Daily/Weekly missions (with the All tab, the batch can span every category).
        var claimedDailyCount = distinctTargets.Count(p =>
            missionExcelById.TryGetValue(p.MissionUniqueId, out var excel)
            && excel.Category == MissionCategory.Daily);
        var claimedWeeklyCount = distinctTargets.Count(p =>
            missionExcelById.TryGetValue(p.MissionUniqueId, out var excel)
            && excel.Category == MissionCategory.Weekly);

        if (claimedDailyCount > 0 || claimedWeeklyCount > 0)
        {
            var updatedMetaMissions = new List<MissionProgressDB>();
            if (claimedDailyCount > 0)
            {
                updatedMetaMissions.AddRange(_missionService.UpdateMissionProgress(
                    db,
                    account,
                    MissionCompleteConditionType.Reset_DailyMissionFulfill,
                    claimedDailyCount));
                updatedMetaMissions.AddRange(_missionService.UpdateMissionProgress(
                    db,
                    account,
                    MissionCompleteConditionType.Reset_DayCompleteMission,
                    claimedDailyCount));
            }
            if (claimedWeeklyCount > 0)
            {
                updatedMetaMissions.AddRange(_missionService.UpdateMissionProgress(
                    db,
                    account,
                    MissionCompleteConditionType.Reset_CompleteMission,
                    claimedWeeklyCount));
            }

            if (updatedMetaMissions.Count > 0)
                response.MissionProgressDBs = updatedMetaMissions;
        }
        else if (request.EventContentId.GetValueOrDefault() > 0)
        {
            var updatedEventMeta = UpdateEventCompleteMissionMeta(
                db,
                account,
                request.EventContentId!.Value,
                distinctTargets.Select(p => p.MissionUniqueId));
            if (updatedEventMeta.Count > 0)
                response.MissionProgressDBs = updatedEventMeta;
        }

        if (request.EventContentId.GetValueOrDefault() == 0)
        {
            var completeMissionTasks = _missionService.SyncCompleteMissionTasks(db, account);
            if (completeMissionTasks.Count > 0)
                (response.MissionProgressDBs ??= []).AddRange(completeMissionTasks);
        }

        await db.SaveChangesAsync();

        return response;
    }

    private List<MissionProgressDB> UpdateEventCompleteMissionMeta(
        SchaleDataContext db,
        AccountDBServer account,
        long eventContentId,
        IEnumerable<long> justClaimedIds)
    {
        var claimedSet = db.GetAccountMissionHistories(account.ServerId)
            .Select(x => x.MissionUniqueId)
            .ToHashSet();
        foreach (var id in justClaimedIds)
            claimedSet.Add(id);

        var metaMissions = _excelService.GetTable<EventContentMissionExcelT>()
            .Where(x => x.EventContentId == eventContentId
                && x.CompleteConditionType == MissionCompleteConditionType.Reset_CompleteMission
                && x.CompleteConditionParameter is { Count: > 0 }
                && !claimedSet.Contains(x.Id))
            .ToList();

        if (metaMissions.Count == 0)
            return [];

        var now = account.GameSettings.ServerDateTime();
        var updated = new List<MissionProgressDB>();
        var completedProgressIds = db.GetAccountMissionProgresses(account.ServerId)
            .Where(p => p.Complete)
            .Select(p => p.MissionUniqueId)
            .ToHashSet();

        foreach (var meta in metaMissions)
        {
            var done = meta.CompleteConditionParameter!
                .Where(mid => claimedSet.Contains(mid) || completedProgressIds.Contains(mid))
                .ToList();
            if (done.Count == 0)
                continue;

            var prog = db.MissionProgresses.FirstOrDefault(x =>
                x.AccountServerId == account.ServerId && x.MissionUniqueId == meta.Id);
            if (prog == null)
            {
                prog = new MissionProgressDBServer
                {
                    AccountServerId = account.ServerId,
                    MissionUniqueId = meta.Id,
                    StartTime = now,
                    ProgressParameters = new Dictionary<long, long>()
                };
                db.MissionProgresses.Add(prog);
            }

            prog.ProgressParameters ??= new Dictionary<long, long>();
            foreach (var mid in done)
                prog.ProgressParameters[mid] = 1;

            if (prog.ProgressParameters.Values.Sum() >= Math.Max(1, meta.CompleteConditionCount))
                prog.Complete = true;

            updated.Add(prog.ToMap(_mapper));
        }

        return updated;
    }

    [ProtocolHandler(Protocol.Mission_GuideReward)]
    public async Task<MissionGuideRewardResponse> GuideReward(
        SchaleDataContext db,
        MissionGuideRewardRequest request,
        MissionGuideRewardResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.Mission_MultipleGuideReward)]
    public async Task<MissionMultipleGuideRewardResponse> MultipleGuideReward(
        SchaleDataContext db,
        MissionMultipleGuideRewardRequest request,
        MissionMultipleGuideRewardResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }
}
