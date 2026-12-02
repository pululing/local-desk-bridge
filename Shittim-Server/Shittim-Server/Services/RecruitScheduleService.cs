using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Schale.Crypto;
using Schale.FlatData;
using Serilog;

namespace Shittim_Server.Services;

// Client recruitment tabs are built entirely from the client's local encrypted ExcelDB.db (ShopRecruitDBSchema):
// banners whose SalePeriodFrom..SalePeriodTo window does not include now are hidden client-side.
// Rewriting only the date strings (and blank banner art) through RealignedRowReader.WithString preserves every
// unknown/drifted slot on newer builds such as 1.96.480345 (46 slots vs 33 compiled) and stays cleanly reversible.
public static class RecruitScheduleService
{
    private const string SchemaTable = "ShopRecruitDBSchema";
    private const string ForcedOpen = "2020-01-01 00:00:00";
    private const string ForcedClose = "2099-12-31 23:59:59";

    private static string StatePath => Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "recruit_schedule.json");

    private sealed class ScheduleState
    {
        public List<long> enabled { get; set; } = new();
    }

    public static HashSet<long> Enabled { get; private set; } = new();
    public static bool Configured { get; private set; }

    public static bool IsPlayableBanner(ShopRecruitExcelT banner) =>
        banner.CategoryType is not (ShopCategoryType.TutoGacha or ShopCategoryType.BeforehandGacha);

    // Returns every playable banner in ShopRecruitExcelT. When includeWeeklyDuplicates is false (default),
    // deduplicates weekly clones of the same TicketGacha / GlobalSpecialGacha / SelectPickupFesGacha family
    // by picking the currently active row (or latest SalePeriodTo) so the recruitment tab list has zero duplicate cards.
    public static List<long> GetAllPlayableBannerIds(ExcelTableService excel, bool includeWeeklyDuplicates = false, DateTime? referenceNow = null)
    {
        var now = referenceNow ?? DateTime.Now;
        var playable = excel.GetTable<ShopRecruitExcelT>()
            .Where(IsPlayableBanner)
            .GroupBy(b => b.Id)
            .Select(g => g.First())
            .ToList();

        if (includeWeeklyDuplicates)
            return playable.Select(b => b.Id).OrderBy(x => x).ToList();

        var result = new List<long>();
        var grouped = new Dictionary<string, List<ShopRecruitExcelT>>(StringComparer.OrdinalIgnoreCase);

        foreach (var banner in playable)
        {
            if (banner.CategoryType is ShopCategoryType.LimitedGacha
                or ShopCategoryType.FesGacha
                or ShopCategoryType.PickupGacha
                or ShopCategoryType.NormalGacha)
            {
                result.Add(banner.Id);
                continue;
            }

            var artKey = string.IsNullOrWhiteSpace(banner.GachaBannerPath)
                ? $"id:{banner.Id}"
                : banner.GachaBannerPath.Trim();
            var groupKey = $"{banner.CategoryType}|{artKey}";
            if (!grouped.TryGetValue(groupKey, out var bucket))
            {
                bucket = [];
                grouped[groupKey] = bucket;
            }
            bucket.Add(banner);
        }

        static (bool IsActiveNow, DateTime PeriodTo, long TieId) RankCandidate(ShopRecruitExcelT b, DateTime now)
        {
            var hasFrom = DateTime.TryParse(b.SalePeriodFrom, out var from);
            var hasTo = DateTime.TryParse(b.SalePeriodTo, out var to);
            var activeNow = hasFrom && hasTo && from <= now && now <= to;
            return (activeNow, hasTo ? to : DateTime.MinValue, b.Id);
        }

        foreach (var bucket in grouped.Values)
        {
            var best = bucket
                .OrderByDescending(b => RankCandidate(b, now).IsActiveNow)
                .ThenByDescending(b => RankCandidate(b, now).PeriodTo)
                .ThenBy(b => b.Id)
                .First();
            result.Add(best.Id);
        }

        result.Sort();
        return result;
    }

    public static List<Schale.MX.GameLogic.DBModel.AccountLimitedGachaDB> BuildAccountLimitedGachaDBs(ExcelTableService excel, DateTime now)
    {
        var list = new List<Schale.MX.GameLogic.DBModel.AccountLimitedGachaDB>();
        foreach (var banner in excel.GetTable<ShopRecruitExcelT>())
        {
            if (banner.CategoryType == ShopCategoryType.SelectPickupFesGacha && banner.IsOverrideSalePeriodTo && banner.IsNewbie)
            {
                list.Add(new Schale.MX.GameLogic.DBModel.AccountLimitedGachaDB
                {
                    Id = banner.Id,
                    StartDate = now.AddDays(-1),
                    EndDate = new DateTime(2099, 12, 31, 23, 59, 59)
                });
            }
        }
        return list;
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

            Enabled = state.enabled.ToHashSet();
            Configured = true;
            if (Enabled.Count > 0)
                Log.Information("Recruit banner override: {Count} historical banner(s) forced open", Enabled.Count);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not read {Path}; recruit banners stay as shipped", StatePath);
        }
    }

    public static int Set(IEnumerable<long> enabled, ExcelTableService excel)
    {
        var previous = Enabled;
        Enabled = enabled.ToHashSet();

        int written;
        try
        {
            written = Apply(excel);
        }
        catch
        {
            Enabled = previous;
            throw;
        }

        var state = new ScheduleState { enabled = Enabled.OrderBy(x => x).ToList() };
        File.WriteAllText(Path.GetFullPath(StatePath), JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        Configured = true;
        return written;
    }

    public static int Apply(ExcelTableService excel)
    {
        var pristine = excel.GetTable<ShopRecruitExcelT>()
            .GroupBy(b => b.Id)
            .ToDictionary(g => g.Key, g => g.First());
        if (pristine.Count == 0)
            throw new InvalidOperationException("ShopRecruitExcel loaded empty on the server side, so there is nothing to restore disabled banners to");

        var dbPath = GetExcelDbPath();
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath))
            throw new FileNotFoundException("The installed client's ExcelDB.db was not found, so recruit banners cannot be changed", dbPath);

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
            ApplyKey(conn);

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

            var props = typeof(ShopRecruitExcelT).GetProperties();
            var slots = SelectSlotsForRows(typeof(ShopRecruitExcelT), "ShopRecruitExcel", props, rawRows);
            var fromSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopRecruitExcelT.SalePeriodFrom))];
            var toSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopRecruitExcelT.SalePeriodTo))];
            var artSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopRecruitExcelT.GachaBannerPath))];
            var newbieSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopRecruitExcelT.IsNewbie))];
            var overrideToSlot = slots[Array.FindIndex(props, p => p.Name == nameof(ShopRecruitExcelT.IsOverrideSalePeriodTo))];

            var decoded = new List<(long RowId, byte[] Bytes, ShopRecruitExcelT Rec)>(rawRows.Count);
            foreach (var row in rawRows)
            {
                var rec = (ShopRecruitExcelT)RealignedRowReader.Read(row.Bytes, typeof(ShopRecruitExcelT), slots);
                decoded.Add((row.RowId, row.Bytes, rec));
            }

            var withArt = decoded
                .Where(x => !string.IsNullOrEmpty(x.Rec.GachaBannerPath))
                .Select(x => (x.Rec.Id, Art: x.Rec.GachaBannerPath!))
                .ToList();

            var bannerDir = Path.Combine(AppContext.BaseDirectory, "Data", "Banner");
            bool HasOfficialBannerArt(long recruitId) =>
                File.Exists(Path.Combine(bannerDir, $"official_gacha_{recruitId}.png"));

            using (var tx = conn.BeginTransaction())
            {
                foreach (var item in decoded)
                {
                    var rec = item.Rec;
                    string wantedFrom;
                    string wantedTo;
                    string? wantedArt = null;
                    bool? wantedNewbie = null;
                    bool? wantedOverrideTo = null;

                    if (Enabled.Contains(rec.Id))
                    {
                        wantedFrom = ForcedOpen;
                        wantedTo = ForcedClose;
                        // Client 1.96 UIService.GetActiveGachaList (0x1822B1EA0) evaluates IsNewbie GlobalSpecialGacha
                        // against NewbieContentService.GetNewbiePeriodEndDateWithReleaseDate(SalePeriodFrom) and gates
                        // IsAccountLimitedGacha (SelectPickupFesGacha && IsOverrideSalePeriodTo && IsNewbie) on
                        // AccountLimitedGachaDB. Clearing these two bools while forced open makes 90070000/90070001/90071000
                        // use the normal SalePeriodFrom..SalePeriodTo window cleanly and reversibly.
                        if (rec.IsNewbie)
                            wantedNewbie = false;
                        if (rec.IsOverrideSalePeriodTo)
                            wantedOverrideTo = false;

                        // Banners with an official local PNG load via Management_BannerList (BannerDisplayType.Gacha);
                        // otherwise map to an authentic built-in Event_Banner_* asset matching the banner category.
                        if (rec.LinkedRobbyBannerId > 0 && HasOfficialBannerArt(rec.Id))
                        {
                            if (!string.IsNullOrEmpty(rec.GachaBannerPath))
                                wantedArt = "";
                        }
                        else if ((string.IsNullOrEmpty(rec.GachaBannerPath)
                                  || string.Equals(rec.GachaBannerPath, "uis/00_images/banner/Event_Banner_3", StringComparison.OrdinalIgnoreCase))
                            && rec.CategoryType != ShopCategoryType.BeforehandGacha
                            && withArt.Count > 0)
                        {
                            wantedArt = PickFallbackArt(rec.Id, rec.CategoryType, withArt);
                        }
                    }
                    else if (pristine.TryGetValue(rec.Id, out var original))
                    {
                        wantedFrom = original.SalePeriodFrom ?? "";
                        wantedTo = original.SalePeriodTo ?? "";
                        wantedNewbie = original.IsNewbie;
                        wantedOverrideTo = original.IsOverrideSalePeriodTo;
                        if ((rec.GachaBannerPath ?? "") != (original.GachaBannerPath ?? ""))
                            wantedArt = original.GachaBannerPath ?? "";
                    }
                    else
                    {
                        unmatched++;
                        continue;
                    }

                    var bytes = item.Bytes;
                    var changed = false;

                    if ((rec.SalePeriodFrom ?? "") != wantedFrom && fromSlot >= 0)
                    {
                        var next = RealignedRowReader.WithString(bytes, fromSlot, wantedFrom);
                        if (next != null)
                        {
                            bytes = next;
                            changed = true;
                        }
                    }

                    if ((rec.SalePeriodTo ?? "") != wantedTo && toSlot >= 0)
                    {
                        var next = RealignedRowReader.WithString(bytes, toSlot, wantedTo);
                        if (next != null)
                        {
                            bytes = next;
                            changed = true;
                        }
                    }

                    if (wantedArt != null && (rec.GachaBannerPath ?? "") != wantedArt && artSlot >= 0)
                    {
                        var next = RealignedRowReader.WithString(bytes, artSlot, wantedArt);
                        if (next != null)
                        {
                            bytes = next;
                            changed = true;
                        }
                    }

                    if (wantedNewbie.HasValue && rec.IsNewbie != wantedNewbie.Value && newbieSlot >= 0)
                    {
                        var next = RealignedRowReader.WithBool(bytes, newbieSlot, wantedNewbie.Value);
                        if (next != null)
                        {
                            bytes = next;
                            changed = true;
                        }
                    }

                    if (wantedOverrideTo.HasValue && rec.IsOverrideSalePeriodTo != wantedOverrideTo.Value && overrideToSlot >= 0)
                    {
                        var next = RealignedRowReader.WithBool(bytes, overrideToSlot, wantedOverrideTo.Value);
                        if (next != null)
                        {
                            bytes = next;
                            changed = true;
                        }
                    }

                    if (!changed)
                        continue;

                    using var upd = conn.CreateCommand();
                    upd.Transaction = tx;
                    upd.CommandText = $"UPDATE [{SchemaTable}] SET Bytes = @b WHERE rowid = @r";
                    upd.Parameters.Add("@b", SqliteType.Blob).Value = bytes;
                    upd.Parameters.Add("@r", SqliteType.Integer).Value = item.RowId;
                    upd.ExecuteNonQuery();
                    written++;
                }

                tx.Commit();
            }
        }

        var install = ModCatalogService.InstallCatalogPath();
        if (install != null)
            ModCatalogService.SyncTableCatalog(install);

        if (unmatched > 0)
            Log.Warning("Recruit schedule: {Count} client banner row(s) had no counterpart in the server dump and were left alone", unmatched);

        Log.Information("Recruit schedule: {Written} banner row(s) rewritten, {Enabled} banner(s) forced open", written, Enabled.Count);
        return written;
    }

    internal static string PickFallbackArt(long emptyId, ShopCategoryType category, List<(long Id, string Art)> withArt)
    {
        var preferred = category switch
        {
            ShopCategoryType.FesGacha or ShopCategoryType.SelectPickupFesGacha => "uis/00_images/banner/Event_Banner_51000",
            ShopCategoryType.LimitedGacha or ShopCategoryType.SelectPickupLimitedGacha => "uis/00_images/banner/Event_Banner_52000",
            ShopCategoryType.PickupGacha or ShopCategoryType.SelectPickupGacha => "uis/00_images/banner/Event_Banner_90050002",
            _ => null
        };

        if (preferred != null && withArt.Any(x => string.Equals(x.Art, preferred, StringComparison.OrdinalIgnoreCase)))
            return preferred;

        return PickRelatedArt(emptyId, withArt);
    }

    internal static int[] SelectSlotsForRows(Type modelType, string excelName, PropertyInfo[] props, List<(long RowId, byte[] Bytes)> rows)
    {
        var identity = new int[props.Length];
        for (var i = 0; i < identity.Length; i++)
            identity[i] = i;

        var candidate = ClientExcelSchema.SlotMapFor(modelType, excelName);
        if (candidate == null)
            return identity;

        int widestRow = 0, compiledMisfits = 0, candidateMisfits = 0;
        var limit = Math.Min(rows.Count, 200);
        for (var i = 0; i < limit; i++)
        {
            var buf = rows[i].Bytes;
            widestRow = Math.Max(widestRow, RowSlotCount(buf));
            var (c, cand) = RealignedRowReader.ScoreMaps(buf, props, candidate);
            compiledMisfits += c;
            candidateMisfits += cand;
        }

        return widestRow > props.Length || candidateMisfits < compiledMisfits ? candidate : identity;
    }

    private static int RowSlotCount(byte[] row)
    {
        if (row.Length < 8)
            return 0;
        var table = BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(0));
        if (table < 0 || table + 4 > row.Length)
            return 0;
        var vtable = table - BinaryPrimitives.ReadInt32LittleEndian(row.AsSpan(table));
        if (vtable < 0 || vtable + 2 > row.Length)
            return 0;
        var vtableBytes = BinaryPrimitives.ReadUInt16LittleEndian(row.AsSpan(vtable));
        return Math.Max(0, (vtableBytes - 4) / 2);
    }

    private static string PickRelatedArt(long emptyId, List<(long Id, string Art)> withArt)
    {
        var key = emptyId.ToString();
        var best = withArt[0].Art;
        var bestScore = -1;
        foreach (var candidate in withArt)
        {
            var candKey = candidate.Id.ToString();
            var n = Math.Min(key.Length, candKey.Length);
            var score = 0;
            while (score < n && key[score] == candKey[score])
                score++;
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate.Art;
            }
        }
        return best;
    }

    internal static void ApplyKey(SqliteConnection conn)
    {
        var key = Environment.GetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY");
        if (string.IsNullOrWhiteSpace(key))
            key = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA key = \"x'{key.Trim()}'\";";
        cmd.ExecuteNonQuery();
    }

    internal static string GetExcelDbPath()
    {
        var configured = Environment.GetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH");
        if (string.IsNullOrWhiteSpace(configured))
            configured = Config.Instance.ServerConfiguration.ClientExcelDbPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            if (!File.Exists(configured))
                throw new FileNotFoundException("The configured client ExcelDB.db does not exist", configured);
            return configured;
        }

        const string relative = @"BlueArchive_Data\StreamingAssets\PUB\Resource\Preload\TableBundles\ExcelDB.db";

        var metaPath = Config.Instance.ServerConfiguration.ClientMetadataPath;
        if (!string.IsNullOrWhiteSpace(metaPath))
        {
            var idx = metaPath.IndexOf(@"\BlueArchive_Data", StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                var candidate = Path.Combine(metaPath[..idx], relative);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        return SteamGameLocator.FindGameFile(relative) ?? string.Empty;
    }
}
