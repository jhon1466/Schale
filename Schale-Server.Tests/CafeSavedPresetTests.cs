using System.Collections.Concurrent;
using System.Reflection;
using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schale.Commands;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale.Services.IrcClient;
using Schale_Server.Managers;
using Schale_Server.Services;
using Xunit;

namespace Schale_Server.Tests;

public class CafeSavedPresetTests : IDisposable
{
    private const long Chair = 100, Lamp = 101, Floor = 1, Wall = 2, Back = 3;

    [Fact]
    public async Task ASavedDesignComesBackAndTheFurnitureCountStaysTheSame()
    {
        var (account, home, _) = Seed(chairs: 2);
        Deploy(account, home, Chair, 3, 4);
        await _presets.Save(_db, account, home.CafeDBId, 0);
        await _presets.Rename(_db, account, CafePresetType.Preset, 0, " Study ");

        var slots = await _presets.List(_db, account, CafePresetType.Preset);
        Assert.Equal(Enumerable.Range(0, 10), slots.Select(x => x.SlotId));
        Assert.Equal("Study", slots[0].PresetName);
        Assert.False(slots[0].IsEmpty);
        Assert.All(slots.Skip(1), x => Assert.True(x.IsEmpty));
        Assert.All(await _presets.List(_db, account, CafePresetType.CopyPreset), x => Assert.True(x.IsEmpty));
        Assert.Equal(1, (await _presets.CountPieces(_db, account, CafePresetType.Preset, 0))[Chair]);

        var before = Total(account, Chair);
        _db.Furnitures.Single(x => x.UniqueId == Chair && x.ItemDeploySequence != 0).PositionX = 9;
        _db.SaveChanges();

        for (var i = 0; i < 2; i++)
            await _presets.Apply(_db, account, CafePresetType.Preset, 0, home.CafeDBId, false);

        var chair = _db.Furnitures.Single(x => x.UniqueId == Chair && x.ItemDeploySequence != 0);
        Assert.Equal((3f, 4f, home.CafeDBId), (chair.PositionX, chair.PositionY, chair.CafeDBId));
        Assert.Equal(before, Total(account, Chair));
        Assert.Equal(3, _db.Furnitures.Count(x => x.CafeDBId == home.CafeDBId && x.ItemDeploySequence != 0 && x.UniqueId <= Back));
    }

    [Fact]
    public async Task PiecesInTheOtherCafeAreOnlyTakenWhenAsked()
    {
        var (account, home, second) = Seed(chairs: 0);
        var lamp = Deploy(account, home, Lamp, 1, 1);
        await _presets.Save(_db, account, home.CafeDBId, 2);
        lamp.CafeDBId = second.CafeDBId;
        _db.SaveChanges();

        await _presets.Apply(_db, account, CafePresetType.Preset, 2, home.CafeDBId, false);
        Assert.Equal(second.CafeDBId, _db.Furnitures.Single(x => x.UniqueId == Lamp).CafeDBId);

        await _presets.Apply(_db, account, CafePresetType.Preset, 2, home.CafeDBId, true);
        Assert.Equal(home.CafeDBId, _db.Furnitures.Single(x => x.UniqueId == Lamp).CafeDBId);
        foreach (var cafe in new[] { home, second })
            foreach (var interior in new[] { Floor, Wall, Back })
                Assert.Single(_db.Furnitures.Where(x => x.CafeDBId == cafe.CafeDBId && x.UniqueId == interior && x.ItemDeploySequence != 0));
    }

    [Fact]
    public async Task ClearedUnknownAndForeignSlotsAreRefused()
    {
        var (account, home, _) = Seed(chairs: 1);
        await _presets.Save(_db, account, home.CafeDBId, 0);
        await _presets.Clear(_db, account, CafePresetType.Preset, 0);

        await Refused(WebAPIErrorCode.CafePresetIsEmpty, () => _presets.Apply(_db, account, CafePresetType.Preset, 0, home.CafeDBId, false));
        await Refused(WebAPIErrorCode.CafePresetNotFound, () => _presets.Save(_db, account, home.CafeDBId, 10));

        var other = NewAccount(2);
        await Refused(WebAPIErrorCode.CafeNotFound, () => _presets.Save(_db, other, home.CafeDBId, 0));

        await _presets.Copy(_db, other, account.ServerId, home.CafeDBId, 0);
        Assert.False((await _presets.List(_db, other, CafePresetType.CopyPreset))[0].IsEmpty);

        account.ContentInfo.Option.CafeAllowCopy = CafeAllowCopyPreset.None;
        _db.SaveChanges();
        await Refused(WebAPIErrorCode.CafeUpdatePresetFurnitureFail, () => _presets.Copy(_db, other, account.ServerId, home.CafeDBId, 1));
    }

    [Fact]
    public async Task ExistingDatabasesGetTheNewTable()
    {
        await _db.Database.ExecuteSqlRawAsync("DROP TABLE CafePresetSlots");
        await SchemaReconciler.ReconcileAsync(_db);
        var (account, home, _) = Seed(chairs: 0);
        await _presets.Save(_db, account, home.CafeDBId, 0);
        Assert.Equal(1, _db.CafePresetSlots.Count());
    }

    [Fact]
    public async Task ARefusedEquipLeavesThePieceInTheInventory()
    {
        var account = NewAccount(1);
        var other = NewAccount(2);
        var foreign = new CharacterDBServer { AccountServerId = other.ServerId, UniqueId = 1 };
        var piece = new EquipmentDBServer { AccountServerId = account.ServerId, UniqueId = 1, StackCount = 1 };
        _db.Characters.Add(foreign);
        _db.Equipments.Add(piece);
        _db.SaveChanges();

        var manager = new EquipmentManager(_excel, new ParcelHandler(_excel, Mapper, new MissionService(_excel, Mapper)), new ConsumeHandler(_excel, Mapper));
        await Refused(WebAPIErrorCode.CharacterNotFound, () => manager.EquipmentEquip(_db, account,
            new EquipmentItemEquipRequest { CharacterServerId = foreign.ServerId, EquipmentServerId = piece.ServerId, SlotIndex = 0 }));

        _db.ChangeTracker.Clear();
        Assert.Equal(0, _db.Equipments.Single().BoundCharacterServerId);
    }

    [Fact]
    public void UnlockingStoriesIncludesWhatTheyRequire()
    {
        ScenarioModeExcelT Mode(long id, ScenarioModeTypes type, long eventId, params long[] needs) =>
            new() { ModeId = id, ModeType = type, EventContentId = eventId, ClearedModeId = [.. needs] };

        var cleared = UnlockAllCommand.StoryModesToClear(
        [
            Mode(1, ScenarioModeTypes.Main, 0, 2, 999),
            Mode(2, ScenarioModeTypes.Main, 800, 3),
            Mode(3, ScenarioModeTypes.Sub, 800, 1),
            Mode(4, ScenarioModeTypes.Sub, 800),
        ]);
        Assert.Equal([1, 2, 3], cleared.Order());
    }

    [Fact]
    public void BinahLunaticKeepsTheReportedPhase() =>
        Assert.Equal(2, RaidService.AIPhaseCheck(0, 10, 2, "Binah", Difficulty.Lunatic, [5], [new CharacterStatExcelT { CharacterId = 5, MaxHP100 = 100 }]));

    [Fact]
    public void PingIsAnsweredWithItsToken() => Assert.Equal("PONG :abc", IrcServer.HandlePing(":abc"));

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"schale-savedpreset-{Guid.NewGuid():N}.sqlite3");
    private readonly SchaleDataContext _db;
    private readonly ExcelTableService _excel = Tables();
    private readonly CafePresetService _presets;

    public CafeSavedPresetTests()
    {
        _db = new SchaleDataContext(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={_path}").Options);
        _db.Database.EnsureCreated();
        var cafes = new CafeManager(_excel, new ParcelHandler(_excel, Mapper, new MissionService(_excel, Mapper)), new ConsumeHandler(_excel, Mapper), Mapper);
        _presets = new CafePresetService(_excel, cafes);
    }

    public void Dispose()
    {
        _db.Dispose();
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }

    private static async Task Refused(WebAPIErrorCode code, Func<Task> action) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<WebAPIException>(action)).ErrorCode);

    private int Total(AccountDBServer account, long id) =>
        (int)_db.Furnitures.Where(x => x.AccountServerId == account.ServerId && x.UniqueId == id).Sum(x => x.StackCount);

    private (AccountDBServer, CafeDBServer, CafeDBServer) Seed(int chairs)
    {
        var account = NewAccount(1);
        CafeDBServer home = new(account, 1), second = new(account, 2);
        _db.AddCafes(account.ServerId, home, second);
        if (chairs > 0)
            _db.Furnitures.Add(new FurnitureDBServer { AccountServerId = 1, UniqueId = Chair, StackCount = chairs });
        _db.SaveChanges();
        foreach (var cafe in new[] { home, second })
            foreach (var id in new[] { Floor, Wall, Back })
                Deploy(account, cafe, id, 0, 0);
        return (account, home, second);
    }

    private FurnitureDBServer Deploy(AccountDBServer account, CafeDBServer cafe, long id, float x, float y)
    {
        var row = new FurnitureDBServer
        {
            AccountServerId = account.ServerId, CafeDBId = cafe.CafeDBId, UniqueId = id,
            Location = FurnitureLocation.Floor, PositionX = x, PositionY = y, StackCount = 1
        };
        _db.Furnitures.Add(row);
        _db.SaveChanges();
        row.ItemDeploySequence = row.ServerId;
        _db.SaveChanges();
        return row;
    }

    private AccountDBServer NewAccount(long id)
    {
        var account = new AccountDBServer { ServerId = id, Nickname = $"Sensei{id}" };
        _db.Accounts.Add(account);
        _db.SaveChanges();
        return account;
    }

    // Only the furniture matters; every other table the services read starts empty.
    private static ExcelTableService Tables()
    {
        var service = new ExcelTableService();
        var caches = (ConcurrentDictionary<Type, object>)typeof(ExcelTableService)
            .GetField("caches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        foreach (var type in typeof(FurnitureExcelT).Assembly.GetTypes().Where(x => x.Namespace == "Schale.FlatData" && x.Name.EndsWith("ExcelT")))
            caches[type] = Activator.CreateInstance(typeof(List<>).MakeGenericType(type))!;

        caches[typeof(FurnitureExcelT)] = new List<FurnitureExcelT>
        {
            new() { Id = Floor, Category = FurnitureCategory.Interiors, SubCategory = FurnitureSubCategory.Floor },
            new() { Id = Wall, Category = FurnitureCategory.Interiors, SubCategory = FurnitureSubCategory.Wallpaper },
            new() { Id = Back, Category = FurnitureCategory.Interiors, SubCategory = FurnitureSubCategory.Background },
            new() { Id = Chair, SubCategory = FurnitureSubCategory.Chair, ComfortBonus = 5 },
            new() { Id = Lamp, SubCategory = FurnitureSubCategory.Chair, ComfortBonus = 5 },
        };
        return service;
    }

    private static readonly IMapper Mapper = new ServiceCollection().AddLogging()
        .AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly).BuildServiceProvider().GetRequiredService<IMapper>();
}
