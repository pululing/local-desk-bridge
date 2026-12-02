using System.Buffers.Binary;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;
using Schale.MX.GameLogic.DBModel;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class CashShopShelfTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-cashshop-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;
    private readonly string? _originalSqlKeyEnv = Environment.GetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY");

    public CashShopShelfTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        ExcelTableService.DumpedDir = _originalDumpedDir;
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", _originalSqlKeyEnv);
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void RealignedRowReader_InsertsOmittedBoolAndPatchesScalarsWithFullFlatBuffersCompatibility()
    {
        TableEncryptionService.UseEncryption = false;

        var original = new ShopCashExcelT
        {
            Id = 81505,
            CashProductId = 81505,
            PackageType = PurchaseSourceType.Product,
            TargetGroup = TargetGroup.Comeback,
            LocalizeEtcId = 123456,
            IconPath = "UIs/01_Common/26_ShopContent/Goods_Icon_Package_Test",
            DisplayOrder = 10000,
            CategoryType = ProductCategory.TimeLimit,
            ProductSaleType = ProductSaleType.SaleDay,
            SalePeriodFrom = "2021-11-09 08:00:00",
            SalePeriodTo = "2021-12-07 12:00:00",
            ProductSaleDay = 28,
            IsStartDash = true,
            ViewFlag = false, // Omitted by FlatBuffers default-value elision!
        };

        var fbb = new FlatBufferBuilder(256);
        var offset = ShopCashExcel.Pack(fbb, original);
        fbb.Finish(offset.Value);
        var bytes = fbb.SizedByteArray();

        var props = typeof(ShopCashExcelT).GetProperties();
        int SlotOf(string name) => Array.FindIndex(props, p => p.Name == name);

        // Without insertIfMissing, patching omitted ViewFlag=false -> true returns null.
        Assert.Null(RealignedRowReader.WithBool(bytes, SlotOf(nameof(ShopCashExcelT.ViewFlag)), true, insertIfMissing: false));

        var patched = bytes;
        patched = RealignedRowReader.WithString(patched, SlotOf(nameof(ShopCashExcelT.SalePeriodFrom)), "2020-01-01 00:00:00")!;
        patched = RealignedRowReader.WithString(patched, SlotOf(nameof(ShopCashExcelT.SalePeriodTo)), "2099-12-31 23:59:59")!;
        patched = RealignedRowReader.WithBool(patched, SlotOf(nameof(ShopCashExcelT.ViewFlag)), true, insertIfMissing: true)!;
        patched = RealignedRowReader.WithInt32(patched, SlotOf(nameof(ShopCashExcelT.TargetGroup)), (int)TargetGroup.Normal, insertIfMissing: true)!;
        patched = RealignedRowReader.WithInt32(patched, SlotOf(nameof(ShopCashExcelT.ProductSaleType)), (int)ProductSaleType.Limited)!;
        patched = RealignedRowReader.WithInt64(patched, SlotOf(nameof(ShopCashExcelT.ProductSaleDay)), 0)!;
        patched = RealignedRowReader.WithBool(patched, SlotOf(nameof(ShopCashExcelT.IsStartDash)), false)!;

        // Verify via BOTH standard generated FlatBuffers reader (same logic as IL2CPP client) and RealignedRowReader!
        var unpacked = ShopCashExcel.GetRootAsShopCashExcel(new ByteBuffer(patched)).UnPack();
        Assert.Equal(81505, unpacked.Id);
        Assert.Equal(81505, unpacked.CashProductId);
        Assert.Equal(PurchaseSourceType.Product, unpacked.PackageType);
        Assert.Equal(123456u, unpacked.LocalizeEtcId);
        Assert.Equal("UIs/01_Common/26_ShopContent/Goods_Icon_Package_Test", unpacked.IconPath);
        Assert.Equal(10000, unpacked.DisplayOrder);
        Assert.Equal(ProductCategory.TimeLimit, unpacked.CategoryType);
        Assert.Equal("2020-01-01 00:00:00", unpacked.SalePeriodFrom);
        Assert.Equal("2099-12-31 23:59:59", unpacked.SalePeriodTo);
        Assert.True(unpacked.ViewFlag);
        Assert.Equal(TargetGroup.Normal, unpacked.TargetGroup);
        Assert.Equal(ProductSaleType.Limited, unpacked.ProductSaleType);
        Assert.Equal(0, unpacked.ProductSaleDay);
        Assert.False(unpacked.IsStartDash);

        var identitySlots = Enumerable.Range(0, props.Length).ToArray();
        var realigned = (ShopCashExcelT)RealignedRowReader.Read(patched, typeof(ShopCashExcelT), identitySlots);
        Assert.True(realigned.ViewFlag);
        Assert.Equal("2020-01-01 00:00:00", realigned.SalePeriodFrom);
        Assert.Equal("2099-12-31 23:59:59", realigned.SalePeriodTo);
        Assert.Equal(TargetGroup.Normal, realigned.TargetGroup);
        Assert.Equal(ProductSaleType.Limited, realigned.ProductSaleType);
        Assert.Equal(0, realigned.ProductSaleDay);
        Assert.False(realigned.IsStartDash);
        Assert.Equal(original.IconPath, realigned.IconPath);
    }

    [Fact]
    public void CashShopSchedule_ShelvesAllValid196PackagesIdempotentlyAndRestoresBitForBit()
    {
        var realDumped = FindRealDumpedDir();
        if (realDumped == null)
            return;

        ExcelTableService.DumpedDir = realDumped;
        EnsureSqlKeyForRealDump();

        var excel = new ExcelTableService();
        var shelvableIds = CashShopScheduleService.GetShelvablePackageIds(excel);

        // Verified on 1.96.480345: 257 STEAM/Free shelvable packages (Monthly=12, Package=22, TimeLimit=192,
        // PackagePickup=10, PackageDaily=1, PackageWeekly=3, PackageMonthly=2, SpecialSupport=15).
        Assert.Equal(257, shelvableIds.Count);
        Assert.Contains(81505L, shelvableIds); // Retired TimeLimit with ViewFlag=false
        Assert.Contains(81515L, shelvableIds); // Expired Package with IsStartDash=true
        Assert.Contains(81570L, shelvableIds); // TimeLimit with IsStartDash=true
        Assert.Contains(81678L, shelvableIds); // SpecialSupport with SaleDay=28
        Assert.Contains(81679L, shelvableIds); // SpecialSupport with TargetGroup=Comeback
        Assert.Contains(3081501L, shelvableIds); // PackagePickup with SaleType=SaleDay & SaleMs=1209600000
        Assert.Contains(900000L, shelvableIds); // FreeProduct Daily Free Package
        Assert.DoesNotContain(81100L, shelvableIds); // Pre-2023 duplicate retired Gem tier

        var sourceDb = Path.Combine(realDumped, "ExcelDB.db");
        var tempDb = Path.Combine(_dir, "ExcelDB.db");
        File.Copy(sourceDb, tempDb);

        var originalBlobs = ReadAllRawRows(tempDb);

        var firstWritten = CashShopScheduleService.Apply(excel, dbPathOverride: tempDb, syncCatalog: false, shelveAllOverride: true);
        Assert.True(firstWritten > 200, $"Expected >200 rows rewritten on 1.96, got {firstWritten}");

        // Second pass must be idempotent.
        var secondWritten = CashShopScheduleService.Apply(excel, dbPathOverride: tempDb, syncCatalog: false, shelveAllOverride: true);
        Assert.Equal(0, secondWritten);

        var patchedBlobs = ReadAllRawRows(tempDb);
        var props = typeof(ShopCashExcelT).GetProperties();
        var slots = RecruitScheduleService.SelectSlotsForRows(
            typeof(ShopCashExcelT),
            "ShopCashExcel",
            props,
            patchedBlobs.Select(x => (x.RowId, x.Bytes)).ToList());
        var saleMsSlot = ClientExcelSchema.ClientSlotIndex("ShopCashExcel", "ProductSaleMilliSeconds");

        var byId = new Dictionary<long, (byte[] Bytes, ShopCashExcelT Rec)>();
        foreach (var (_, bytes) in patchedBlobs)
        {
            var rec = (ShopCashExcelT)RealignedRowReader.Read(bytes, typeof(ShopCashExcelT), slots);
            byId[rec.Id] = (bytes, rec);
        }

        foreach (var id in shelvableIds)
        {
            Assert.True(byId.TryGetValue(id, out var entry), $"Missing shelved row {id}");
            var (bytes, rec) = entry;
            Assert.Equal("2020-01-01 00:00:00", rec.SalePeriodFrom);
            Assert.Equal("2099-12-31 23:59:59", rec.SalePeriodTo);
            Assert.True(rec.ViewFlag, $"Row {id} must have ViewFlag=true");
            Assert.Equal(TargetGroup.Normal, rec.TargetGroup);
            Assert.Equal(ProductSaleType.Limited, rec.ProductSaleType);
            Assert.Equal(0, rec.ProductSaleDay);
            Assert.False(rec.IsStartDash);
            Assert.False(string.IsNullOrWhiteSpace(rec.IconPath));
            if (saleMsSlot >= 0)
                Assert.Equal(0, CashShopScheduleService.ReadInt64Slot(bytes, saleMsSlot));
        }

        // Non-shelvable rows (e.g. BattlePass, GooglePoint, retired duplicate Gem, blank-icon dummies) stay untouched.
        foreach (var orig in originalBlobs)
        {
            var origRec = (ShopCashExcelT)RealignedRowReader.Read(orig.Bytes, typeof(ShopCashExcelT), slots);
            if (!shelvableIds.Contains(origRec.Id))
            {
                var after = patchedBlobs.Single(x => x.RowId == orig.RowId).Bytes;
                Assert.True(orig.Bytes.AsSpan().SequenceEqual(after), $"Non-shelvable row {origRec.Id} was unexpectedly modified");
            }
        }

        // Restoring with shelveAllOverride=false returns every row bit-for-bit identical to the original dump.
        var restoredWritten = CashShopScheduleService.Apply(excel, dbPathOverride: tempDb, syncCatalog: false, shelveAllOverride: false);
        Assert.Equal(firstWritten, restoredWritten);

        var afterRestore = ReadAllRawRows(tempDb);
        for (var i = 0; i < originalBlobs.Count; i++)
        {
            Assert.Equal(originalBlobs[i].RowId, afterRestore[i].RowId);
            Assert.True(originalBlobs[i].Bytes.AsSpan().SequenceEqual(afterRestore[i].Bytes),
                $"Row {originalBlobs[i].RowId} did not restore bit-for-bit");
        }
    }

    [Fact]
    public void BillingHandler_ResolvesAllShelved196PackagesAndAutoSelectionGroups()
    {
        var realDumped = FindRealDumpedDir();
        if (realDumped == null)
            return;

        ExcelTableService.DumpedDir = realDumped;
        EnsureSqlKeyForRealDump();

        var excel = new ExcelTableService();
        var shelvableIds = CashShopScheduleService.GetShelvablePackageIds(excel);

        foreach (var id in shelvableIds)
        {
            var resolved = BillingHandler.ResolveCashShopProduct(excel, id);
            Assert.True(resolved.HasValue, $"ShopCashId {id} failed to resolve");
            Assert.True(resolved.Value.Parcels.Count > 0, $"ShopCashId {id} resolved with zero parcels");
        }

        // Verify 1.96 auto-select packages (81700 Favorite Gift Select group 1002, 81711 Eleph Select group 1004).
        var autoGroups = excel.GetTable<ProductAutoSelectionGroupExcelT>();
        var sample1002 = autoGroups.First(x => x.ProductAutoSelectionGroupId == 1002);
        var sample1004 = autoGroups.First(x => x.ProductAutoSelectionGroupId == 1004);

        var resolved81700 = BillingHandler.ResolveCashShopProduct(
            excel,
            81700,
            selectionDBs: [new ShopCashProductSelectionDB { SlotGroupId = 1002, SelectionId = sample1002.CharacterId }]);
        Assert.True(resolved81700.HasValue);
        Assert.True(resolved81700.Value.Parcels.Count > 2, "81700 should include fixed currencies plus auto-selected character gifts");

        var resolved81711 = BillingHandler.ResolveCashShopProduct(
            excel,
            81711,
            selectionDBs: [new ShopCashProductSelectionDB { SlotGroupId = 1004, SelectionId = sample1004.CharacterId }]);
        Assert.True(resolved81711.HasValue);
        Assert.True(resolved81711.Value.Parcels.Count > 1, "81711 should include fixed ticket plus auto-selected character eleph");
    }

    private static string? FindRealDumpedDir()
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++)
        {
            string[] candidates =
            [
                Path.Combine(dir, "server_standalone", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            ];
            var hit = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "ExcelDB.db")));
            if (hit != null)
                return hit;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }

    private static void EnsureSqlKeyForRealDump()
    {
        // Load default Config.Instance key (which matches 1.96 ExcelDB.db) and clear any leftover env override.
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", null);
        _ = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;
    }

    private static List<(long RowId, byte[] Bytes)> ReadAllRawRows(string dbPath)
    {
        SqliteProvider.EnsureInitialized();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        conn.Open();
        RecruitScheduleService.ApplyKey(conn);

        var rows = new List<(long RowId, byte[] Bytes)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT rowid, Bytes FROM [ShopCashDBSchema] ORDER BY rowid";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            rows.Add((reader.GetInt64(0), (byte[])reader[1]));
        return rows;
    }
}
