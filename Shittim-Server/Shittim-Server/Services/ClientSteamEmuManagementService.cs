using System.Text;
using BlueArchiveAPI.Configuration;

namespace Shittim_Server.Services
{
    /// <summary>
    /// Swaps the real Valve steam_api64.dll with Goldberg Steam Emulator (gbe_fork regular x64, FileVersion 08.33.09.23)
    /// and stages steam_settings/ + steam_appid.txt so BlueArchive.exe can launch completely standalone without Steam running.
    /// Restores the original steam_api64.dll and cleans up staged emulator config files on server shutdown.
    /// </summary>
    public class ClientSteamEmuManagementService : IHostedService
    {
        private const string BlueArchiveAppId = "3557620";
        private const string DefaultSteamId64 = "76561198260711461";
        private const string MarkerFileName = ".shittim_managed";

        private readonly ILogger<ClientSteamEmuManagementService> logger;
        private string resolvedSteamApiPath = "";
        private string resolvedRootAppIdPath = "";
        private bool didSwap;
        private bool createdRootAppId;

        public ClientSteamEmuManagementService(ILogger<ClientSteamEmuManagementService> logger)
        {
            this.logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                resolvedSteamApiPath = GetSteamApiPath();
                if (!IsEnabled())
                {
                    RestoreIfPresent();
                    logger.LogInformation("Steam emulator management disabled");
                    return Task.CompletedTask;
                }

                if (string.IsNullOrWhiteSpace(resolvedSteamApiPath))
                {
                    logger.LogWarning("steam_api64.dll path not found; skipping Steam emulator management");
                    return Task.CompletedTask;
                }

                var emuDllPath = GetEmuDllPath();
                if (string.IsNullOrWhiteSpace(emuDllPath) || !File.Exists(emuDllPath))
                {
                    logger.LogWarning("Steam emulator DLL not found at {EmuPath}; skipping Steam emulator management", emuDllPath);
                    return Task.CompletedTask;
                }

                var bakPath = resolvedSteamApiPath + ".bak";
                var emuSize = new FileInfo(emuDllPath).Length;

                if (File.Exists(resolvedSteamApiPath) && !File.Exists(bakPath))
                {
                    var currentSize = new FileInfo(resolvedSteamApiPath).Length;
                    if (currentSize != emuSize)
                    {
                        File.Move(resolvedSteamApiPath, bakPath);
                        File.Copy(emuDllPath, resolvedSteamApiPath, overwrite: true);
                        logger.LogInformation("Swapped steam_api64.dll: real -> {BakPath}, emu -> {Path}", bakPath, resolvedSteamApiPath);
                    }
                    else
                    {
                        logger.LogInformation("steam_api64.dll already matches emulator size ({Size} bytes)", currentSize);
                    }
                }
                else if (File.Exists(bakPath))
                {
                    File.Copy(emuDllPath, resolvedSteamApiPath, overwrite: true);
                    logger.LogInformation("Deployed Steam emulator DLL (real preserved in {BakPath})", bakPath);
                }
                else
                {
                    File.Copy(emuDllPath, resolvedSteamApiPath, overwrite: true);
                    logger.LogInformation("Deployed Steam emulator DLL (no original found): {Path}", resolvedSteamApiPath);
                }

                didSwap = true;
                StageSteamSettings(Path.GetDirectoryName(resolvedSteamApiPath)!);
                StageRootSteamAppId();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to manage standalone Steam emulator");
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (!didSwap && string.IsNullOrWhiteSpace(resolvedSteamApiPath))
                return Task.CompletedTask;

            try
            {
                RestoreIfPresent();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to restore original steam_api64.dll");
            }

            return Task.CompletedTask;
        }

        private void RestoreIfPresent()
        {
            if (string.IsNullOrWhiteSpace(resolvedSteamApiPath))
                return;

            var bakPath = resolvedSteamApiPath + ".bak";
            if (File.Exists(bakPath))
            {
                if (File.Exists(resolvedSteamApiPath))
                    File.Delete(resolvedSteamApiPath);
                File.Move(bakPath, resolvedSteamApiPath);
                logger.LogInformation("Restored original steam_api64.dll from {BakPath}", bakPath);
            }

            var pluginDir = Path.GetDirectoryName(resolvedSteamApiPath);
            if (!string.IsNullOrWhiteSpace(pluginDir))
            {
                var settingsDir = Path.Combine(pluginDir, "steam_settings");
                if (Directory.Exists(settingsDir) && File.Exists(Path.Combine(settingsDir, MarkerFileName)))
                {
                    Directory.Delete(settingsDir, recursive: true);
                    logger.LogInformation("Removed managed steam_settings directory: {Dir}", settingsDir);
                }
            }

            if (createdRootAppId && !string.IsNullOrWhiteSpace(resolvedRootAppIdPath) && File.Exists(resolvedRootAppIdPath))
            {
                File.Delete(resolvedRootAppIdPath);
                logger.LogInformation("Removed managed steam_appid.txt: {Path}", resolvedRootAppIdPath);
            }
        }

        private void StageSteamSettings(string pluginDir)
        {
            var settingsDir = Path.Combine(pluginDir, "steam_settings");
            Directory.CreateDirectory(settingsDir);
            File.WriteAllText(Path.Combine(settingsDir, MarkerFileName), "managed-by-shittim", Encoding.ASCII);
            File.WriteAllText(Path.Combine(settingsDir, "steam_appid.txt"), BlueArchiveAppId, Encoding.ASCII);

            var userIni = """
                [user::general]
                account_name=Sensei
                account_steamid=76561198260711461
                language=english
                ip_country=US

                [user::saves]
                local_save_path=./steam_saves
                """;
            File.WriteAllText(Path.Combine(settingsDir, "configs.user.ini"), userIni, Encoding.UTF8);

            var mainIni = """
                [main::general]
                new_app_ticket=1
                gc_token=1

                [main::connectivity]
                disable_networking=1
                offline=0
                """;
            File.WriteAllText(Path.Combine(settingsDir, "configs.main.ini"), mainIni, Encoding.UTF8);

            var appIni = """
                [app::dlcs]
                unlock_all=0
                """;
            File.WriteAllText(Path.Combine(settingsDir, "configs.app.ini"), appIni, Encoding.UTF8);

            File.WriteAllText(
                Path.Combine(settingsDir, "supported_languages.txt"),
                "english\nkoreana\ntchinese\nschinese\njapanese\nthai\n",
                Encoding.ASCII);

            // Copy steam_interfaces.txt if available beside emulator template
            var interfacesTemplate = GetInterfacesTemplatePath();
            if (!string.IsNullOrWhiteSpace(interfacesTemplate) && File.Exists(interfacesTemplate))
            {
                File.Copy(interfacesTemplate, Path.Combine(settingsDir, "steam_interfaces.txt"), overwrite: true);
            }

            logger.LogInformation("Staged standalone steam_settings for AppId {AppId} (SteamID {SteamId}): {Dir}",
                BlueArchiveAppId, DefaultSteamId64, settingsDir);
        }

        private void StageRootSteamAppId()
        {
            var rootDir = SteamGameLocator.CombineGamePath("");
            if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir))
                return;

            resolvedRootAppIdPath = Path.Combine(rootDir, "steam_appid.txt");
            if (!File.Exists(resolvedRootAppIdPath))
            {
                File.WriteAllText(resolvedRootAppIdPath, BlueArchiveAppId, Encoding.ASCII);
                createdRootAppId = true;
                logger.LogInformation("Created standalone steam_appid.txt: {Path}", resolvedRootAppIdPath);
            }
        }

        private static bool IsEnabled()
        {
            var env = Environment.GetEnvironmentVariable("SHITTIM_AUTO_MANAGE_STEAM_EMU");
            if (!string.IsNullOrWhiteSpace(env) && bool.TryParse(env, out var enabled))
                return enabled;

            return Config.Instance.ServerConfiguration.AutoManageSteamEmu;
        }

        private static string GetSteamApiPath()
        {
            var env = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_STEAM_API_PATH");
            if (!string.IsNullOrWhiteSpace(env))
                return env;

            var configured = Config.Instance.ServerConfiguration.ClientSteamApiPath;
            if (!string.IsNullOrWhiteSpace(configured))
                return configured;

            var located = SteamGameLocator.CombineGamePath(Path.Combine("BlueArchive_Data", "Plugins", "x86_64", "steam_api64.dll"));
            if (!string.IsNullOrWhiteSpace(located) && (File.Exists(located) || File.Exists(located + ".bak")))
                return located;

            return "";
        }

        private static string GetEmuDllPath()
        {
            var env = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_STEAM_EMU_DLL_PATH");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
                return env;

            var configured = Config.Instance.ServerConfiguration.SteamEmuDllPath;
            if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
                return configured;

            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(baseDir, "steam_emu", "steam_api64.dll"),
                Path.Combine(baseDir, "steam_api64_emu.dll"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "tools", "gbe", "extracted", "release", "regular", "x64", "steam_api64.dll")),
            };

            return candidates.FirstOrDefault(File.Exists) ?? "";
        }

        private static string GetInterfacesTemplatePath()
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(baseDir, "steam_emu", "steam_interfaces.txt"),
                Path.GetFullPath(Path.Combine(baseDir, "..", "tools", "gbe", "config_template", "steam_interfaces.txt")),
            };
            return candidates.FirstOrDefault(File.Exists) ?? "";
        }
    }
}
