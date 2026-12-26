using System.Text.Json;
using AutoMapper;
using Microsoft.EntityFrameworkCore.Storage;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.FlatData;
using Schale.MX.GameLogic.Parcel;
using Schale.Data.ModelMapping;
using BlueArchiveAPI.Services;
using Schale.Services;
using Serilog;

namespace Schale_Server.Services;

public class ParcelHandler
{
    private readonly ExcelTableService _excelService;
    private readonly IMapper _mapper;

    private List<ExpLevelData> _characterExpData = [];
    private List<ExpLevelData> _favorExpData = [];
    private List<ExpLevelData> _academyLocationExpData = [];

    private List<CharacterExcelT> _characterExcels = [];
    private List<AccountLevelExcelT> _accountLevelExcels = [];
    private List<GachaElementExcelT> _gachaElementExcels = [];
    private List<CostumeExcelT> _costumeExcels = [];
    private List<CurrencyExcelT> _currencyExcels = [];

    private readonly MissionService _missionService;

    public ParcelHandler(ExcelTableService excelService, IMapper mapper, MissionService missionService)
    {
        _missionService = missionService;
        _excelService = excelService;
        _mapper = mapper;

        Reload();
        _excelService.TablesReloaded += Reload;
    }

    private void Reload()
    {
        var characterLevelExcel = _excelService.GetTable<CharacterLevelExcelT>();
        var favorLevelExcel = _excelService.GetTable<FavorLevelExcelT>();
        var academyLocationLevelExcel = _excelService.GetTable<AcademyLocationRankExcelT>();

        _characterExcels = _excelService.GetTable<CharacterExcelT>().GetReleaseCharacters();
        _accountLevelExcels = _excelService.GetTable<AccountLevelExcelT>();
        _gachaElementExcels = _excelService.GetTable<GachaElementExcelT>();
        _costumeExcels = _excelService.GetTable<CostumeExcelT>();
        _currencyExcels = _excelService.GetTable<CurrencyExcelT>();

        _characterExpData = new ExpLevelData().ConvertExpLevelData(characterLevelExcel);
        _favorExpData = new ExpLevelData().ConvertExpLevelData(favorLevelExcel);
        _academyLocationExpData = new ExpLevelData().ConvertExpLevelData(academyLocationLevelExcel);
    }

    public async Task<ParcelResolver> BuildParcel(
        SchaleDataContext context,
        AccountDBServer account,
        ParcelResult parcelResult,
        ParcelResultDB? parcelResultDB = null,
        bool isConsume = false)
        => await BuildParcel(context, account, [parcelResult], parcelResultDB, isConsume);

    public async Task<ParcelResolver> BuildParcel(
        SchaleDataContext context,
        AccountDBServer account,
        List<ParcelInfo> parcelInfoList,
        ParcelResultDB? parcelResultDB = null,
        bool isConsume = false)
    {
        var parcelResultList = ParcelResult.ConvertParcelResult(parcelInfoList);
        return await BuildParcel(context, account, parcelResultList, parcelResultDB, isConsume);
    }

    public async Task<ParcelResolver> BuildParcel(
        SchaleDataContext context,
        AccountDBServer account,
        List<ParcelResult> parcelResultList,
        ParcelResultDB? parcelResultDB = null,
        bool isConsume = false)
    {
        var parcelResolver = new ParcelResolver(context, account, _mapper, parcelResultDB, isConsume, _currencyExcels);
        if (parcelResultList.Count == 0)
            return parcelResolver;

        var filteredParcels = parcelResultList
            .GenerateGachaGroup(_gachaElementExcels)
            .Aggregate()
            .ConvertToConsume(isConsume);

        await using var transaction = await context.Database.BeginTransactionAsync();
        try
        {
            foreach (var parcel in filteredParcels)
            {
                switch (parcel.Type)
                {
                    case ParcelType.Character:
                        await parcelResolver.UpdateCharacter(parcel, _characterExcels);
                        break;
                    case ParcelType.Currency:
                        await parcelResolver.UpdateAccountCurrency(parcel);
                        break;
                    case ParcelType.Equipment:
                        await parcelResolver.UpdateEquipment(parcel);
                        break;
                    case ParcelType.Item:
                        await parcelResolver.UpdateItem(parcel);
                        break;
                    case ParcelType.GachaGroup:
                        // Already been handled 
                        break;
                    case ParcelType.Product:
                        Log.Debug("Product is not supported");
                        break;
                    case ParcelType.Shop:
                        Log.Debug("Shop is not supported");
                        break;
                    case ParcelType.MemoryLobby:
                        await parcelResolver.UpdateMemoryLobby(parcel);
                        break;
                    case ParcelType.AccountExp:
                        await parcelResolver.UpdateAccountExp(parcel, _accountLevelExcels);
                        break;
                    case ParcelType.CharacterExp:
                        await parcelResolver.UpdateCharacterExp(parcel, _characterExpData);
                        break;
                    case ParcelType.FavorExp:
                        await parcelResolver.UpdateFavorCharacter(parcel, _favorExpData);
                        break;
                    case ParcelType.TSS:
                        Log.Debug("TSS is not supported");
                        break;
                    case ParcelType.Furniture:
                        await parcelResolver.UpdateFurniture(parcel);
                        break;
                    case ParcelType.ShopRefresh:
                        Log.Debug("Shop Refresh is not supported");
                        break;
                    case ParcelType.LocationExp:
                        await parcelResolver.UpdateLocationExp(parcel, _academyLocationExpData);
                        break;
                    case ParcelType.Recipe:
                        Log.Debug("Recipe is not supported");
                        break;
                    case ParcelType.CharacterWeapon:
                        await parcelResolver.UpdateCharacterWeapon(parcel);
                        break;
                    case ParcelType.CharacterGear:
                        Log.Debug("Character Gear is not supported");
                        break;
                    case ParcelType.IdCardBackground:
                        await parcelResolver.UpdateIdCardBackground(parcel);
                        break;
                    case ParcelType.Emblem:
                        await parcelResolver.UpdateEmblem(parcel);
                        break;
                    case ParcelType.Sticker:
                        await parcelResolver.UpdateSticker(parcel);
                        break;
                    case ParcelType.SNSPost:
                        parcelResolver.AddSnsPost(parcel, _excelService.GetTable<SNSPostExcelT>());
                        break;
                    case ParcelType.Costume:
                        await parcelResolver.UpdateCostume(parcel, _costumeExcels);
                        break;
                    case ParcelType.PossessionCheck:
                        Log.Debug("Possession Check is not supported");
                        break;
                    case ParcelType.BattlePassExp:
                        {
                            var bpService = new BattlePassService(_excelService);
                            var bpNow = account.GameSettings.ServerDateTime();
                            var battlePassId = parcel.Id > 0 ? parcel.Id : (bpService.GetActiveSeason(bpNow)?.Id ?? 0);
                            if (battlePassId > 0 && parcel.Amount > 0)
                            {
                                var bp = context.BattlePasses.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.BattlePassId == battlePassId);
                                if (bp == null)
                                {
                                    bp = new BattlePassDBServer
                                    {
                                        AccountServerId = account.ServerId,
                                        BattlePassId = battlePassId,
                                        PassLevel = 1,
                                        PassExp = 0,
                                        PurchaseGroupId = 0,
                                        ReceiveRewardLevel = 0,
                                        ReceivePurchaseRewardLevel = 0,
                                        WeeklyPassExp = 0,
                                        LastWeeklyPassExpLimitRefreshDate = bpNow
                                    };
                                    context.BattlePasses.Add(bp);
                                }
                                bpService.AddPassExp(bp, parcel.Amount, bpNow);
                                parcelResolver.CreateParcelInfo(new ParcelResult(ParcelType.BattlePassExp, battlePassId, parcel.Amount));
                            }
                        }
                        break;
                    case ParcelType.StudentFrame:
                        Log.Debug("StudentFrame parcel {Id} granted (client cosmetic frame)", parcel.Id);
                        break;
                    case ParcelType.SelectedCharacter:
                        Log.Debug("Selected Character is not supported");
                        break;
                    case ParcelType.UnSelectedCharacter:
                        Log.Debug("Unselected Character is not supported");
                        break;
                    default:
                        Log.Warning("Unknown Parcel Type: {Type}", parcel.Type.ToString());
                        break;
                }
            }

            await parcelResolver.FinalizeUpdates(transaction);

            // Every AP spend (stages, dungeons, sweeps...) goes through here, so the "use N AP" dailies are counted once, centrally.
            var apSpent = -filteredParcels
                .Where(p => p.Type == ParcelType.Currency && p.Id == (long)CurrencyTypes.ActionPoint && p.Amount < 0)
                .Sum(p => p.Amount);
            var goldSpent = -filteredParcels
                .Where(p => p.Type == ParcelType.Currency && p.Id == (long)CurrencyTypes.Gold && p.Amount < 0)
                .Sum(p => p.Amount);
            var touched = false;
            if (apSpent > 0)
            {
                _missionService.UpdateMissionProgress(context, account, MissionCompleteConditionType.Reset_UseActionPoint, apSpent);
                touched = true;
            }
            if (goldSpent > 0)
            {
                _missionService.UpdateMissionProgress(context, account, MissionCompleteConditionType.Achieve_UseGold, goldSpent);
                touched = true;
            }
            // Daily sudden "obtain N items / equipment with tag X"
            if (!isConsume)
                touched |= _missionService.TickObtainedWithTags(context, account, filteredParcels) > 0;
            if (touched)
                await context.SaveChangesAsync();

            if (!isConsume)
            {
                parcelResolver.ParcelResult.ParcelForMission = parcelResolver.ParcelInfos;
                parcelResolver.ParcelResult.DisplaySequence = DisplaySequenceFor(parcelResolver.ParcelInfos);
            }

            return parcelResolver;
        }
        catch
        {
            await transaction.RollbackAsync();
            throw;
        }
    }

    /// <summary>
    /// The reward strip the client animates, which is ParcelForMission minus the two exp types.
    /// Verified against the official campaign clear: ParcelForMission carried 15 entries and DisplaySequence the same 15 less the six CharacterExp and the one AccountExp.
    /// The strip has no icon for either - exp is drawn from the ParcelResultDB's Base/Additional/NewbieBoost fields and from the new levels on the CharacterDBs instead.
    /// </summary>
    public static List<ParcelInfo> DisplaySequenceFor(IEnumerable<ParcelInfo> parcelInfos)
        => parcelInfos
            .Where(x => x.Key.Type is not (ParcelType.AccountExp or ParcelType.CharacterExp))
            .ToList();
}

public class ParcelResult
{
    public ParcelType Type { get; set; }
    public long Id { get; set; }
    public long Amount { get; set; }

    public ParcelResult() { }

    public ParcelResult(ParcelType type, long id, long amount)
    {
        Type = type;
        Id = id;
        Amount = amount;
    }

    public static List<ParcelResult> ConvertParcelResult(List<ParcelType> parcelTypes, List<long> parcelIds, List<long> parcelAmounts)
    {
        var parcelResultList = new List<ParcelResult>();
        for (int i = 0; i < parcelTypes.Count; i++)
        {
            parcelResultList.Add(new ParcelResult(parcelTypes[i], parcelIds[i], parcelAmounts[i]));
        }
        return parcelResultList;
    }

    public static List<ParcelResult> ConvertParcelResult(List<ParcelType> parcelTypes, List<long> parcelIds, List<int> parcelAmounts)
    {
        var parcelResultList = new List<ParcelResult>();
        for (int i = 0; i < parcelTypes.Count; i++)
        {
            parcelResultList.Add(new ParcelResult(parcelTypes[i], parcelIds[i], parcelAmounts[i]));
        }
        return parcelResultList;
    }

    public static List<ParcelResult> ConvertParcelResult(List<ParcelInfo> parcelInfos)
    {
        var parcelResultList = new List<ParcelResult>();
        foreach (var parcelInfo in parcelInfos)
        {
            parcelResultList.Add(new ParcelResult(parcelInfo.Key.Type, parcelInfo.Key.Id, parcelInfo.Amount));
        }
        return parcelResultList;
    }
}

public static class ParcelResultExtensions
{
    public static List<ParcelResult> Aggregate(this List<ParcelResult> parcelResultList)
    {
        var aggregatedParcels = parcelResultList
            .GroupBy(pr => new { pr.Type, pr.Id })
            .Select(group => new ParcelResult(group.Key.Type, group.Key.Id, group.Sum(pr => pr.Amount)))
            .ToList();

        return aggregatedParcels;
    }

    public static List<ParcelResult> GenerateGachaGroup(this List<ParcelResult> parcelResultList, List<GachaElementExcelT> gachaElementExcels)
    {
        var gachaParcels = parcelResultList.Where(pr => pr.Type == ParcelType.GachaGroup).ToList();
        parcelResultList.RemoveAll(pr => pr.Type == ParcelType.GachaGroup);

        var gachaGroupHandler = new GachaGroupHandler(gachaElementExcels);
        var generatedParcels = gachaGroupHandler.CreateGachaGroupParcel(gachaParcels);

        parcelResultList.AddRange(generatedParcels);

        return parcelResultList;
    }

    public static List<ParcelResult> ConvertToConsume(this List<ParcelResult> parcelResultList, bool isConsume)
    {
        return parcelResultList.Select(pr => new ParcelResult(pr.Type, pr.Id, pr.Amount * (isConsume ? -1 : 1))).ToList();
    }

    public static ParcelResult ConvertToAccountExp(this List<ParcelResult> parcelResultList)
    {
        var actionPointParcel = parcelResultList.FirstOrDefault(pr => pr.Type == ParcelType.Currency && pr.Id == (long)CurrencyTypes.ActionPoint);
        if (actionPointParcel == null) return new ParcelResult(ParcelType.AccountExp, 0, 0);
        actionPointParcel.Type = ParcelType.AccountExp;
        return actionPointParcel;
    }
}
