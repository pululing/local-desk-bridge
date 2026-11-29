using Microsoft.Extensions.Logging;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

// The reachability gate is the one site that decides whether the client gets as far as the title screen at all, so it is worth a test of its own even though the other six sites share the apply/revert path with it.
[Collection("steam-offline-patch")]
public class SteamOfflinePatchTests : IDisposable
{
    private const int Site = 0x400;

    private static readonly byte[] Precheck = Bytes("48 8B 15 E1 01 E1 0B 48 8B 0D AA 83 E5 0B E8 C5 88 C4 01 48 89 C7 31 C9 E8 8B 8A 10 09 85 C0 74 3D");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-steam-{Guid.NewGuid():N}");
    private readonly string _path;

    public SteamOfflinePatchTests()
    {
        Directory.CreateDirectory(_dir);

        var data = new byte[4096];
        Precheck.CopyTo(data, Site);

        _path = Path.Combine(_dir, "GameAssembly.dll");
        File.WriteAllBytes(_path, data);

        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GAMEASSEMBLY_PATH", _path);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_STEAM_OFFLINE", "true");
    }

    [Fact]
    public async Task TheTitleScreenReachabilityGateIsNoppedOut()
    {
        await new ClientSteamOfflinePatchService(new NullLogger()).StartAsync(CancellationToken.None);

        var data = File.ReadAllBytes(_path);
        Assert.Equal(new byte[] { 0x90, 0x90 }, data.AsSpan(Site + Precheck.Length - 2, 2).ToArray());
    }

    [Fact]
    public async Task TurningTheOfflinePatchOffPutsTheGateBack()
    {
        var before = File.ReadAllBytes(_path);

        var service = new ClientSteamOfflinePatchService(new NullLogger());
        await service.StartAsync(CancellationToken.None);
        Assert.NotEqual(before, File.ReadAllBytes(_path));

        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_STEAM_OFFLINE", "false");
        await new ClientSteamOfflinePatchService(new NullLogger()).StartAsync(CancellationToken.None);

        Assert.Equal(before, File.ReadAllBytes(_path));
    }

    [Fact]
    public async Task ShopEligmaPatchesApplyAndRevertBitForBit()
    {
        var sites = new (int Offset, byte[] Anchor, byte[] Orig, byte[] Patched)[]
        {
            (0x100, Bytes("00 00 00 48 89 F9 45 31 C0 E8 3D BC 23 09 48 89 46 48 49 89 FF 40 84 ED"), Bytes("75 5A"), Bytes("EB 5A")),
            (0x200, Bytes("00 00 48 89 85 20 01 00 00 41 83 BD 78 01 00 00 01 4C 89 A5 10 01 00 00"), Bytes("0F 85 64 07 00 00"), Bytes("E9 65 07 00 00 90")),
            (0x300, Bytes("1A 06 48 85 C0 0F 84 C4 03 00 00 4C 29 FB 4C 0F AF 70 20 49 83 7D 10 00"), Bytes("0F 8F C3 00 00 00"), Bytes("E9 C4 00 00 00 90")),
            (0x400, Bytes("48 8B 0D 80 66 F5 0C E8 83 9E 64 FF 48 85 C0 74 1D 48 89 C1 31 D2 48 89 C6 E8 01 88 09 09"), Bytes("C7 46 10 00 00 00 00"), Bytes("C7 46 10 FF FF FF FF")),
        };

        var data = new byte[4096];
        foreach (var s in sites)
        {
            s.Anchor.CopyTo(data, s.Offset);
            s.Orig.CopyTo(data, s.Offset + s.Anchor.Length);
        }
        File.WriteAllBytes(_path, data);

        var service = new ClientSteamOfflinePatchService(new NullLogger());
        await service.StartAsync(CancellationToken.None);

        var afterStart = File.ReadAllBytes(_path);
        foreach (var s in sites)
            Assert.Equal(s.Patched, afterStart.AsSpan(s.Offset + s.Anchor.Length, s.Patched.Length).ToArray());

        await service.StopAsync(CancellationToken.None);
        Assert.Equal(data, File.ReadAllBytes(_path));
    }

    [Fact]
    public void Client196480345ShopEligmaSignaturesMatchUniquelyWhenInstalled()
    {
        const string installedGa = @"D:\Steam\steamapps\common\BlueArchive\GameAssembly.dll";
        if (!File.Exists(installedGa))
            return;

        var data = File.ReadAllBytes(installedGa);
        var checks = new (string Name, byte[] Anchor, byte[] Orig, byte[] Patched)[]
        {
            ("shop.UIShopMaxMinButtonController.Init.bypassSamePriceCap",
                Bytes("00 00 00 48 89 F9 45 31 C0 E8 3D BC 23 09 48 89 46 48 49 89 FF 40 84 ED"),
                Bytes("75 5A"),
                Bytes("EB 5A")),
            ("shop.UIShop_Popup_Input_Count.SetData.bypassSecretStoneMilestoneClamp",
                Bytes("00 00 48 89 85 20 01 00 00 41 83 BD 78 01 00 00 01 4C 89 A5 10 01 00 00"),
                Bytes("0F 85 64 07 00 00"),
                Bytes("E9 65 07 00 00 90")),
            ("shop.ShopListElementData.ctor.usePurchaseCountLimit",
                Bytes("1A 06 48 85 C0 0F 84 C4 03 00 00 4C 29 FB 4C 0F AF 70 20 49 83 7D 10 00"),
                Bytes("0F 8F C3 00 00 00"),
                Bytes("E9 C4 00 00 00 90")),
            ("integrity.ClientModified.bypassCheck",
                Bytes("48 8B 0D 80 66 F5 0C E8 83 9E 64 FF 48 85 C0 74 1D 48 89 C1 31 D2 48 89 C6 E8 01 88 09 09"),
                Bytes("C7 46 10 00 00 00 00"),
                Bytes("C7 46 10 FF FF FF FF")),
        };

        foreach (var (name, anchor, orig, patched) in checks)
        {
            var hits = new List<int>();
            int pos = 0;
            while (pos <= data.Length - anchor.Length)
            {
                int idx = data.AsSpan(pos).IndexOf(anchor);
                if (idx < 0) break;
                hits.Add(pos + idx);
                pos += idx + 1;
            }
            Assert.True(hits.Count == 1, $"Signature {name} matched {hits.Count} sites (expected 1)");
            var target = data.AsSpan(hits[0] + anchor.Length, orig.Length);
            Assert.True(target.SequenceEqual(orig) || target.SequenceEqual(patched),
                $"Target bytes for {name} matched neither Original nor Patched");
        }
    }

    private static byte[] Bytes(string hex) => hex.Split(' ').Select(x => Convert.ToByte(x, 16)).ToArray();

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_GAMEASSEMBLY_PATH", null);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_PATCH_STEAM_OFFLINE", null);

        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class NullLogger : ILogger<ClientSteamOfflinePatchService>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) { }
    }
}
