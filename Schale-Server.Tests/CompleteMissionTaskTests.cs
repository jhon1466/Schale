using System.Collections.Concurrent;
using System.Reflection;
using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.NetworkProtocol;
using Schale_Server.Core.NetworkProtocol.Handlers;
using Schale_Server.Services;
using Xunit;

namespace Schale_Server.Tests;

// "Complete 5 or more Daily Tasks" (1514) and its weekly twin (2399) name the tasks that count. They used to stay at 0 forever.
public class CompleteMissionTaskTests
{
    private const long DailyMeta = 1514, WeeklyMeta = 2399, Sudden = 1600, Expired = 1511;
    private static readonly long[] Dailies = [1502, 1503, 1504, 1505];
    private static readonly long[] Weeklies = [2300, 2301];

    [Fact]
    public async Task ClaimingListedTasksOneByOneCompletesTheDailyTask()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        long[] ids = [.. Dailies, Sudden];
        for (var i = 0; i < ids.Length; i++)
        {
            AddComplete(db, ids[i]);
            var response = await Handler().Reward(db, new MissionRewardRequest { SessionKey = Key(account), MissionUniqueId = ids[i] }, new MissionRewardResponse());
            var meta = Assert.Single(response.MissionProgressDBs!, x => x.MissionUniqueId == DailyMeta);
            Assert.Equal(i + 1, meta.ProgressParameters!.Count);
            Assert.Equal(i == 4, meta.Complete);
        }

        // and it can then be claimed, once
        await Handler().Reward(db, new MissionRewardRequest { SessionKey = Key(account), MissionUniqueId = DailyMeta }, new MissionRewardResponse());
        Assert.Null(Row(db, DailyMeta));
        Assert.Null(Row(db, Expired));
    }

    [Fact]
    public async Task ClaimAllCountsEveryListedTask()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        foreach (var id in Dailies.Concat(Weeklies)) AddComplete(db, id);

        var response = await Handler().MultipleReward(db, new MissionMultipleRewardRequest { SessionKey = Key(account), MissionCategory = MissionCategory.All }, new MissionMultipleRewardResponse());

        Assert.Equal(4, Assert.Single(response.MissionProgressDBs!, x => x.MissionUniqueId == DailyMeta).ProgressParameters!.Count);
        Assert.Equal(2, Assert.Single(response.MissionProgressDBs!, x => x.MissionUniqueId == WeeklyMeta).ProgressParameters!.Count);
        Assert.False(Row(db, DailyMeta)!.Complete);
    }

    [Fact]
    public void AlreadyClaimedTasksCatchUpAndYesterdaysDoNotCount()
    {
        using var db = NewContext();
        var account = NewAccount(db);
        var now = account.GameSettings.ServerDateTime();
        foreach (var id in Dailies) AddClaim(db, id, now);
        AddClaim(db, Sudden, now.AddDays(-1));
        db.MissionProgresses.Add(new MissionProgressDBServer { AccountServerId = 1, MissionUniqueId = DailyMeta, StartTime = now.AddDays(-1), Complete = true, ProgressParameters = new() { [1] = 1 } });
        db.SaveChanges();

        Service().SyncCompleteMissionTasks(db, account);
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var row = Row(db, DailyMeta)!;
        Assert.Equal(Dailies.Order(), row.ProgressParameters!.Keys.Order());
        Assert.False(row.Complete);
        Assert.Empty(Service().SyncCompleteMissionTasks(db, account));
    }

    private static readonly ExcelTableService Excels = Tables();

    private static ExcelTableService Tables()
    {
        MissionExcelT Row(long id, MissionCategory category, MissionResetType reset, MissionCompleteConditionType type, long count = 1, List<long>? parameters = null, string end = "") => new()
        {
            Id = id, Category = category, ResetType = reset, CompleteConditionType = type, CompleteConditionCount = count,
            CompleteConditionParameter = parameters ?? [], StartDate = "2024-10-22 04:00:00", EndDate = end,
            MissionRewardParcelType = [], MissionRewardParcelId = [], MissionRewardAmount = [],
        };
        var missions = new List<MissionExcelT>
        {
            Row(DailyMeta, MissionCategory.Daily, MissionResetType.Daily, MissionCompleteConditionType.Reset_CompleteMission, 5, [.. Dailies, Sudden]),
            Row(Expired, MissionCategory.Daily, MissionResetType.Daily, MissionCompleteConditionType.Reset_CompleteMission, 6, [.. Dailies, Sudden], "2025-09-24 03:59:59"),
            Row(WeeklyMeta, MissionCategory.Weekly, MissionResetType.Weekly, MissionCompleteConditionType.Reset_CompleteMission, 6, [.. Weeklies]),
            Row(Sudden, MissionCategory.DailySudden, MissionResetType.Daily, MissionCompleteConditionType.Reset_CraftCount),
        };
        missions.AddRange(Dailies.Select(id => Row(id, MissionCategory.Daily, MissionResetType.Daily, MissionCompleteConditionType.Reset_CraftCount)));
        missions.AddRange(Weeklies.Select(id => Row(id, MissionCategory.Weekly, MissionResetType.Weekly, MissionCompleteConditionType.Reset_CraftCount)));

        var service = new ExcelTableService();
        var caches = (ConcurrentDictionary<Type, object>)typeof(ExcelTableService).GetField("caches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        caches[typeof(MissionExcelT)] = missions;
        caches[typeof(BattlePassMissionExcelT)] = new List<BattlePassMissionExcelT>();
        caches[typeof(EventContentMissionExcelT)] = new List<EventContentMissionExcelT>();
        return service;
    }

    private static MissionProgressDBServer? Row(SchaleDataContext db, long id) => db.MissionProgresses.SingleOrDefault(x => x.MissionUniqueId == id);

    private static void AddClaim(SchaleDataContext db, long id, DateTime time) =>
        db.MissionHistories.Add(new MissionHistoryDBServer { AccountServerId = 1, MissionUniqueId = id, CompleteTime = time });

    private static void AddComplete(SchaleDataContext db, long id)
    {
        db.MissionProgresses.Add(new MissionProgressDBServer { AccountServerId = 1, MissionUniqueId = id, StartTime = DateTime.Now, Complete = true, ProgressParameters = new() { [0] = 1 } });
        db.SaveChanges();
    }

    private static MissionService Service() => new(Excels, Mapper);

    private static MissionHandler Handler() => new(null!, new FixedSessionService(), Mapper, Excels,
        new ParcelHandler(Excels, Mapper, Service()), Service(), new MissionStateEvaluator(Excels));

    private static SessionKey Key(AccountDBServer account) => new() { AccountServerId = account.ServerId, MxToken = "t" };

    private class FixedSessionService : ISessionKeyService
    {
        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext context, SessionKey? sessionKey) =>
            Task.FromResult(context.Accounts.Single(x => x.ServerId == sessionKey!.AccountServerId));
        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) => throw new NotSupportedException();
        public bool ValidateRequest(RequestPacket request) => true;
        public void RevokeSession(long userId) { }
        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"schale-completemission-{Guid.NewGuid():N}.sqlite3");
        var context = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei1" };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(1));
        db.SaveChanges();
        return account;
    }

    private static readonly IMapper Mapper = BuildMapper();

    private static IMapper BuildMapper()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly);
        return services.BuildServiceProvider().GetRequiredService<IMapper>();
    }
}
