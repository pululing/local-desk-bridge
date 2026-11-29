using AutoMapper;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class TrainerAndBillingTests : IDisposable
{
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-trainer-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;
    private readonly string _recruitStateFile = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "recruit_schedule.json"));
    private readonly string? _savedRecruitState;

    public TrainerAndBillingTests()
    {
        Directory.CreateDirectory(_dir);
        if (File.Exists(_recruitStateFile))
            _savedRecruitState = File.ReadAllText(_recruitStateFile);
    }

    [Fact]
    public async Task InfiniteApPreventsConsumptionAndOverflowMailSpam()
    {
        try
        {
            TrainerStateService.Update(infiniteAp: true, unlimitedShop: false, unlimitedCashShop: true, persist: false);

            using var db = NewContext();
            var account = NewAccount(db, actionPoint: 999);
            var handler = new ParcelHandler(LoadRealExcels(), Mapper);

            await handler.BuildParcel(db, account, new ParcelResult(ParcelType.Currency, (long)CurrencyTypes.ActionPoint, 120), isConsume: true);
            Assert.Equal(999, db.Currencies.Single().CurrencyDict[CurrencyTypes.ActionPoint]);

            await handler.BuildParcel(db, account, new ParcelResult(ParcelType.Currency, (long)CurrencyTypes.ActionPoint, 500), isConsume: false);
            Assert.Equal(1499, db.Currencies.Single().CurrencyDict[CurrencyTypes.ActionPoint]);
            Assert.Empty(db.Mails);
        }
        finally
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: false, unlimitedCashShop: true, persist: false);
        }
    }

    [Fact]
    public async Task UnlimitedShopBypassesPurchaseCountLimit()
    {
        try
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: true, unlimitedCashShop: true, persist: false);

            using var db = NewContext();
            var account = NewAccount(db, actionPoint: 100);
            var shop = new ShopExcelT
            {
                Id = 999,
                PurchaseCountLimit = 3,
                PurchaseCountResetType = PurchaseCountResetType.Day,
                CategoryType = ShopCategoryType.General
            };

            var history = await ShopManager.EnsurePurchasable(db, account, shop.Id, shop, 3);
            history.PurchaseCount += 3;
            await db.SaveChangesAsync();

            // Would throw ShopExceedPurchaseCountLimit when UnlimitedShop is false; must pass when true.
            var next = await ShopManager.EnsurePurchasable(db, account, shop.Id, shop, 10);
            Assert.Equal(3, next.PurchaseCount);
        }
        finally
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: false, unlimitedCashShop: true, persist: false);
        }
    }

    [Fact]
    public void RecruitScheduleForcesPastBannerOpenFillsArtAndRestoresShippedDates()
    {
        var dumped = Path.Combine(_dir, "Dumped");
        var clientDb = Path.Combine(_dir, "client", "ExcelDB.db");
        Directory.CreateDirectory(dumped);
        Directory.CreateDirectory(Path.GetDirectoryName(clientDb)!);

        var shipped = new List<ShopRecruitExcelT>
        {
            new()
            {
                Id = 100101,
                CategoryType = ShopCategoryType.LimitedGacha,
                GoodsDevName = "Banner_With_Art",
                GachaBannerPath = "UI/Gacha/Banner_1001",
                SalePeriodFrom = "2024-01-01 11:00:00",
                SalePeriodTo = "2024-01-15 10:59:59",
                InfoCharacterId = [10000],
                VideoId = [],
            },
            new()
            {
                Id = 100102,
                CategoryType = ShopCategoryType.FesGacha,
                GoodsDevName = "Banner_Empty_Art",
                GachaBannerPath = "",
                SalePeriodFrom = "2024-02-01 11:00:00",
                SalePeriodTo = "2024-02-10 10:59:59",
                InfoCharacterId = [10001],
                VideoId = [],
            },
        };

        WriteRecruitDb(clientDb, shipped);
        File.Copy(clientDb, Path.Combine(dumped, "ExcelDB.db"));

        ExcelTableService.DumpedDir = dumped;
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", Key);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", clientDb);

        var excel = new ExcelTableService();
        RecruitScheduleService.Set([100102L], excel);

        var afterEnable = ReadRecruitBack(clientDb);
        var b1 = afterEnable.Single(x => x.Id == 100101);
        var b2 = afterEnable.Single(x => x.Id == 100102);

        Assert.Equal("2024-01-01 11:00:00", b1.SalePeriodFrom);
        Assert.Equal("2024-01-15 10:59:59", b1.SalePeriodTo);
        Assert.Equal("2020-01-01 00:00:00", b2.SalePeriodFrom);
        Assert.Equal("2099-12-31 23:59:59", b2.SalePeriodTo);
        Assert.Equal("UI/Gacha/Banner_1001", b2.GachaBannerPath);

        // Second apply must be a no-op (0 rows rewritten).
        Assert.Equal(0, RecruitScheduleService.Apply(excel));

        // Disabling restores shipped dates.
        RecruitScheduleService.Set([], excel);
        var afterRestore = ReadRecruitBack(clientDb).Single(x => x.Id == 100102);
        Assert.Equal("2024-02-01 11:00:00", afterRestore.SalePeriodFrom);
        Assert.Equal("2024-02-10 10:59:59", afterRestore.SalePeriodTo);
    }

    [Fact]
    public async Task BillingPaymentToyBypassPatchAppliesAndRevertsBitForBit()
    {
        var fakeGa = Path.Combine(_dir, "GameAssembly.dll");
        var anchor = Convert.FromHexString("C605A5233A0D014D85F60F842D010000");
        var orig = Convert.FromHexString("458B6610");
        var patched = Convert.FromHexString("4531E490");

        var data = new byte[1024];
        anchor.CopyTo(data, 128);
        orig.CopyTo(data, 128 + anchor.Length);
        File.WriteAllBytes(fakeGa, data);

        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GAMEASSEMBLY_PATH", fakeGa);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_STEAM_OFFLINE", "true");
        try
        {
            var service = new ClientSteamOfflinePatchService(new NullLogger());
            await service.StartAsync(CancellationToken.None);

            var afterStart = File.ReadAllBytes(fakeGa);
            Assert.Equal(patched, afterStart.AsSpan(128 + anchor.Length, 4).ToArray());

            await service.StopAsync(CancellationToken.None);
            Assert.Equal(data, File.ReadAllBytes(fakeGa));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GAMEASSEMBLY_PATH", null);
            Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_STEAM_OFFLINE", null);
        }
    }

    private static void WriteRecruitDb(string path, List<ShopRecruitExcelT> rows)
    {
        SqliteProvider.EnsureInitialized();
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        conn.Open();
        using (var key = conn.CreateCommand()) { key.CommandText = $"PRAGMA key = \"x'{Key}'\";"; key.ExecuteNonQuery(); }
        using (var create = conn.CreateCommand()) { create.CommandText = "CREATE TABLE ShopRecruitDBSchema (Bytes BLOB)"; create.ExecuteNonQuery(); }
        foreach (var row in rows)
        {
            var fbb = new FlatBufferBuilder(512);
            fbb.Finish(ShopRecruitExcel.Pack(fbb, row).Value);
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO ShopRecruitDBSchema (Bytes) VALUES (@b)";
            ins.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
            ins.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
    }

    private static List<ShopRecruitExcelT> ReadRecruitBack(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        using var conn = ExcelTableService.OpenExcelDbConnection(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Bytes FROM ShopRecruitDBSchema ORDER BY rowid";
        var result = new List<ShopRecruitExcelT>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            result.Add(ShopRecruitExcel.GetRootAsShopRecruitExcel(new ByteBuffer((byte[])r[0])).UnPack());
        return result;
    }

    private static ExcelTableService LoadRealExcels()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "Shittim-Server")))
            dir = Path.GetDirectoryName(dir);

        ExcelTableService.DumpedDir = new[]
        {
            Path.Combine(dir!, "Shittim-Server", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            Path.Combine(dir!, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
        }.First(Directory.Exists);

        return new ExcelTableService();
    }

    private static SchaleDataContext NewContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"shittim-trainertest-{Guid.NewGuid():N}.sqlite3");
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db, long actionPoint)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        var currency = new AccountCurrencyDBServer(1);
        currency.CurrencyDict[CurrencyTypes.ActionPoint] = actionPoint;
        db.Accounts.Add(account);
        db.Currencies.Add(currency);
        db.SaveChanges();
        return account;
    }

    private static readonly IMapper Mapper = new ServiceCollection()
        .AddLogging()
        .AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly)
        .BuildServiceProvider()
        .GetRequiredService<IMapper>();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", null);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", null);
        ExcelTableService.DumpedDir = _originalDumpedDir;

        if (_savedRecruitState != null)
            File.WriteAllText(_recruitStateFile, _savedRecruitState);
        else if (File.Exists(_recruitStateFile))
            File.Delete(_recruitStateFile);

        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class NullLogger : ILogger<ClientSteamOfflinePatchService>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
