using System.Text.Json;
using BlueArchiveAPI.Configuration;
using Serilog;

namespace Shittim_Server.Services;

public static class TrainerStateService
{
    private static readonly object Sync = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string StatePath => Path.Combine(Config.ConfigDirectory, "trainer_state.json");

    // Defaults stay conservative for unit tests that never call Load(); standalone server Config/trainer_state.json enables unlimited shop/cash shop out of the box.
    public static bool InfiniteAp { get; private set; }
    public static bool UnlimitedShop { get; private set; }
    public static bool UnlimitedCashShop { get; private set; } = true;

    private sealed class TrainerStateFile
    {
        public bool InfiniteAp { get; set; }
        public bool UnlimitedShop { get; set; }
        public bool UnlimitedCashShop { get; set; } = true;
    }

    public static void Load()
    {
        lock (Sync)
        {
            try
            {
                var path = StatePath;
                if (!File.Exists(path))
                    return;

                var state = JsonSerializer.Deserialize<TrainerStateFile>(File.ReadAllText(path));
                if (state == null)
                    return;

                InfiniteAp = state.InfiniteAp;
                UnlimitedShop = state.UnlimitedShop;
                UnlimitedCashShop = state.UnlimitedCashShop;
                Log.Information(
                    "Trainer state loaded: InfiniteAp={InfiniteAp}, UnlimitedShop={UnlimitedShop}, UnlimitedCashShop={UnlimitedCashShop}",
                    InfiniteAp, UnlimitedShop, UnlimitedCashShop);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read trainer state from {Path}; keeping defaults", StatePath);
            }
        }
    }

    public static void Update(bool? infiniteAp = null, bool? unlimitedShop = null, bool? unlimitedCashShop = null, bool persist = true)
    {
        lock (Sync)
        {
            if (infiniteAp.HasValue) InfiniteAp = infiniteAp.Value;
            if (unlimitedShop.HasValue) UnlimitedShop = unlimitedShop.Value;
            if (unlimitedCashShop.HasValue) UnlimitedCashShop = unlimitedCashShop.Value;

            if (!persist)
                return;

            Directory.CreateDirectory(Config.ConfigDirectory);
            var payload = new TrainerStateFile
            {
                InfiniteAp = InfiniteAp,
                UnlimitedShop = UnlimitedShop,
                UnlimitedCashShop = UnlimitedCashShop,
            };
            File.WriteAllText(StatePath, JsonSerializer.Serialize(payload, JsonOptions));
        }
    }
}
