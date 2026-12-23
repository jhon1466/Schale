using System.Globalization;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.MX.Data;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Schale.FlatData;
using Schale_Server.Core;
using Schale_Server.Services;

namespace Schale_Server.Core.NetworkProtocol.Handlers;

public class ManagementHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelService;

    public ManagementHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelService) : base(registry)
    {
        _sessionService = sessionService;
        _excelService = excelService;
    }

    private static DateTime? TryParseEventDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
    }

    [ProtocolHandler(Protocol.Management_BannerList)]
    public async Task<ManagementBannerListResponse> BannerList(
        SchaleDataContext db,
        ManagementBannerListRequest request,
        ManagementBannerListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var server = Config.Instance.ServerConfiguration;
        // The segment changes with the art so clients drop placeholders cached in LocalLow/Banner.
        string BannerUrl(string name) => $"{Config.ClientBaseUrl()}/banner/{BannerArtService.UrlSegment(name, DateTime.Now)}/";
        var bannerUrl = $"{Config.ClientBaseUrl()}/banner/v6/";
        var banners = new List<BannerDB>();
        long nextOrder = 1;

        if (server.KoyukiIncident)
        {
            // OpenWebView is the one banner type with no content behind it, so the tap goes straight to WebViewUrl instead of resolving a stage/shop/raid id.
            banners.Add(new BannerDB
            {
                BannerOrder = nextOrder++,
                StartDate = DateTime.Now.AddYears(-1),
                EndDate = DateTime.Now.AddYears(1),
                Url = bannerUrl,
                FileName = "koyuki.png",
                WebViewTitle = "nihahahaha",
                WebViewUrl = "https://zerofps-hk.github.io/koyuki-clicker/",
                BannerType = EventContentType.OpenWebView,
                BannerDisplayType = BannerDisplayType.Lobby
            });
        }

        // An interactive world raid has no door of its own: UILobbyEventScrollElement is the only thing that starts InteractiveWorldRaidTask and it takes the season off LinkedLobbyBannerId, so a season nobody sends a banner for is live and unreachable. Classic seasons are entered from the raid menu and WorldRaid is not one of the types the banner element resolves season info for, so they stay out of this list. Exposed..extension rather than the playable window, so the banner is up for exactly as long as the season rows patched into ExcelDB say the event is activated.
        var raid = WorldRaidService.Manifest;
        if (raid != null
            && _excelService.GetTable<InteractiveWorldRaidSeasonManageExcelT>().Any(x => x.SeasonId == raid.seasonId)
            && WorldRaidService.TryLocal(string.IsNullOrEmpty(raid.exposed) ? raid.open : raid.exposed, out var raidFrom)
            && WorldRaidService.TryLocal(string.IsNullOrEmpty(raid.extension) ? raid.close : raid.extension, out var raidUntil))
        {
            banners.Add(new BannerDB
            {
                BannerOrder = nextOrder++,
                StartDate = raidFrom,
                EndDate = raidUntil,
                Url = bannerUrl,
                FileName = $"Event_Banner_{raid.seasonId}.png",
                LinkedLobbyBannerId = (int)raid.seasonId,
                BannerType = EventContentType.InteractiveWorldRaid,
                BannerDisplayType = BannerDisplayType.Lobby
            });
        }

        // 1. Active EventContentSeason lobby banners (date-active or forced open via EventScheduleService).
        var now = account.GameSettings.ServerDateTime();
        var activeEvents = _excelService.GetTable<EventContentSeasonExcelT>()
            .Where(s => s.EventDisplay && s.EventContentReleaseType == EventContentReleaseType.None)
            .GroupBy(s => s.EventContentId)
            .Select(g => g.FirstOrDefault(s => s.EventContentType == EventContentType.Stage) ?? g.First())
            .Where(s => s.EventContentType == EventContentType.Stage
                     || s.EventContentType == EventContentType.Conquest
                     || s.EventContentType == EventContentType.Field
                     || s.EventContentType == EventContentType.SeasonalEvent)
            .OrderBy(s => s.IconOrder)
            .ThenByDescending(s => s.EventContentId);

        foreach (var ev in activeEvents)
        {
            var forced = EventScheduleService.Enabled.Contains(ev.EventContentId);
            var start = TryParseEventDate(ev.BeforehandExposedTime) ?? TryParseEventDate(ev.EventContentOpenTime);
            // ExtensionTime only keeps the reward shop open; the lobby stops advertising the event when it closes.
            var end = TryParseEventDate(ev.EventContentCloseTime) ?? TryParseEventDate(ev.ExtensionTime);

            if (!forced)
            {
                if (start is null || end is null || now < start.Value || now >= end.Value)
                    continue;
            }

            banners.Add(new BannerDB
            {
                BannerOrder = nextOrder++,
                StartDate = forced ? now.AddDays(-1) : start!.Value,
                EndDate = forced ? now.AddDays(30) : end!.Value,
                Url = BannerUrl($"Event_Banner_{ev.EventContentId}"),
                FileName = $"Event_Banner_{ev.EventContentId}.png",
                LinkedLobbyBannerId = (int)ev.EventContentId,
                BannerType = ev.EventContentType,
                BannerDisplayType = BannerDisplayType.Lobby
            });
        }

        // 2. Active Pick-Up / Limited / Fes Gacha banners.
        // - BannerDisplayType.Lobby: shown in the Lobby banner strip (time-limited banners only, skipping 2099 permanent Archive/Select banners).
        // - BannerDisplayType.Gacha: shown in "View All Recruitments" for banners with empty GachaBannerPath (all modern Pickup/Limited/Fes banners).
        //   The client matches them by LinkedLobbyBannerId == ShopRecruitExcel.LinkedRobbyBannerId (falling back to recruit.Id when 0).
        var activePickups = _excelService.GetTable<ShopRecruitExcelT>()
            .Where(r => !r.IsLegacy && (
                r.CategoryType == ShopCategoryType.PickupGacha ||
                r.CategoryType == ShopCategoryType.LimitedGacha ||
                r.CategoryType == ShopCategoryType.FesGacha ||
                r.CategoryType == ShopCategoryType.SelectPickupGacha ||
                r.CategoryType == ShopCategoryType.SelectPickupLimitedGacha ||
                r.CategoryType == ShopCategoryType.SelectPickupFesGacha))
            .OrderBy(r => r.DisplayOrder)
            .ThenBy(r => r.Id);

        long nextGachaOrder = 1;
        foreach (var recruit in activePickups)
        {
            var start = TryParseEventDate(recruit.SalePeriodFrom);
            var end = TryParseEventDate(recruit.SalePeriodTo);
            if (start is null || end is null || now < start.Value || now >= end.Value)
                continue;

            var linkedId = recruit.LinkedRobbyBannerId > 0 ? (int)recruit.LinkedRobbyBannerId : (int)recruit.Id;
            var fileName = $"Gacha_Banner_{recruit.Id}.png";

            if (end.Value.Year < 2090)
            {
                banners.Add(new BannerDB
                {
                    BannerOrder = nextOrder++,
                    StartDate = start.Value,
                    EndDate = end.Value,
                    Url = BannerUrl($"Gacha_Banner_{recruit.Id}"),
                    FileName = fileName,
                    LinkedLobbyBannerId = linkedId,
                    BannerType = EventContentType.Gacha,
                    BannerDisplayType = BannerDisplayType.Lobby
                });
            }

            if (string.IsNullOrEmpty(recruit.GachaBannerPath))
            {
                banners.Add(new BannerDB
                {
                    BannerOrder = nextGachaOrder++,
                    StartDate = start.Value,
                    EndDate = end.Value,
                    Url = BannerUrl($"Gacha_Recruit_{recruit.Id}"),
                    FileName = $"Gacha_Recruit_{recruit.Id}.png",
                    LinkedLobbyBannerId = linkedId,
                    BannerType = EventContentType.Gacha,
                    BannerDisplayType = BannerDisplayType.Gacha
                });
            }
        }

        // 3. Active Grand Assault (EliminateRaid) banner.
        var activeEliminate = _excelService.GetTable<EliminateRaidSeasonManageExcelT>()
            .FirstOrDefault(s =>
                TryParseEventDate(s.SeasonStartData) is { } sFrom && sFrom <= now
                && (TryParseEventDate(s.SettlementEndDate) ?? TryParseEventDate(s.SeasonEndData)) is { } sTo && now < sTo);
        if (activeEliminate != null)
        {
            var eStart = TryParseEventDate(activeEliminate.SeasonStartData) ?? now.AddDays(-1);
            var eEnd = TryParseEventDate(activeEliminate.SettlementEndDate) ?? TryParseEventDate(activeEliminate.SeasonEndData) ?? now.AddDays(7);
            banners.Add(new BannerDB
            {
                BannerOrder = nextOrder++,
                StartDate = eStart,
                EndDate = eEnd,
                Url = bannerUrl,
                FileName = "EliminateRaid_Banner.png",
                LinkedLobbyBannerId = (int)activeEliminate.SeasonId,
                BannerType = EventContentType.EliminateRaid,
                BannerDisplayType = BannerDisplayType.Lobby
            });
        }

        // 4. Active Joint Firing Drill (TimeAttackDungeon) banner.
        var activeJfd = _excelService.GetTable<TimeAttackDungeonSeasonManageExcelT>()
            .FirstOrDefault(s =>
                TryParseEventDate(s.StartDate) is { } jFrom && jFrom <= now
                && TryParseEventDate(s.EndDate) is { } jTo && now < jTo);
        if (activeJfd != null)
        {
            var jStart = TryParseEventDate(activeJfd.StartDate) ?? now.AddDays(-1);
            var jEnd = TryParseEventDate(activeJfd.EndDate) ?? now.AddDays(7);
            banners.Add(new BannerDB
            {
                BannerOrder = nextOrder++,
                StartDate = jStart,
                EndDate = jEnd,
                Url = bannerUrl,
                FileName = "TimeAttackDungeon_Banner.png",
                LinkedLobbyBannerId = (int)activeJfd.Id,
                BannerType = EventContentType.TimeAttackDungeon,
                BannerDisplayType = BannerDisplayType.Lobby
            });
        }

        response.BannerDBs = banners;

        return response;
    }

    [ProtocolHandler(Protocol.Management_ProtocolLockList)]
    public async Task<ManagementProtocolLockListResponse> ProtocolLockList(
        SchaleDataContext db,
        ManagementProtocolLockListRequest request,
        ManagementProtocolLockListResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.ProtocolLockDBs = [];

        return response;
    }
}
