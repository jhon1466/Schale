using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;

namespace Schale_Server.Services
{
    // The "View All Recruitments" list is built client-side from the client's encrypted ExcelDB.db; the server never serves it.
    // Active recruitment rows with an empty GachaBannerPath draw as a blank but still selectable banner, and the empty slot pushes the real ones into a gap.
    //
    // So this patches the source: at startup it opens ExcelDB.db (SQLCipher, same key ExcelTableService uses) and fills each empty GachaBannerPath with the art of the most closely related banner - longest shared Id prefix, meaning the same event family.
    // Same idea as ClientMetadataPatchService and global-metadata.dat.
    public class ClientExcelBannerPatchService : IHostedService
    {
        private const string SchemaTable = "ShopRecruitDBSchema";

        private readonly ILogger<ClientExcelBannerPatchService> logger;

        public ClientExcelBannerPatchService(ILogger<ClientExcelBannerPatchService> logger)
        {
            this.logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            RefreshBanners(logger);
            return Task.CompletedTask;
        }

        internal static void RefreshBanners(ILogger? logger = null)
        {
            try
            {
                if (!Config.Instance.ServerConfiguration.AutoPatchClientBanners)
                    return;

                var dbPath = GetExcelDbPath();
                if (!string.IsNullOrWhiteSpace(dbPath) && File.Exists(dbPath))
                {
                    PatchBanners(dbPath, logger);
                }
                else if (!Config.Instance.ServerConfiguration.IsAndroidClient)
                {
                    logger?.LogWarning("Client banner auto-patch enabled but client ExcelDB.db was not found ({Path})", dbPath);
                }

                EnsureServerPatchedExcelDb(logger);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "Failed to patch client recruitment banners");
            }
        }

        internal static string ServerPatchedExcelDbPath =>
            Path.Combine(ResourceService.ResourceDir, "Patched", "ExcelDB.db");

        internal static string ServerPatchedCatalogPath =>
            Path.Combine(ResourceService.ResourceDir, "Patched", "TableCatalog.bytes");

        private static void EnsureServerPatchedExcelDb(ILogger? logger = null)
        {
            var source = Path.Combine(ResourceService.DumpedDir, "ExcelDB.db");
            if (!File.Exists(source))
                return;

            var target = ServerPatchedExcelDbPath;
            var dir = Path.GetDirectoryName(target)!;
            Directory.CreateDirectory(dir);

            var versionMarker = Path.Combine(dir, "version.txt");
            var versionId = (Config.Instance.ServerConfiguration.VersionId ?? string.Empty) + ":v4";
            var needsRefresh = !File.Exists(target)
                || !File.Exists(versionMarker)
                || File.ReadAllText(versionMarker) != versionId;

            if (needsRefresh)
            {
                File.Copy(source, target, overwrite: true);
                File.WriteAllText(versionMarker, versionId);
                if (File.Exists(ServerPatchedCatalogPath))
                    File.Delete(ServerPatchedCatalogPath);
            }

            PatchBanners(target, logger);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        internal static void PatchBanners(string dbPath, ILogger? logger = null)
        {
            SqliteProvider.EnsureInitialized();
            // ExcelDB flatbuffer strings are stored plaintext (the SQLCipher layer is the only encryption); read and write them as-is so non-modified fields round-trip byte-equal.
            TableEncryptionService.UseEncryption = false;

            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            conn.Open();
            ApplyKey(conn);

            // ShopRecruitExcel has drifted - the client inserted two fields mid-table since the models were generated - so a straight UnPack walks a later field's offset into the middle of another one and throws.
            var slots = ClientExcelSchema.RowSlots(typeof(ShopRecruitExcelT), "ShopRecruitExcel");
            var artSlot = slots[Array.FindIndex(typeof(ShopRecruitExcelT).GetProperties(), p => p.Name == nameof(ShopRecruitExcelT.GachaBannerPath))];
            var endSlot = slots[Array.FindIndex(typeof(ShopRecruitExcelT).GetProperties(), p => p.Name == nameof(ShopRecruitExcelT.SalePeriodTo))];

            var rows = new List<BannerRow>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT rowid, Bytes FROM [{SchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rowid = reader.GetInt64(0);
                    var bytes = (byte[])reader[1];
                    var rec = (ShopRecruitExcelT)RealignedRowReader.Read(bytes, typeof(ShopRecruitExcelT), slots);
                    rows.Add(new BannerRow(rowid, rec.Id, rec.GachaBannerPath ?? string.Empty, rec.SalePeriodTo ?? string.Empty, IsProtectedBanner(rec), bytes));
                }
            }

            var pristineRows = LoadPristineRows(dbPath, slots, logger);

            // Self-heal: earlier builds hid art-less Pickup/Limited/Fes banners (e.g. 90050758, 90050759) by setting
            // SalePeriodTo to 2000-01-01 00:00:00. Restore any protected banner whose SalePeriodTo was clobbered.
            var restored = 0;
            using (var tx = conn.BeginTransaction())
            {
                for (var i = 0; i < rows.Count; i++)
                {
                    var row = rows[i];
                    if (!row.Protected || row.SalePeriodTo != HiddenSaleEnd)
                        continue;
                    if (!pristineRows.TryGetValue(row.Id, out var pristine) || string.IsNullOrEmpty(pristine.SalePeriodTo) || pristine.SalePeriodTo == HiddenSaleEnd)
                        continue;

                    var restoredBytes = RealignedRowReader.WithString(row.Bytes, endSlot, pristine.SalePeriodTo);
                    if (restoredBytes == null)
                        continue;

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = restoredBytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = row.RowId;
                    upd.ExecuteNonQuery();

                    rows[i] = row with { SalePeriodTo = pristine.SalePeriodTo, Bytes = restoredBytes };
                    restored++;
                    logger?.LogInformation("Restored recruitment banner {Id} SalePeriodTo -> {End}", row.Id, pristine.SalePeriodTo);
                }
                if (restored > 0)
                    tx.Commit();
            }

            var withArt = rows.Where(r => !string.IsNullOrEmpty(r.Art)).ToList();
            if (withArt.Count == 0)
            {
                logger?.LogWarning("Client recruitment banners: no banner carries art to copy; skipping");
                return;
            }

            var now = DateTime.Now;
            // Rows that ship without art (excluding protected real gacha banners, which render dynamically without GachaBannerPath).
            var originallyEmpty = rows.Where(r => !r.Protected && string.IsNullOrEmpty(r.Art)).Select(r => r.Id).ToHashSet();
            foreach (var (id, p) in pristineRows)
            {
                if (!p.Protected && string.IsNullOrEmpty(p.Art))
                    originallyEmpty.Add(id);
            }

            // TicketGacha rows that share art are left alone: the client pairs the paid and free variants itself
            // (UIGacha.CheckDuplicateThreeStarTab) and shows both when half of a pair is missing.

            // Only touch non-protected banners that can still be displayed (no end date / future / unparseable).
            var targets = rows
                .Where(r => !r.Protected && originallyEmpty.Contains(r.Id))
                .Where(r => !IsExpired(r.SalePeriodTo, now))
                .ToList();

            if (targets.Count == 0)
            {
                if (restored == 0)
                    logger?.LogInformation("Client recruitment banners: no displayable empty-art rows to patch");
                return;
            }

            var patched = 0;
            using (var tx = conn.BeginTransaction())
            {
                foreach (var target in targets)
                {
                    // Hide it: the client lists recruitments by sale period, so an end date in the past drops the row from
                    // "View All Recruitments" instead of drawing it with someone else's banner art.
                    var newBytes = RealignedRowReader.WithString(target.Bytes, endSlot, HiddenSaleEnd);
                    var art = "(hidden)";
                    if (newBytes == null)
                    {
                        // No end-date field to point at (undated row): keep the old behaviour so it is at least not blank.
                        if (!string.IsNullOrEmpty(target.Art)) continue;
                        art = PickRelatedArt(target.Id, withArt);
                        newBytes = RealignedRowReader.WithString(target.Bytes, artSlot, art);
                        if (newBytes == null) continue;
                    }

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = newBytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = target.RowId;
                    upd.ExecuteNonQuery();
                    patched++;

                    logger?.LogInformation("Banner {Id}: no own art -> {Art}", target.Id, art);
                }
                tx.Commit();
            }

            logger?.LogInformation("Patched {Count} empty recruitment banner art path(s) in client ExcelDB", patched);
        }

        private const string HiddenSaleEnd = "2000-01-01 00:00:00";

        private static bool IsProtectedBanner(ShopRecruitExcelT rec)
        {
            if (rec.InfoCharacterId is { Count: > 0 })
                return true;

            return rec.CategoryType is
                ShopCategoryType.NormalGacha or
                ShopCategoryType.PickupGacha or
                ShopCategoryType.LimitedGacha or
                ShopCategoryType.FesGacha or
                ShopCategoryType.SelectPickupGacha or
                ShopCategoryType.SelectPickupLimitedGacha or
                ShopCategoryType.SelectPickupFesGacha or
                ShopCategoryType.TicketGacha or
                ShopCategoryType.GlobalSpecialGacha;
        }

        private static Dictionary<long, (string Art, string SalePeriodTo, bool Protected)> LoadPristineRows(string dbPath, int[] slots, ILogger? logger)
        {
            var result = new Dictionary<long, (string Art, string SalePeriodTo, bool Protected)>();
            var pristine = Path.Combine(ResourceService.DumpedDir, "ExcelDB.db");
            if (!File.Exists(pristine) || string.Equals(Path.GetFullPath(pristine), Path.GetFullPath(dbPath), StringComparison.OrdinalIgnoreCase))
                return result;
            try
            {
                using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = pristine, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                conn.Open();
                ApplyKey(conn);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"SELECT Bytes FROM [{SchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var rec = (ShopRecruitExcelT)RealignedRowReader.Read((byte[])reader[0], typeof(ShopRecruitExcelT), slots);
                    result[rec.Id] = (rec.GachaBannerPath ?? string.Empty, rec.SalePeriodTo ?? string.Empty, IsProtectedBanner(rec));
                }
                return result;
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Could not read the pristine ExcelDB to inspect recruitment banners");
                return result;
            }
        }

        // Reuse the art of the banner whose Id shares the longest leading-digit run -> same event/family, so the blank slot shows that event's real banner image.
        private static string PickRelatedArt(long emptyId, List<BannerRow> withArt)
        {
            var key = emptyId.ToString();
            var best = withArt[0].Art;
            var bestScore = -1;
            foreach (var candidate in withArt)
            {
                var score = CommonPrefixLength(key, candidate.Id.ToString());
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate.Art;
                }
            }
            return best;
        }

        private static int CommonPrefixLength(string a, string b)
        {
            var n = Math.Min(a.Length, b.Length);
            var i = 0;
            while (i < n && a[i] == b[i]) i++;
            return i;
        }

        private static bool IsExpired(string salePeriodTo, DateTime now)
        {
            if (string.IsNullOrWhiteSpace(salePeriodTo))
                return false;
            return DateTime.TryParse(salePeriodTo, out var to) && to < now;
        }

        private static void ApplyKey(SqliteConnection conn)
        {
            var key = Environment.GetEnvironmentVariable("SCHALE_EXCELDB_SQLCIPHER_KEY");
            if (string.IsNullOrWhiteSpace(key))
                key = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"PRAGMA key = \"x'{key.Trim()}'\";";
            cmd.ExecuteNonQuery();
        }

        private static string GetExcelDbPath()
        {
            var configured = Environment.GetEnvironmentVariable("SCHALE_CLIENT_EXCELDB_PATH");
            if (string.IsNullOrWhiteSpace(configured))
                configured = Config.Instance.ServerConfiguration.ClientExcelDbPath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                return configured;

            const string relative = @"BlueArchive_Data\StreamingAssets\PUB\Resource\Preload\TableBundles\ExcelDB.db";

            // Derive from the configured client-metadata install root (same install tree).
            var metaPath = Config.Instance.ServerConfiguration.ClientMetadataPath;
            if (!string.IsNullOrWhiteSpace(metaPath))
            {
                var idx = metaPath.IndexOf(@"\BlueArchive_Data", StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    var candidate = Path.Combine(metaPath[..idx], relative);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            // Any Steam library can hold the install.
            return SteamGameLocator.FindGameFile(relative) ?? string.Empty;
        }

        private readonly record struct BannerRow(long RowId, long Id, string Art, string SalePeriodTo, bool Protected, byte[] Bytes);
    }
}
