using System.Collections.Concurrent;
using System.Reflection;
using BlueArchiveAPI.Services;
using Schale.FlatData;
using Schale.GameMasters;
using Xunit;

namespace Schale_Server.Tests;

public class SeasonListTests
{
    private static ExcelTableService Tables(params object[] tables)
    {
        var service = new ExcelTableService();
        var caches = (ConcurrentDictionary<Type, object>)typeof(ExcelTableService)
            .GetField("caches", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
        foreach (var table in tables)
            caches[table.GetType().GetGenericArguments()[0]] = table;
        return service;
    }

    [Fact]
    public void AnnouncedSeasonWithoutStagesDoesNotBreakTheList()
    {
        var excel = Tables(
            new List<CharacterExcelT> { new() { Id = 1, BulletType = BulletType.Pierce } },
            new List<GroundExcelT>(),
            new List<RaidStageExcelT>
            {
                new() { RaidBossGroup = "Binah_Outdoor", Difficulty = Difficulty.Normal, RaidCharacterId = 1 },
                new() { RaidBossGroup = "Binah_Outdoor", Difficulty = Difficulty.Hard, RaidCharacterId = 1 },
            },
            new List<RaidSeasonManageExcelT>
            {
                new() { SeasonId = 1, OpenRaidBossGroup = ["Binah_Outdoor"], SeasonStartData = "2026-01-01 11:00:00" },
                new() { SeasonId = 93, OpenRaidBossGroup = ["EN0023"], SeasonStartData = "2027-02-16 11:00:00" },
            });

        var season = Assert.Single(ContentGM.GenTotalAssaultData(excel));
        Assert.Equal(1, season.SeasonId);
        Assert.Equal("Binah", season.BossName);
        Assert.Equal("Pierce", season.AttackType);
    }
}
