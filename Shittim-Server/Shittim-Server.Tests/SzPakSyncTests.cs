using System.Text;
using System.Text.Json;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

public class SzPakSyncTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"shittim-szpak-{Guid.NewGuid():N}");
    private readonly string _installCatalog;
    private readonly string _excelDb;
    private readonly string _tableCatalog;
    private readonly string _szPak;

    public SzPakSyncTests()
    {
        var dataDir = Path.Combine(_root, "BlueArchive_Data");
        var resDir = Path.Combine(dataDir, "StreamingAssets", "PUB", "Resource");
        var preloadDir = Path.Combine(resDir, "Preload", "TableBundles");
        var catTableDir = Path.Combine(resDir, "Catalog", "TableBundles");
        var catWinDir = Path.Combine(resDir, "Catalog", "Windows");
        var localesDir = Path.Combine(dataDir, "Plugins", "x86_64", "ToyWebView", "locales");

        Directory.CreateDirectory(preloadDir);
        Directory.CreateDirectory(catTableDir);
        Directory.CreateDirectory(catWinDir);
        Directory.CreateDirectory(localesDir);

        _installCatalog = Path.Combine(catWinDir, "catalog_Windows.bytes");
        _excelDb = Path.Combine(preloadDir, "ExcelDB.db");
        _tableCatalog = Path.Combine(catTableDir, "TableCatalog.bytes");
        _szPak = Path.Combine(localesDir, "sz.pak");

        File.WriteAllBytes(_installCatalog, [1, 2, 3, 4]);
        File.WriteAllBytes(_excelDb, Encoding.ASCII.GetBytes("patched-excel-db-payload"));

        // Build minimal TableCatalog.bytes carrying the MemoryPack anchor for ExcelDB.db + stale CRC32
        var name = Encoding.UTF8.GetBytes("ExcelDB.db");
        var catBlob = new byte[9 + name.Length + 8];
        catBlob[0] = 4;
        BitConverter.GetBytes(~name.Length).CopyTo(catBlob, 1);
        BitConverter.GetBytes(name.Length).CopyTo(catBlob, 5);
        name.CopyTo(catBlob, 9);
        BitConverter.GetBytes(0x11223344u).CopyTo(catBlob, 9 + name.Length);
        File.WriteAllBytes(_tableCatalog, catBlob);

        var initialManifest = new Dictionary<string, ModCatalogService.SzPakEntry>
        {
            ["/Preload/TableBundles/ExcelDB.db"] = new() { Length = 10, Crc32 = 0x11223344u },
            ["/Catalog/TableBundles/TableCatalog.bytes"] = new() { Length = catBlob.Length, Crc32 = 0x55667788u },
            ["/GameData/Windows/untouched.bundle"] = new() { Length = 999, Crc32 = 0xAABBCCDDu }
        };
        var enc = ModCatalogService.XorSzPak(JsonSerializer.SerializeToUtf8Bytes(initialManifest));
        File.WriteAllBytes(_szPak, enc);
    }

    [Fact]
    public void SyncTableCatalogUpdatesBothTableCatalogAndSzPakAndPreservesAsciiRoundTrip()
    {
        var originalEnc = File.ReadAllBytes(_szPak);

        ModCatalogService.SyncTableCatalog(_installCatalog);

        // 1. Premods backup preserved original sz.pak
        Assert.True(File.Exists(_szPak + ".premods"));
        Assert.Equal(originalEnc, File.ReadAllBytes(_szPak + ".premods"));

        // 2. Re-encrypted sz.pak must stay pure 7-bit ASCII so client's File.ReadAllText round-trips identically
        var syncedEnc = File.ReadAllBytes(_szPak);
        Assert.All(syncedEnc, b => Assert.True(b < 0x80, $"Byte 0x{b:X2} >= 0x80 would corrupt UTF-8 ReadAllText"));

        var viaReadAllText = Encoding.UTF8.GetBytes(File.ReadAllText(_szPak));
        Assert.Equal(syncedEnc, viaReadAllText);

        var decoded = JsonSerializer.Deserialize<Dictionary<string, ModCatalogService.SzPakEntry>>(
            ModCatalogService.XorSzPak(viaReadAllText));
        Assert.NotNull(decoded);

        var excelBytes = File.ReadAllBytes(_excelDb);
        var catBytes = File.ReadAllBytes(_tableCatalog);
        var expectedExcelCrc = ComputeCrc32(excelBytes);
        var expectedCatCrc = ComputeCrc32(catBytes);

        // 3. TableCatalog.bytes and sz.pak both carry exact updated length & CRC32
        Assert.Equal(excelBytes.Length, decoded["/Preload/TableBundles/ExcelDB.db"].Length);
        Assert.Equal(expectedExcelCrc, decoded["/Preload/TableBundles/ExcelDB.db"].Crc32);
        Assert.Equal(catBytes.Length, decoded["/Catalog/TableBundles/TableCatalog.bytes"].Length);
        Assert.Equal(expectedCatCrc, decoded["/Catalog/TableBundles/TableCatalog.bytes"].Crc32);
        Assert.Equal(999, decoded["/GameData/Windows/untouched.bundle"].Length);
        Assert.Equal(0xAABBCCDDu, decoded["/GameData/Windows/untouched.bundle"].Crc32);

        // 4. Second call is idempotent (0 entries updated)
        var secondUpdates = ModCatalogService.SyncSzPak(_installCatalog, new Dictionary<string, (long, uint)>
        {
            ["/Preload/TableBundles/ExcelDB.db"] = (excelBytes.Length, expectedExcelCrc),
            ["/Catalog/TableBundles/TableCatalog.bytes"] = (catBytes.Length, expectedCatCrc)
        });
        Assert.Equal(0, secondUpdates);
    }

    private static uint ComputeCrc32(byte[] data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (int k = 0; k < 8; k++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
