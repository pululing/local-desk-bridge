using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.MappingProfiles;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Managers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class ScenarioProtocol196Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-scenario196-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;

    public ScenarioProtocol196Tests()
    {
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public async Task ScenarioClearAndListEmit196FlatIdsSchema()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "scenario196.sqlite3");

        using var db = NewContext(dbPath);
        var account = NewAccount(db);
        var sessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" };

        var parcelHandler = new ParcelHandler(excels, Mapper);
        var scenarioManager = new ScenarioManager(excels, parcelHandler);
        var handler = new ScenarioHandler(null!, new FixedSessionService(account.ServerId), Mapper, scenarioManager);

        // 1. Clear two consecutive Vol.1 Ch.1 episodes (11010, 11020)
        var clear1 = await handler.Clear(db, new ScenarioClearRequest
        {
            SessionKey = sessionKey,
            ScenarioId = 11010
        }, new ScenarioClearResponse());

        var clear2 = await handler.Clear(db, new ScenarioClearRequest
        {
            SessionKey = sessionKey,
            ScenarioId = 11020
        }, new ScenarioClearResponse());

        Assert.Equal(11010, clear1.ScenarioHistoryId);
        Assert.Equal(11020, clear2.ScenarioHistoryId);
        Assert.NotNull(clear2.ScenarioCollectionDBs);

        // Verify exact wire JSON emitted for Scenario_Clear matches 1.96.480345 global-metadata.dat
        var clearJson = JObject.Parse(JsonConvert.SerializeObject(clear2, GatewayController.OfficialPacketJsonSettings));
        Assert.Equal(11020L, (long)clearJson["ScenarioHistoryId"]!);
        Assert.Null(clearJson["ScenarioHistoryDB"]);
        Assert.NotNull(clearJson["ScenarioCollectionDBs"]);

        // 2. Scenario_List must emit flat ScenarioHistoryIds (List<long>) without legacy ScenarioHistoryDBs
        var listResp = await handler.List(db, new ScenarioListRequest { SessionKey = sessionKey }, new ScenarioListResponse());
        Assert.NotNull(listResp.ScenarioHistoryIds);
        Assert.Contains(11010L, listResp.ScenarioHistoryIds!);
        Assert.Contains(11020L, listResp.ScenarioHistoryIds!);

        var listJson = JObject.Parse(JsonConvert.SerializeObject(listResp, GatewayController.OfficialPacketJsonSettings));
        var ids = listJson["ScenarioHistoryIds"]?.Values<long>().ToList();
        Assert.NotNull(ids);
        Assert.Contains(11010L, ids!);
        Assert.Contains(11020L, ids!);
        Assert.Null(listJson["ScenarioHistoryDBs"]);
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

    private static SchaleDataContext NewContext(string path)
    {
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        var currency = new AccountCurrencyDBServer(1);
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
        ExcelTableService.DumpedDir = _originalDumpedDir;
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class FixedSessionService(long accountId) : ISessionKeyService
    {
        public Task<SessionKey?> GenerateSession(long publisherAccountId, string? customToken = null) =>
            Task.FromResult<SessionKey?>(new SessionKey { AccountServerId = accountId, MxToken = "tok" });

        public bool ValidateRequest(RequestPacket request) => true;

        public Task<AccountDBServer> GetAuthenticatedUser(SchaleDataContext db, SessionKey? sessionKey) =>
            Task.FromResult(db.Accounts.Single(a => a.ServerId == accountId));

        public void RevokeSession(long userId) { }

        public int PurgeExpiredSessions(TimeSpan maxInactivity) => 0;
    }
}
