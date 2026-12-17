using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.Data.ModelMapping;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Schale_Server.Services;

public class ShopManager
{
    private readonly ExcelTableService _excelTableService;
    private readonly SharedDataCacheService _sharedDataCacheService;
    private readonly ParcelHandler _parcelHandler;
    private readonly IMapper _mapper;

    private List<ItemExcelT> _itemExcels = [];
    private List<GoodsExcelT> _goodsExcels = [];
    private List<PickupDuplicateBonusExcelT> _pickupDuplicateBonusExcels = [];
    private List<ShopRecruitExcelT> _shopRecruitmentExcels = [];
    private List<CharacterExcelT> _characterExcels = [];
    private Dictionary<long, CharacterExcelT> _charactersById = [];
    private Dictionary<long, GachaGroupExcelT> _gachaGroupsById = [];
    private Dictionary<long, List<GachaElementExcelT>> _gachaElementsByGroup = [];
    private Dictionary<long, List<GachaElementRecursiveExcelT>> _gachaRecursiveByGroup = [];
    private readonly Dictionary<long, (List<CharacterExcelT> Ssr, List<CharacterExcelT> Sr, List<CharacterExcelT> R)> _gachaGroupPoolCache = [];

    public ShopManager(
        ExcelTableService excelTableService,
        SharedDataCacheService sharedDataCacheService,
        ParcelHandler parcelHandler,
        IMapper mapper)
    {
        _excelTableService = excelTableService;
        _sharedDataCacheService = sharedDataCacheService;
        _parcelHandler = parcelHandler;
        _mapper = mapper;

        Reload();
        _excelTableService.TablesReloaded += Reload;
    }

    public void Reload()
    {
        _itemExcels = _excelTableService.GetTable<ItemExcelT>();
        _goodsExcels = _excelTableService.GetTable<GoodsExcelT>();
        _pickupDuplicateBonusExcels = _excelTableService.GetTable<PickupDuplicateBonusExcelT>();
        _shopRecruitmentExcels = _excelTableService.GetTable<ShopRecruitExcelT>();
        var characterExcels = _excelTableService.GetTable<CharacterExcelT>()
            .GetReleaseCharacters().ToList();
        _characterExcels = characterExcels;
        _charactersById = characterExcels
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());
        _gachaGroupsById = _excelTableService.GetTable<GachaGroupExcelT>()
            .GroupBy(x => x.ID)
            .ToDictionary(g => g.Key, g => g.First());
        _gachaElementsByGroup = _excelTableService.GetTable<GachaElementExcelT>()
            .GroupBy(x => x.GachaGroupID)
            .ToDictionary(g => g.Key, g => g.ToList());
        _gachaRecursiveByGroup = _excelTableService.GetTable<GachaElementRecursiveExcelT>()
            .GroupBy(x => x.GachaGroupID)
            .ToDictionary(g => g.Key, g => g.ToList());

        lock (_gachaGroupPoolCache)
        {
            _gachaGroupPoolCache.Clear();
        }
    }

    private long ResolveGoodsGachaAmount(long goodsId, long fallbackAmount)
    {
        if (goodsId <= 0)
            return fallbackAmount;

        var goods = _goodsExcels.FirstOrDefault(x => x.Id == goodsId);
        if (goods?.ParcelType == null || goods.ParcelAmount == null)
            return fallbackAmount;

        long total = 0;
        var count = Math.Min(goods.ParcelType.Count, goods.ParcelAmount.Count);
        for (int i = 0; i < count; i++)
        {
            if (goods.ParcelType[i] == ParcelType.GachaGroup && goods.ParcelAmount[i] > 0)
                total += goods.ParcelAmount[i];
        }

        return total > 0 ? total : fallbackAmount;
    }

    private List<long> ResolveGoodsSlotGroups(ShopRecruitExcelT banner, long goodsId, long gachaAmount)
    {
        var effectiveGoodsId = goodsId > 0
            ? goodsId
            : (gachaAmount >= 10 && banner.TenGachaGoodsId > 0 ? banner.TenGachaGoodsId : banner.OneGachaGoodsId);

        if (effectiveGoodsId <= 0)
            return [];

        var goods = _goodsExcels.FirstOrDefault(x => x.Id == effectiveGoodsId);
        if (goods?.ParcelType == null || goods.ParcelId == null || goods.ParcelAmount == null)
            return [];

        var slots = new List<long>();
        var count = Math.Min(goods.ParcelType.Count, Math.Min(goods.ParcelId.Count, goods.ParcelAmount.Count));
        for (int i = 0; i < count; i++)
        {
            if (goods.ParcelType[i] != ParcelType.GachaGroup)
                continue;

            var repeat = (int)Math.Clamp(goods.ParcelAmount[i], 0, 100);
            for (int r = 0; r < repeat; r++)
                slots.Add(goods.ParcelId[i]);
        }

        return slots;
    }

    private (List<CharacterExcelT> Ssr, List<CharacterExcelT> Sr, List<CharacterExcelT> R) ResolveGachaGroupPools(long groupId)
    {
        lock (_gachaGroupPoolCache)
        {
            if (_gachaGroupPoolCache.TryGetValue(groupId, out var cached))
                return cached;
        }

        var visited = new HashSet<long>();
        var ssr = new Dictionary<long, CharacterExcelT>();
        var sr = new Dictionary<long, CharacterExcelT>();
        var r = new Dictionary<long, CharacterExcelT>();

        void Walk(long gid)
        {
            if (!visited.Add(gid))
                return;

            if (_gachaGroupsById.TryGetValue(gid, out var grp) && grp.IsRecursive &&
                _gachaRecursiveByGroup.TryGetValue(gid, out var recs))
            {
                foreach (var rec in recs)
                {
                    if (rec.ParcelType == ParcelType.GachaGroup)
                        Walk(rec.ParcelID);
                }
            }

            if (_gachaElementsByGroup.TryGetValue(gid, out var elems))
            {
                foreach (var el in elems)
                {
                    if (el.ParcelType != ParcelType.Character)
                        continue;
                    if (!_charactersById.TryGetValue(el.ParcelID, out var ch))
                        continue;

                    if (el.Rarity == Rarity.SSR || ch.DefaultStarGrade >= 3)
                        ssr.TryAdd(ch.Id, ch);
                    else if (el.Rarity == Rarity.SR || ch.DefaultStarGrade == 2)
                        sr.TryAdd(ch.Id, ch);
                    else
                        r.TryAdd(ch.Id, ch);
                }
            }
        }

        Walk(groupId);
        var result = (ssr.Values.ToList(), sr.Values.ToList(), r.Values.ToList());

        lock (_gachaGroupPoolCache)
        {
            _gachaGroupPoolCache[groupId] = result;
        }

        return result;
    }

    private CharacterExcelT RollSinglePull(
        ShopCategoryType categoryType,
        CharacterExcelT? rateUpChar,
        List<CharacterExcelT> otherRateUpList,
        long rateUpSSRRate,
        long fesSSRRate,
        long limitedSSRRate,
        long permanentSSRRate,
        long srRate,
        IReadOnlyList<CharacterExcelT> ssrPool,
        IReadOnlyList<CharacterExcelT> srPool,
        IReadOnlyList<CharacterExcelT> rPool,
        bool guaranteedSsr,
        bool guaranteedSr)
    {
        var effectiveSsr = ssrPool.Count > 0 ? ssrPool : _sharedDataCacheService.CharaListSSRNormal;
        var effectiveSr = srPool.Count > 0 ? srPool : _sharedDataCacheService.CharaListSRNormal;
        var effectiveR = rPool.Count > 0 ? rPool : _sharedDataCacheService.CharaListRNormal;

        if (guaranteedSsr)
            return GachaService.GetRandomCharacterId(effectiveSsr);

        var hasRateUp = rateUpSSRRate > 0 && rateUpChar != null && rateUpChar.Id > 0;
        var isFesBanner = categoryType is ShopCategoryType.FesGacha or ShopCategoryType.SelectPickupFesGacha;

        long rateUpEnd = hasRateUp ? rateUpSSRRate : 0;
        long fesEnd = rateUpEnd + (isFesBanner ? fesSSRRate : 0);
        long limitedEnd = fesEnd + limitedSSRRate;
        long permEnd = limitedEnd + permanentSSRRate;
        long srEnd = permEnd + srRate;

        var randomNumber = Random.Shared.NextInt64(1000);

        if (randomNumber < rateUpEnd)
            return rateUpChar!;

        if (randomNumber < fesEnd)
        {
            var fesPool = _sharedDataCacheService.CharaListFest.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
            if (fesPool.Count > 0)
                return GachaService.GetRandomCharacterId(fesPool);
            return GachaService.GetRandomCharacterId(effectiveSsr);
        }

        if (randomNumber < limitedEnd)
        {
            var limitedPool = _sharedDataCacheService.CharaListUnique.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
            if (limitedPool.Count > 0)
                return GachaService.GetRandomCharacterId(limitedPool);
            return GachaService.GetRandomCharacterId(effectiveSsr);
        }

        if (randomNumber < permEnd)
        {
            var excludeRateUp = hasRateUp && effectiveSsr.Count > 1;
            return GachaService.GetRandomCharacterId(effectiveSsr, rateUpChar?.Id ?? -1, excludeRateUp);
        }

        if (randomNumber < srEnd || guaranteedSr)
            return GachaService.GetRandomCharacterId(effectiveSr);

        return GachaService.GetRandomCharacterId(effectiveR);
    }

    public async Task<(AccountCurrencyDB, List<ItemDB>?, long)> ConsumeCurrency(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req)
    {
        long gachaAmount = 10;
        List<ItemDB> consumedItems = [];

        if (req.Cost == null)
        {
             gachaAmount = ResolveGoodsGachaAmount(req.GoodsId, gachaAmount);
             var currentCurrencyEntity = context.GetAccountCurrencies(account.ServerId).FirstOrDefault();
             var currentCurrencyDB = currentCurrencyEntity?.ToMap(_mapper) ?? new AccountCurrencyDB();
             return (currentCurrencyDB, consumedItems, gachaAmount);
        }

        var parcelConsume = ParcelResult.ConvertParcelResult(req.Cost.ParcelInfos);
        foreach (var parcel in parcelConsume)
        {
            gachaAmount = parcel.Type switch
            {
                ParcelType.Currency => parcel.Amount / 120,
                ParcelType.Item => GachaService.GetGachaAmountByItem(_itemExcels, parcel.Id),
                _ => 10,
            };
        }
        gachaAmount = ResolveGoodsGachaAmount(req.GoodsId, gachaAmount);
        var parcelResolver = await _parcelHandler.BuildParcel(context, account, parcelConsume, isConsume: true);
        if (parcelResolver.ParcelResult.ItemDBs.Count > 0)
            consumedItems.AddRange(parcelResolver.ParcelResult.ItemDBs.Values);

        return (parcelResolver.ParcelResult.AccountCurrencyDB, consumedItems, gachaAmount);
    }

    // The recruit point exchange arrives on the gacha protocols, not Shop_BuyMerchandise: the client's ShopRecruitBuyStudentNetworkTask sends Shop_BuyGacha3 (Shop_PickupSelectionGachaBuy on selection banners) with GoodsId pointing at the RecruitSellection goods and Cost carrying the coins. That goods rewards the chosen character directly, so it must never be rolled as a ten-pull.
    public async Task<(AccountCurrencyDB, List<ItemDB>, List<GachaResult>)?> TryBuyStudent(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req)
    {
        var goods = _goodsExcels.FirstOrDefault(x => x.Id == req.GoodsId);
        if (goods == null || goods.ParcelType == null)
            return null;

        var characterSlot = goods.ParcelType.IndexOf(ParcelType.Character);
        if (characterSlot < 0)
            return null;

        // Validate that the account actually owns enough of every required cost item (e.g. 200 Archive/Recruit Points)
        // before granting the student, preventing infinite redemptions if the client state is stale.
        if (req.Cost?.ParcelInfos != null)
        {
            foreach (var costParcel in ParcelResult.ConvertParcelResult(req.Cost.ParcelInfos))
            {
                if (costParcel.Type == ParcelType.Item && costParcel.Amount > 0)
                {
                    var owned = context.Items.FirstOrDefault(x =>
                        x.AccountServerId == account.ServerId &&
                        x.UniqueId == costParcel.Id);
                    if (owned == null || owned.StackCount < costParcel.Amount)
                        throw new WebAPIException(WebAPIErrorCode.ItemNotFound);
                }
            }
        }

        var (accountCurrency, consumedItems, _) = await ConsumeCurrency(context, account, req);

        var character = _characterExcels.GetCharacter(goods.ParcelId[characterSlot]);
        var gachaList = new List<GachaResult>();
        var itemList = new List<ItemDBServer>();
        await GachaService.AddGachaResult(context, account, _mapper, character, gachaList, itemList);

        // the coin's post-consume stack rides AcquiredItems, same as the pull path reporting the coins it awards
        var acquired = itemList.ToMapList(_mapper);
        if (consumedItems != null)
            acquired.AddRange(consumedItems);

        return (accountCurrency, acquired, gachaList);
    }

    public async Task<(List<ItemDBServer>, List<GachaResult>)> CreateTenGacha(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req, long gachaAmount)
    {
        var dateTime = account.GameSettings.ServerDateTime();

        var ssrCharacterList = _sharedDataCacheService.CharaListSSRNormal;
        var srCharacterList = _sharedDataCacheService.CharaListSRNormal;
        var rCharacterList = _sharedDataCacheService.CharaListRNormal;
        var uniqCharacterList = _sharedDataCacheService.CharaListUnique;
        var festCharacterList = _sharedDataCacheService.CharaListFest;

        var characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == req.ShopUniqueId);
        if (characterBanner == null)
        {
            var availableIds = string.Join(", ", _shopRecruitmentExcels.Select(x => x.Id).OrderBy(x => x));
            Console.WriteLine($"[ShopManager] Shop ID {req.ShopUniqueId} not found. Available IDs: {availableIds}");
            
            characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.CategoryType == ShopCategoryType.NormalGacha);
            if (characterBanner == null)
            {
                throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound, $"Shop recruitment with ID {req.ShopUniqueId} not found. Available shops: {availableIds}");
            }
            Console.WriteLine($"[ShopManager] Falling back to normal gacha banner ID: {characterBanner.Id}");
        }

        var rateUpPickUp = new PickupDuplicateBonusExcelT();
        var rateUpChar = new CharacterExcelT();
        var otherRateUpList = new List<CharacterExcelT>();

        if (characterBanner.CategoryType != ShopCategoryType.NormalGacha)
        {
            rateUpPickUp = _pickupDuplicateBonusExcels.FirstOrDefault(x => x.ShopId == req.ShopUniqueId);
            long pickupCharId = rateUpPickUp?.PickupCharacterId ?? 0;
            if (pickupCharId == 0 &&
                account.ContentInfo.PickupSelections != null &&
                account.ContentInfo.PickupSelections.TryGetValue(req.ShopUniqueId, out var selections) &&
                selections.Count > 0)
            {
                pickupCharId = selections.Values.FirstOrDefault(v => v > 0 && v != 10000);
            }
            if (pickupCharId == 0 && characterBanner.InfoCharacterId?.Count > 0)
                pickupCharId = characterBanner.InfoCharacterId[0];

            rateUpChar = (pickupCharId > 0 ? _characterExcels.FirstOrDefault(x => x.Id == pickupCharId) : null)
                ?? ssrCharacterList.First();

            if (rateUpPickUp != null)
            {
                var otherShopRecruitChars = _shopRecruitmentExcels
                    .GetAssignedCharacterIdShopRecruit().GetAssignedSaleShopRecruit()
                    .GetCategorizedShopRecruit(rateUpPickUp.ShopCategoryType).GetTimelinedShopRecruit(dateTime);
                var characterIds = otherShopRecruitChars.SelectMany(x => x.InfoCharacterId);
                foreach (long characterId in characterIds)
                {
                    if (characterId == rateUpChar.Id) continue;
                    var character = _characterExcels.FirstOrDefault(x => x.Id == characterId);
                    if (character != null) otherRateUpList.Add(character);
                }
            }
        }

        const int guaranteedSRIndex = 9;
        List<GachaResult> gachaList = new((int)gachaAmount);
        List<ItemDBServer> itemList = [];

        var (rateUpSSRRate, fesSSRRate, limitedSSRRate, permanentSSRRate, SRRate, _) = GachaService.InitializeGachaRates(characterBanner.CategoryType);
        var slotGroups = ResolveGoodsSlotGroups(characterBanner, req.GoodsId, gachaAmount);

        var guaranteedCharIdOnce = Core.GachaCommand.GetGuaranteedCharacterId();
        bool guaranteedUsed = false;

        if (guaranteedCharIdOnce.HasValue)
        {
            Console.WriteLine($"[ShopManager] Guaranteed character active: {guaranteedCharIdOnce.Value}");
        }

        var customRates = Core.GachaCommand.GetCustomRates();

        for (int i = 0; i < gachaAmount; i++)
        {
            if (guaranteedCharIdOnce.HasValue && !guaranteedUsed)
            {
                var guaranteedChar = _characterExcels.GetCharacter(guaranteedCharIdOnce.Value);
                if (guaranteedChar != null)
                {
                    Console.WriteLine($"[ShopManager] Granting guaranteed character {guaranteedCharIdOnce.Value} on pull {i + 1}");
                    await GachaService.AddGachaResult(context, account, _mapper, guaranteedChar, gachaList, itemList);
                    guaranteedUsed = true;
                    continue;
                }
            }

            IReadOnlyList<CharacterExcelT> slotSsr = ssrCharacterList;
            IReadOnlyList<CharacterExcelT> slotSr = srCharacterList;
            IReadOnlyList<CharacterExcelT> slotR = rCharacterList;
            bool guaranteedSsr = false;
            bool guaranteedSr = i == guaranteedSRIndex;

            if (i < slotGroups.Count)
            {
                var (gSsr, gSr, gR) = ResolveGachaGroupPools(slotGroups[i]);
                if (gSsr.Count > 0 || gSr.Count > 0 || gR.Count > 0)
                {
                    if (gSsr.Count > 0) slotSsr = gSsr;
                    if (gSr.Count > 0) slotSr = gSr;
                    if (gR.Count > 0) slotR = gR;
                    guaranteedSsr = gSsr.Count > 0 && gSr.Count == 0 && gR.Count == 0;
                    guaranteedSr = !guaranteedSsr && gSr.Count > 0 && gR.Count == 0;
                }
            }

            if (customRates.Count > 0 && !guaranteedSsr)
            {
                var randomNumber = Random.Shared.NextInt64(1000);
                double ssrThreshold = customRates.TryGetValue(3, out double ssrRate) ? ssrRate * 10 : 0;
                double srThreshold = ssrThreshold + (customRates.TryGetValue(2, out double srRate) ? srRate * 10 : 0);

                if (randomNumber < ssrThreshold)
                {
                    var currentSSRCharacterList = !characterBanner.CategoryType.Equals(ShopCategoryType.NormalGacha) && rateUpChar.Id > 0
                        ? slotSsr.Concat([rateUpChar]).Concat(otherRateUpList).DistinctBy(x => x.Id).ToList()
                        : slotSsr;
                    await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(currentSSRCharacterList), gachaList, itemList);
                }
                else if (randomNumber < srThreshold || guaranteedSr)
                {
                    await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(slotSr), gachaList, itemList);
                }
                else
                {
                    await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(slotR), gachaList, itemList);
                }
                continue;
            }

            var pulled = RollSinglePull(
                characterBanner.CategoryType,
                rateUpChar,
                otherRateUpList,
                rateUpSSRRate,
                fesSSRRate,
                limitedSSRRate,
                permanentSSRRate,
                SRRate,
                slotSsr,
                slotSr,
                slotR,
                guaranteedSsr,
                guaranteedSr);
            await GachaService.AddGachaResult(context, account, _mapper, pulled, gachaList, itemList);
        }

        foreach (var coinId in new[] { characterBanner.RecruitCoinId, characterBanner.RecruitStackItemId }.Where(id => id > 0).Distinct())
        {
            var recruitCoinItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == coinId);
            if (recruitCoinItem != null)
            {
                recruitCoinItem.StackCount += gachaAmount;
            }
            else
            {
                context.Items.Add(new ItemDBServer
                {
                    AccountServerId = account.ServerId,
                    UniqueId = coinId,
                    StackCount = gachaAmount
                });
                await context.SaveChangesAsync();
                recruitCoinItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == coinId);
            }

            if (recruitCoinItem != null)
            {
                var existingCoin = itemList.FirstOrDefault(x => x.UniqueId == coinId);
                if (existingCoin != null)
                {
                    existingCoin.StackCount = recruitCoinItem.StackCount;
                }
                else
                {
                    itemList.Add(recruitCoinItem);
                }
            }
        }

        return (itemList, gachaList);
    }

    public ShopRecruitMileageHistoryDB? UpdateRecruitMileage(
        SchaleDataContext context, AccountDBServer account, long shopUniqueId, long gachaAmount)
    {
        var banner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == shopUniqueId);
        if (banner == null || banner.RecruitMileageGroupId <= 0)
            return null;

        account.ContentInfo.RecruitMileageCounts ??= [];
        var current = account.ContentInfo.RecruitMileageCounts.GetValueOrDefault(banner.RecruitMileageGroupId);
        var updated = current + gachaAmount;
        account.ContentInfo.RecruitMileageCounts[banner.RecruitMileageGroupId] = updated;
        context.Entry(account).Property(x => x.ContentInfo).IsModified = true;

        return new ShopRecruitMileageHistoryDB
        {
            MileageGroupId = banner.RecruitMileageGroupId,
            RecruitMileageCount = updated
        };
    }

    // Audit_GachaStatistics: the client asks for a simulated run against a banner and renders the tally. Same ladder as CreateTenGacha minus the grants and the GUI cheat hooks - nothing here touches the account.
    public Dictionary<long, long> SimulateGacha(long shopUniqueId, long count)
    {
        var dateTime = DateTime.Now;

        var ssrCharacterList = _sharedDataCacheService.CharaListSSRNormal;
        var srCharacterList = _sharedDataCacheService.CharaListSRNormal;
        var rCharacterList = _sharedDataCacheService.CharaListRNormal;
        var uniqCharacterList = _sharedDataCacheService.CharaListUnique;
        var festCharacterList = _sharedDataCacheService.CharaListFest;

        var characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == shopUniqueId)
            ?? _shopRecruitmentExcels.First(x => x.CategoryType == ShopCategoryType.NormalGacha);

        var rateUpChar = new CharacterExcelT();
        var otherRateUpList = new List<CharacterExcelT>();

        if (characterBanner.CategoryType != ShopCategoryType.NormalGacha)
        {
            var rateUpPickUp = _pickupDuplicateBonusExcels.FirstOrDefault(x => x.ShopId == characterBanner.Id);
            long pickupCharId = rateUpPickUp?.PickupCharacterId ?? 0;
            if (pickupCharId == 0 && characterBanner.InfoCharacterId?.Count > 0)
                pickupCharId = characterBanner.InfoCharacterId[0];

            rateUpChar = (pickupCharId > 0 ? _characterExcels.FirstOrDefault(x => x.Id == pickupCharId) : null)
                ?? ssrCharacterList.First();

            if (rateUpPickUp != null)
            {
                var otherShopRecruitChars = _shopRecruitmentExcels
                    .GetAssignedCharacterIdShopRecruit().GetAssignedSaleShopRecruit()
                    .GetCategorizedShopRecruit(rateUpPickUp.ShopCategoryType).GetTimelinedShopRecruit(dateTime);
                var characterIds = otherShopRecruitChars.SelectMany(x => x.InfoCharacterId);
                foreach (long characterId in characterIds)
                {
                    if (characterId == rateUpChar.Id) continue;
                    var character = _characterExcels.FirstOrDefault(x => x.Id == characterId);
                    if (character != null) otherRateUpList.Add(character);
                }
            }
        }

        const int guaranteedSRIndex = 9;
        var (rateUpSSRRate, fesSSRRate, limitedSSRRate, permanentSSRRate, SRRate, _) = GachaService.InitializeGachaRates(characterBanner.CategoryType);
        var slotGroups = ResolveGoodsSlotGroups(characterBanner, 0, count >= 10 ? 10 : 1);

        // the client only ever asks for the odds-screen sizes; a hand-rolled request shouldn't be able to spin this loop forever
        if (count > 100000) count = 100000;

        var result = new Dictionary<long, long>();
        void Tally(CharacterExcelT character)
        {
            result.TryGetValue(character.Id, out var n);
            result[character.Id] = n + 1;
        }

        for (long i = 0; i < count; i++)
        {
            IReadOnlyList<CharacterExcelT> slotSsr = ssrCharacterList;
            IReadOnlyList<CharacterExcelT> slotSr = srCharacterList;
            IReadOnlyList<CharacterExcelT> slotR = rCharacterList;
            bool guaranteedSsr = false;
            bool guaranteedSr = i % 10 == guaranteedSRIndex;

            if (slotGroups.Count > 0)
            {
                var slotIdx = (int)(i % slotGroups.Count);
                var (gSsr, gSr, gR) = ResolveGachaGroupPools(slotGroups[slotIdx]);
                if (gSsr.Count > 0 || gSr.Count > 0 || gR.Count > 0)
                {
                    if (gSsr.Count > 0) slotSsr = gSsr;
                    if (gSr.Count > 0) slotSr = gSr;
                    if (gR.Count > 0) slotR = gR;
                    guaranteedSsr = gSsr.Count > 0 && gSr.Count == 0 && gR.Count == 0;
                    guaranteedSr = !guaranteedSsr && gSr.Count > 0 && gR.Count == 0;
                }
            }

            Tally(RollSinglePull(
                characterBanner.CategoryType,
                rateUpChar,
                otherRateUpList,
                rateUpSSRRate,
                fesSSRRate,
                limitedSSRRate,
                permanentSSRRate,
                SRRate,
                slotSsr,
                slotSr,
                slotR,
                guaranteedSsr,
                guaranteedSr));
        }

        return result;
    }

    public async Task<List<ShopInfoDB>> GetShopList(
        SchaleDataContext context,
        AccountDBServer account,
        List<ShopExcelT> shopExcel,
        List<ShopCategoryType> reqCategoryList)
    {
        var dateTime = account.GameSettings.ServerDateTime();
        var purchases = context.GetAccountShopPurchases(account.ServerId).ToList();

        List<ShopInfoDB> CategoryList = [];
        foreach (ShopCategoryType shopCategoryType in reqCategoryList)
        {
            var ShopProductList = new List<ShopProductDB>();
            var nonSaleProduct = shopExcel.GetNonSaleShopExcel();
            var saleProduct = shopExcel.GetAssignedSaleShopExcel().GetTimelinedShopExcel(dateTime);
            var combinedProduct = nonSaleProduct.Concat(saleProduct).DistinctBy(x => x.Id).ToList();
            var products = combinedProduct.GetCategorizedShopExcel(shopCategoryType).ToList();

            foreach (var product in products)
            {
                // Purchases made in an expired reset window don't count towards the current one.
                var history = purchases.FirstOrDefault(x => x.ShopUniqueId == product.Id);
                var purchased = history != null
                    && history.PeriodStart == PeriodStart(product.PurchaseCountResetType, dateTime)
                        ? history.PurchaseCount
                        : 0;

                ShopProductList.Add(new ShopProductDB
                {
                    ShopExcelId = product.Id,
                    Category = product.CategoryType,
                    DisplayOrder = product.DisplayOrder,
                    PurchaseCount = purchased,
                    SoldOut = product.PurchaseCountLimit > 0 && purchased >= product.PurchaseCountLimit,
                    PurchaseCountLimit = product.PurchaseCountLimit,
                    ProductType = ShopProductType.General
                    // No Price: across 876 products in the official Shop_List captures the key appears exactly once, and that one response came from our own local server.
                });
            }

            if (ShopProductList.Count != 0)
            {
                CategoryList.Add(new ShopInfoDB
                {
                    Category = shopCategoryType,
                    ShopProductList = ShopProductList
                });
            }
        }

        return CategoryList;
    }

    /// <summary>
    /// Loads (or creates) the account's purchase counter for a shop, rolls it over if its reset window has passed, and rejects the purchase when it would exceed the shop's PurchaseCountLimit.
    /// Returns the tracked row so the caller can increment it after the consume/reward succeeds.
    /// The row is added to the context but not saved - the caller's SaveChangesAsync commits the counter together with the parcels it paid for.
    /// </summary>
    public static async Task<ShopPurchaseHistoryDBServer> EnsurePurchasable(
        SchaleDataContext context,
        AccountDBServer account,
        long shopUniqueId,
        ShopExcelT shopExcel,
        long purchaseCount)
    {
        var periodStart = PeriodStart(shopExcel.PurchaseCountResetType, account.GameSettings.ServerDateTime());

        var history = await context.ShopPurchaseHistories
            .FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId && x.ShopUniqueId == shopUniqueId);

        if (history == null)
        {
            history = new ShopPurchaseHistoryDBServer
            {
                AccountServerId = account.ServerId,
                ShopUniqueId = shopUniqueId,
                PurchaseCount = 0,
                PeriodStart = periodStart
            };
            context.ShopPurchaseHistories.Add(history);
        }
        else if (history.PeriodStart != periodStart)
        {
            history.PurchaseCount = 0;
            history.PeriodStart = periodStart;
        }

        if (shopExcel.PurchaseCountLimit > 0
            && history.PurchaseCount + purchaseCount > shopExcel.PurchaseCountLimit)
        {
            throw new WebAPIException(WebAPIErrorCode.ShopExceedPurchaseCountLimit,
                $"Shop {shopUniqueId}: {history.PurchaseCount} + {purchaseCount} exceeds limit {shopExcel.PurchaseCountLimit}");
        }

        return history;
    }

    /// <summary>
    /// Start of the reset window a purchase falls into. The game day rolls over at 04:00, so a purchase at 02:00 belongs to the previous calendar day's window. Weeks start Monday.
    /// </summary>
    internal static DateTime PeriodStart(PurchaseCountResetType resetType, DateTime now)
    {
        if (resetType == PurchaseCountResetType.None)
            return DateTime.MinValue;

        var gameDay = (now.TimeOfDay < TimeSpan.FromHours(4) ? now.AddDays(-1) : now).Date;

        return resetType switch
        {
            PurchaseCountResetType.Day => gameDay,
            PurchaseCountResetType.Week => gameDay.AddDays(-(((int)gameDay.DayOfWeek + 6) % 7)),
            PurchaseCountResetType.Month => new DateTime(gameDay.Year, gameDay.Month, 1),
            _ => DateTime.MinValue
        };
    }
}
