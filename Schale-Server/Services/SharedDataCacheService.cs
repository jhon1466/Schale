using BlueArchiveAPI.Services;
using Schale.Excel;
using Schale.FlatData;
using Schale.GameMasters;

namespace Schale_Server.Services;

public class SharedDataCacheService
{
    private readonly ExcelTableService _excelTableService;
    private List<PickupDuplicateBonusExcelT> _charaPickUp = [];
    private List<CharacterExcelT> _charaList = [];
    private List<CharacterExcelT> _charaListR = [];
    private List<CharacterExcelT> _charaListSR = [];
    private List<CharacterExcelT> _charaListSSR = [];
    private List<CharacterExcelT> _charaListRNormal = [];
    private List<CharacterExcelT> _charaListSRNormal = [];
    private List<CharacterExcelT> _charaListSSRNormal = [];
    private List<CharacterExcelT> _charaListUnique = [];
    private List<CharacterExcelT> _charaListEvent = [];
    private List<CharacterExcelT> _charaListFest = [];

    public IReadOnlyList<CharacterExcelT> CharaList => _charaList;
    public IReadOnlyList<CharacterExcelT> CharaListR => _charaListR;
    public IReadOnlyList<CharacterExcelT> CharaListSR => _charaListSR;
    public IReadOnlyList<CharacterExcelT> CharaListSSR => _charaListSSR;
    public IReadOnlyList<CharacterExcelT> CharaListRNormal => _charaListRNormal;
    public IReadOnlyList<CharacterExcelT> CharaListSRNormal => _charaListSRNormal;
    public IReadOnlyList<CharacterExcelT> CharaListSSRNormal => _charaListSSRNormal;
    public IReadOnlyList<CharacterExcelT> CharaListUnique => _charaListUnique;
    public IReadOnlyList<CharacterExcelT> CharaListEvent => _charaListEvent;
    public IReadOnlyList<CharacterExcelT> CharaListFest => _charaListFest;

    public SharedDataCacheService(ExcelTableService excelTableService)
    {
        _excelTableService = excelTableService;
        Reload();
        _excelTableService.TablesReloaded += Reload;
    }

    public void Reload()
    {
        var charaList = _excelTableService.GetTable<CharacterExcelT>()
            .GetReleaseCharacters()
            .ToList();

        var charaPickUp = _excelTableService.GetTable<PickupDuplicateBonusExcelT>();

        var charaListR = charaList.Where(x => x.Rarity == Rarity.R).ToList();
        var charaListSR = charaList.Where(x => x.Rarity == Rarity.SR).ToList();
        var charaListSSR = charaList.Where(x => x.Rarity == Rarity.SSR).ToList();

        _charaList = charaList;
        _charaPickUp = charaPickUp;
        _charaListR = charaListR;
        _charaListSR = charaListSR;
        _charaListSSR = charaListSSR;

        _charaListRNormal = charaListR.Where(x => GetStudentType(x) == StudentType.Permanent).ToList();
        _charaListSRNormal = charaListSR.Where(x => GetStudentType(x) == StudentType.Permanent).ToList();
        _charaListSSRNormal = charaListSSR.Where(x => GetStudentType(x) == StudentType.Permanent).ToList();

        _charaListUnique = charaListSSR.Where(x => GetStudentType(x) == StudentType.Unique).ToList();
        _charaListEvent = charaListR.Where(x => GetStudentType(x) == StudentType.Event).ToList();
        _charaListFest = GetFestCharacter(charaPickUp, charaListSSR);

        CharacterGM.characterExcel = _excelTableService.GetTable<CharacterExcelT>();
        CharacterGM.characterLevelExcel = _excelTableService.GetTable<CharacterLevelExcelT>();
        CharacterGM.weaponExcel = _excelTableService.GetTable<CharacterWeaponExcelT>();
        CharacterGM.equipmentExcel = _excelTableService.GetTable<EquipmentExcelT>();
        CharacterGM.uniqueGearExcel = _excelTableService.GetTable<CharacterGearExcelT>();
    }

    public static List<CharacterExcelT> GetFestCharacter(
        List<PickupDuplicateBonusExcelT> pickupDupBonus,
        List<CharacterExcelT> characterExcel)
    {
        return pickupDupBonus
            .Where(x => x.ShopCategoryType == ShopCategoryType.FesGacha)
            .Select(x => characterExcel.FirstOrDefault(c => c.Id == x.PickupCharacterId))
            .Where(c => c != null)
            .Select(c => c!)
            .DistinctBy(x => x.Id).ToList();
    }

    public static StudentType GetStudentType(CharacterExcelT ch)
    {
        if (!ch.CollectionVisibleEndDate.StartsWith("2099"))
        {
            return StudentType.Unique;
        }
        else if (ch.CombineRecipeId == 0)
        {
            return StudentType.Event;
        }

        return StudentType.Permanent;
    }

    public enum StudentType
    {
        Permanent,
        Unique,
        Event,
        Festival
    }
}

public static class DataCacheServiceExtensions
{
    public static void AddSharedDataCache(this IServiceCollection services)
    {
        services.AddSingleton<SharedDataCacheService>();
    }
}
