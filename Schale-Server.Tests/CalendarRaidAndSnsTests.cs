using System.Collections.Concurrent;
using System.Reflection;
using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.GameMasters;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.Logic.Battles.Summary;
using Schale.MX.Logic.Data;
using Schale.MX.NetworkProtocol;
using Schale_Server.Services;
using Xunit;

namespace Schale_Server.Tests;

public class CalendarRaidAndSnsTests : IDisposable
{
    [Fact]
    public async Task GrandAssaultFollowsTheCalendarButKeepsAManualChoiceUntilTheNextSeason()
    {
        var manager = new EliminateRaidManager(_excel);
        var info = Account.ContentInfo.EliminateRaidDataInfo;

        await manager.FollowCalendar(_db, Account);
        Assert.Equal(2, info.SeasonId); // 3 starts later, 4 has no stages yet
        await manager.GetUpdatedLobby(_db, Account);

        await ContentGM.SetEliminateRaidSeason(_db, Account, _excel, 1);
        await manager.FollowCalendar(_db, Account);
        Assert.Equal(1, info.SeasonId);

        Season(3).SeasonStartData = Now.AddDays(-1).ToString("yyyy-MM-dd HH:mm:ss");
        await manager.FollowCalendar(_db, Account);
        _db.ChangeTracker.Clear();
        Assert.Equal(3, Account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        Assert.Equal(3, (await manager.GetUpdatedLobby(_db, Account)).SeasonId);
    }

    [Fact]
    public async Task ASeasonPickedBeforeTheUpdateIsNotReplacedHalfway()
    {
        Account.ContentInfo.EliminateRaidDataInfo.SeasonId = 3;
        await new EliminateRaidManager(_excel).FollowCalendar(_db, Account);
        Assert.Equal(3, Account.ContentInfo.EliminateRaidDataInfo.SeasonId);
        Assert.Equal(2, Account.ContentInfo.EliminateRaidDataInfo.CalendarSeasonId);
    }

    [Fact]
    public async Task PermanentRaidKeepsDamageBetweenTeamsAndBanksTheBestScore()
    {
        var raids = new PermanentRaidService(_excel, Mapper);
        var entered = await raids.Enter(_db, Account, 10, null);
        Assert.NotEmpty(entered.RaidBattleDB!.RaidMembers!);

        var (open, noScore) = await raids.EndBattle(_db, Account, Battle(600, 300));
        Assert.Null(noScore);
        Assert.Equal(RaidStatus.Playing, open.Status);

        _db.ChangeTracker.Clear();
        var resumed = await raids.CurrentRun(_db, Account);
        Assert.Equal(400, resumed!.RaidBossDBs!.Single().BossCurrentHP);
        Assert.Equal(400, resumed.RaidBattleDB!.CurrentBossHP);
        Assert.Equal([77], resumed.ParticipateCharacterUniqueIds!);

        var (done, score) = await raids.EndBattle(_db, Account, Battle(400, 300));
        Assert.Equal(RaidStatus.Clear, done.Status);
        Assert.Equal((3600 - 20) * 10 + 5 + 7, score!.RankingPoint);
        Assert.Null(await raids.CurrentRun(_db, Account));

        await raids.Enter(_db, Account, 10, null);
        var (_, slower) = await raids.EndBattle(_db, Account, Battle(1000, 3000));
        Assert.True(slower!.RankingPoint < score.RankingPoint);
        Assert.Equal(score.RankingPoint, slower.BestRankingPoint);
        _db.ChangeTracker.Clear();
        var best = Assert.Single(raids.BestScores(_db, Account));
        Assert.Equal((10L, score.RankingPoint, 2), (best.StageId, best.Score, best.ClearDeckDBs!.Count));

        await raids.Enter(_db, Account, 10, null);
        await raids.EndBattle(_db, Account, Battle(1000, 30));
        Assert.True(Assert.Single(raids.BestScores(_db, Account)).Score > score.RankingPoint);
    }

    [Fact]
    public async Task PermanentRaidRunsEndByGivingUpOrRunningOutOfTime()
    {
        var raids = new PermanentRaidService(_excel, Mapper);
        await raids.Enter(_db, Account, 10, null);
        await raids.GiveUp(_db, Account);
        Assert.Null(await raids.CurrentRun(_db, Account));

        await raids.Enter(_db, Account, 10, null);
        _db.PermanentRaidRuns.Single().EndDate = Now.AddMinutes(-1);
        _db.SaveChanges();
        Assert.Null(await raids.CurrentRun(_db, Account));
        Assert.Empty(raids.BestScores(_db, Account));

        var error = await Assert.ThrowsAsync<WebAPIException>(() => raids.EndBattle(_db, Account, Battle(1, 1)));
        Assert.Equal(WebAPIErrorCode.PermanentRaidDataNotFound, error.ErrorCode);
    }

    [Fact]
    public async Task PostsComeFromClearedEpisodesAndStayRead()
    {
        var sns = new SnsPostService(_excel);
        _db.ScenarioHistories.Add(new ScenarioHistoryDBServer { AccountServerId = 1, ScenarioUniqueId = 500, ClearDateTime = Now });
        _db.SaveChanges();

        Assert.Equal([1], (await sns.SyncWithStory(_db, Account)).Select(x => x.PostId));

        var parcels = new ParcelHandler(_excel, Mapper, new MissionService(_excel, Mapper));
        var result = await parcels.BuildParcel(_db, Account, new ParcelResult(ParcelType.SNSPost, 2, 1));
        Assert.Null(Assert.Single(result.ParcelResult.SNSPostDBs).ReadDate);
        Assert.Empty(result.ParcelResult.DisplaySequence);

        Assert.All(await sns.MarkRead(_db, Account, 1), x => Assert.NotNull(x.ReadDate));
        _db.ChangeTracker.Clear();
        var again = await sns.SyncWithStory(_db, Account);
        Assert.Equal(2, again.Count);
        Assert.All(again, x => Assert.NotNull(x.ReadDate));
    }

    [Fact]
    public async Task ExistingDatabasesGetTheNewTables()
    {
        await _db.Database.ExecuteSqlRawAsync("DROP TABLE PermanentRaidRuns; DROP TABLE SnsPosts;");
        await SchemaReconciler.ReconcileAsync(_db);
        await new PermanentRaidService(_excel, Mapper).Enter(_db, Account, 10, null);
        Assert.Equal((1, 0), (_db.PermanentRaidRuns.Count(), _db.SnsPosts.Count()));
    }

    private static readonly DateTime Now = DateTime.Now;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"schale-calendar-{Guid.NewGuid():N}.sqlite3");
    private readonly SchaleDataContext _db;
    private readonly ExcelTableService _excel = new();

    private AccountDBServer Account => _db.Accounts.Single(x => x.ServerId == 1);
    private EliminateRaidSeasonManageExcelT Season(long id) => _excel.GetTable<EliminateRaidSeasonManageExcelT>().Single(x => x.SeasonId == id);

    public CalendarRaidAndSnsTests()
    {
        _db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseLazyLoadingProxies().UseSqlite($"Data Source={_path}").Options);
        _db.Database.EnsureCreated();
        _db.Accounts.Add(new AccountDBServer(1) { ServerId = 1, Nickname = "Sensei" });
        _db.Currencies.Add(new AccountCurrencyDBServer(1));
        _db.SaveChanges();
        _db.ChangeTracker.Clear();

        var caches = (ConcurrentDictionary<Type, object>)typeof(ExcelTableService)
            .GetField("caches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(_excel)!;
        foreach (var type in typeof(FurnitureExcelT).Assembly.GetTypes().Where(x => x.Namespace == "Schale.FlatData" && x.Name.EndsWith("ExcelT")))
            caches[type] = Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;

        EliminateRaidSeasonManageExcelT NewSeason(long id, int days, string boss) => new()
        {
            SeasonId = id, SeasonStartData = Now.AddDays(days).ToString("yyyy-MM-dd HH:mm:ss"),
            OpenRaidBossGroup01 = boss + "_A", OpenRaidBossGroup02 = boss + "_B", OpenRaidBossGroup03 = boss + "_C", SeasonRewardId = []
        };
        caches[typeof(EliminateRaidSeasonManageExcelT)] = new List<EliminateRaidSeasonManageExcelT>
            { NewSeason(1, -60, "Goz"), NewSeason(2, -20, "HOD"), NewSeason(3, 5, "Goz"), NewSeason(4, -2, "New") };
        caches[typeof(EliminateRaidStageExcelT)] = new[] { "Goz", "HOD" }.SelectMany(b => new[] { "_A", "_B", "_C" }.Select(s => b + s))
            .Select(x => new EliminateRaidStageExcelT { RaidBossGroup = x }).ToList();
        caches[typeof(PermanentRaidManageExcelT)] = new List<PermanentRaidManageExcelT> { new() { OpenRaidBossGroup = ["Goz"] } };
        caches[typeof(RaidStageExcelT)] = new List<RaidStageExcelT>
        {
            new() { Id = 10, RaidBossGroup = "Goz", BossCharacterId = [900], RaidRoomLifeTime = 3600000, PerSecondMinusScore = 100, HPPercentScore = 5, DefaultClearScore = 7 }
        };
        caches[typeof(CharacterStatExcelT)] = new List<CharacterStatExcelT> { new() { CharacterId = 900, MaxHP100 = 1000 } };
        caches[typeof(SNSPostExcelT)] = new List<SNSPostExcelT> { new() { Id = 1, SNSInfoId = 1 }, new() { Id = 2, SNSInfoId = 1 } };
        caches[typeof(ScenarioModeRewardExcelT)] = new List<ScenarioModeRewardExcelT>
        {
            new() { ScenarioModeRewardId = 500, RewardParcelType = ParcelType.SNSPost, RewardParcelId = 1, RewardParcelAmount = 1 },
            new() { ScenarioModeRewardId = 501, RewardParcelType = ParcelType.SNSPost, RewardParcelId = 2, RewardParcelAmount = 1 }
        };
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private static BattleSummary Battle(long damage, int frames)
    {
        var heroes = new HeroSummaryCollection();
        heroes.Add(new HeroSummary { ServerId = 5, CharacterId = 77, Grade = 5, Level = 90 });
        var results = new RaidBossResultCollection();
        results.Add(new RaidBossResult { RaidDamage = new RaidDamage { Index = 0, GivenDamage = damage } });
        return new BattleSummary
        {
            EndFrame = frames,
            Group01Summary = new GroupSummary { Heroes = heroes },
            RaidSummary = new RaidSummary { RaidBossResults = results }
        };
    }

    private static readonly IMapper Mapper = new ServiceCollection().AddLogging()
        .AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly).BuildServiceProvider().GetRequiredService<IMapper>();
}
