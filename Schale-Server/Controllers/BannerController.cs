using BlueArchiveAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Schale.FlatData;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Schale_Server.Controllers;

// Lobby & Gacha banner art for Management_BannerList.
// Serves static files from Data/Banner first; for brand-new gacha banners whose art is not bundled yet,
// automatically fetches the featured student's transparent portrait from SchaleDB, composes a clean
// 612x288 Blue Archive-style rounded banner card, and caches it under Resources/Cache/Banner.
[ApiController]
public class BannerController : ControllerBase
{
    private const int BannerWidth = 612;
    private const int BannerHeight = 288;
    private const string CacheSuffix = "_v3";

    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly SemaphoreSlim _fetchLock = new(1, 1);

    private readonly ExcelTableService _excelService;
    private readonly ILogger<BannerController> _logger;

    static BannerController()
    {
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "SchaleServer/1.0");
    }

    public BannerController(ExcelTableService excelService, ILogger<BannerController> logger)
    {
        _excelService = excelService;
        _logger = logger;
    }

    [HttpGet("/banner/{**path}")]
    public async Task<IResult> Image(string path, CancellationToken ct)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dir = Path.Combine(AppContext.BaseDirectory, "Data", "Banner");
        var cacheDir = Path.Combine(ResourceService.ResourceDir, "Cache", "Banner");

        // Strip trailing language suffix (e.g. Gacha_Banner_90050758_En -> Gacha_Banner_90050758)
        var cut = name.LastIndexOf('_');
        var baseName = cut > 0 && name.Length - cut <= 4 ? name[..cut] : name;

        string? candidate = FindExistingFile(dir, name, baseName)
            ?? FindExistingFile(cacheDir, baseName + CacheSuffix, baseName + CacheSuffix);

        // If Gacha_Recruit_{id}.png is not bundled separately, try Gacha_Banner_{id}.png before auto-composing
        if (candidate == null && baseName.StartsWith("Gacha_Recruit_", StringComparison.OrdinalIgnoreCase))
        {
            var altBase = "Gacha_Banner_" + baseName["Gacha_Recruit_".Length..];
            candidate = FindExistingFile(dir, altBase, altBase)
                ?? FindExistingFile(cacheDir, altBase + CacheSuffix, altBase + CacheSuffix);
        }

        // Automatically fetch & compose a 612x288 card for new Gacha_Banner_{recruitId} / Gacha_Recruit_{recruitId} banners
        if (candidate == null &&
            (baseName.StartsWith("Gacha_Banner_", StringComparison.OrdinalIgnoreCase)
             || baseName.StartsWith("Gacha_Recruit_", StringComparison.OrdinalIgnoreCase)))
        {
            var idPart = baseName.StartsWith("Gacha_Recruit_", StringComparison.OrdinalIgnoreCase)
                ? baseName["Gacha_Recruit_".Length..]
                : baseName["Gacha_Banner_".Length..];
            if (long.TryParse(idPart, out var recruitId))
            {
                candidate = await TryFetchAndCacheGachaBannerAsync(recruitId, $"Gacha_Banner_{recruitId}{CacheSuffix}", cacheDir, ct);
            }
        }

        if (candidate == null && Directory.Exists(dir))
        {
            var prefix = name.StartsWith("Gacha_Banner_", StringComparison.OrdinalIgnoreCase)
                ? "Gacha_Banner_*.png"
                : name.StartsWith("Event_Banner_", StringComparison.OrdinalIgnoreCase)
                    ? "Event_Banner_*.png"
                    : null;

            if (prefix != null)
            {
                candidate = Directory.GetFiles(dir, prefix)
                    .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
        }

        var bannerFallback = Path.Combine(dir, "Event_Banner_854.png");
        var koyukiFallback = Path.Combine(AppContext.BaseDirectory, "Data", "Koyuki", "koyuki.png");

        var file = candidate ?? (System.IO.File.Exists(bannerFallback) ? bannerFallback : koyukiFallback);
        if (!System.IO.File.Exists(file))
            return Results.NotFound();

        return Results.Bytes(await System.IO.File.ReadAllBytesAsync(file, ct), "image/png");
    }

    private static string? FindExistingFile(string directory, string name, string baseName)
    {
        if (!Directory.Exists(directory))
            return null;

        var exact = Path.Combine(directory, name + ".png");
        if (System.IO.File.Exists(exact))
            return exact;

        var trimmed = Path.Combine(directory, baseName + ".png");
        if (System.IO.File.Exists(trimmed))
            return trimmed;

        return null;
    }

    private async Task<string?> TryFetchAndCacheGachaBannerAsync(long recruitId, string cacheBaseName, string cacheDir, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable("SCHALE_OFFLINE_MODE") == "1")
            return null;

        var recruits = _excelService.GetTable<ShopRecruitExcelT>();
        var recruit = recruits.FirstOrDefault(r => r.Id == recruitId || r.LinkedRobbyBannerId == recruitId);
        var charId = recruit?.InfoCharacterId?.FirstOrDefault(id => id > 0) ?? 0;
        if (charId <= 0)
            return null;

        var outPath = Path.Combine(cacheDir, cacheBaseName + ".png");
        if (System.IO.File.Exists(outPath))
            return outPath;

        await _fetchLock.WaitAsync(ct);
        try
        {
            if (System.IO.File.Exists(outPath))
                return outPath;

            var isLimitedOrFes = recruit?.CategoryType is
                ShopCategoryType.FesGacha or
                ShopCategoryType.LimitedGacha or
                ShopCategoryType.SelectPickupFesGacha or
                ShopCategoryType.SelectPickupLimitedGacha;

            var urls = new[]
            {
                $"https://schaledb.com/images/student/portrait/{charId}.webp",
                $"https://schaledb.com/images/student/collection/{charId}.webp"
            };

            foreach (var url in urls)
            {
                try
                {
                    using var resp = await _http.GetAsync(url, ct);
                    if (!resp.IsSuccessStatusCode)
                        continue;

                    var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
                    if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
                        continue;

                    await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                    using var portrait = await SixLabors.ImageSharp.Image.LoadAsync<Rgba32>(stream, ct);
                    using var banner = ComposeBannerCard(portrait, isLimitedOrFes);

                    Directory.CreateDirectory(cacheDir);
                    var tempPath = outPath + ".tmp";
                    await banner.SaveAsync(tempPath, new PngEncoder(), ct);
                    System.IO.File.Move(tempPath, outPath, overwrite: true);

                    _logger.LogInformation("Auto-composed 612x288 gacha banner for {RecruitId} (character {CharId}) from {Url}", recruitId, charId, url);
                    return outPath;
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not fetch banner art from {Url}", url);
                }
            }
        }
        finally
        {
            _fetchLock.Release();
        }

        return null;
    }

    internal static Image<Rgba32> ComposeBannerCard(Image<Rgba32> portrait, bool isLimitedOrFes)
    {
        var canvas = new Image<Rgba32>(BannerWidth, BannerHeight, new Rgba32(0, 0, 0, 0));

        // Official 612x288 card footprint (rounded rectangle with subtle outer margin for drop shadow & head pop-out)
        const int cardLeft = 10;
        const int cardTop = 26;
        const int cardRight = 602;
        const int cardBottom = 274;
        const float radius = 18f;

        // Palette: Blue Archive sky-cyan for Pickup, rose-gold for Limited/Fes
        var bgLeft = isLimitedOrFes ? new Rgba32(255, 240, 248, 255) : new Rgba32(236, 249, 255, 255);
        var bgRight = isLimitedOrFes ? new Rgba32(255, 198, 226, 255) : new Rgba32(150, 218, 255, 255);
        var accent = isLimitedOrFes ? new Rgba32(236, 92, 160, 255) : new Rgba32(18, 138, 246, 255);
        var accentLight = isLimitedOrFes ? new Rgba32(255, 160, 204, 140) : new Rgba32(94, 194, 255, 140);

        // 1. Draw rounded card background + subtle drop shadow + diagonal Blue Archive stripe accents
        canvas.ProcessPixelRows(accessor =>
        {
            for (int y = 0; y < BannerHeight; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (int x = 0; x < BannerWidth; x++)
                {
                    float dist = RoundedRectSdf(x, y, cardLeft, cardTop, cardRight, cardBottom, radius);
                    if (dist <= 0.5f)
                    {
                        float t = Math.Clamp((float)(x - cardLeft) / (cardRight - cardLeft), 0f, 1f);
                        float v = Math.Clamp((float)(y - cardTop) / (cardBottom - cardTop), 0f, 1f);

                        byte r = (byte)(bgLeft.R + (bgRight.R - bgLeft.R) * (t * 0.85f + v * 0.15f));
                        byte g = (byte)(bgLeft.G + (bgRight.G - bgLeft.G) * (t * 0.85f + v * 0.15f));
                        byte b = (byte)(bgLeft.B + (bgRight.B - bgLeft.B) * (t * 0.85f + v * 0.15f));

                        // Subtle diagonal Blue Archive ribbon on the left
                        float diag = (x - cardLeft) + (y - cardTop) * 0.55f;
                        if (diag is > 28 and < 44 || diag is > 54 and < 62)
                        {
                            r = (byte)((r * 3 + accentLight.R) / 4);
                            g = (byte)((g * 3 + accentLight.G) / 4);
                            b = (byte)((b * 3 + accentLight.B) / 4);
                        }

                        // Accent bottom bar inside the card
                        if (y >= cardBottom - 10)
                        {
                            r = accent.R;
                            g = accent.G;
                            b = accent.B;
                        }

                        // Crisp white inner border (3px)
                        if (dist > -3.2f)
                        {
                            r = 255;
                            g = 255;
                            b = 255;
                        }

                        byte alpha = dist <= -0.5f ? (byte)255 : (byte)Math.Clamp((0.5f - dist) * 255f, 0f, 255f);
                        row[x] = new Rgba32(r, g, b, alpha);
                    }
                    else if (y > cardTop + 6)
                    {
                        // Soft bottom drop shadow
                        float shadowDist = RoundedRectSdf(x, y - 5, cardLeft, cardTop, cardRight, cardBottom, radius);
                        if (shadowDist > 0 && shadowDist < 10f)
                        {
                            byte sa = (byte)((1f - shadowDist / 10f) * 55f);
                            row[x] = new Rgba32(15, 35, 65, sa);
                        }
                    }
                }
            }
        });

        // 2. Trim empty transparent padding around the portrait and scale cleanly onto the right side of the card
        var bounds = FindOpaqueBounds(portrait);
        using var cropped = portrait.Clone(ctx => ctx.Crop(bounds));

        // Scale so the upper body & face fill ~320px tall (head pops slightly above cardTop=26, clipped cleanly at cardBottom)
        var targetHeight = Math.Max(290, (int)(BannerHeight * 1.18f));
        var scale = (float)targetHeight / cropped.Height;
        var targetWidth = Math.Max(1, (int)(cropped.Width * scale));
        if (targetWidth > 420)
        {
            targetWidth = 420;
            targetHeight = Math.Max(1, (int)(cropped.Height * (420f / cropped.Width)));
        }

        cropped.Mutate(ctx => ctx.Resize(targetWidth, targetHeight, KnownResamplers.Lanczos3));

        // Center horizontally on the right half of the card, anchored near the top so face/head is always visible
        int drawX = Math.Clamp(cardRight - targetWidth / 2 - 140, cardLeft + 120, cardRight - targetWidth + 30);
        int drawY = 4;

        // Composite portrait onto canvas, clipping below/outside the card's bottom & side rounded edges while allowing head pop-out at the top
        for (int py = 0; py < cropped.Height; py++)
        {
            int cy = drawY + py;
            if (cy < 0 || cy >= BannerHeight)
                continue;

            for (int px = 0; px < cropped.Width; px++)
            {
                int cx = drawX + px;
                if (cx < 0 || cx >= BannerWidth)
                    continue;

                var src = cropped[px, py];
                if (src.A == 0)
                    continue;

                // Clip against left/right/bottom rounded card edges (allow top pop-out above cardTop)
                if (cy >= cardTop + (int)radius)
                {
                    float dist = RoundedRectSdf(cx, cy, cardLeft, cardTop, cardRight, cardBottom, radius);
                    if (dist > 0.5f)
                        continue;
                    if (dist > -0.5f)
                        src.A = (byte)(src.A * Math.Clamp(0.5f - dist, 0f, 1f));
                }
                else if (cx < cardLeft || cx > cardRight)
                {
                    continue;
                }

                canvas[cx, cy] = AlphaBlend(canvas[cx, cy], src);
            }
        }

        // 3. Draw 3 golden stars on the bottom-left inside the card (classic 3★ Pick-Up indicator)
        DrawStar(canvas, cardLeft + 44, cardBottom - 44, 15f, new Rgba32(255, 206, 46, 255), new Rgba32(204, 128, 12, 255));
        DrawStar(canvas, cardLeft + 80, cardBottom - 44, 15f, new Rgba32(255, 206, 46, 255), new Rgba32(204, 128, 12, 255));
        DrawStar(canvas, cardLeft + 116, cardBottom - 44, 15f, new Rgba32(255, 206, 46, 255), new Rgba32(204, 128, 12, 255));

        return canvas;
    }

    private static Rectangle FindOpaqueBounds(Image<Rgba32> img)
    {
        int minX = img.Width, minY = img.Height, maxX = -1, maxY = -1;
        for (int y = 0; y < img.Height; y++)
        {
            for (int x = 0; x < img.Width; x++)
            {
                if (img[x, y].A > 16)
                {
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
        }
        if (maxX < minX || maxY < minY)
            return new Rectangle(0, 0, img.Width, img.Height);

        return new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
    }

    private static float RoundedRectSdf(float x, float y, float left, float top, float right, float bottom, float r)
    {
        float cx = (left + right) * 0.5f;
        float cy = (top + bottom) * 0.5f;
        float hx = (right - left) * 0.5f - r;
        float hy = (bottom - top) * 0.5f - r;
        float dx = MathF.Abs(x - cx) - hx;
        float dy = MathF.Abs(y - cy) - hy;
        return MathF.Sqrt(MathF.Max(dx, 0f) * MathF.Max(dx, 0f) + MathF.Max(dy, 0f) * MathF.Max(dy, 0f))
            + MathF.Min(MathF.Max(dx, dy), 0f) - r;
    }

    private static Rgba32 AlphaBlend(Rgba32 dst, Rgba32 src)
    {
        float sa = src.A / 255f;
        float da = dst.A / 255f;
        float outA = sa + da * (1f - sa);
        if (outA <= 0.0001f)
            return new Rgba32(0, 0, 0, 0);

        byte r = (byte)Math.Clamp((src.R * sa + dst.R * da * (1f - sa)) / outA, 0f, 255f);
        byte g = (byte)Math.Clamp((src.G * sa + dst.G * da * (1f - sa)) / outA, 0f, 255f);
        byte b = (byte)Math.Clamp((src.B * sa + dst.B * da * (1f - sa)) / outA, 0f, 255f);
        return new Rgba32(r, g, b, (byte)Math.Clamp(outA * 255f, 0f, 255f));
    }

    private static void DrawStar(Image<Rgba32> img, int cx, int cy, float outerR, Rgba32 fill, Rgba32 outline)
    {
        float innerR = outerR * 0.45f;
        int pad = (int)MathF.Ceiling(outerR + 3);
        for (int y = Math.Max(0, cy - pad); y < Math.Min(img.Height, cy + pad); y++)
        {
            for (int x = Math.Max(0, cx - pad); x < Math.Min(img.Width, cx + pad); x++)
            {
                float dx = x - cx;
                float dy = y - cy;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                if (dist > outerR + 2.5f)
                    continue;

                float angle = MathF.Atan2(dy, dx) + MathF.PI / 2f;
                if (angle < 0) angle += MathF.Tau;
                float sector = MathF.Tau / 5f;
                float local = (angle % sector) / sector;
                float edgeT = MathF.Abs(local - 0.5f) * 2f;
                float maxR = innerR + (outerR - innerR) * edgeT;

                if (dist <= maxR)
                    img[x, y] = AlphaBlend(img[x, y], fill);
                else if (dist <= maxR + 2f)
                    img[x, y] = AlphaBlend(img[x, y], outline);
            }
        }
    }
}
