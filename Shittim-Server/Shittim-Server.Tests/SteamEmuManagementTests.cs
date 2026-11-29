using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("steam-emu-management")]
public class SteamEmuManagementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-steamemu-{Guid.NewGuid():N}");
    private readonly string _gameDir;
    private readonly string _steamApiPath;
    private readonly string _emuDllPath;

    public SteamEmuManagementTests()
    {
        _gameDir = Path.Combine(_dir, "game");
        var pluginDir = Path.Combine(_gameDir, "BlueArchive_Data", "Plugins", "x86_64");
        Directory.CreateDirectory(pluginDir);

        _steamApiPath = Path.Combine(pluginDir, "steam_api64.dll");
        File.WriteAllBytes(_steamApiPath, Encoding.ASCII.GetBytes("ORIGINAL_VALVE_STEAM_API_64_DLL_BYTES"));

        _emuDllPath = Path.Combine(_dir, "emu_steam_api64.dll");
        File.WriteAllBytes(_emuDllPath, Encoding.ASCII.GetBytes("GBE_FORK_REGULAR_X64_STEAM_API_64_EMULATOR_BYTES_DIFFERENT_LEN"));

        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_INSTALL_DIR", _gameDir);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_STEAM_API_PATH", _steamApiPath);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_STEAM_EMU_DLL_PATH", _emuDllPath);
        Environment.SetEnvironmentVariable("SHITTIM_AUTO_MANAGE_STEAM_EMU", "true");
    }

    [Fact]
    public async Task SwapsSteamApiStagesSettingsAndRestoresOriginalHashOnStop()
    {
        var originalHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_steamApiPath)));
        var emuHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_emuDllPath)));

        var service = new ClientSteamEmuManagementService(new NullLogger());
        await service.StartAsync(CancellationToken.None);

        Assert.Equal(emuHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_steamApiPath))));
        Assert.True(File.Exists(_steamApiPath + ".bak"));
        Assert.Equal("3557620", File.ReadAllText(Path.Combine(_gameDir, "steam_appid.txt")));

        var settingsDir = Path.Combine(Path.GetDirectoryName(_steamApiPath)!, "steam_settings");
        Assert.Equal("3557620", File.ReadAllText(Path.Combine(settingsDir, "steam_appid.txt")));
        Assert.Contains("account_steamid=76561198260711461", File.ReadAllText(Path.Combine(settingsDir, "configs.user.ini")));

        await service.StopAsync(CancellationToken.None);

        Assert.Equal(originalHash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(_steamApiPath))));
        Assert.False(File.Exists(_steamApiPath + ".bak"));
        Assert.False(Directory.Exists(settingsDir));
        Assert.False(File.Exists(Path.Combine(_gameDir, "steam_appid.txt")));
    }

    public void Dispose()
    {
        foreach (var k in new[] { "SHITTIM_CLIENT_INSTALL_DIR", "SHITTIM_CLIENT_STEAM_API_PATH", "SHITTIM_CLIENT_STEAM_EMU_DLL_PATH", "SHITTIM_AUTO_MANAGE_STEAM_EMU" })
            Environment.SetEnvironmentVariable(k, null);

        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private sealed class NullLogger : ILogger<ClientSteamEmuManagementService>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
