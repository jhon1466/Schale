using System.Globalization;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;

namespace Schale_Server.Services;

public record BattlePassPurchaseApplication(
    BattlePassDBServer BattlePass,
    BattlePassProductPurchaseDB ProductPurchase,
    List<ParcelInfo> BonusParcels);

public class BattlePassService
{
    private const int DefaultMaxLevel = 60;
    private readonly ExcelTableService _excelTableService;

    public BattlePassService(ExcelTableService excelTableService)
    {
        _excelTableService = excelTableService;
    }

    public BattlePassInfoExcelT? GetSeasonInfo(long battlePassId) =>
        _excelTableService.GetTable<BattlePassInfoExcelT>()
            .FirstOrDefault(x => x.Id == battlePassId);

    public BattlePassInfoExcelT? GetActiveSeason(DateTime now)
    {
        var seasons = _excelTableService.GetTable<BattlePassInfoExcelT>();
        if (seasons.Count == 0)
            return null;

        var active = seasons.FirstOrDefault(s =>
            TryParseExcelTime(s.SalePeriodFrom, out var from) &&
            TryParseExcelTime(s.SalePeriodTo, out var to) &&
            now >= from && now <= to);

        return active ?? seasons.OrderByDescending(s => s.Id).First();
    }

    public int GetMaxLevel(long battlePassId)
    {
        var levelRows = _excelTableService.GetTable<BattlePassLevelExcelT>()
            .Where(x => x.BattlePassId == battlePassId)
            .ToList();

        if (levelRows.Count > 0)
            return (int)levelRows.Max(x => x.Level);

        var season = GetSeasonInfo(battlePassId);
        if (season != null)
        {
            var rewardRows = _excelTableService.GetTable<BattlePassRewardExcelT>()
                .Where(x => x.RewardGroupId == season.FreeRewardGroupID || x.RewardGroupId == season.PurchaseRewardGroupID)
                .ToList();

            if (rewardRows.Count > 0)
                return (int)rewardRows.Max(x => x.Level);
        }

        return DefaultMaxLevel;
    }

    public static bool IsValidPurchaseGroupId(BattlePassInfoExcelT season, long purchaseGroupId) =>
        purchaseGroupId != 0 &&
        (purchaseGroupId == season.NormalProductGroupID ||
         purchaseGroupId == season.PremiumProductGroupID ||
         purchaseGroupId == season.DiscountPremiumProductGroupID);

    public static long GetPreferredPaidPurchaseGroupId(BattlePassInfoExcelT season)
    {
        if (season.PremiumProductGroupID != 0)
            return season.PremiumProductGroupID;
        if (season.NormalProductGroupID != 0)
            return season.NormalProductGroupID;
        return season.DiscountPremiumProductGroupID;
    }

    public bool IsPaidUnlocked(BattlePassDBServer bp)
    {
        var season = GetSeasonInfo(bp.BattlePassId);
        return season != null
            ? IsValidPurchaseGroupId(season, bp.PurchaseGroupId)
            : bp.PurchaseGroupId != 0;
    }

    public bool Normalize(BattlePassDBServer bp, DateTime now)
    {
        var changed = false;
        var season = GetSeasonInfo(bp.BattlePassId);

        if (season != null)
        {
            // Auto-heal legacy rows written with PurchaseGroupId = 1 (from older unlock commands).
            // The client compares PurchaseGroupId against Normal/Premium/DiscountPremiumProductGroupID (e.g. 101/102/103, 301/302/303),
            // so 1 kept the right-hand paid track locked behind padlocks.
            if (bp.PurchaseGroupId != 0 && !IsValidPurchaseGroupId(season, bp.PurchaseGroupId))
            {
                var wasLegacyUnlock = bp.PurchaseGroupId == 1;
                bp.PurchaseGroupId = GetPreferredPaidPurchaseGroupId(season);
                if (wasLegacyUnlock && bp.ReceivePurchaseRewardLevel > 0)
                    bp.ReceivePurchaseRewardLevel = 0;
                changed = true;
            }

            var maxLevel = GetMaxLevel(bp.BattlePassId);
            if (bp.PassLevel < 1)
            {
                bp.PassLevel = 1;
                changed = true;
            }
            else if (bp.PassLevel > maxLevel)
            {
                bp.PassLevel = maxLevel;
                bp.PassExp = 0;
                changed = true;
            }
            else if (bp.PassLevel == maxLevel && bp.PassExp != 0)
            {
                bp.PassExp = 0;
                changed = true;
            }

            if (bp.PassExp < 0)
            {
                bp.PassExp = 0;
                changed = true;
            }

            if (bp.ReceiveRewardLevel < 0 || bp.ReceiveRewardLevel > bp.PassLevel)
            {
                bp.ReceiveRewardLevel = Math.Clamp(bp.ReceiveRewardLevel, 0, bp.PassLevel);
                changed = true;
            }

            if (bp.ReceivePurchaseRewardLevel < 0 || bp.ReceivePurchaseRewardLevel > bp.PassLevel)
            {
                bp.ReceivePurchaseRewardLevel = Math.Clamp(bp.ReceivePurchaseRewardLevel, 0, bp.PassLevel);
                changed = true;
            }

            if (RefreshWeeklyExpWindowIfNeeded(bp, now))
                changed = true;
        }

        return changed;
    }

    public void AddPassExp(BattlePassDBServer bp, long amount, DateTime now)
    {
        Normalize(bp, now);
        if (amount <= 0)
            return;

        var maxLevel = GetMaxLevel(bp.BattlePassId);
        bp.WeeklyPassExp += amount;

        if (bp.PassLevel >= maxLevel)
        {
            bp.PassLevel = maxLevel;
            bp.PassExp = 0;
            return;
        }

        bp.PassExp += amount;

        var needExp = GetSeasonInfo(bp.BattlePassId)?.NextLvNeedExp ?? 0;
        while (needExp > 0 && bp.PassExp >= needExp && bp.PassLevel < maxLevel)
        {
            bp.PassExp -= needExp;
            bp.PassLevel += 1;
        }

        if (bp.PassLevel >= maxLevel)
        {
            bp.PassLevel = maxLevel;
            bp.PassExp = 0;
        }
    }

    public void AddPassLevels(BattlePassDBServer bp, int levels, DateTime now)
    {
        Normalize(bp, now);
        if (levels <= 0)
            return;

        var maxLevel = GetMaxLevel(bp.BattlePassId);
        bp.PassLevel = Math.Min(maxLevel, bp.PassLevel + levels);
        if (bp.PassLevel >= maxLevel)
            bp.PassExp = 0;
    }

    public async Task<BattlePassDBServer> GetOrCreateAsync(
        SchaleDataContext db,
        long accountServerId,
        long battlePassId,
        DateTime now)
    {
        var bp = await db.BattlePasses
            .FirstOrDefaultAsync(x => x.AccountServerId == accountServerId && x.BattlePassId == battlePassId);

        if (bp == null)
        {
            bp = new BattlePassDBServer
            {
                AccountServerId = accountServerId,
                BattlePassId = battlePassId,
                PassLevel = 1,
                PassExp = 0,
                PurchaseGroupId = 0,
                ReceiveRewardLevel = 0,
                ReceivePurchaseRewardLevel = 0,
                WeeklyPassExp = 0,
                LastWeeklyPassExpLimitRefreshDate = now
            };
            db.BattlePasses.Add(bp);
            await db.SaveChangesAsync();
        }
        else if (Normalize(bp, now))
        {
            await db.SaveChangesAsync();
        }

        return bp;
    }

    public async Task<BattlePassDBServer> UnlockSeasonAsync(
        SchaleDataContext db,
        long accountServerId,
        BattlePassInfoExcelT season,
        bool setMaxLevel,
        DateTime now)
    {
        var bp = await db.BattlePasses
            .FirstOrDefaultAsync(x => x.AccountServerId == accountServerId && x.BattlePassId == season.Id);

        if (bp == null)
        {
            bp = new BattlePassDBServer
            {
                AccountServerId = accountServerId,
                BattlePassId = season.Id,
                PassLevel = 1,
                PassExp = 0,
                PurchaseGroupId = 0,
                ReceiveRewardLevel = 0,
                ReceivePurchaseRewardLevel = 0,
                WeeklyPassExp = 0,
                LastWeeklyPassExpLimitRefreshDate = now
            };
            db.BattlePasses.Add(bp);
        }

        var wasLegacyInvalid = bp.PurchaseGroupId != 0 && !IsValidPurchaseGroupId(season, bp.PurchaseGroupId);
        var wasUnpurchased = bp.PurchaseGroupId == 0;

        bp.PurchaseGroupId = GetPreferredPaidPurchaseGroupId(season);

        // If the row was corrupted by the old buggy unlockall (PurchaseGroupId=1, ReceiveRewardLevel=50, ReceivePurchaseRewardLevel=50),
        // reset receive levels so the player can actually claim all rewards in-game.
        if (wasLegacyInvalid || wasUnpurchased)
        {
            bp.ReceivePurchaseRewardLevel = 0;
            if (setMaxLevel && wasLegacyInvalid && bp.ReceiveRewardLevel == 50)
                bp.ReceiveRewardLevel = 0;
        }

        if (setMaxLevel)
        {
            bp.PassLevel = GetMaxLevel(season.Id);
            bp.PassExp = 0;
        }

        Normalize(bp, now);
        return bp;
    }

    public List<BattlePassProductPurchaseDB> BuildPurchasedProductList(
        SchaleDataContext db,
        long accountServerId,
        DateTime now,
        out bool dbModified)
    {
        dbModified = false;
        var battlePasses = db.BattlePasses
            .Where(x => x.AccountServerId == accountServerId && x.PurchaseGroupId != 0)
            .ToList();

        var result = new List<BattlePassProductPurchaseDB>();
        if (battlePasses.Count == 0)
            return result;

        var productBpExcels = _excelTableService.GetTable<ProductBattlePassExcelT>();
        var shopCashExcels = _excelTableService.GetTable<ShopCashExcelT>();

        foreach (var bp in battlePasses)
        {
            if (Normalize(bp, now))
                dbModified = true;

            var shopCash = ResolveShopCashForPurchaseGroup(productBpExcels, shopCashExcels, bp.PurchaseGroupId);
            if (shopCash == null)
                continue;

            result.Add(new BattlePassProductPurchaseDB
            {
                ProductId = shopCash.Id,
                BattlePassId = bp.BattlePassId,
                PurchaseBattlePassGroupId = bp.PurchaseGroupId
            });
        }

        return result;
    }

    public async Task<BattlePassPurchaseApplication?> TryApplyCashShopPurchaseAsync(
        SchaleDataContext db,
        long accountServerId,
        ShopCashExcelT shopCash,
        DateTime now)
    {
        var productBp = _excelTableService.GetTable<ProductBattlePassExcelT>()
            .FirstOrDefault(x => x.Id == shopCash.CashProductId);

        if (productBp == null)
            return null;

        var groupId = productBp.BattlePassProductGroupId;
        var season = _excelTableService.GetTable<BattlePassInfoExcelT>()
            .FirstOrDefault(s =>
                s.NormalProductGroupID == groupId ||
                s.PremiumProductGroupID == groupId ||
                s.DiscountPremiumProductGroupID == groupId);

        if (season == null)
            return null;

        var bp = await db.BattlePasses
            .FirstOrDefaultAsync(x => x.AccountServerId == accountServerId && x.BattlePassId == season.Id);

        if (bp == null)
        {
            bp = new BattlePassDBServer
            {
                AccountServerId = accountServerId,
                BattlePassId = season.Id,
                PassLevel = 1,
                PassExp = 0,
                PurchaseGroupId = 0,
                ReceiveRewardLevel = 0,
                ReceivePurchaseRewardLevel = 0,
                WeeklyPassExp = 0,
                LastWeeklyPassExpLimitRefreshDate = now
            };
            db.BattlePasses.Add(bp);
        }
        else
        {
            Normalize(bp, now);
        }

        var isPremiumUpgrade = groupId == season.PremiumProductGroupID || groupId == season.DiscountPremiumProductGroupID;
        var alreadyHasPremium = bp.PurchaseGroupId == season.PremiumProductGroupID || bp.PurchaseGroupId == season.DiscountPremiumProductGroupID;

        if (!alreadyHasPremium)
            bp.PurchaseGroupId = groupId;

        if (isPremiumUpgrade && !alreadyHasPremium && season.BuyPremiumLvUpAmount > 0)
            AddPassLevels(bp, season.BuyPremiumLvUpAmount, now);

        var bonusParcels = new List<ParcelInfo>();
        var parcelTypes = productBp.ParcelType ?? [];
        var parcelIds = productBp.ParcelId ?? [];
        var parcelAmounts = productBp.ParcelAmount ?? [];
        var count = Math.Min(parcelTypes.Count, Math.Min(parcelIds.Count, parcelAmounts.Count));

        for (var i = 0; i < count; i++)
        {
            bonusParcels.Add(new ParcelInfo
            {
                Key = new ParcelKeyPair { Type = parcelTypes[i], Id = parcelIds[i] },
                Amount = parcelAmounts[i]
            });
        }

        var purchaseDb = new BattlePassProductPurchaseDB
        {
            ProductId = shopCash.Id,
            BattlePassId = bp.BattlePassId,
            PurchaseBattlePassGroupId = bp.PurchaseGroupId
        };

        return new BattlePassPurchaseApplication(bp, purchaseDb, bonusParcels);
    }

    public static BattlePassInfoDB ToInfoDB(BattlePassDBServer bp) => new()
    {
        BattlePassId = bp.BattlePassId,
        PassLevel = bp.PassLevel,
        PassExp = bp.PassExp,
        PurchaseGroupId = bp.PurchaseGroupId,
        ReceiveRewardLevel = bp.ReceiveRewardLevel,
        ReceivePurchaseRewardLevel = bp.ReceivePurchaseRewardLevel,
        WeeklyPassExp = bp.WeeklyPassExp,
        LastWeeklyPassExpLimitRefreshDate = bp.LastWeeklyPassExpLimitRefreshDate
    };

    private static ShopCashExcelT? ResolveShopCashForPurchaseGroup(
        List<ProductBattlePassExcelT> productBpExcels,
        List<ShopCashExcelT> shopCashExcels,
        long purchaseGroupId)
    {
        var matchingProducts = productBpExcels
            .Where(x => x.BattlePassProductGroupId == purchaseGroupId)
            .OrderBy(x => x.StoreType switch
            {
                StoreType.STEAM => 0,
                StoreType.GooglePlay => 1,
                StoreType.AppStore => 2,
                StoreType.OneStore => 3,
                StoreType.GalaxyStore => 4,
                _ => 5
            })
            .ToList();

        foreach (var prod in matchingProducts)
        {
            var shopCash = shopCashExcels.FirstOrDefault(x => x.CashProductId == prod.Id);
            if (shopCash != null)
                return shopCash;
        }

        return null;
    }

    private bool RefreshWeeklyExpWindowIfNeeded(BattlePassDBServer bp, DateTime now)
    {
        var limits = _excelTableService.GetTable<BattlePassExpLimitExcelT>()
            .Where(x => x.BattlePassId == bp.BattlePassId);

        foreach (var window in limits)
        {
            if (TryParseExcelTime(window.LimitStartTime, out var start) &&
                TryParseExcelTime(window.LimitEndTime, out var end) &&
                now >= start && now <= end)
            {
                if (bp.LastWeeklyPassExpLimitRefreshDate < start)
                {
                    bp.WeeklyPassExp = 0;
                    bp.LastWeeklyPassExpLimitRefreshDate = now;
                    return true;
                }
                break;
            }
        }

        return false;
    }

    private static bool TryParseExcelTime(string? value, out DateTime parsed)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            parsed = default;
            return false;
        }

        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed);
    }
}
