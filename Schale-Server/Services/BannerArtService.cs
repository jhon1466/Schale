using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueArchiveAPI.Services;
using Schale.FlatData;

namespace Schale_Server.Services;

// Keeps the official Global (EN) lobby and recruitment art up to date without touching the server build.
// The game data names every banner but not its picture, so the picture is looked up on the community wiki, whose banner
// list uses the game's own LinkedRobbyBannerId as Id and stores the untouched 612x288 files the official server sends.
public class BannerArtService(ExcelTableService excelService, ILogger<BannerArtService> logger) : BackgroundService
{
    private const string Api = "https://bluearchive.wiki/w/api.php?format=json&formatversion=2&action=query";
    private const string CacheSuffix = "_official";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(30);
    // Next period's art is fetched ahead, so it is already here when the banner opens.
    private static readonly TimeSpan LookAhead = TimeSpan.FromDays(7);

    private static readonly HttpClient Http = CreateClient();
    private static readonly SemaphoreSlim FetchLock = new(1, 1);
    private static readonly ConcurrentDictionary<string, DateTime> RetryAfter = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<int, (DateTime At, IReadOnlyDictionary<long, string> Images)> YearCache = new();

    private static string BundledDir => Path.Combine(AppContext.BaseDirectory, "Data", "Banner");
    private static string CacheDir => Path.Combine(ResourceService.ResourceDir, "Cache", "Banner");

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SchaleServer/1.0");
        return http;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await PrefetchAsync(DateTime.Now, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { logger.LogWarning(ex, "Could not refresh banner art"); }

            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    internal async Task PrefetchAsync(DateTime now, CancellationToken ct)
    {
        foreach (var name in WantedNames(
            excelService.GetTable<ShopRecruitExcelT>(), excelService.GetTable<EventContentSeasonExcelT>(), now))
            await GetOfficialAsync(name, ct);
    }

    internal static bool IsLobbyEvent(EventContentSeasonExcelT s) =>
        s.EventDisplay && s.EventContentReleaseType == EventContentReleaseType.None
        && s.EventContentType is (EventContentType.Stage or EventContentType.Conquest or EventContentType.Field or EventContentType.SeasonalEvent);

    internal static List<string> WantedNames(IEnumerable<ShopRecruitExcelT> recruits, IEnumerable<EventContentSeasonExcelT> seasons, DateTime now)
    {
        bool Soon(string? from, string? to) =>
            DateTime.TryParse(from, out var f) && DateTime.TryParse(to, out var t) && f <= now + LookAhead && now < t;

        return recruits
            .Where(r => !r.IsLegacy && string.IsNullOrEmpty(r.GachaBannerPath) && r.LinkedRobbyBannerId > 0 && Soon(r.SalePeriodFrom, r.SalePeriodTo))
            .Select(r => $"Gacha_Banner_{r.Id}")
            .Concat(seasons
                .Where(s => IsLobbyEvent(s) && Soon(s.EventContentOpenTime, s.EventContentCloseTime))
                .Select(s => $"Event_Banner_{s.EventContentId}"))
            .Distinct().ToList();
    }

    // Official art already on disk: bundled with the server or downloaded earlier.
    public static string? FindLocal(string name)
    {
        // The recruitment list uses a caption-less variant; without it the lobby version of the same banner is the right picture.
        var names = name.StartsWith("Gacha_Recruit_", StringComparison.OrdinalIgnoreCase)
            ? new[] { name, "Gacha_Banner_" + name["Gacha_Recruit_".Length..] }
            : [name];
        foreach (var n in names)
        {
            var bundled = Path.Combine(BundledDir, n + ".png");
            if (File.Exists(bundled)) return bundled;
            var cached = Path.Combine(CacheDir, n + CacheSuffix + ".png");
            if (File.Exists(cached)) return cached;
        }
        return null;
    }

    // The client caches a banner by URL for good, so a placeholder must not share the URL of the real art:
    // while the art is missing the URL changes every hour, and it settles once the art is here.
    public static string UrlSegment(string name, DateTime now) =>
        FindLocal(name) != null ? "v6" : "pending" + now.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);

    public async Task<string?> GetOfficialAsync(string name, CancellationToken ct)
    {
        if (FindLocal(name) is { } local) return local;
        if (Environment.GetEnvironmentVariable("SCHALE_OFFLINE_MODE") == "1") return null;

        var target = name.StartsWith("Gacha_Recruit_", StringComparison.OrdinalIgnoreCase)
            ? "Gacha_Banner_" + name["Gacha_Recruit_".Length..]
            : name;
        if (!Regex.IsMatch(target, @"^(Gacha|Event)_Banner_\d+$", RegexOptions.IgnoreCase)) return null;
        if (RetryAfter.TryGetValue(target, out var retry) && DateTime.UtcNow < retry) return null;

        await FetchLock.WaitAsync(ct);
        try
        {
            if (FindLocal(target) is { } ready) return ready;
            if (RetryAfter.TryGetValue(target, out retry) && DateTime.UtcNow < retry) return null;

            var url = await ResolveUrlAsync(target, ct);
            if (url != null)
            {
                var bytes = await Http.GetByteArrayAsync(url, ct);
                var info = SixLabors.ImageSharp.Image.Identify(bytes);
                if (info.Width != 612 || info.Height != 288 || info.Metadata.DecodedImageFormat?.Name != "PNG")
                    throw new InvalidDataException($"unexpected banner format {info.Width}x{info.Height}");

                Directory.CreateDirectory(CacheDir);
                var path = Path.Combine(CacheDir, target + CacheSuffix + ".png");
                await File.WriteAllBytesAsync(path + ".tmp", bytes, ct);
                File.Move(path + ".tmp", path, overwrite: true);
                logger.LogInformation("Downloaded official banner art {Name} from {Url}", target, url);
                return path;
            }
            logger.LogInformation("Official banner art {Name} is not published yet; will retry", target);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Could not download banner art {Name}: {Error}", target, ex.Message);
        }
        finally { FetchLock.Release(); }

        RetryAfter[target] = DateTime.UtcNow.AddMinutes(15);
        return null;
    }

    private async Task<string?> ResolveUrlAsync(string name, CancellationToken ct)
    {
        var id = long.Parse(name[(name.LastIndexOf('_') + 1)..], CultureInfo.InvariantCulture);
        if (name.StartsWith("Event_", StringComparison.OrdinalIgnoreCase))
            return await ResolveFileAsync(EventFileNames(id), ct);

        var recruit = excelService.GetTable<ShopRecruitExcelT>().FirstOrDefault(r => r.Id == id);
        if (recruit == null || recruit.LinkedRobbyBannerId <= 0 || !DateTime.TryParse(recruit.SalePeriodFrom, out var from))
            return null;

        var images = await GetYearAsync(from.Year, ct);
        return images.TryGetValue(recruit.LinkedRobbyBannerId, out var file) ? await ResolveFileAsync([file], ct) : null;
    }

    // A rerun keeps the art of the first run: 10848 is the rerun of event 848.
    internal static List<string> EventFileNames(long id)
    {
        var names = new List<string> { $"Event_Banner_{id}_En.png" };
        if (id > 10000) names.Add($"Event_Banner_{id % 10000}_En.png");
        return names;
    }

    private static async Task<IReadOnlyDictionary<long, string>> GetYearAsync(int year, CancellationToken ct)
    {
        if (YearCache.TryGetValue(year, out var cached) && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(10))
            return cached.Images;

        using var doc = await GetJsonAsync($"{Api}&prop=revisions&rvprop=content&rvslots=main&titles={Uri.EscapeDataString($"Banner_List_(Global)/Banners_of_{year}")}", ct);
        var page = doc.RootElement.GetProperty("query").GetProperty("pages")[0];
        var images = page.TryGetProperty("revisions", out var revisions)
            ? ParseBannerList(revisions[0].GetProperty("slots").GetProperty("main").GetProperty("content").GetString() ?? "")
            : new Dictionary<long, string>();
        YearCache[year] = (DateTime.UtcNow, images);
        return images;
    }

    internal static Dictionary<long, string> ParseBannerList(string wikitext)
    {
        var result = new Dictionary<long, string>();
        foreach (var block in Regex.Split(wikitext, @"\{\{\s*Banner\s*(?=\|)").Skip(1))
        {
            string Field(string key) => Regex.Match(block, $@"^[ \t]*\|[ \t]*{key}[ \t]*=[ \t]*([^\r\n]*?)[ \t]*\r?$", RegexOptions.Multiline).Groups[1].Value;
            if (Field("Server") == "GL" && long.TryParse(Field("Id"), out var id) && Field("Image") is { Length: > 0 } image)
                result[id] = image;
        }
        return result;
    }

    private static async Task<string?> ResolveFileAsync(IReadOnlyList<string> files, CancellationToken ct)
    {
        foreach (var file in files)
        {
            using var doc = await GetJsonAsync($"{Api}&prop=imageinfo&iiprop=url&titles={Uri.EscapeDataString("File:" + file)}", ct);
            var page = doc.RootElement.GetProperty("query").GetProperty("pages")[0];
            if (page.TryGetProperty("imageinfo", out var info) && info.GetArrayLength() > 0
                && Uri.TryCreate(info[0].GetProperty("url").GetString(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
                return uri.ToString();
        }
        return null;
    }

    private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct) =>
        JsonDocument.Parse(await Http.GetByteArrayAsync(url, ct));
}
