using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;
using Schale_Server.Services;
using Schale_Server.Core.NetworkProtocol.Handlers;
using Xunit;
using Xunit.Abstractions;

namespace Schale_Server.Tests;

public class ActiveRecruitBannerTests(ITestOutputHelper output)
{
    [Fact]
    public void LiveExcelDb_CheckActiveBanners()
    {
        var dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Schale", "server", "Resources", "Dumped", "ExcelDB.db");
        if (!File.Exists(dbPath)) return;

        SqliteProvider.EnsureInitialized();
        TableEncryptionService.UseEncryption = false;
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        conn.Open();
        using (var keyCmd = conn.CreateCommand())
        {
            keyCmd.CommandText = $"PRAGMA key = \"x'{Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey.Trim()}'\";";
            keyCmd.ExecuteNonQuery();
        }
        var slots = ClientExcelSchema.RowSlots(typeof(ShopRecruitExcelT), "ShopRecruitExcel");
        var rows = new List<ShopRecruitExcelT>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT Bytes FROM [ShopRecruitDBSchema]";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rows.Add((ShopRecruitExcelT)RealignedRowReader.Read((byte[])reader[0], typeof(ShopRecruitExcelT), slots));
        }

        var res = ShopHandler.GetActiveRecruitBanners(rows, [], DateTime.UtcNow);
        output.WriteLine($"GetActiveRecruitBanners returned {res.Count} banners:");
        foreach (var b in res)
        {
            var r = rows.First(x => x.Id == b.Id);
            output.WriteLine($"  ID={r.Id} Cat={r.CategoryType} Newbie={r.IsNewbie} Linked={r.LinkedRobbyBannerId} Path='{r.GachaBannerPath}' To='{r.SalePeriodTo}'");
        }
    }

    private const string From = "2026-12-22 11:00:00", To = "2027-01-05 10:59:59";
    private static readonly DateTime Now = new(2026, 12, 23, 11, 0, 0);

    [Fact]
    public void KeepsBothHalvesOfTicketPairs()
    {
        var recruits = new long[] { 90060002, 90060003, 90060092, 90060093 }
            .Select(id => new ShopRecruitExcelT { Id = id, CategoryType = ShopCategoryType.TicketGacha, LinkedRobbyBannerId = 1001 + id % 10, SalePeriodFrom = From, SalePeriodTo = To })
            .ToList();
        Assert.Equal(4, ShopHandler.GetActiveRecruitBanners(recruits, [], Now).Count);
    }

    [Fact]
    public void ClosedTokens_AreThoseTheAccountCouldNotSeeOtherwise()
    {
        var recruits = new List<ShopRecruitExcelT>
        {
            new() { Id = 90070001, IsNewbie = true, DirectPayInvisibleTokenId = 1, SalePeriodFrom = "2024-07-23 11:00:00", SalePeriodTo = "2099-12-31 03:59:59" },
            new() { Id = 90080005, DirectPayInvisibleTokenId = 2, SalePeriodFrom = "2026-09-15 11:00:00", SalePeriodTo = "2027-08-10 10:59:59" },
            new() { Id = 90080007, DirectPayInvisibleTokenId = 3, SalePeriodFrom = "2026-11-10 11:00:00", SalePeriodTo = "2026-12-15 10:59:59" },
        };
        Assert.Equal([1, 3], RecruitTokenCleaner.ClosedTokens(recruits, Now, Now.AddDays(-32)).Order());
        Assert.Equal([3], RecruitTokenCleaner.ClosedTokens(recruits, Now, Now.AddDays(-2)));
    }

    [Fact]
    public void WantedArt_CoversOpenAndNextPeriod_NotClosedEvents()
    {
        var recruits = new List<ShopRecruitExcelT>
        {
            new() { Id = 1, LinkedRobbyBannerId = 748, SalePeriodFrom = From, SalePeriodTo = To },
            new() { Id = 2, LinkedRobbyBannerId = 753, SalePeriodFrom = "2027-01-05 11:00:00", SalePeriodTo = "2027-01-19 10:59:59" },
        };
        var seasons = new List<EventContentSeasonExcelT>
        {
            new() { EventContentId = 861, EventDisplay = true, EventContentType = EventContentType.Stage, EventContentOpenTime = "2026-12-08 11:00:00", EventContentCloseTime = "2026-12-22 10:59:59", ExtensionTime = "2026-12-29 10:59:59" },
            new() { EventContentId = 10848, EventDisplay = true, EventContentType = EventContentType.Stage, EventContentOpenTime = From, EventContentCloseTime = To },
        };
        Assert.Equal(["Gacha_Banner_1", "Event_Banner_10848"], BannerArtService.WantedNames(recruits, seasons, Now));
        Assert.Contains("Gacha_Banner_2", BannerArtService.WantedNames(recruits, seasons, new DateTime(2026, 12, 30)));
    }

    [Fact]
    public void ParsesWikiBannerList_ByGameBannerId_GlobalOnly()
    {
        const string text = "{{BannerTable |\n{{Banner\n| Id = 748\n| Server = GL\n| NameEN = \n| Image = Lobby_Banner_EN_20261222_01.png\n| Notes = \n}}\n{{Banner\n| Id = 749\n| Server = JP\n| Image = x.png\n}}\n{{Banner\n| Id = 750\n| Server = GL\n| Image = \n| Notes = n\n}}\n}}";
        var map = BannerArtService.ParseBannerList(text);
        Assert.Equal("Lobby_Banner_EN_20261222_01.png", Assert.Single(map, x => x.Key == 748).Value);
        Assert.Single(map);
    }

    [Fact]
    public void RerunEventFallsBackToFirstRunArt()
    {
        Assert.Equal(["Event_Banner_10848_En.png", "Event_Banner_848_En.png"], BannerArtService.EventFileNames(10848));
        Assert.Equal(["Event_Banner_861_En.png"], BannerArtService.EventFileNames(861));
    }

    private static ShopRecruitExcelT FestSelective() => new()
    {
        Id = 90071000, CategoryType = ShopCategoryType.SelectPickupFesGacha, IsNewbie = true, IsOverrideSalePeriodTo = true,
        SalePeriodDayParameter = 27, SalePeriodFrom = "2026-10-13 11:00:00", SalePeriodTo = "2099-12-31 03:59:59"
    };

    [Fact]
    public void AccountLimitedGacha_OpensOnceAndKeepsItsWindow()
    {
        var starts = new Dictionary<long, DateTime>();
        var first = Assert.Single(AccountLimitedGachaService.GetWindows([FestSelective()], starts, Now, out var opened));
        Assert.True(opened);
        Assert.Equal(Now, first.StartDate);
        Assert.Equal(new DateTime(2027, 1, 20, 3, 59, 59), first.EndDate);

        var later = Assert.Single(AccountLimitedGachaService.GetWindows([FestSelective()], starts, Now.AddDays(20), out opened));
        Assert.False(opened);
        Assert.Equal((first.StartDate, first.EndDate), (later.StartDate, later.EndDate));

        Assert.Empty(AccountLimitedGachaService.GetWindows([FestSelective()], starts, Now.AddDays(29), out opened));
        Assert.False(opened);
    }

    [Fact]
    public void AccountLimitedGacha_IgnoresOtherAndUnreleasedRows()
    {
        var starts = new Dictionary<long, DateTime>();
        var plain = FestSelective();
        plain.IsNewbie = false;
        Assert.Empty(AccountLimitedGachaService.GetWindows([plain], starts, Now, out var opened));
        Assert.Empty(AccountLimitedGachaService.GetWindows([FestSelective()], starts, new DateTime(2026, 10, 1), out opened));
        Assert.False(opened);
        Assert.Empty(starts);
    }
}
