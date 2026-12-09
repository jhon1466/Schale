using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Schale.Excel;
using Schale.FlatData;
using Schale_Server.Core.NetworkProtocol.Handlers;

namespace Schale_Server.Services;

/// <summary>
/// Periodically polls Nexon's patch API for new Blue Archive content updates (characters, gacha, banners, events),
/// downloads updated Excel/HexaMap resources, and hot-reloads all in-memory server tables without requiring a restart.
/// </summary>
public class ResourceAutoUpdateService : BackgroundService
{
    private readonly ExcelTableService _excelTableService;
    private readonly CustomCharacterService _customCharacterService;
    private readonly ILogger<ResourceAutoUpdateService> _logger;
    private readonly ILogger<BlueArchiveVersionResolver> _resolverLogger;
    private readonly SemaphoreSlim _updateLock = new(1, 1);

    public ResourceAutoUpdateService(
        ExcelTableService excelTableService,
        CustomCharacterService customCharacterService,
        ILogger<ResourceAutoUpdateService> logger,
        ILogger<BlueArchiveVersionResolver> resolverLogger)
    {
        _excelTableService = excelTableService;
        _customCharacterService = customCharacterService;
        _logger = logger;
        _resolverLogger = resolverLogger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var serverConfig = Config.Instance.ServerConfiguration;
        var offlineMode = Environment.GetEnvironmentVariable("SCHALE_OFFLINE_MODE") == "1";

        if (offlineMode || !serverConfig.AutoUpdateVersion || !serverConfig.AutoUpdateResources || serverConfig.UseCustomExcel)
        {
            _logger.LogInformation("[AutoUpdate] Periodic resource auto-update is disabled by configuration.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(serverConfig.OverrideVersionId) && !string.IsNullOrWhiteSpace(serverConfig.OverrideCdnBaseUrl))
        {
            _logger.LogInformation("[AutoUpdate] Manual VersionId override is active; periodic resource auto-update is disabled.");
            return;
        }

        var intervalMinutes = serverConfig.AutoUpdateCheckIntervalMinutes;
        if (intervalMinutes <= 0)
        {
            _logger.LogInformation("[AutoUpdate] Periodic resource auto-update interval is {Minutes}; disabled.", intervalMinutes);
            return;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(5, intervalMinutes));
        _logger.LogInformation("[AutoUpdate] Watching Nexon patch API every {Minutes} minute(s) for new characters, gacha, and banners.", interval.TotalMinutes);

        using var timer = new PeriodicTimer(interval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    break;

                await CheckAndUpdateAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[AutoUpdate] Periodic check failed; will retry on next interval.");
            }
        }
    }

    public async Task<bool> CheckAndUpdateAsync(CancellationToken ct = default)
    {
        if (!await _updateLock.WaitAsync(0, ct))
            return false;

        try
        {
            var serverConfig = Config.Instance.ServerConfiguration;
            var currentVersionId = BlueArchiveVersionState.Current.VersionId;
            var currentBuild = serverConfig.GameVersion;

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var resolver = new BlueArchiveVersionResolver(httpClient, _resolverLogger);

            var (latestVersionId, latestCdnBaseUrl) = await resolver.GetOrUpdateVersionIdAsync(
                serverConfig.OverrideVersionId,
                serverConfig.OverrideCdnBaseUrl,
                forceRefresh: true,
                ct: ct);

            var cachedBuildStr = BlueArchiveVersionResolver.GetCachedSourceBuildVersion();
            var hasNewBuild = serverConfig.IsAndroidClient
                && Version.TryParse(cachedBuildStr, out var latestBuild)
                && latestBuild != currentBuild;

            var hasNewVersion = !string.IsNullOrWhiteSpace(latestVersionId)
                && !string.Equals(latestVersionId, currentVersionId, StringComparison.Ordinal);

            if (!hasNewVersion && !hasNewBuild)
                return false;

            _logger.LogInformation(
                "[AutoUpdate] New Blue Archive content detected: VersionId {OldVersion} -> {NewVersion} (Build: {Build})",
                currentVersionId, latestVersionId, cachedBuildStr ?? currentBuild.ToString());

            BlueArchiveVersionState.Initialise(new BlueArchiveVersionState
            {
                VersionId = latestVersionId,
                CdnBaseUrl = latestCdnBaseUrl
            });

            if (hasNewBuild && Version.TryParse(cachedBuildStr, out var androidBuild))
            {
                serverConfig.GameVersion = androidBuild;
                Config.Instance.ServerInfoConfig = Config.GetServerInfoConfig();
                Config.Save();
                _logger.LogInformation("[AutoUpdate] Updated Android server metadata to build {GameVersion}", androidBuild);
            }

            if (hasNewVersion)
            {
                await ResourceService.LoadResources(serverConfig.UseCustomExcel);

                try
                {
                    ExcelTableService.ValidateExcelDbKey();
                }
                catch (Exception keyEx)
                {
                    _logger.LogError(keyEx, "[AutoUpdate] ExcelDB SQLCipher key validation failed after update; tables may require a new key.");
                }

                // Hot-reload all Excel tables and dependent singleton caches (characters, gacha, shop, banners, raids, maps).
                _excelTableService.DropCache();
                HexaMapService.DropCache();

                // Re-patch recruitment banners in Resources/Patched/ExcelDB.db (and local Steam ExcelDB.db if present).
                ClientExcelBannerPatchService.RefreshBanners(_logger);

                if (!serverConfig.IsAndroidClient)
                {
                    try { _customCharacterService.SyncMissing(); }
                    catch (Exception ex) { _logger.LogWarning(ex, "[AutoUpdate] Failed to reconcile custom characters after update."); }

                    if (EventScheduleService.Configured)
                    {
                        try { EventScheduleService.Apply(_excelTableService); }
                        catch (Exception ex) { _logger.LogWarning(ex, "[AutoUpdate] Failed to re-apply event schedule after update."); }
                    }
                }

                var charCount = _excelTableService.GetTable<CharacterExcelT>().GetReleaseCharacters().Count;
                var activeBanners = ShopHandler.GetActiveRecruitBanners(_excelTableService, DateTime.UtcNow).Count;
                _logger.LogInformation(
                    "[AutoUpdate] Live reload complete for {VersionId}: {CharCount} playable characters, {BannerCount} active recruit banners.",
                    latestVersionId, charCount, activeBanners);
            }

            return true;
        }
        finally
        {
            _updateLock.Release();
        }
    }
}
