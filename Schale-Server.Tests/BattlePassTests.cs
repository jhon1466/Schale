using System.Reflection;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale_Server.Services;
using Xunit;

namespace Schale_Server.Tests;

public class BattlePassTests
{
    private static (SchaleDataContext Db, SqliteConnection Connection) CreateMemoryDb()
    {
        var conn = new SqliteConnection("DataSource=:memory:");
        conn.Open();
        var options = new DbContextOptionsBuilder<SchaleDataContext>()
            .UseSqlite(conn)
            .Options;
        var db = new SchaleDataContext(options);
        db.Database.EnsureCreated();
        db.Accounts.Add(new AccountDBServer
        {
            ServerId = 1,
            Nickname = "Sensei",
            Level = 90
        });
        db.SaveChanges();
        return (db, conn);
    }

    private static ExcelTableService CreateExcelWithSyntheticBattlePass()
    {
        var service = new ExcelTableService();
        var cachesField = typeof(ExcelTableService).GetField("caches", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var caches = (System.Collections.Concurrent.ConcurrentDictionary<Type, object>)cachesField.GetValue(service)!;

        caches[typeof(BattlePassInfoExcelT)] = new List<BattlePassInfoExcelT>
        {
            new()
            {
                Id = 3,
                FreeRewardGroupID = 30,
                PurchaseRewardGroupID = 31,
                NormalProductGroupID = 301,
                PremiumProductGroupID = 302,
                DiscountPremiumProductGroupID = 303,
                NextLvNeedExp = 1000,
                PassLvUpGoodsID = 300,
                BuyPremiumLvUpAmount = 10,
                SalePeriodFrom = "2026-11-10 11:00:00",
                SalePeriodTo = "2026-12-24 10:59:59"
            }
        };

        caches[typeof(BattlePassLevelExcelT)] = Enumerable.Range(1, 60)
            .Select(lv => new BattlePassLevelExcelT { BattlePassId = 3, Level = lv })
            .ToList();

        caches[typeof(BattlePassRewardExcelT)] = new List<BattlePassRewardExcelT>();

        caches[typeof(BattlePassExpLimitExcelT)] = new List<BattlePassExpLimitExcelT>
        {
            new() { BattlePassId = 3, LimitStartTime = "2026-11-10 11:00:00", LimitEndTime = "2026-11-16 03:59:59", ExpLimitAmount = 13000 },
            new() { BattlePassId = 3, LimitStartTime = "2026-11-16 04:00:00", LimitEndTime = "2026-11-23 03:59:59", ExpLimitAmount = 13000 }
        };

        caches[typeof(ProductBattlePassExcelT)] = new List<ProductBattlePassExcelT>
        {
            new()
            {
                Id = 981021,
                StoreType = StoreType.STEAM,
                BattlePassProductGroupId = 301,
                ParcelType = [],
                ParcelId = [],
                ParcelAmount = []
            },
            new()
            {
                Id = 981022,
                StoreType = StoreType.STEAM,
                BattlePassProductGroupId = 302,
                ParcelType = [ParcelType.Emblem, ParcelType.Currency, ParcelType.StudentFrame],
                ParcelId = [9100002, 3, 9100000],
                ParcelAmount = [1, 200, 1]
            },
            new()
            {
                Id = 981023,
                StoreType = StoreType.STEAM,
                BattlePassProductGroupId = 303,
                ParcelType = [ParcelType.Emblem, ParcelType.Currency, ParcelType.StudentFrame],
                ParcelId = [9100002, 3, 9100000],
                ParcelAmount = [1, 200, 1]
            }
        };

        caches[typeof(ShopCashExcelT)] = new List<ShopCashExcelT>
        {
            new() { Id = 981021, CashProductId = 981021, CategoryType = ProductCategory.BattlePass, PackageClientType = PurchaseSourceType.ProductBattlePass },
            new() { Id = 981022, CashProductId = 981022, CategoryType = ProductCategory.BattlePass, PackageClientType = PurchaseSourceType.ProductBattlePass },
            new() { Id = 981023, CashProductId = 981023, CategoryType = ProductCategory.BattlePass, PackageClientType = PurchaseSourceType.ProductBattlePass }
        };

        return service;
    }

    [Fact]
    public async Task UnlockSeasonMaxLevelUsesRealPremiumGroupIdAndLeavesRewardsClaimable()
    {
        var (db, conn) = CreateMemoryDb();
        await using var _ = db;
        using var __ = conn;

        var excel = CreateExcelWithSyntheticBattlePass();
        var service = new BattlePassService(excel);
        var season = service.GetSeasonInfo(3)!;
        var now = new DateTime(2026, 11, 20, 12, 0, 0);

        var bp = await service.UnlockSeasonAsync(db, 1, season, setMaxLevel: true, now);
        await db.SaveChangesAsync();

        Assert.Equal(60, bp.PassLevel);
        Assert.Equal(0, bp.PassExp);
        Assert.Equal(302, bp.PurchaseGroupId);
        Assert.Equal(0, bp.ReceiveRewardLevel);
        Assert.Equal(0, bp.ReceivePurchaseRewardLevel);
        Assert.True(service.IsPaidUnlocked(bp));
    }

    [Fact]
    public async Task UnlockSeasonHealsLegacyBuggyRowFromOldUnlockAll()
    {
        var (db, conn) = CreateMemoryDb();
        await using var _ = db;
        using var __ = conn;

        var now = new DateTime(2026, 11, 20, 12, 0, 0);
        db.BattlePasses.Add(new BattlePassDBServer
        {
            AccountServerId = 1,
            BattlePassId = 3,
            PassLevel = 50,
            PassExp = 0,
            PurchaseGroupId = 1, // Legacy bug value!
            ReceiveRewardLevel = 50,
            ReceivePurchaseRewardLevel = 50,
            LastWeeklyPassExpLimitRefreshDate = now
        });
        await db.SaveChangesAsync();

        var service = new BattlePassService(CreateExcelWithSyntheticBattlePass());
        var season = service.GetSeasonInfo(3)!;

        var bp = await service.UnlockSeasonAsync(db, 1, season, setMaxLevel: true, now);
        await db.SaveChangesAsync();

        Assert.Equal(60, bp.PassLevel);
        Assert.Equal(302, bp.PurchaseGroupId);
        Assert.Equal(0, bp.ReceiveRewardLevel);
        Assert.Equal(0, bp.ReceivePurchaseRewardLevel);
    }

    [Fact]
    public async Task NormalizeAutoHealsLegacyPurchaseGroupIdOnRead()
    {
        var (db, conn) = CreateMemoryDb();
        await using var _ = db;
        using var __ = conn;

        var now = new DateTime(2026, 11, 20, 12, 0, 0);
        db.BattlePasses.Add(new BattlePassDBServer
        {
            AccountServerId = 1,
            BattlePassId = 3,
            PassLevel = 50,
            PurchaseGroupId = 1,
            ReceiveRewardLevel = 50,
            ReceivePurchaseRewardLevel = 50,
            LastWeeklyPassExpLimitRefreshDate = now
        });
        await db.SaveChangesAsync();

        var service = new BattlePassService(CreateExcelWithSyntheticBattlePass());
        var bp = await service.GetOrCreateAsync(db, 1, 3, now);

        Assert.Equal(302, bp.PurchaseGroupId);
        Assert.Equal(0, bp.ReceivePurchaseRewardLevel);
        Assert.True(service.IsPaidUnlocked(bp));
    }

    [Fact]
    public async Task BuildPurchasedProductListMapsViaProductBattlePassExcel()
    {
        var (db, conn) = CreateMemoryDb();
        await using var _ = db;
        using var __ = conn;

        var now = new DateTime(2026, 11, 20, 12, 0, 0);
        var service = new BattlePassService(CreateExcelWithSyntheticBattlePass());
        await service.UnlockSeasonAsync(db, 1, service.GetSeasonInfo(3)!, setMaxLevel: true, now);
        await db.SaveChangesAsync();

        var list = service.BuildPurchasedProductList(db, 1, now, out var modified);
        Assert.False(modified);

        var entry = Assert.Single(list);
        Assert.Equal(981022, entry.ProductId);
        Assert.Equal(3, entry.BattlePassId);
        Assert.Equal(302, entry.PurchaseBattlePassGroupId);
    }

    [Fact]
    public async Task InGameCashShopPurchaseAppliesNormalThenDiscountPremiumUpgrade()
    {
        var (db, conn) = CreateMemoryDb();
        await using var _ = db;
        using var __ = conn;

        var excel = CreateExcelWithSyntheticBattlePass();
        var service = new BattlePassService(excel);
        var now = new DateTime(2026, 11, 20, 12, 0, 0);
        var shopCash = excel.GetTable<ShopCashExcelT>();

        // 1. Buy Normal (301)
        var normal = await service.TryApplyCashShopPurchaseAsync(db, 1, shopCash.Single(x => x.Id == 981021), now);
        await db.SaveChangesAsync();

        Assert.NotNull(normal);
        Assert.Equal(301, normal!.BattlePass.PurchaseGroupId);
        Assert.Equal(1, normal.BattlePass.PassLevel);
        Assert.Empty(normal.BonusParcels);

        // 2. Upgrade to DiscountPremium (303) -> +10 levels + 3 bonus parcels
        var upgrade = await service.TryApplyCashShopPurchaseAsync(db, 1, shopCash.Single(x => x.Id == 981023), now);
        await db.SaveChangesAsync();

        Assert.NotNull(upgrade);
        Assert.Equal(303, upgrade!.BattlePass.PurchaseGroupId);
        Assert.Equal(11, upgrade.BattlePass.PassLevel);
        Assert.Equal(3, upgrade.BonusParcels.Count);
    }

    [Fact]
    public void ExpAndLevelAddCapAtMaxLevelAndRefreshWeeklyWindow()
    {
        var service = new BattlePassService(CreateExcelWithSyntheticBattlePass());
        var week1 = new DateTime(2026, 11, 12, 12, 0, 0);
        var week2 = new DateTime(2026, 11, 18, 12, 0, 0);

        var bp = new BattlePassDBServer
        {
            AccountServerId = 1,
            BattlePassId = 3,
            PassLevel = 58,
            PassExp = 500,
            WeeklyPassExp = 9000,
            LastWeeklyPassExpLimitRefreshDate = week1
        };

        // Crossing into week 2 resets WeeklyPassExp before adding new exp, and caps level at 60 with 0 overflow exp.
        service.AddPassExp(bp, 5000, week2);

        Assert.Equal(60, bp.PassLevel);
        Assert.Equal(0, bp.PassExp);
        Assert.Equal(5000, bp.WeeklyPassExp);
    }

    [Fact]
    public void ToInfoDBStripsServerOnlyEntityFields()
    {
        var entity = new BattlePassDBServer
        {
            ServerId = 42,
            AccountServerId = 99,
            BattlePassId = 3,
            PassLevel = 60,
            PurchaseGroupId = 302
        };

        var dto = BattlePassService.ToInfoDB(entity);
        var json = JObject.FromObject(dto);

        Assert.False(json.ContainsKey("ServerId"));
        Assert.False(json.ContainsKey("AccountServerId"));
        Assert.Equal(302, json["PurchaseGroupId"]!.Value<long>());
    }

    [Fact]
    public void DisplaySequenceKeepsBattlePassExpSoRewardModalAppears()
    {
        var expParcel = new Schale.MX.GameLogic.Parcel.ParcelInfo
        {
            Key = new Schale.MX.GameLogic.Parcel.ParcelKeyPair { Type = ParcelType.BattlePassExp, Id = 3 },
            Amount = 100
        };

        var display = ParcelHandler.DisplaySequenceFor([expParcel]);

        var shown = Assert.Single(display);
        Assert.Equal(ParcelType.BattlePassExp, shown.Key.Type);
        Assert.Equal(3, shown.Key.Id);
        Assert.Equal(100, shown.Amount);
    }
}
