using System.Text.Json;
using Serilog;

namespace Shittim_Server.Core
{
    public static class GachaCommand
    {
        private static readonly object Sync = new();
        private static Dictionary<long, double>? _customRates;
        private static long? _guaranteedCharacterId;
        private static DateTime _lastConfigCheck = DateTime.MinValue;
        private static readonly TimeSpan ConfigCacheTime = TimeSpan.FromSeconds(5);

        internal static string? ConfigPathOverride { get; set; }

        private static string ConfigPath =>
            !string.IsNullOrWhiteSpace(ConfigPathOverride)
                ? ConfigPathOverride
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "gacha_config.json");

        private class GachaConfig
        {
            public Dictionary<string, double>? custom_rates { get; set; }
            public long? guaranteed_character { get; set; }
        }

        private static void LoadConfigIfNeededLocked()
        {
            if (DateTime.UtcNow - _lastConfigCheck < ConfigCacheTime)
                return;

            _lastConfigCheck = DateTime.UtcNow;

            try
            {
                var configPath = Path.GetFullPath(ConfigPath);
                // Re-reads every 5s while gacha is in use, so these are Debug rather than console spam. An absent config is the normal case (no rate overrides), not a failure.
                Log.Debug("[GachaCommand] Loading config from: {ConfigPath}", configPath);

                if (!File.Exists(configPath))
                {
                    Log.Debug("[GachaCommand] Config file not found at: {ConfigPath}", configPath);
                    _customRates = null;
                    _guaranteedCharacterId = null;
                    return;
                }

                var json = File.ReadAllText(configPath);
                var config = JsonSerializer.Deserialize<GachaConfig>(json);

                if (config == null)
                {
                    _customRates = null;
                    _guaranteedCharacterId = null;
                    return;
                }

                if (config.custom_rates != null && config.custom_rates.Count > 0)
                {
                    _customRates = new Dictionary<long, double>();

                    if (config.custom_rates.TryGetValue("ssr", out double ssrRate))
                    {
                        _customRates[3] = ssrRate;
                        Log.Debug("[GachaCommand] Loaded SSR rate: {Rate}%", ssrRate);
                    }

                    if (config.custom_rates.TryGetValue("sr", out double srRate))
                    {
                        _customRates[2] = srRate;
                        Log.Debug("[GachaCommand] Loaded SR rate: {Rate}%", srRate);
                    }

                    if (config.custom_rates.TryGetValue("r", out double rRate))
                    {
                        _customRates[1] = rRate;
                        Log.Debug("[GachaCommand] Loaded R rate: {Rate}%", rRate);
                    }
                }
                else
                {
                    Log.Debug("[GachaCommand] No custom rates found in config");
                    _customRates = null;
                }

                if (config.guaranteed_character.HasValue && config.guaranteed_character.Value > 0)
                {
                    _guaranteedCharacterId = config.guaranteed_character.Value;
                }
                else
                {
                    _guaranteedCharacterId = null;
                }
            }
            catch
            {
                _customRates = null;
                _guaranteedCharacterId = null;
            }
        }

        public static Dictionary<long, double> GetCustomRates()
        {
            lock (Sync)
            {
                LoadConfigIfNeededLocked();
                return _customRates != null
                    ? new Dictionary<long, double>(_customRates)
                    : new Dictionary<long, double>();
            }
        }

        public static long? GetGuaranteedCharacterId()
        {
            lock (Sync)
            {
                LoadConfigIfNeededLocked();
                return _guaranteedCharacterId;
            }
        }

        // Atomically claims the configured guaranteed character for a single gacha roll and clears it
        // both in memory and in gacha_config.json (preserving any custom_rates).
        public static long? TryTakeGuaranteedCharacterId(Func<long, bool>? isValid = null)
        {
            lock (Sync)
            {
                LoadConfigIfNeededLocked();
                if (!_guaranteedCharacterId.HasValue || _guaranteedCharacterId.Value <= 0)
                    return null;

                var candidate = _guaranteedCharacterId.Value;
                if (isValid != null && !isValid(candidate))
                    return null;

                _guaranteedCharacterId = null;
                _lastConfigCheck = DateTime.UtcNow;
                PersistClearedGuaranteeLocked();
                return candidate;
            }
        }

        private static void PersistClearedGuaranteeLocked()
        {
            try
            {
                var configPath = Path.GetFullPath(ConfigPath);
                if (!File.Exists(configPath))
                    return;

                var existing = JsonSerializer.Deserialize<GachaConfig>(File.ReadAllText(configPath)) ?? new GachaConfig();
                if (!existing.guaranteed_character.HasValue)
                    return;

                existing.guaranteed_character = null;
                var json = JsonSerializer.Serialize(existing, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(configPath, json);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[GachaCommand] Failed to persist cleared guaranteed_character to {ConfigPath}", ConfigPath);
            }
        }

        public static void ClearCache()
        {
            lock (Sync)
            {
                _lastConfigCheck = DateTime.MinValue;
                _customRates = null;
                _guaranteedCharacterId = null;
            }
        }
    }
}
