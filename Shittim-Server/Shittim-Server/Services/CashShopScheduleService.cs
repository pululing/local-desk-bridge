using System.Buffers.Binary;
using System.Text.Json;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;
using Serilog;

namespace Shittim_Server.Services;

// Client cash-shop shelves are driven entirely by the client's local encrypted ExcelDB.db (ShopCashDBSchema):
// UICashShop.IsExcelAvailable (1.96.480345 VA 0x18263D2C0) checks ViewFlag, StoreType (STEAM or FreeProduct),
// AccountBillingInfo.IsExpired (VA 0x1816BAD80: ProductSaleType == SaleDay requires a server LimitedFlashSaleDB;
// Limited checks SalePeriodTo), IsStartDash (newbie window), and SalePeriodFrom <= now.
// Rewriting only those fields via RealignedRowReader preserves every 1.96-drifted slot (30 slots vs 25 compiled)
// and restores cleanly from the server's pristine ExcelDB.db dump when disabled.
public static class CashShopScheduleService
{
    private const string SchemaTable = "ShopCashDBSchema";
    private const string ForcedOpen = "2020-01-01 00:00:00";
    private const string ForcedClose = "2099-12-31 23:59:59";

    // Cash-shop package/shelf ProductCategory IDs mapped in 1.96 ShopCashTabGroupDBSchema.
    // Excludes Gem(1) (17 active tiers are already open; 7 ViewFlag=false rows 81100..81106 are retired pre-2023 duplicates),
    // BattlePass(6), GooglePoint(7), DailyRecord(8), and StreakRecord(9).
    private static readonly HashSet<int> ShelvableCategoryIds =
    [
        2,  // Monthly (Monthly / Half-Monthly / Weekly AP packs)
        3,  // Package (Special Support & historical packages)
        5,  // TimeLimit (Special Sale / Anniversary / 3-star select & guaranteed / growth packs)
        10, // PackagePickup (Special Eleph Pickup packs)
        11, // PackageDaily (Daily Free Package)
        12, // PackageWeekly (Weekly packages)
        13, // PackageMonthly (Monthly craft packages)
        14, // GemLimited (Limited Pyroxene packages if present)
        20, // SpecialSupport (Newbie / Comeback / PC-exclusive / Recruit Support packages)
    ];

    private static string StatePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "cash_shop_schedule.json");

    private sealed class ScheduleState
    {
        public bool shelveAll { get; set; } = true;
    }

    public static bool ShelveAll { get; private set; } = true;
    public static bool Configured { get; private set; }
    public static int LastShelvedCount { get; private set; }

    public static HashSet<long> GetShelvablePackageIds(ExcelTableService excel)
    {
        var storeByProductId = BuildStoreMap(excel);
        var validLocalizeKeys = BuildValidLocalizeEtcKeys(excel);
        var result = new HashSet<long>();

        foreach (var row in excel.GetTable<ShopCashExcelT>())
        {
            if (IsShelvablePackage(row, storeByProductId, validLocalizeKeys))
                result.Add(row.Id);
        }

        return result;
    }

    internal static bool IsShelvablePackage(
        ShopCashExcelT row,
        IReadOnlyDictionary<long, StoreType> storeByProductId,
        IReadOnlySet<uint> validLocalizeKeys)
    {
        if (!storeByProductId.TryGetValue(row.CashProductId, out var store))
            return false;

        if (store is not (StoreType.STEAM or StoreType.FreeProduct))
            return false;

        if (!ShelvableCategoryIds.Contains((int)row.CategoryType))
            return false;

        if (string.IsNullOrWhiteSpace(row.IconPath))
            return false;

        if (!validLocalizeKeys.Contains(row.LocalizeEtcId))
            return false;

        return true;
    }

    public static void Load()
    {
        try
        {
            var path = Path.GetFullPath(StatePath);
            if (!File.Exists(path))
                return;

            var state = JsonSerializer.Deserialize<ScheduleState>(File.ReadAllText(path));
            if (state == null)
                return;

            ShelveAll = state.shelveAll;
            Configured = true;
            Log.Information("Cash shop shelf override loaded: ShelveAll={ShelveAll}", ShelveAll);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not read {Path}; cash shop shelf stays at default", StatePath);
        }
    }

    public static int Set(bool shelveAll, ExcelTableService excel)
    {
        var previous = ShelveAll;
        ShelveAll = shelveAll;

        int written;
        try
        {
            written = Apply(excel);
        }
        catch
        {
            ShelveAll = previous;
            throw;
        }

        var state = new ScheduleState { shelveAll = ShelveAll };
        File.WriteAllText(Path.GetFullPath(StatePath), JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        Configured = true;
        return written;
    }

    public static int Apply(ExcelTableService excel, string? dbPathOverride = null, bool syncCatalog = true, bool? shelveAllOverride = null)
    {
        var effectiveShelveAll = shelveAllOverride ?? ShelveAll;
        var pristineList = excel.GetTable<ShopCashExcelT>();
        if (pristineList.Count == 0)
            throw new InvalidOperationException("ShopCashExcel loaded empty on the server side, so cash shop rows cannot be updated");

        var pristine = pristineList
            .GroupBy(b => b.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var dbPath = string.IsNullOrWhiteSpace(dbPathOverride)
            ? RecruitScheduleService.GetExcelDbPath()
            : dbPathOverride;
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            throw new FileNotFoundException("The installed client's ExcelDB.db was not found, so cash shop packages cannot be shelved", dbPath);

        var shelvableIds = GetShelvablePackageIds(excel);
        var pristineRawById = !effectiveShelveAll ? LoadPristineRawRowsById(dbPath) : null;

        SqliteProvider.EnsureInitialized();

        var written = 0;
        var unmatched = 0;

        lock (ExcelTableService.loadLock)
        {
            TableEncryptionService.UseEncryption = false;

            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWrite
            }.ToString());
            conn.Open();
            RecruitScheduleService.ApplyKey(conn);

            var rawRows = new List<(long RowId, byte[] Bytes)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT rowid, Bytes FROM [{SchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    rawRows.Add((reader.GetInt64(0), (byte[])reader[1]));
            }

            if (rawRows.Count == 0)
                return 0;

            var props = typeof(ShopCashExcelT).GetProperties();
            var slots = RecruitScheduleService.SelectSlotsForRows(typeof(ShopCashExcelT), "ShopCashExcel", props, rawRows);

            int SlotOf(string name)
            {
                var idx = Array.FindIndex(props, p => p.Name == name);
                return idx >= 0 ? slots[idx] : -1;
            }

            var fromSlot = SlotOf(nameof(ShopCashExcelT.SalePeriodFrom));
            var toSlot = SlotOf(nameof(ShopCashExcelT.SalePeriodTo));
            var viewFlagSlot = SlotOf(nameof(ShopCashExcelT.ViewFlag));
            var targetGroupSlot = SlotOf(nameof(ShopCashExcelT.TargetGroup));
            var saleTypeSlot = SlotOf(nameof(ShopCashExcelT.ProductSaleType));
            var saleDaySlot = SlotOf(nameof(ShopCashExcelT.ProductSaleDay));
            var isStartDashSlot = SlotOf(nameof(ShopCashExcelT.IsStartDash));
            var accountLevelLimitSlot = SlotOf(nameof(ShopCashExcelT.AccountLevelLimit));
            var accountLevelHideSlot = SlotOf(nameof(ShopCashExcelT.AccountLevelHide));
            var clearMissionLimitSlot = SlotOf(nameof(ShopCashExcelT.ClearMissionLimit));
            var clearMissionHideSlot = SlotOf(nameof(ShopCashExcelT.ClearMissionHide));
            var saleMsSlot = ClientExcelSchema.ClientSlotIndex("ShopCashExcel", "ProductSaleMilliSeconds");

            using (var tx = conn.BeginTransaction())
            {
                foreach (var (rowId, rawBytes) in rawRows)
                {
                    var rec = (ShopCashExcelT)RealignedRowReader.Read(rawBytes, typeof(ShopCashExcelT), slots);

                    if (!effectiveShelveAll)
                    {
                        byte[]? restoredBytes = null;
                        if (pristineRawById != null && pristineRawById.TryGetValue(rec.Id, out var origBlob))
                        {
                            if (!rawBytes.AsSpan().SequenceEqual(origBlob))
                                restoredBytes = origBlob;
                        }
                        else if (pristine.TryGetValue(rec.Id, out var original))
                        {
                            var b = rawBytes;
                            var dirty = false;
                            dirty |= TryPatchString(ref b, fromSlot, rec.SalePeriodFrom ?? "", original.SalePeriodFrom ?? "");
                            dirty |= TryPatchString(ref b, toSlot, rec.SalePeriodTo ?? "", original.SalePeriodTo ?? "");
                            dirty |= TryPatchBool(ref b, viewFlagSlot, rec.ViewFlag, original.ViewFlag, insertIfMissing: original.ViewFlag);
                            dirty |= TryPatchInt32(ref b, targetGroupSlot, (int)rec.TargetGroup, (int)original.TargetGroup, insertIfMissing: original.TargetGroup != 0);
                            dirty |= TryPatchInt32(ref b, saleTypeSlot, (int)rec.ProductSaleType, (int)original.ProductSaleType, insertIfMissing: original.ProductSaleType != 0);
                            dirty |= TryPatchInt64(ref b, saleDaySlot, rec.ProductSaleDay, original.ProductSaleDay, insertIfMissing: original.ProductSaleDay != 0);
                            dirty |= TryPatchBool(ref b, isStartDashSlot, rec.IsStartDash, original.IsStartDash, insertIfMissing: original.IsStartDash);
                            dirty |= TryPatchInt64(ref b, accountLevelLimitSlot, rec.AccountLevelLimit, original.AccountLevelLimit, insertIfMissing: original.AccountLevelLimit != 0);
                            dirty |= TryPatchBool(ref b, accountLevelHideSlot, rec.AccountLevelHide, original.AccountLevelHide, insertIfMissing: original.AccountLevelHide);
                            dirty |= TryPatchInt64(ref b, clearMissionLimitSlot, rec.ClearMissionLimit, original.ClearMissionLimit, insertIfMissing: original.ClearMissionLimit != 0);
                            dirty |= TryPatchBool(ref b, clearMissionHideSlot, rec.ClearMissionHide, original.ClearMissionHide, insertIfMissing: original.ClearMissionHide);
                            if (dirty)
                                restoredBytes = b;
                        }
                        else
                        {
                            unmatched++;
                            continue;
                        }

                        if (restoredBytes == null)
                            continue;

                        using var updRestore = conn.CreateCommand();
                        updRestore.Transaction = tx;
                        updRestore.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                        updRestore.Parameters.Add("@b", SqliteType.Blob).Value = restoredBytes;
                        updRestore.Parameters.Add("@r", SqliteType.Integer).Value = rowId;
                        updRestore.ExecuteNonQuery();
                        written++;
                        continue;
                    }

                    if (!shelvableIds.Contains(rec.Id))
                        continue;

                    var bytes = rawBytes;
                    var changed = false;

                    changed |= TryPatchString(ref bytes, fromSlot, rec.SalePeriodFrom ?? "", ForcedOpen);
                    changed |= TryPatchString(ref bytes, toSlot, rec.SalePeriodTo ?? "", ForcedClose);
                    changed |= TryPatchBool(ref bytes, viewFlagSlot, rec.ViewFlag, true, insertIfMissing: true);
                    changed |= TryPatchInt32(ref bytes, targetGroupSlot, (int)rec.TargetGroup, (int)TargetGroup.Normal, insertIfMissing: true);
                    changed |= TryPatchInt32(ref bytes, saleTypeSlot, (int)rec.ProductSaleType, (int)ProductSaleType.Limited, insertIfMissing: false);
                    changed |= TryPatchInt64(ref bytes, saleDaySlot, rec.ProductSaleDay, 0, insertIfMissing: false);
                    if (saleMsSlot >= 0)
                    {
                        var currentSaleMs = ReadInt64Slot(bytes, saleMsSlot);
                        changed |= TryPatchInt64(ref bytes, saleMsSlot, currentSaleMs, 0, insertIfMissing: false);
                    }
                    changed |= TryPatchBool(ref bytes, isStartDashSlot, rec.IsStartDash, false, insertIfMissing: false);
                    changed |= TryPatchInt64(ref bytes, accountLevelLimitSlot, rec.AccountLevelLimit, 0, insertIfMissing: false);
                    changed |= TryPatchBool(ref bytes, accountLevelHideSlot, rec.AccountLevelHide, false, insertIfMissing: false);
                    changed |= TryPatchInt64(ref bytes, clearMissionLimitSlot, rec.ClearMissionLimit, 0, insertIfMissing: false);
                    changed |= TryPatchBool(ref bytes, clearMissionHideSlot, rec.ClearMissionHide, false, insertIfMissing: false);

                    if (!changed)
                        continue;

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = bytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = rowId;
                    upd.ExecuteNonQuery();
                    written++;
                }

                tx.Commit();
            }
        }

        if (syncCatalog)
        {
            var install = ModCatalogService.InstallCatalogPath();
            if (install != null)
                ModCatalogService.SyncTableCatalog(install);
        }

        if (!shelveAllOverride.HasValue)
            LastShelvedCount = effectiveShelveAll ? shelvableIds.Count : 0;

        if (unmatched > 0)
            Log.Warning("Cash shop shelf: {Count} client row(s) had no counterpart in the server dump and were left alone", unmatched);

        Log.Information(
            "Cash shop shelf: {Written} row(s) rewritten (ShelveAll={ShelveAll}, Eligible={Eligible})",
            written, effectiveShelveAll, shelvableIds.Count);
        return written;
    }

    private static Dictionary<long, byte[]>? LoadPristineRawRowsById(string targetDbPath)
    {
        try
        {
            var dumpDbPath = Path.Combine(ExcelTableService.DumpedDir, "ExcelDB.db");
            if (!File.Exists(dumpDbPath))
                return null;

            if (string.Equals(Path.GetFullPath(dumpDbPath), Path.GetFullPath(targetDbPath), StringComparison.OrdinalIgnoreCase))
                return null;

            SqliteProvider.EnsureInitialized();
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dumpDbPath,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());
            conn.Open();
            RecruitScheduleService.ApplyKey(conn);

            var rawRows = new List<(long RowId, byte[] Bytes)>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"SELECT rowid, Bytes FROM [{SchemaTable}]";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    rawRows.Add((reader.GetInt64(0), (byte[])reader[1]));
            }

            if (rawRows.Count == 0)
                return null;

            var props = typeof(ShopCashExcelT).GetProperties();
            var slots = RecruitScheduleService.SelectSlotsForRows(typeof(ShopCashExcelT), "ShopCashExcel", props, rawRows);
            var idSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopCashExcelT.Id))];

            var map = new Dictionary<long, byte[]>(rawRows.Count);
            foreach (var (_, bytes) in rawRows)
            {
                var id = ReadInt64Slot(bytes, idSlot);
                if (id != 0)
                    map[id] = bytes;
            }

            return map;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not load pristine raw ShopCashDBSchema rows from server dump; falling back to field restore");
            return null;
        }
    }

    private static Dictionary<long, StoreType> BuildStoreMap(ExcelTableService excel)
    {
        var map = new Dictionary<long, StoreType>();
        foreach (var p in excel.GetTable<ProductExcelT>())
            map.TryAdd(p.Id, p.StoreType);
        foreach (var p in excel.GetTable<ProductMonthlyExcelT>())
            map.TryAdd(p.Id, p.StoreType);
        foreach (var p in excel.GetTable<ProductBattlePassExcelT>())
            map.TryAdd(p.Id, p.StoreType);
        foreach (var p in excel.GetTable<ProductSelectExcelT>())
            map.TryAdd(p.Id, p.StoreType);
        return map;
    }

    private static HashSet<uint> BuildValidLocalizeEtcKeys(ExcelTableService excel)
    {
        var keys = new HashSet<uint>();
        foreach (var e in excel.GetTable<LocalizeEtcExcelT>())
        {
            if (!string.IsNullOrWhiteSpace(e.NameTw)
                || !string.IsNullOrWhiteSpace(e.NameEn)
                || !string.IsNullOrWhiteSpace(e.NameJp)
                || !string.IsNullOrWhiteSpace(e.NameKr))
            {
                keys.Add(e.Key);
            }
        }
        return keys;
    }

    private static bool TryPatchString(ref byte[] bytes, int slot, string current, string wanted)
    {
        if (slot < 0 || current == wanted)
            return false;

        var next = RealignedRowReader.WithString(bytes, slot, wanted);
        if (next == null)
            return false;

        bytes = next;
        return true;
    }

    private static bool TryPatchBool(ref byte[] bytes, int slot, bool current, bool wanted, bool insertIfMissing)
    {
        if (slot < 0 || current == wanted)
            return false;

        var next = RealignedRowReader.WithBool(bytes, slot, wanted, insertIfMissing);
        if (next == null || ReferenceEquals(next, bytes))
            return false;

        bytes = next;
        return true;
    }

    private static bool TryPatchInt32(ref byte[] bytes, int slot, int current, int wanted, bool insertIfMissing)
    {
        if (slot < 0 || current == wanted)
            return false;

        var next = RealignedRowReader.WithInt32(bytes, slot, wanted, insertIfMissing);
        if (next == null || ReferenceEquals(next, bytes))
            return false;

        bytes = next;
        return true;
    }

    private static bool TryPatchInt64(ref byte[] bytes, int slot, long current, long wanted, bool insertIfMissing)
    {
        if (slot < 0 || current == wanted)
            return false;

        var next = RealignedRowReader.WithInt64(bytes, slot, wanted, insertIfMissing);
        if (next == null || ReferenceEquals(next, bytes))
            return false;

        bytes = next;
        return true;
    }

    internal static long ReadInt64Slot(byte[] row, int slot)
    {
        if (slot < 0 || row.Length < 8)
            return 0;

        var table = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(0));
        if (table < 0 || table + 4 > row.Length)
            return 0;

        var vtable = table - BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(table));
        if (vtable < 0 || vtable + 4 > row.Length)
            return 0;

        var vtableBytes = BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(vtable));
        var slotPos = 4 + slot * 2;
        if (slotPos + 2 > vtableBytes)
            return 0;

        var fieldOffset = BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(vtable + slotPos));
        if (fieldOffset == 0)
            return 0;

        var fieldPos = table + fieldOffset;
        if (fieldPos < 0 || fieldPos + 8 > row.Length)
            return 0;

        return BinaryPrimitives.ReadInt64LittleEndian(row.AsSpan(fieldPos));
    }
}
