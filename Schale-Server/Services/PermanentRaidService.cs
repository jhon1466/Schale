using AutoMapper;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.Logic.Battles.Summary;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core;
using Schale.Services;

namespace Schale_Server.Services;

/// <summary>
/// Permanent raids: any boss of the permanent list, fought with as many teams as needed within the room's lifetime.
/// </summary>
public class PermanentRaidService(ExcelTableService excels, IMapper mapper)
{
    public async Task<PermanentRaidBattleHistoryDB?> CurrentRun(SchaleDataContext db, AccountDBServer account)
    {
        var run = Playing(db, account);
        if (run == null || run.EndDate > account.GameSettings.ServerDateTime())
            return run == null ? null : History(run, RaidStatus.Playing);

        await GiveUp(db, account);
        return null;
    }

    public List<PermanentRaidBestScoreHistoryDB> BestScores(SchaleDataContext db, AccountDBServer account) =>
        db.PermanentRaidRuns.Where(x => x.AccountServerId == account.ServerId && x.IsClear).ToList()
            .Select(x => new PermanentRaidBestScoreHistoryDB { StageId = x.StageId, Score = x.Score, ClearDeckDBs = x.Decks })
            .ToList();

    public async Task<PermanentRaidBattleHistoryDB> Enter(SchaleDataContext db, AccountDBServer account, long stageId, ClanAssistUseInfo? assist)
    {
        var groups = excels.GetTable<PermanentRaidManageExcelT>().SelectMany(x => x.OpenRaidBossGroup).ToHashSet();
        var stage = Stage(stageId);
        if (!groups.Contains(stage.RaidBossGroup))
            throw new WebAPIException(WebAPIErrorCode.PermanentRaidNotOpen);

        await CurrentRun(db, account);
        var run = Playing(db, account);
        if (run != null && run.StageId != stageId)
        {
            await GiveUp(db, account);
            run = null;
        }

        if (run == null)
        {
            var now = account.GameSettings.ServerDateTime();
            var bosses = RaidService.CreateRaidBosses(stage.BossCharacterId, excels.GetTable<CharacterStatExcelT>());
            bosses.ForEach(x => x.ContentType = ContentType.PermanentRaid);

            run = new PermanentRaidRunDBServer
            {
                AccountServerId = account.ServerId,
                StageId = stageId,
                StartDate = now,
                EndDate = now.AddMilliseconds(stage.RaidRoomLifeTime),
                Bosses = bosses,
                // The client builds the whole raid screen from this member list, and throws when it is missing.
                Battle = new RaidBattleDBServer
                {
                    ContentType = ContentType.PermanentRaid,
                    RaidUniqueId = stageId,
                    CurrentBossHP = bosses[0].BossCurrentHP,
                    RaidMembers =
                    [
                        new()
                        {
                            AccountId = account.ServerId,
                            AccountName = account.Nickname,
                            CharacterId = account.RepresentCharacterServerId,
                            DamageCollection = new()
                        }
                    ]
                }
            };
            db.PermanentRaidRuns.Add(run);
        }

        if (assist != null)
            run.AssistCharacterDBId = assist.CharacterDBId;

        await db.SaveChangesAsync();
        return History(run, RaidStatus.Playing);
    }

    /// <summary>Applies one team's damage. The score only exists once every boss is down; until then the client keeps the raid open for the next team.</summary>
    public async Task<(PermanentRaidBattleHistoryDB, RaidScoreInfo?)> EndBattle(SchaleDataContext db, AccountDBServer account, BattleSummary? summary)
    {
        var run = Playing(db, account) ?? throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);
        if (summary == null)
            throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);

        var stage = Stage(run.StageId);

        if (summary.RaidSummary?.RaidBossResults != null)
        {
            RaidService.CalculateRaidCollection(run.Battle, summary.RaidSummary);
            var room = new RaidDBServer { RaidBossDBs = run.Bosses };
            RaidService.UpdateRaidBossStats(summary, excels.GetTable<CharacterStatExcelT>(),
                RaidService.BossNameOf(stage.RaidBossGroup), stage.Difficulty, stage.BossCharacterId,
                room, run.Battle, new SingleRaidLobbyInfoDBServer { PlayingRaidDB = room });
        }

        run.ElapsedFrames += summary.EndFrame;
        if (summary.Group01Summary != null)
        {
            var deck = Deck(summary.Group01Summary, stage.EchelonExtensionType);
            run.Decks.Add(deck);
            if (!account.GameSettings.BypassTeamDeployment)
                run.UsedCharacterIds = run.UsedCharacterIds.Union(deck.ClearDeckCharacterDBs!.Select(x => x.UniqueId)).ToList();
        }

        RaidScoreInfo? score = null;
        if (run.Bosses.All(x => x.BossCurrentHP <= 0))
        {
            var timePoint = Math.Max(0, MathService.CalculateTimeScore(run.ElapsedFrames / 30f, stage.PerSecondMinusScore));
            run.Score = timePoint + stage.HPPercentScore + stage.DefaultClearScore;
            run.IsClear = run.Battle.IsClear = true;

            var previous = db.PermanentRaidRuns
                .Where(x => x.AccountServerId == account.ServerId && x.IsClear && x.StageId == run.StageId && x.ServerId != run.ServerId).ToList();
            var best = previous.Select(x => x.Score).Append(run.Score).Max();
            if (previous.Any(x => x.Score >= run.Score))
                db.PermanentRaidRuns.Remove(run);
            else
                db.PermanentRaidRuns.RemoveRange(previous);

            score = new RaidScoreInfo
            {
                ClearTimePoint = timePoint,
                HPPercentScorePoint = stage.HPPercentScore,
                DefaultClearPoint = stage.DefaultClearScore,
                RankingPoint = run.Score,
                BestRankingPoint = best
            };
        }

        // The battle state is stored as JSON and edited in place, which change tracking may not notice.
        if (db.Entry(run).State != Microsoft.EntityFrameworkCore.EntityState.Deleted)
            db.PermanentRaidRuns.Update(run);
        await db.SaveChangesAsync();
        return (History(run, score == null ? RaidStatus.Playing : RaidStatus.Clear), score);
    }

    public async Task GiveUp(SchaleDataContext db, AccountDBServer account)
    {
        db.PermanentRaidRuns.RemoveRange(db.PermanentRaidRuns.Where(x => x.AccountServerId == account.ServerId && !x.IsClear));
        await db.SaveChangesAsync();
    }

    private RaidStageExcelT Stage(long id) =>
        excels.GetTable<RaidStageExcelT>().FirstOrDefault(x => x.Id == id) ?? throw new WebAPIException(WebAPIErrorCode.PermanentRaidDataNotFound);

    private static PermanentRaidRunDBServer? Playing(SchaleDataContext db, AccountDBServer account) =>
        db.PermanentRaidRuns.FirstOrDefault(x => x.AccountServerId == account.ServerId && !x.IsClear);

    private PermanentRaidBattleHistoryDB History(PermanentRaidRunDBServer run, RaidStatus status) => new()
    {
        StageId = run.StageId,
        StartDate = run.StartDate,
        EndDate = run.EndDate,
        Status = status,
        AssistCharacterDBId = run.AssistCharacterDBId,
        RaidBattleDB = run.Battle.ToMap(mapper),
        RaidBossDBs = run.Bosses.Select(x => new RaidBossDB
        {
            ContentType = x.ContentType,
            BossIndex = x.BossIndex,
            BossCurrentHP = x.BossCurrentHP,
            BossGroggyPoint = x.BossGroggyPoint
        }).ToList(),
        ParticipateCharacterUniqueIds = run.UsedCharacterIds
    };

    private static ClearDeckDB Deck(GroupSummary group, EchelonExtensionType extension)
    {
        static IEnumerable<ClearDeckCharacterDB> Squad(IEnumerable<HeroSummary>? heroes, SquadType type) =>
            (heroes ?? []).Select((hero, slot) => new ClearDeckCharacterDB
            {
                UniqueId = hero.CharacterId,
                StarGrade = hero.Grade,
                Level = hero.Level,
                SlotNumber = slot,
                SquadType = type,
                HasWeapon = hero.CharacterWeapon?.UniqueId > 0,
                WeaponStarGrade = hero.CharacterWeapon?.UniqueId > 0 ? hero.CharacterWeapon.Value.StarGrade : 0
            });

        var leader = group.Heroes?.FirstOrDefault(x => x.BattleEntityId.Equals(group.LeaderEntityId)) ?? group.Heroes?.FirstOrDefault();
        return new ClearDeckDB
        {
            EchelonType = EchelonType.PermanentRaid,
            EchelonExtensionType = (long)extension,
            LeaderUniqueId = leader?.CharacterId ?? 0,
            MulliganUniqueIds = [],
            ClearDeckCharacterDBs = [.. Squad(group.Heroes, SquadType.Main), .. Squad(group.Supporters, SquadType.Support)]
        };
    }
}
