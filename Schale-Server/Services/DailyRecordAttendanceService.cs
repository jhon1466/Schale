using System.Globalization;
using System.Text;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;

namespace Schale_Server.Services;

/// <summary>
/// Manages Blue Archive 1.96 Integrated Attendance systems:
/// - Work Support Campaign (StreakRecordInfoDBSchema / StreakRecordRewardDBSchema -> StreakRecordDBs)
/// - Kivotos Field Survey (SeasonRecordInfoDBSchema / SeasonRecordRewardDBSchema -> SeasonRecordDBs)
/// </summary>
public class DailyRecordAttendanceService
{
    private readonly ExcelTableService _excelService;
    private readonly ParcelHandler _parcelHandler;
    private readonly ILogger<DailyRecordAttendanceService> _logger;
    private readonly object _cacheLock = new();

    private CachedTables? _tables;

    public DailyRecordAttendanceService(
        ExcelTableService excelService,
        ParcelHandler parcelHandler,
        ILogger<DailyRecordAttendanceService> logger)
    {
        _excelService = excelService;
        _parcelHandler = parcelHandler;
        _logger = logger;

        _excelService.TablesReloaded += DropCache;
    }

    public void DropCache()
    {
        lock (_cacheLock)
            _tables = null;
    }

    public async Task<(List<StreakRecordDB> Streaks, List<AttendanceSeasonRecordDB> Seasons)> SyncAndBuildAsync(
        SchaleDataContext db,
        AccountDBServer account)
    {
        var tables = GetTables();
        var now = account.GameSettings.ServerDateTime();
        var reset = DailyResetTime(now);
        var dirty = false;

        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.StreakRecords ??= [];
        account.ContentInfo.SeasonRecords ??= [];

        var streaks = new List<StreakRecordDB>();
        foreach (var info in tables.StreakInfos)
        {
            if (!IsActive(info.StartDate, info.EndDate, now))
                continue;

            var maxStep = tables.MaxStepByStreakGroup.GetValueOrDefault(info.FreeRewardGroupId, 4);
            var daySize = info.DaySize > 0 ? info.DaySize : 7;

            if (!account.ContentInfo.StreakRecords.TryGetValue(info.Id, out var progress))
            {
                progress = new StreakRecordProgress
                {
                    SeasonId = info.Id,
                    Step = 1,
                    Day = 1,
                    PeakStreakStep = 1,
                    PeakStreakDay = 1,
                    FreeRewardStep = 1,
                    FreeRewardDay = 0,
                    PurchaseRewardStep = 1,
                    PurchaseRewardDay = 0,
                    ProductId = null,
                    AbsentDay = 0,
                    LastAttendedDate = now,
                };
                account.ContentInfo.StreakRecords[info.Id] = progress;
                dirty = true;
            }
            else if (progress.LastAttendedDate == null || progress.LastAttendedDate.Value < reset)
            {
                if (progress.Step < maxStep || progress.Day < daySize)
                {
                    progress.Day++;
                    if (progress.Day > daySize)
                    {
                        if (progress.Step < maxStep)
                        {
                            progress.Step++;
                            progress.Day = 1;
                        }
                        else
                        {
                            progress.Day = daySize;
                        }
                    }

                    if (CompareStepDay(progress.Step, progress.Day, progress.PeakStreakStep, progress.PeakStreakDay) > 0)
                    {
                        progress.PeakStreakStep = progress.Step;
                        progress.PeakStreakDay = progress.Day;
                    }
                }
                progress.AbsentDay = 0;
                progress.LastAttendedDate = now;
                dirty = true;
            }

            if (progress.ProductId == -1 && tables.ProductIdByStreakRecord.TryGetValue(info.Id, out var healedProductId))
            {
                progress.ProductId = healedProductId;
                dirty = true;
            }

            streaks.Add(ToWire(progress));
        }

        var seasons = new List<AttendanceSeasonRecordDB>();
        foreach (var info in tables.SeasonInfos)
        {
            if (!IsActive(info.StartDate, info.EndDate, now))
                continue;
            if (account.Level < info.AccountLevelLimit)
                continue;

            var maxDay = tables.MaxDayBySeasonGroup.GetValueOrDefault(info.BasicRewardId, 28);

            if (!account.ContentInfo.SeasonRecords.TryGetValue(info.Id, out var progress))
            {
                progress = new SeasonRecordProgress
                {
                    SeasonRecordId = info.Id,
                    CurrentDay = 1,
                    ReceivedRewardDay = 0,
                    LastAttendedDate = now,
                };
                account.ContentInfo.SeasonRecords[info.Id] = progress;
                dirty = true;
            }
            else if (progress.LastAttendedDate == null || progress.LastAttendedDate.Value < reset)
            {
                if (progress.CurrentDay < maxDay)
                    progress.CurrentDay++;
                progress.LastAttendedDate = now;
                dirty = true;
            }

            seasons.Add(ToWire(progress));
        }

        if (dirty)
        {
            db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            await db.SaveChangesAsync();
        }

        return (streaks, seasons);
    }

    public async Task<(ParcelResultDB? ParcelResult, StreakRecordDB Record)> ClaimStreakRewardAsync(
        SchaleDataContext db,
        AccountDBServer account,
        long streakRecordId)
    {
        var tables = GetTables();
        var info = tables.StreakInfos.FirstOrDefault(x => x.Id == streakRecordId)
            ?? throw new InvalidOperationException($"Unknown StreakRecordId {streakRecordId}");

        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.StreakRecords ??= [];
        if (!account.ContentInfo.StreakRecords.TryGetValue(streakRecordId, out var progress))
        {
            progress = new StreakRecordProgress { SeasonId = streakRecordId, LastAttendedDate = account.GameSettings.ServerDateTime() };
            account.ContentInfo.StreakRecords[streakRecordId] = progress;
        }

        var parcels = new List<ParcelResult>();

        // Free track rewards up to current (Step, Day)
        foreach (var r in tables.StreakRewards.Where(x => x.GroupId == info.FreeRewardGroupId))
        {
            if (CompareStepDay(r.Step, r.StreakDay, progress.FreeRewardStep, progress.FreeRewardDay) > 0
                && CompareStepDay(r.Step, r.StreakDay, progress.Step, progress.Day) <= 0)
            {
                parcels.AddRange(r.Parcels);
            }
        }
        progress.FreeRewardStep = progress.Step;
        progress.FreeRewardDay = progress.Day;

        // Purchased track rewards if unlocked
        if (progress.ProductId is > 0)
        {
            foreach (var r in tables.StreakRewards.Where(x => x.GroupId == info.PurchaseRewardGroupId))
            {
                if (CompareStepDay(r.Step, r.StreakDay, progress.PurchaseRewardStep, progress.PurchaseRewardDay) > 0
                    && CompareStepDay(r.Step, r.StreakDay, progress.Step, progress.Day) <= 0)
                {
                    parcels.AddRange(r.Parcels);
                }
            }
            progress.PurchaseRewardStep = progress.Step;
            progress.PurchaseRewardDay = progress.Day;
        }

        ParcelResultDB? parcelResultDb = null;
        if (parcels.Count > 0)
        {
            var resolver = await _parcelHandler.BuildParcel(db, account, parcels);
            parcelResultDb = resolver.ParcelResult;
        }

        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        return (parcelResultDb, ToWire(progress));
    }

    public async Task<(ParcelResultDB? ParcelResult, StreakRecordDB Record)> RestoreStreakAttendanceAsync(
        SchaleDataContext db,
        AccountDBServer account,
        long streakRecordId)
    {
        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.StreakRecords ??= [];
        if (!account.ContentInfo.StreakRecords.TryGetValue(streakRecordId, out var progress))
        {
            progress = new StreakRecordProgress { SeasonId = streakRecordId, LastAttendedDate = account.GameSettings.ServerDateTime() };
            account.ContentInfo.StreakRecords[streakRecordId] = progress;
        }

        progress.AbsentDay = 0;
        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        return (null, ToWire(progress));
    }

    public async Task<(ParcelResultDB? ParcelResult, AttendanceSeasonRecordDB Record)> ClaimSeasonRewardAsync(
        SchaleDataContext db,
        AccountDBServer account,
        long seasonRecordId)
    {
        var tables = GetTables();
        var info = tables.SeasonInfos.FirstOrDefault(x => x.Id == seasonRecordId)
            ?? throw new InvalidOperationException($"Unknown SeasonRecordId {seasonRecordId}");

        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.SeasonRecords ??= [];
        if (!account.ContentInfo.SeasonRecords.TryGetValue(seasonRecordId, out var progress))
        {
            progress = new SeasonRecordProgress { SeasonRecordId = seasonRecordId, LastAttendedDate = account.GameSettings.ServerDateTime() };
            account.ContentInfo.SeasonRecords[seasonRecordId] = progress;
        }

        var parcels = new List<ParcelResult>();
        for (int day = progress.ReceivedRewardDay + 1; day <= progress.CurrentDay; day++)
        {
            foreach (var r in tables.SeasonRewards.Where(x =>
                (x.GroupId == info.BasicRewardId || (info.AccumulatedRewardId > 0 && x.GroupId == info.AccumulatedRewardId))
                && x.Day == day))
            {
                parcels.AddRange(r.Parcels);
            }
        }

        progress.ReceivedRewardDay = Math.Max(progress.ReceivedRewardDay, progress.CurrentDay);

        ParcelResultDB? parcelResultDb = null;
        if (parcels.Count > 0)
        {
            var resolver = await _parcelHandler.BuildParcel(db, account, parcels);
            parcelResultDb = resolver.ParcelResult;
        }

        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        return (parcelResultDb, ToWire(progress));
    }

    public async Task<(ParcelResultDB? ParcelResult, AttendanceSeasonRecordDB Record)> SupplementSeasonAttendanceAsync(
        SchaleDataContext db,
        AccountDBServer account,
        long seasonRecordId,
        int supplementDays)
    {
        var tables = GetTables();
        var info = tables.SeasonInfos.FirstOrDefault(x => x.Id == seasonRecordId)
            ?? throw new InvalidOperationException($"Unknown SeasonRecordId {seasonRecordId}");

        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.SeasonRecords ??= [];
        if (!account.ContentInfo.SeasonRecords.TryGetValue(seasonRecordId, out var progress))
        {
            progress = new SeasonRecordProgress { SeasonRecordId = seasonRecordId, LastAttendedDate = account.GameSettings.ServerDateTime() };
            account.ContentInfo.SeasonRecords[seasonRecordId] = progress;
        }

        var maxDay = tables.MaxDayBySeasonGroup.GetValueOrDefault(info.BasicRewardId, 28);
        var addDays = Math.Clamp(supplementDays, 1, Math.Max(1, maxDay - progress.CurrentDay));
        progress.CurrentDay = Math.Min(maxDay, progress.CurrentDay + addDays);

        ParcelResultDB? parcelResultDb = null;
        var totalCost = info.SupplementCost * addDays;
        if (totalCost > 0)
        {
            var consume = new List<ParcelResult> { new(ParcelType.Currency, (long)CurrencyTypes.Gem, totalCost) };
            var resolver = await _parcelHandler.BuildParcel(db, account, consume, isConsume: true);
            parcelResultDb = resolver.ParcelResult;
        }

        db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
        await db.SaveChangesAsync();

        return (parcelResultDb, ToWire(progress));
    }

    public static async Task<int> UnlockAllSpecialPassesAsync(SchaleDataContext db, AccountDBServer account)
    {
        var tables = LoadFromExcelDbStatic();
        var now = account.GameSettings.ServerDateTime();

        account.ContentInfo ??= new ContentInfoDB();
        account.ContentInfo.StreakRecords ??= [];

        int unlocked = 0;
        foreach (var info in tables.StreakInfos)
        {
            if (!tables.ProductIdByStreakRecord.TryGetValue(info.Id, out var productId) || productId <= 0)
                continue;

            if (!account.ContentInfo.StreakRecords.TryGetValue(info.Id, out var progress))
            {
                progress = new StreakRecordProgress
                {
                    SeasonId = info.Id,
                    Step = 1,
                    Day = 1,
                    PeakStreakStep = 1,
                    PeakStreakDay = 1,
                    FreeRewardStep = 1,
                    FreeRewardDay = 0,
                    PurchaseRewardStep = 1,
                    PurchaseRewardDay = 0,
                    ProductId = productId,
                    AbsentDay = 0,
                    LastAttendedDate = now,
                };
                account.ContentInfo.StreakRecords[info.Id] = progress;
            }
            else
            {
                progress.ProductId = productId;
            }
            unlocked++;
        }

        if (unlocked > 0)
        {
            db.Entry(account).Property(x => x.ContentInfo).IsModified = true;
            await db.SaveChangesAsync();
        }

        return unlocked;
    }

    public static List<PurchaseCountDB> BuildPurchasedCountList(AccountDBServer account)
    {
        var list = new List<PurchaseCountDB>();
        var records = account.ContentInfo?.StreakRecords;
        if (records == null || records.Count == 0)
            return list;

        var now = account.GameSettings.ServerDateTime();
        foreach (var progress in records.Values)
        {
            if (progress.ProductId is > 0)
            {
                list.Add(new PurchaseCountDB
                {
                    ShopCashId = progress.ProductId.Value,
                    PurchaseCount = 1,
                    ResetDate = DateTime.MinValue,
                    PurchaseDate = progress.LastAttendedDate ?? now,
                    ManualResetDate = null,
                });
            }
        }
        return list;
    }

    private static StreakRecordDB ToWire(StreakRecordProgress p) => new()
    {
        SeasonId = p.SeasonId,
        Step = p.Step,
        Day = p.Day,
        PeakStreakStep = p.PeakStreakStep,
        PeakStreakDay = p.PeakStreakDay,
        FreeRewardStep = p.FreeRewardStep,
        FreeRewardDay = p.FreeRewardDay,
        PurchaseRewardStep = p.PurchaseRewardStep,
        PurchaseRewardDay = p.PurchaseRewardDay,
        ProductId = p.ProductId is > 0 ? p.ProductId : null,
        AbsentDay = p.AbsentDay,
    };

    private static AttendanceSeasonRecordDB ToWire(SeasonRecordProgress p) => new()
    {
        SeasonRecordId = p.SeasonRecordId,
        CurrentDay = p.CurrentDay,
        ReceivedRewardDay = p.ReceivedRewardDay,
    };

    private static int CompareStepDay(int s1, int d1, int s2, int d2) =>
        s1 != s2 ? s1.CompareTo(s2) : d1.CompareTo(d2);

    private static DateTime DailyResetTime(DateTime now)
    {
        var todaysReset = now.Date.AddHours(4);
        return now < todaysReset ? todaysReset.AddDays(-1) : todaysReset;
    }

    private static bool IsActive(string? startRaw, string? endRaw, DateTime now)
    {
        if (!DateTime.TryParse(startRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return false;
        if (!DateTime.TryParse(endRaw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            return false;
        return start <= now && now < end;
    }

    private CachedTables GetTables()
    {
        lock (_cacheLock)
        {
            if (_tables != null)
                return _tables;

            _tables = LoadFromExcelDb();
            return _tables;
        }
    }

    private CachedTables LoadFromExcelDb() => LoadFromExcelDbStatic(_logger);

    private static CachedTables LoadFromExcelDbStatic(ILogger? logger = null)
    {
        var result = new CachedTables();
        var dbPath = Path.Combine(ExcelTableService.DumpedDir, "ExcelDB.db");
        if (!File.Exists(dbPath))
            return result;

        try
        {
            SqliteProvider.EnsureInitialized();
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            conn.Open();

            var key = Environment.GetEnvironmentVariable("SCHALE_EXCELDB_SQLCIPHER_KEY");
            if (string.IsNullOrWhiteSpace(key))
                key = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;
            if (!string.IsNullOrWhiteSpace(key))
            {
                using var kcmd = conn.CreateCommand();
                kcmd.CommandText = $"PRAGMA key = \"x'{key.Trim()}'\";";
                kcmd.ExecuteNonQuery();
            }

            if (TableExists(conn, "ProductStreakRecordDBSchema"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Bytes FROM [ProductStreakRecordDBSchema]";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var b = (byte[])r[0];
                    int tp = BitConverter.ToInt32(b, 0);
                    var productUniqueId = ReadLong(b, tp, 0);
                    var storeType = ReadInt(b, tp, 3);
                    var streakId = ReadLong(b, tp, 6);
                    if (streakId > 0 && productUniqueId > 0)
                    {
                        // Prefer STEAM (6) when present; otherwise keep first valid product Id for this streak record.
                        if (storeType == (int)StoreType.STEAM || !result.ProductIdByStreakRecord.ContainsKey(streakId))
                            result.ProductIdByStreakRecord[streakId] = productUniqueId;
                    }
                }
            }

            if (TableExists(conn, "StreakRecordInfoDBSchema"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Bytes FROM [StreakRecordInfoDBSchema]";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var b = (byte[])r[0];
                    int tp = BitConverter.ToInt32(b, 0);
                    result.StreakInfos.Add(new StreakInfoRow(
                        ReadLong(b, tp, 0),
                        ReadInt(b, tp, 1),
                        ReadStr(b, tp, 2),
                        ReadStr(b, tp, 3),
                        ReadLong(b, tp, 4),
                        ReadLong(b, tp, 5)));
                }
            }

            if (TableExists(conn, "StreakRecordRewardDBSchema"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Bytes FROM [StreakRecordRewardDBSchema]";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var b = (byte[])r[0];
                    int tp = BitConverter.ToInt32(b, 0);
                    var grp = ReadLong(b, tp, 0);
                    var step = ReadInt(b, tp, 1);
                    var day = ReadInt(b, tp, 2);
                    var types = ReadIntVec(b, tp, 3);
                    var ids = ReadLongVec(b, tp, 4);
                    var amounts = ReadLongVec(b, tp, 5);
                    var parcels = BuildParcels(types, ids, amounts);
                    result.StreakRewards.Add(new StreakRewardRow(grp, step, day, parcels));
                    if (!result.MaxStepByStreakGroup.TryGetValue(grp, out var cur) || step > cur)
                        result.MaxStepByStreakGroup[grp] = step;
                }
            }

            if (TableExists(conn, "SeasonRecordInfoDBSchema"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Bytes FROM [SeasonRecordInfoDBSchema]";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var b = (byte[])r[0];
                    int tp = BitConverter.ToInt32(b, 0);
                    result.SeasonInfos.Add(new SeasonInfoRow(
                        ReadLong(b, tp, 0),
                        ReadInt(b, tp, 1),
                        ReadLong(b, tp, 2),
                        ReadStr(b, tp, 4),
                        ReadStr(b, tp, 5),
                        ReadLong(b, tp, 6),
                        ReadLong(b, tp, 7),
                        ReadLong(b, tp, 8)));
                }
            }

            if (TableExists(conn, "SeasonRecordRewardDBSchema"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Bytes FROM [SeasonRecordRewardDBSchema]";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var b = (byte[])r[0];
                    int tp = BitConverter.ToInt32(b, 0);
                    var grp = ReadLong(b, tp, 0);
                    var day = ReadInt(b, tp, 1);
                    var types = ReadIntVec(b, tp, 2);
                    var ids = ReadLongVec(b, tp, 3);
                    var amounts = ReadLongVec(b, tp, 4);
                    var parcels = BuildParcels(types, ids, amounts);
                    result.SeasonRewards.Add(new SeasonRewardRow(grp, day, parcels));
                    if (!result.MaxDayBySeasonGroup.TryGetValue(grp, out var cur) || day > cur)
                        result.MaxDayBySeasonGroup[grp] = day;
                }
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to load StreakRecord/SeasonRecord tables from ExcelDB.db");
        }

        return result;
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=@n LIMIT 1";
        cmd.Parameters.AddWithValue("@n", tableName);
        return cmd.ExecuteScalar() != null;
    }

    private static List<ParcelResult> BuildParcels(int[] types, long[] ids, long[] amounts)
    {
        var count = Math.Min(types.Length, Math.Min(ids.Length, amounts.Length));
        var list = new List<ParcelResult>(count);
        for (int i = 0; i < count; i++)
        {
            if (amounts[i] > 0)
                list.Add(new ParcelResult((ParcelType)types[i], ids[i], amounts[i]));
        }
        return list;
    }

    private static int FieldOffset(byte[] buf, int tp, int slot)
    {
        int vtable = tp - BitConverter.ToInt32(buf, tp);
        int vlen = BitConverter.ToUInt16(buf, vtable);
        int offPos = 4 + slot * 2;
        if (offPos >= vlen) return 0;
        return BitConverter.ToUInt16(buf, vtable + offPos);
    }

    private static long ReadLong(byte[] buf, int tp, int slot)
    {
        int o = FieldOffset(buf, tp, slot);
        return o != 0 ? BitConverter.ToInt64(buf, tp + o) : 0;
    }

    private static int ReadInt(byte[] buf, int tp, int slot)
    {
        int o = FieldOffset(buf, tp, slot);
        return o != 0 ? BitConverter.ToInt32(buf, tp + o) : 0;
    }

    private static string ReadStr(byte[] buf, int tp, int slot)
    {
        int o = FieldOffset(buf, tp, slot);
        if (o == 0) return "";
        int p = tp + o + BitConverter.ToInt32(buf, tp + o);
        int len = BitConverter.ToInt32(buf, p);
        return Encoding.UTF8.GetString(buf, p + 4, len);
    }

    private static int[] ReadIntVec(byte[] buf, int tp, int slot)
    {
        int o = FieldOffset(buf, tp, slot);
        if (o == 0) return [];
        int p = tp + o + BitConverter.ToInt32(buf, tp + o);
        int len = BitConverter.ToInt32(buf, p);
        var arr = new int[len];
        for (int i = 0; i < len; i++)
            arr[i] = BitConverter.ToInt32(buf, p + 4 + i * 4);
        return arr;
    }

    private static long[] ReadLongVec(byte[] buf, int tp, int slot)
    {
        int o = FieldOffset(buf, tp, slot);
        if (o == 0) return [];
        int p = tp + o + BitConverter.ToInt32(buf, tp + o);
        int len = BitConverter.ToInt32(buf, p);
        var arr = new long[len];
        for (int i = 0; i < len; i++)
            arr[i] = BitConverter.ToInt64(buf, p + 4 + i * 8);
        return arr;
    }

    private sealed class CachedTables
    {
        public List<StreakInfoRow> StreakInfos { get; } = [];
        public List<StreakRewardRow> StreakRewards { get; } = [];
        public Dictionary<long, int> MaxStepByStreakGroup { get; } = [];
        public Dictionary<long, long> ProductIdByStreakRecord { get; } = [];
        public List<SeasonInfoRow> SeasonInfos { get; } = [];
        public List<SeasonRewardRow> SeasonRewards { get; } = [];
        public Dictionary<long, int> MaxDayBySeasonGroup { get; } = [];
    }

    private sealed record StreakInfoRow(long Id, int DaySize, string StartDate, string EndDate, long FreeRewardGroupId, long PurchaseRewardGroupId);
    private sealed record StreakRewardRow(long GroupId, int Step, int StreakDay, List<ParcelResult> Parcels);
    private sealed record SeasonInfoRow(long Id, int TargetGroup, long AccountLevelLimit, string StartDate, string EndDate, long BasicRewardId, long AccumulatedRewardId, long SupplementCost);
    private sealed record SeasonRewardRow(long GroupId, int Day, List<ParcelResult> Parcels);
}
