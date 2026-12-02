using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Schale.Crypto;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Shittim.GameMasters;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Services;

namespace Shittim_Server.Controllers;

[ApiController]
[AdminAuth]
public class TrainerController : ControllerBase
{
    // Verified from 1.96.480345 ExcelDB.db (ItemDBSchema + LocalizeEtcDBSchema + ShopDBSchema/GoodsDBSchema):
    public const long EligmaItemUniqueId = 23;                // 神名文字碎片 (Eligma)
    public const long RaidCoinItemUniqueId = 7;               // 總力戰硬幣 (Total Assault Coin)
    public const long RaidCoinHighItemUniqueId = 9;           // 高級總力戰硬幣 (Rare Total Assault Coin)
    public const long EliminateRaidCoinItemUniqueId = 70;     // 大決戰硬幣 (Grand Assault Coin)
    public const long EliminateRaidCoinHighItemUniqueId = 71; // 高級大決戰硬幣 (Rare Grand Assault Coin)
    public const long BeautifulBouquetItemUniqueId = 5997;    // 美麗的花束 (Beautiful Bouquet, StackableMax=999999)
    // Verified from 1.96.480345 ExcelDB.db (EquipmentDBSchema, WeaponExpGrowthZ, StackableMax=999999):
    public const long TitaniumFiringPinEquipmentUniqueId = 43; // 鈦製擊針 (Titanium Firing Pin)

    // Verified from 1.96.480345 ExcelDB.db (ItemDBSchema, Item_Icon_Material_Selection_0..3, StackableMax=999999):
    public static readonly long[] OopartsChoiceBoxItemIds =
    [
        150008, // 歐帕茲選擇箱1 (N)
        150009, // 歐帕茲選擇箱2 (R)
        150010, // 歐帕茲選擇箱3 (SR)
        150011, // 歐帕茲選擇箱4 (SSR)
    ];

    // Verified from 1.96.480345 ExcelDB.db (ItemDBSchema, Equipment_Icon_Selection_Tier2..10_Piece, StackableMax=999999):
    public static readonly long[] EquipmentBlueprintChoiceBoxItemIds =
    [
        150028, // T2裝備設計圖選擇箱
        150029, // T3裝備設計圖選擇箱
        150030, // T4裝備設計圖選擇箱
        150031, // T5裝備設計圖選擇箱
        150032, // T6裝備設計圖選擇箱
        150033, // T7裝備設計圖選擇箱
        150041, // T8裝備設計圖選擇箱
        150045, // T9裝備設計圖選擇箱
        150048, // T10裝備設計圖選擇箱
    ];

    private static readonly long[] TrackedQuickItemIds =
    [
        EligmaItemUniqueId,
        RaidCoinItemUniqueId,
        RaidCoinHighItemUniqueId,
        EliminateRaidCoinItemUniqueId,
        EliminateRaidCoinHighItemUniqueId,
        BeautifulBouquetItemUniqueId,
        .. OopartsChoiceBoxItemIds,
        .. EquipmentBlueprintChoiceBoxItemIds,
    ];

    private readonly IDbContextFactory<SchaleDataContext> _dbFactory;
    private readonly ExcelTableService _excel;
    private readonly ParcelHandler _parcelHandler;
    private readonly IHostApplicationLifetime _lifetime;

    public TrainerController(
        IDbContextFactory<SchaleDataContext> dbFactory,
        ExcelTableService excel,
        ParcelHandler parcelHandler,
        IHostApplicationLifetime lifetime)
    {
        _dbFactory = dbFactory;
        _excel = excel;
        _parcelHandler = parcelHandler;
        _lifetime = lifetime;
    }

    [HttpPost("/api/trainer/shutdown")]
    public IActionResult ShutdownServer()
    {
        // Trigger ASP.NET Core graceful shutdown after sending the response so hosted services
        // (ClientSteamOfflinePatchService, ClientMetadataPatchService, ClientGamescalePatchService,
        // ClientSteamEmuService) execute StopAsync and restore client binaries bit-for-bit.
        _ = Task.Run(async () =>
        {
            await Task.Delay(150);
            _lifetime.StopApplication();
        });
        return Ok(new { ok = true, message = "Graceful shutdown requested" });
    }

    [HttpGet("/trainer")]
    public IActionResult TrainerUi()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Resources", "Trainer", "index.html"),
            Path.Combine(Directory.GetCurrentDirectory(), "Resources", "Trainer", "index.html"),
        };
        var path = candidates.FirstOrDefault(System.IO.File.Exists);
        if (path == null)
            return NotFound("Trainer UI asset not found (Resources/Trainer/index.html)");

        return Content(System.IO.File.ReadAllText(path, Encoding.UTF8), "text/html; charset=utf-8");
    }

    [HttpGet("/api/trainer/state")]
    public async Task<IActionResult> GetState()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var accounts = await db.Accounts
            .Where(a => a.DevId == null)
            .OrderBy(a => a.ServerId)
            .ToListAsync();

        var accountIds = accounts.Select(a => a.ServerId).ToList();
        var currencyRows = await db.Currencies
            .Where(c => accountIds.Contains(c.AccountServerId))
            .ToDictionaryAsync(c => c.AccountServerId);
        var trackedItemRows = await db.Items
            .Where(i => accountIds.Contains(i.AccountServerId) && TrackedQuickItemIds.Contains(i.UniqueId))
            .GroupBy(i => new { i.AccountServerId, i.UniqueId })
            .Select(g => new { g.Key.AccountServerId, g.Key.UniqueId, Total = g.Sum(x => x.StackCount) })
            .ToListAsync();
        var trackedItemsByAccount = trackedItemRows
            .GroupBy(x => x.AccountServerId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.UniqueId, x => x.Total));

        var furnitureTotalCount = _excel.GetTable<FurnitureExcelT>().Select(f => f.Id).Distinct().Count();
        var furnitureOwnedRows = await db.Furnitures
            .Where(f => accountIds.Contains(f.AccountServerId))
            .Select(f => new { f.AccountServerId, f.UniqueId })
            .Distinct()
            .GroupBy(f => f.AccountServerId)
            .Select(g => new { AccountServerId = g.Key, Count = g.Count() })
            .ToListAsync();
        var furnitureOwnedByAccount = furnitureOwnedRows.ToDictionary(x => x.AccountServerId, x => x.Count);

        var trackedEquipmentRows = await db.Equipments
            .Where(e => accountIds.Contains(e.AccountServerId)
                && e.BoundCharacterServerId == 0
                && e.UniqueId == TitaniumFiringPinEquipmentUniqueId)
            .GroupBy(e => new { e.AccountServerId, e.UniqueId })
            .Select(g => new { g.Key.AccountServerId, g.Key.UniqueId, Total = g.Sum(x => x.StackCount) })
            .ToListAsync();
        var trackedEquipmentsByAccount = trackedEquipmentRows
            .GroupBy(x => x.AccountServerId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(x => x.UniqueId, x => x.Total));

        var cfg = Config.Instance.ServerConfiguration;
        return Ok(new
        {
            gameVersion = cfg.GameVersion.ToString(),
            selectedAccountId = cfg.SelectedAccountId,
            infiniteAp = TrainerStateService.InfiniteAp,
            unlimitedShop = TrainerStateService.UnlimitedShop,
            unlimitedCashShop = TrainerStateService.UnlimitedCashShop,
            enabledEventsCount = EventScheduleService.Enabled.Count,
            enabledRecruitsCount = RecruitScheduleService.Enabled.Count,
            shelveAllCashShop = CashShopScheduleService.ShelveAll,
            shelvedCashShopCount = CashShopScheduleService.LastShelvedCount,
            furnitureTotalCount,
            accounts = accounts.Select(a =>
            {
                currencyRows.TryGetValue(a.ServerId, out var c);
                trackedItemsByAccount.TryGetValue(a.ServerId, out var itemMap);
                trackedEquipmentsByAccount.TryGetValue(a.ServerId, out var equipMap);
                long ItemStack(long id) => itemMap != null && itemMap.TryGetValue(id, out var v) ? v : 0L;
                long EquipStack(long id) => equipMap != null && equipMap.TryGetValue(id, out var v) ? v : 0L;
                return new
                {
                    serverId = a.ServerId,
                    nickname = a.Nickname,
                    level = a.Level,
                    exp = a.Exp,
                    eligma = ItemStack(EligmaItemUniqueId),
                    raidCoin = ItemStack(RaidCoinItemUniqueId),
                    raidCoinHigh = ItemStack(RaidCoinHighItemUniqueId),
                    eliminateRaidCoin = ItemStack(EliminateRaidCoinItemUniqueId),
                    eliminateRaidCoinHigh = ItemStack(EliminateRaidCoinHighItemUniqueId),
                    beautifulBouquet = ItemStack(BeautifulBouquetItemUniqueId),
                    titaniumFiringPin = EquipStack(TitaniumFiringPinEquipmentUniqueId),
                    oopartsChoiceBoxes = OopartsChoiceBoxItemIds.ToDictionary(id => id.ToString(), ItemStack),
                    equipmentChoiceBoxes = EquipmentBlueprintChoiceBoxItemIds.ToDictionary(id => id.ToString(), ItemStack),
                    furnitureOwnedCount = furnitureOwnedByAccount.GetValueOrDefault(a.ServerId, 0),
                    furnitureTotalCount,
                    raidSeasonId = a.ContentInfo.RaidDataInfo.SeasonId,
                    eliminateRaidSeasonId = a.ContentInfo.EliminateRaidDataInfo.SeasonId,
                    tadSeasonId = a.ContentInfo.TimeAttackDungeonDataInfo.SeasonId,
                    mfrSeasonId = a.ContentInfo.MultiFloorRaidDataInfo.SeasonId,
                    currencies = c?.CurrencyDict ?? new Dictionary<CurrencyTypes, long>(),
                };
            })
        });
    }

    public sealed class UpdateTogglesRequest
    {
        public long AccountServerId { get; set; }
        public bool? InfiniteAp { get; set; }
        public bool? UnlimitedShop { get; set; }
        public bool? UnlimitedCashShop { get; set; }
    }

    [HttpPost("/api/trainer/toggles")]
    public async Task<IActionResult> UpdateToggles([FromBody] UpdateTogglesRequest request)
    {
        TrainerStateService.Update(request.InfiniteAp, request.UnlimitedShop, request.UnlimitedCashShop, persist: true);

        if (TrainerStateService.InfiniteAp && request.AccountServerId > 0)
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
            var currencies = await db.Currencies.FirstOrDefaultAsync(c => c.AccountServerId == request.AccountServerId);
            if (account != null && currencies != null)
            {
                var current = currencies.CurrencyDict.GetValueOrDefault(CurrencyTypes.ActionPoint);
                if (current < 999)
                {
                    currencies.CurrencyDict[CurrencyTypes.ActionPoint] = 999;
                    currencies.UpdateTimeDict[CurrencyTypes.ActionPoint] = account.GameSettings.ServerDateTime();
                    await db.SaveChangesAsync();
                }
            }
        }

        return Ok(new
        {
            success = true,
            infiniteAp = TrainerStateService.InfiniteAp,
            unlimitedShop = TrainerStateService.UnlimitedShop,
            unlimitedCashShop = TrainerStateService.UnlimitedCashShop,
        });
    }

    public sealed class BatchCurrencyRequest
    {
        public long AccountServerId { get; set; }
        public Dictionary<string, long> Currencies { get; set; } = new();
    }

    [HttpPost("/api/trainer/currency/batch")]
    public async Task<IActionResult> SetCurrenciesBatch([FromBody] BatchCurrencyRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.Currencies.Count == 0)
            return BadRequest(new { error = "AccountServerId and Currencies are required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var currencies = await db.Currencies.FirstOrDefaultAsync(c => c.AccountServerId == request.AccountServerId);
        if (currencies == null)
            return NotFound(new { error = "Account currencies not found" });

        var serverNow = account.GameSettings.ServerDateTime();
        var touchedGemParts = false;

        foreach (var (key, rawValue) in request.Currencies)
        {
            var amount = Math.Max(0, rawValue);
            CurrencyTypes type;
            if (long.TryParse(key, out var numeric))
                type = (CurrencyTypes)numeric;
            else if (!Enum.TryParse(key, ignoreCase: true, out type))
                return BadRequest(new { error = $"Unknown currency type: {key}" });

            if (type == CurrencyTypes.Gem)
            {
                currencies.CurrencyDict[CurrencyTypes.GemBonus] = amount;
                currencies.CurrencyDict[CurrencyTypes.GemPaid] = 0;
                currencies.UpdateTimeDict[CurrencyTypes.GemBonus] = serverNow;
                currencies.UpdateTimeDict[CurrencyTypes.GemPaid] = serverNow;
                touchedGemParts = true;
            }
            else
            {
                currencies.CurrencyDict[type] = amount;
                currencies.UpdateTimeDict[type] = serverNow;
                if (type is CurrencyTypes.GemBonus or CurrencyTypes.GemPaid)
                    touchedGemParts = true;
            }
        }

        if (touchedGemParts)
            currencies.UpdateGem(serverNow);

        await db.SaveChangesAsync();
        return Ok(new { success = true, currencies = currencies.CurrencyDict });
    }

    public sealed class UpdateEligmaRequest
    {
        public long AccountServerId { get; set; }
        public long Amount { get; set; }
        public bool SetExact { get; set; } = true;
        public long? ItemUniqueId { get; set; }
        public long? CharacterId { get; set; }
    }

    [HttpPost("/api/trainer/eligma")]
    public async Task<IActionResult> UpdateEligma([FromBody] UpdateEligmaRequest request)
    {
        if (request == null || request.AccountServerId <= 0)
            return BadRequest(new { error = "AccountServerId is required" });

        var targetItemId = request.ItemUniqueId ?? EligmaItemUniqueId;
        if (request.CharacterId.HasValue && request.CharacterId.Value > 0)
        {
            var ch = _excel.GetTable<CharacterExcelT>().FirstOrDefault(x => x.Id == request.CharacterId.Value);
            if (ch == null || ch.CharacterPieceItemId <= 0)
                return NotFound(new { error = $"Student {request.CharacterId.Value} has no Eleph (CharacterPieceItemId)" });
            targetItemId = ch.CharacterPieceItemId;
        }

        var amount = Math.Max(0, request.Amount);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var item = await db.Items.FirstOrDefaultAsync(i =>
            i.AccountServerId == request.AccountServerId && i.UniqueId == targetItemId);
        if (item == null)
        {
            item = new ItemDBServer
            {
                AccountServerId = request.AccountServerId,
                UniqueId = targetItemId,
                StackCount = amount
            };
            db.Items.Add(item);
        }
        else
        {
            item.StackCount = request.SetExact ? amount : Math.Max(0, item.StackCount + amount);
        }

        await db.SaveChangesAsync();
        return Ok(new { success = true, itemUniqueId = targetItemId, stackCount = item.StackCount });
    }

    public sealed class BatchItemStackRequest
    {
        public long AccountServerId { get; set; }
        public Dictionary<long, long> Items { get; set; } = new();
        public bool SetExact { get; set; } = true;
    }

    [HttpPost("/api/trainer/items/batch")]
    public async Task<IActionResult> SetItemStacksBatch([FromBody] BatchItemStackRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.Items == null || request.Items.Count == 0)
            return BadRequest(new { error = "AccountServerId and Items are required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var itemExcelsById = _excel.GetTable<ItemExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var updated = new Dictionary<long, long>();
        foreach (var (itemUniqueId, rawAmount) in request.Items)
        {
            if (itemUniqueId <= 0)
                continue;

            var maxStack = itemExcelsById.TryGetValue(itemUniqueId, out var itemExcel) && itemExcel.StackableMax > 0
                ? (long)itemExcel.StackableMax
                : 999_999L;

            var existingRows = await db.Items
                .Where(i => i.AccountServerId == request.AccountServerId && i.UniqueId == itemUniqueId)
                .OrderBy(i => i.ServerId)
                .ToListAsync();

            var currentTotal = existingRows.Sum(i => i.StackCount);
            var target = request.SetExact
                ? Math.Clamp(rawAmount, 0L, maxStack)
                : Math.Clamp(currentTotal + rawAmount, 0L, maxStack);

            if (existingRows.Count == 0)
            {
                if (target > 0)
                {
                    db.Items.Add(new ItemDBServer
                    {
                        AccountServerId = request.AccountServerId,
                        UniqueId = itemUniqueId,
                        StackCount = target
                    });
                }
                updated[itemUniqueId] = target;
            }
            else
            {
                var primary = existingRows[0];
                if (existingRows.Count > 1)
                    db.Items.RemoveRange(existingRows.Skip(1));

                if (target <= 0)
                {
                    db.Items.Remove(primary);
                    updated[itemUniqueId] = 0;
                }
                else
                {
                    primary.StackCount = target;
                    updated[itemUniqueId] = target;
                }
            }
        }

        await db.SaveChangesAsync();
        return Ok(new { success = true, items = updated });
    }

    public sealed class BatchEquipmentStackRequest
    {
        public long AccountServerId { get; set; }
        public Dictionary<long, long> Equipments { get; set; } = new();
        public bool SetExact { get; set; } = true;
    }

    [HttpPost("/api/trainer/equipments/batch")]
    public async Task<IActionResult> SetEquipmentStacksBatch([FromBody] BatchEquipmentStackRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.Equipments == null || request.Equipments.Count == 0)
            return BadRequest(new { error = "AccountServerId and Equipments are required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var equipExcelsById = _excel.GetTable<EquipmentExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var updated = new Dictionary<long, long>();
        foreach (var (equipUniqueId, rawAmount) in request.Equipments)
        {
            if (equipUniqueId <= 0)
                continue;

            var maxStack = equipExcelsById.TryGetValue(equipUniqueId, out var equipExcel) && equipExcel.StackableMax > 0
                ? (long)equipExcel.StackableMax
                : 999_999L;

            // Only touch unbound inventory stacks (BoundCharacterServerId == 0) so equipped student gear stays untouched.
            var existingRows = await db.Equipments
                .Where(e => e.AccountServerId == request.AccountServerId
                    && e.UniqueId == equipUniqueId
                    && e.BoundCharacterServerId == 0)
                .OrderBy(e => e.ServerId)
                .ToListAsync();

            var currentTotal = existingRows.Sum(e => e.StackCount);
            var target = request.SetExact
                ? Math.Clamp(rawAmount, 0L, maxStack)
                : Math.Clamp(currentTotal + rawAmount, 0L, maxStack);

            if (existingRows.Count == 0)
            {
                if (target > 0)
                {
                    db.Equipments.Add(new EquipmentDBServer
                    {
                        AccountServerId = request.AccountServerId,
                        UniqueId = equipUniqueId,
                        StackCount = target,
                        BoundCharacterServerId = 0
                    });
                }
                updated[equipUniqueId] = target;
            }
            else
            {
                var primary = existingRows[0];
                if (existingRows.Count > 1)
                    db.Equipments.RemoveRange(existingRows.Skip(1));

                if (target <= 0)
                {
                    db.Equipments.Remove(primary);
                    updated[equipUniqueId] = 0;
                }
                else
                {
                    primary.StackCount = target;
                    updated[equipUniqueId] = target;
                }
            }
        }

        await db.SaveChangesAsync();
        return Ok(new { success = true, equipments = updated });
    }

    public sealed class UnlockAllFurnituresRequest
    {
        public long AccountServerId { get; set; }
        public long StackCount { get; set; } = 99;
        public bool SetExact { get; set; } = false;
    }

    [HttpPost("/api/trainer/furnitures/unlock-all")]
    public async Task<IActionResult> UnlockAllFurnitures([FromBody] UnlockAllFurnituresRequest request)
    {
        if (request == null || request.AccountServerId <= 0)
            return BadRequest(new { error = "AccountServerId is required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var furnitureExcels = _excel.GetTable<FurnitureExcelT>()
            .GroupBy(f => f.Id)
            .Select(g => g.First())
            .ToList();
        if (furnitureExcels.Count == 0)
            return BadRequest(new { error = "FurnitureExcel loaded empty" });

        var requestedStack = request.StackCount <= 0 ? 99L : request.StackCount;

        // Only update/add Inventory stacks so furniture already placed in Cafe 1/2 (Floor/WallLeft/WallRight) stays untouched.
        var existingInventory = await db.Furnitures
            .Where(f => f.AccountServerId == account.ServerId
                && f.Location == FurnitureLocation.Inventory
                && f.CafeDBId == 0
                && f.ItemDeploySequence == 0)
            .OrderBy(f => f.ServerId)
            .ToListAsync();
        var inventoryByUniqueId = existingInventory
            .GroupBy(f => f.UniqueId)
            .ToDictionary(g => g.Key, g => g.First());

        var addedCount = 0;
        var updatedCount = 0;
        foreach (var excel in furnitureExcels)
        {
            var maxStack = excel.StackableMax > 0 ? (long)excel.StackableMax : 9999L;
            var target = Math.Clamp(requestedStack, 1L, maxStack);

            if (inventoryByUniqueId.TryGetValue(excel.Id, out var existing))
            {
                var next = request.SetExact ? target : Math.Max(existing.StackCount, target);
                if (existing.StackCount != next)
                {
                    existing.StackCount = next;
                    updatedCount++;
                }
            }
            else
            {
                db.Furnitures.Add(new FurnitureDBServer
                {
                    AccountServerId = account.ServerId,
                    UniqueId = excel.Id,
                    Location = FurnitureLocation.Inventory,
                    CafeDBId = 0,
                    ItemDeploySequence = 0,
                    StackCount = target
                });
                addedCount++;
            }
        }

        await db.SaveChangesAsync();

        var ownedUniqueCount = await db.Furnitures
            .Where(f => f.AccountServerId == account.ServerId)
            .Select(f => f.UniqueId)
            .Distinct()
            .CountAsync();

        return Ok(new
        {
            success = true,
            totalFurnitures = furnitureExcels.Count,
            addedCount,
            updatedCount,
            ownedUniqueCount,
            stackCount = requestedStack
        });
    }

    [HttpGet("/api/trainer/raids")]
    public async Task<IActionResult> GetRaids([FromQuery] long uid = 0)
    {
        var etc = BuildLocalizeEtcZhMap();
        var chars = _excel.GetTable<CharacterExcelT>()
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var grounds = _excel.GetTable<GroundExcelT>()
            .GroupBy(g => g.Id)
            .ToDictionary(g => g.Key, g => g.First());

        var raidStages = _excel.GetTable<RaidStageExcelT>();
        var raidNormalByGroup = raidStages
            .Where(s => s.Difficulty == Difficulty.Normal && !string.IsNullOrEmpty(s.RaidBossGroup))
            .GroupBy(s => s.RaidBossGroup)
            .ToDictionary(g => g.Key, g => g.First());
        var raidInsaneByGroup = raidStages
            .Where(s => s.Difficulty == Difficulty.Insane && !string.IsNullOrEmpty(s.RaidBossGroup))
            .GroupBy(s => s.RaidBossGroup)
            .ToDictionary(g => g.Key, g => g.First());

        var eraidStages = _excel.GetTable<EliminateRaidStageExcelT>();
        var eraidNormalByGroup = eraidStages
            .Where(s => s.Difficulty == Difficulty.Normal && !string.IsNullOrEmpty(s.RaidBossGroup))
            .GroupBy(s => s.RaidBossGroup)
            .ToDictionary(g => g.Key, g => g.First());
        var eraidInsaneByGroup = eraidStages
            .Where(s => s.Difficulty == Difficulty.Insane && !string.IsNullOrEmpty(s.RaidBossGroup))
            .GroupBy(s => s.RaidBossGroup)
            .ToDictionary(g => g.Key, g => g.First());

        var mfrStages = _excel.GetTable<MultiFloorRaidStageExcelT>();
        var tadExcels = _excel.GetTable<TimeAttackDungeonExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());

        string ResolveBossZh(long charId, string rawGroup)
        {
            if (charId > 0 && chars.TryGetValue(charId, out var c))
            {
                var locName = ResolveName(etc, c.LocalizeEtcId, null);
                if (!string.IsNullOrWhiteSpace(locName) && !locName.StartsWith('#'))
                    return locName;
            }
            var head = rawGroup.Contains('_') ? rawGroup[..rawGroup.IndexOf('_')] : rawGroup;
            return head;
        }

        static string TerrainZh(string? raw) => raw switch
        {
            "Outdoor" => "室外",
            "Indoor" => "室内",
            "Street" => "市街",
            _ => raw ?? ""
        };

        static string ArmorZh(string? raw) => raw switch
        {
            "LightArmor" => "轻装甲",
            "HeavyArmor" => "重装甲",
            "Unarmed" => "特殊装甲",
            "ElasticArmor" => "弹力装甲",
            _ => raw ?? ""
        };

        static string BulletZh(string? raw) => raw switch
        {
            "Explosion" => "爆发",
            "Pierce" => "贯穿",
            "Mystic" => "神秘",
            "Sonic" => "振动",
            "Normal" => "普通",
            _ => raw ?? ""
        };

        static string DrillTypeZh(string? raw) => raw switch
        {
            "Shooting" => "射击演习",
            "Defense" => "防御演习",
            "Destruction" => "突破演习",
            "Escort" => "护卫演习",
            _ => raw ?? ""
        };

        var total = _excel.GetTable<RaidSeasonManageExcelT>()
            .OrderByDescending(s => s.SeasonId)
            .Select(s =>
            {
                var grp = s.OpenRaidBossGroup?.FirstOrDefault() ?? "";
                raidNormalByGroup.TryGetValue(grp, out var st);
                raidInsaneByGroup.TryGetValue(grp, out var stInsane);
                CharacterExcelT? cNormal = st != null && chars.TryGetValue(st.RaidCharacterId, out var cn) ? cn : null;
                CharacterExcelT? cInsane = stInsane != null && chars.TryGetValue(stInsane.RaidCharacterId, out var ci) ? ci : cNormal;
                GroundExcelT? g = st != null && grounds.TryGetValue(st.GroundId, out var gr) ? gr : null;

                var terrainRaw = g?.StageTopography.ToString() ?? (grp.Contains("Indoor") ? "Indoor" : grp.Contains("Street") ? "Street" : "Outdoor");
                var armorRaw = cNormal?.ArmorType.ToString() ?? "";
                var attackRaw = cInsane?.BulletType.ToString() ?? "";

                return new
                {
                    seasonId = s.SeasonId,
                    seasonDisplay = s.SeasonDisplay,
                    bossGroup = grp,
                    bossName = ResolveBossZh(st?.RaidCharacterId ?? 0, grp),
                    terrain = TerrainZh(terrainRaw),
                    terrainRaw,
                    armor = ArmorZh(armorRaw),
                    armorRaw,
                    attack = BulletZh(attackRaw),
                    start = s.SeasonStartData ?? "",
                    end = s.SeasonEndData ?? "",
                };
            })
            .ToList();

        var grand = _excel.GetTable<EliminateRaidSeasonManageExcelT>()
            .OrderByDescending(s => s.SeasonId)
            .Select(s =>
            {
                var groups = new[] { s.OpenRaidBossGroup01, s.OpenRaidBossGroup02, s.OpenRaidBossGroup03 }
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .ToList();
                var primary = groups.FirstOrDefault() ?? "";
                eraidNormalByGroup.TryGetValue(primary, out var st);
                eraidInsaneByGroup.TryGetValue(primary, out var stInsane);
                CharacterExcelT? cInsane = stInsane != null && chars.TryGetValue(stInsane.RaidCharacterId, out var ci) ? ci : null;
                GroundExcelT? g = st != null && grounds.TryGetValue(st.GroundId, out var gr) ? gr : null;

                var terrainRaw = g?.StageTopography.ToString() ?? (primary.Contains("Indoor") ? "Indoor" : primary.Contains("Street") ? "Street" : "Outdoor");
                var armorPairs = groups.Select(grp =>
                {
                    var suffix = grp.Contains('_') ? grp[(grp.LastIndexOf('_') + 1)..] : "";
                    return new { raw = suffix, label = ArmorZh(suffix) };
                }).ToList();

                return new
                {
                    seasonId = s.SeasonId,
                    seasonDisplay = s.SeasonDisplay,
                    bossGroups = groups,
                    bossName = ResolveBossZh(st?.RaidCharacterId ?? 0, primary),
                    terrain = TerrainZh(terrainRaw),
                    terrainRaw,
                    armors = armorPairs,
                    attack = BulletZh(cInsane?.BulletType.ToString()),
                    start = s.SeasonStartData ?? "",
                    end = s.SeasonEndData ?? "",
                };
            })
            .ToList();

        var drill = _excel.GetTable<TimeAttackDungeonSeasonManageExcelT>()
            .OrderByDescending(s => s.Id)
            .Select(s =>
            {
                tadExcels.TryGetValue(s.DungeonId, out var d);
                var rawType = d?.TimeAttackDungeonType.ToString() ?? "";
                return new
                {
                    seasonId = s.Id,
                    dungeonId = s.DungeonId,
                    bossName = string.IsNullOrWhiteSpace(rawType) ? $"演习 #{s.DungeonId}" : DrillTypeZh(rawType),
                    rawType,
                    start = s.StartDate ?? "",
                    end = s.EndDate ?? "",
                };
            })
            .ToList();

        var final = _excel.GetTable<MultiFloorRaidSeasonManageExcelT>()
            .OrderByDescending(s => s.SeasonId)
            .Select(s =>
            {
                var grp = s.OpenRaidBossGroupId ?? "";
                var st = mfrStages.FirstOrDefault(x => x.BossGroupId == grp);
                CharacterExcelT? c = st != null && chars.TryGetValue(st.RaidCharacterId, out var ch) ? ch : null;
                GroundExcelT? g = st != null && grounds.TryGetValue(st.GroundId, out var gr) ? gr : null;
                return new
                {
                    seasonId = s.SeasonId,
                    bossGroup = grp,
                    bossName = ResolveBossZh(st?.RaidCharacterId ?? 0, grp),
                    terrain = TerrainZh(g?.StageTopography.ToString()),
                    armor = ArmorZh(c?.ArmorType.ToString()),
                    start = s.SeasonStartDate ?? "",
                    end = s.SeasonEndDate ?? "",
                };
            })
            .ToList();

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = uid > 0
            ? await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == uid)
            : await db.Accounts.Where(a => a.DevId == null).OrderBy(a => a.ServerId).FirstOrDefaultAsync();

        return Ok(new
        {
            total,
            grand,
            drill,
            final,
            current = account == null ? null : new
            {
                total = account.ContentInfo.RaidDataInfo.SeasonId,
                grand = account.ContentInfo.EliminateRaidDataInfo.SeasonId,
                drill = account.ContentInfo.TimeAttackDungeonDataInfo.SeasonId,
                final = account.ContentInfo.MultiFloorRaidDataInfo.SeasonId,
            }
        });
    }

    public sealed class SetRaidSeasonRequest
    {
        public long AccountServerId { get; set; }
        public string Type { get; set; } = "";
        public long SeasonId { get; set; }
        public bool RefillTickets { get; set; } = false;
    }

    [HttpPost("/api/trainer/raids/season")]
    public async Task<IActionResult> SetRaidSeason([FromBody] SetRaidSeasonRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.SeasonId <= 0 || string.IsNullOrWhiteSpace(request.Type))
            return BadRequest(new { error = "AccountServerId, Type, and SeasonId are required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        var normalized = request.Type.Trim().ToLowerInvariant();
        try
        {
            switch (normalized)
            {
                case "total":
                case "raid":
                case "raids":
                    if (!_excel.GetTable<RaidSeasonManageExcelT>().Any(x => x.SeasonId == request.SeasonId))
                        return BadRequest(new { error = $"总力战赛季 {request.SeasonId} 不存在" });
                    await ContentGM.SetRaidSeason(db, account, _excel, request.SeasonId);
                    normalized = "total";
                    break;

                case "grand":
                case "eraid":
                case "eliminateraid":
                case "eliminateraids":
                    if (!_excel.GetTable<EliminateRaidSeasonManageExcelT>().Any(x => x.SeasonId == request.SeasonId))
                        return BadRequest(new { error = $"大决战赛季 {request.SeasonId} 不存在" });
                    await ContentGM.SetEliminateRaidSeason(db, account, _excel, request.SeasonId);
                    normalized = "grand";
                    break;

                case "drill":
                case "tad":
                case "timeattackdungeons":
                    if (!_excel.GetTable<TimeAttackDungeonSeasonManageExcelT>().Any(x => x.Id == request.SeasonId))
                        return BadRequest(new { error = $"综合战术考试赛季 {request.SeasonId} 不存在" });
                    await ContentGM.SetTimeAttackDungeonSeason(db, account, request.SeasonId);
                    normalized = "drill";
                    break;

                case "final":
                case "mfr":
                case "multifloorraids":
                    if (!_excel.GetTable<MultiFloorRaidSeasonManageExcelT>().Any(x => x.SeasonId == request.SeasonId))
                        return BadRequest(new { error = $"制约解除决战赛季 {request.SeasonId} 不存在" });
                    await ContentGM.SetMultiFloorRaidSeason(db, account, request.SeasonId);
                    normalized = "final";
                    break;

                default:
                    return BadRequest(new { error = $"未知赛季类型: {request.Type}" });
            }

            if (request.RefillTickets)
            {
                var currencies = await db.Currencies.FirstOrDefaultAsync(c => c.AccountServerId == account.ServerId);
                if (currencies != null)
                {
                    var now = account.GameSettings.ServerDateTime();
                    if (normalized == "total")
                    {
                        currencies.CurrencyDict[CurrencyTypes.RaidTicket] = 99;
                        currencies.UpdateTimeDict[CurrencyTypes.RaidTicket] = now;
                    }
                    else if (normalized == "grand")
                    {
                        foreach (var tk in new[] { CurrencyTypes.EliminateTicketA, CurrencyTypes.EliminateTicketB, CurrencyTypes.EliminateTicketC, CurrencyTypes.EliminateTicketD })
                        {
                            currencies.CurrencyDict[tk] = 99;
                            currencies.UpdateTimeDict[tk] = now;
                        }
                    }
                    else if (normalized == "drill")
                    {
                        currencies.CurrencyDict[CurrencyTypes.TimeAttackDungeonTicket] = 99;
                        currencies.UpdateTimeDict[CurrencyTypes.TimeAttackDungeonTicket] = now;
                    }
                    await db.SaveChangesAsync();
                }
            }
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }

        return Ok(new
        {
            success = true,
            type = normalized,
            seasonId = request.SeasonId,
            current = new
            {
                total = account.ContentInfo.RaidDataInfo.SeasonId,
                grand = account.ContentInfo.EliminateRaidDataInfo.SeasonId,
                drill = account.ContentInfo.TimeAttackDungeonDataInfo.SeasonId,
                final = account.ContentInfo.MultiFloorRaidDataInfo.SeasonId,
            }
        });
    }

    [HttpGet("/api/trainer/events")]
    public IActionResult GetEvents()
    {
        var loc = BuildLocalizeZhMap();
        var etc = BuildLocalizeEtcZhMap();
        var charNames = _excel.GetTable<CharacterExcelT>()
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => ResolveName(etc, g.First().LocalizeEtcId, g.First().DevName));
        var bonuses = _excel.GetTable<EventContentCharacterBonusExcelT>()
            .GroupBy(b => b.EventContentId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var stageCounts = _excel.GetTable<EventContentStageExcelT>()
            .GroupBy(s => s.EventContentId)
            .ToDictionary(g => g.Key, g => g.Count());

        var events = _excel.GetTable<EventContentSeasonExcelT>()
            .GroupBy(s => s.EventContentId)
            .Select(g =>
            {
                var head = g.FirstOrDefault(s => s.EventContentType == EventContentType.Stage) ?? g.First();
                var types = g.Select(s => s.EventContentType.ToString()).Distinct().ToList();

                using var hasher = XXHash32.Create();
                hasher.ComputeHash(Encoding.UTF8.GetBytes(head.Name ?? ""));
                loc.TryGetValue(hasher.HashUInt32, out var localized);

                var source = head.OriginalEventContentId > 0 ? head.OriginalEventContentId : g.Key;
                var students = (bonuses.GetValueOrDefault(source) ?? [])
                    .OrderByDescending(b => b.BonusPercentage.Count > 0 ? b.BonusPercentage.Max() : 0)
                    .ThenBy(b => b.CharacterId)
                    .Select(b => charNames.GetValueOrDefault(b.CharacterId))
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct()
                    .Take(4)
                    .ToList();

                return new
                {
                    id = g.Key,
                    name = string.IsNullOrWhiteSpace(localized) ? $"活动 #{g.Key}" : localized,
                    key = head.Name,
                    isReturn = g.Any(s => s.IsReturn),
                    rail = g.Any(s => s.EventDisplay && s.EventContentReleaseType == EventContentReleaseType.None),
                    releaseType = head.EventContentReleaseType.ToString(),
                    stages = stageCounts.GetValueOrDefault(source),
                    types,
                    students,
                    open = head.EventContentOpenTime ?? "",
                    close = head.EventContentCloseTime ?? "",
                    enabled = EventScheduleService.Enabled.Contains(g.Key),
                };
            })
            .OrderByDescending(e => e.id)
            .ToList();

        return Ok(new { events, enabled = EventScheduleService.Enabled.OrderBy(x => x) });
    }

    public sealed class SetIdsRequest
    {
        public List<long>? Enabled { get; set; }
    }

    [HttpPost("/api/trainer/events/schedule")]
    public IActionResult SetEventSchedule([FromBody] SetIdsRequest request)
    {
        try
        {
            var written = EventScheduleService.Set(request.Enabled ?? [], _excel);
            return Ok(new { success = true, rows = written, enabled = EventScheduleService.Enabled.OrderBy(x => x) });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }
    }

    [HttpGet("/api/trainer/recruits")]
    public IActionResult GetRecruits()
    {
        var etc = BuildLocalizeEtcZhMap();
        var charNames = _excel.GetTable<CharacterExcelT>()
            .GroupBy(c => c.Id)
            .ToDictionary(g => g.Key, g => ResolveName(etc, g.First().LocalizeEtcId, g.First().DevName));
        var gachaLoc = _excel.GetTable<LocalizeGachaShopExcelT>()
            .GroupBy(x => x.GachaShopId)
            .ToDictionary(g => g.Key, g => g.First());
        var recommended = RecruitScheduleService.GetAllPlayableBannerIds(_excel, includeWeeklyDuplicates: false).ToHashSet();

        var banners = _excel.GetTable<ShopRecruitExcelT>()
            .Select(b =>
            {
                gachaLoc.TryGetValue(b.Id, out var loc);
                var tabName = loc != null ? FirstNonBlank(loc.TabNameTw, loc.TabNameEn, loc.TabNameJp, loc.TabNameKr) : "";
                var title = loc != null ? FirstNonBlank(loc.TitleNameTw, loc.TitleNameEn, loc.TitleNameJp, loc.TitleNameKr) : "";
                return new
                {
                    id = b.Id,
                    category = b.CategoryType.ToString(),
                    displayTag = b.DisplayTag.ToString(),
                    tabName,
                    title,
                    devName = b.GoodsDevName ?? "",
                    displayOrder = b.DisplayOrder,
                    bannerPath = b.GachaBannerPath ?? "",
                    linkedBannerId = b.LinkedRobbyBannerId,
                    tokenId = b.DirectPayInvisibleTokenId,
                    saleFrom = b.SalePeriodFrom ?? "",
                    saleTo = b.SalePeriodTo ?? "",
                    isLegacy = b.IsLegacy,
                    isNewbie = b.IsNewbie,
                    isSelect = b.IsSelectRecruit,
                    isPlayable = RecruitScheduleService.IsPlayableBanner(b),
                    isRecommended = recommended.Contains(b.Id),
                    enabled = RecruitScheduleService.Enabled.Contains(b.Id),
                    featured = (b.InfoCharacterId ?? [])
                        .Select(id => new { id, name = charNames.TryGetValue(id, out var n) ? n : $"学生 #{id}" })
                        .ToList(),
                };
            })
            .OrderByDescending(b => b.isRecommended)
            .ThenByDescending(b => b.id)
            .ToList();

        return Ok(new
        {
            banners,
            enabled = RecruitScheduleService.Enabled.OrderBy(x => x),
            recommended = recommended.OrderBy(x => x)
        });
    }

    public sealed class EnableAllRecruitsRequest
    {
        public bool IncludeDuplicates { get; set; } = false;
    }

    [HttpPost("/api/trainer/recruits/enable-all")]
    public IActionResult EnableAllRecruits([FromBody] EnableAllRecruitsRequest? request = null)
    {
        try
        {
            var ids = RecruitScheduleService.GetAllPlayableBannerIds(_excel, includeWeeklyDuplicates: request?.IncludeDuplicates ?? false);
            var written = RecruitScheduleService.Set(ids, _excel);
            return Ok(new { success = true, rows = written, enabled = RecruitScheduleService.Enabled.OrderBy(x => x) });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }
    }

    [HttpPost("/api/trainer/recruits/schedule")]
    public IActionResult SetRecruitSchedule([FromBody] SetIdsRequest request)
    {
        try
        {
            var written = RecruitScheduleService.Set(request.Enabled ?? [], _excel);
            return Ok(new { success = true, rows = written, enabled = RecruitScheduleService.Enabled.OrderBy(x => x) });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }
    }

    [HttpGet("/api/trainer/cashshop")]
    public IActionResult GetCashShop([FromQuery] string? search = null, [FromQuery] int limit = 400)
    {
        var etc = BuildLocalizeEtcZhMap();
        var itemNames = _excel.GetTable<ItemExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => ResolveName(etc, g.First().LocalizeEtcId, g.First().Icon));

        var products = _excel.GetTable<ProductExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var monthlies = _excel.GetTable<ProductMonthlyExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var battlePasses = _excel.GetTable<ProductBattlePassExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var selects = _excel.GetTable<ProductSelectExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());

        string FormatParcels(List<ParcelType>? types, List<long>? ids, List<long>? amounts)
        {
            if (types == null || ids == null || amounts == null || types.Count == 0)
                return "";
            var n = Math.Min(types.Count, Math.Min(ids.Count, amounts.Count));
            var parts = new List<string>(n);
            for (var i = 0; i < n; i++)
            {
                if (types[i] == ParcelType.None) continue;
                var label = types[i] switch
                {
                    ParcelType.Currency => ((CurrencyTypes)ids[i]).ToString(),
                    ParcelType.Item => itemNames.GetValueOrDefault(ids[i], $"Item#{ids[i]}"),
                    _ => $"{types[i]}#{ids[i]}"
                };
                parts.Add($"{label}×{amounts[i]}");
            }
            return string.Join(", ", parts);
        }

        var rows = _excel.GetTable<ShopCashExcelT>().Select(sc =>
        {
            string summary = "";
            if (products.TryGetValue(sc.CashProductId, out var p))
                summary = FormatParcels(p.ParcelType, p.ParcelId, p.ParcelAmount);
            else if (monthlies.TryGetValue(sc.CashProductId, out var m))
                summary = $"[月卡] {FormatParcels(m.ParcelType, m.ParcelId, m.ParcelAmount)}";
            else if (battlePasses.TryGetValue(sc.CashProductId, out var bp))
                summary = $"[战令] {FormatParcels(bp.ParcelType, bp.ParcelId, bp.ParcelAmount)}";
            else if (selects.TryGetValue(sc.CashProductId, out var sel))
                summary = $"[自选] {FormatParcels(sel.ParcelType, sel.ParcelId, sel.ParcelAmount)}";

            return new
            {
                id = sc.Id,
                cashProductId = sc.CashProductId,
                name = ResolveName(etc, sc.LocalizeEtcId, $"礼包 #{sc.Id}"),
                category = sc.CategoryType.ToString(),
                packageType = sc.PackageType.ToString(),
                saleFrom = sc.SalePeriodFrom ?? "",
                saleTo = sc.SalePeriodTo ?? "",
                summary
            };
        });

        // Official 1.96 Banner 90080007 (DisplayTag=13 IsNotForSale) uses Item 913000003 with no ShopCash row;
        // surface it in Cash Shop search too so searching "庆典"/"选择" finds it immediately.
        var fesTicket = _excel.GetTable<ItemExcelT>().FirstOrDefault(x => x.Id == BillingHandler.FesSelectTicketItemId);
        if (fesTicket != null)
        {
            rows = rows.Prepend(new
            {
                id = BillingHandler.FesSelectTicketItemId,
                cashProductId = BillingHandler.FesSelectTicketItemId,
                name = $"{ResolveName(etc, fesTicket.LocalizeEtcId, "[特別] 慶典★3學生選擇券")}（官服非卖/邮件赠品）",
                category = "SpecialGift",
                packageType = "SpecialTicket",
                saleFrom = "2026-11-10 11:00:00",
                saleTo = "2026-12-15 10:59:59",
                summary = "可任选 13 名庆典 FES ★3 学生 ×1（支持直发背包或发邮件）"
            });
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            rows = rows.Where(r =>
                r.name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.id.ToString().Contains(q));
        }

        return Ok(rows.OrderBy(r => r.id == BillingHandler.FesSelectTicketItemId ? 0L : r.id).Take(Math.Clamp(limit, 1, 1000)).ToList());
    }

    public sealed class CashShopShelfRequest
    {
        public bool ShelveAll { get; set; } = true;
    }

    [HttpPost("/api/trainer/cashshop/shelf")]
    public IActionResult SetCashShopShelf([FromBody] CashShopShelfRequest? request)
    {
        try
        {
            var shelveAll = request?.ShelveAll ?? true;
            var written = CashShopScheduleService.Set(shelveAll, _excel);
            return Ok(new
            {
                success = true,
                shelveAll = CashShopScheduleService.ShelveAll,
                rows = written,
                shelvedCount = CashShopScheduleService.LastShelvedCount
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }
    }

    public sealed class GrantCashShopRequest
    {
        public long AccountServerId { get; set; }
        public long ShopCashId { get; set; }
        public int Count { get; set; } = 1;
        public bool SendToMail { get; set; } = true;
    }

    [HttpPost("/api/trainer/cashshop/grant")]
    public async Task<IActionResult> GrantCashShop([FromBody] GrantCashShopRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.ShopCashId <= 0)
            return BadRequest(new { error = "AccountServerId and ShopCashId are required" });

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync();
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
            if (account == null)
                return NotFound(new { error = "Account not found" });

            var count = Math.Clamp(request.Count, 1, 100);
            if (request.ShopCashId == BillingHandler.FesSelectTicketItemId)
            {
                if (request.SendToMail)
                {
                    var mail = await BillingHandler.DeliverSpecialTicketToMailAsync(
                        db, account, _excel, BillingHandler.FesSelectTicketItemId, count);
                    return Ok(new
                    {
                        success = true,
                        mode = "mail",
                        mailServerId = mail.ServerId,
                        shopCashId = request.ShopCashId,
                        count,
                        granted = new[] { new { type = ParcelType.Item.ToString(), id = BillingHandler.FesSelectTicketItemId, amount = (long)count } }
                    });
                }

                await _parcelHandler.BuildParcel(db, account, new ParcelResult(ParcelType.Item, BillingHandler.FesSelectTicketItemId, count));
                await db.SaveChangesAsync();
                return Ok(new
                {
                    success = true,
                    mode = "inventory",
                    shopCashId = request.ShopCashId,
                    count,
                    granted = new[] { new { type = ParcelType.Item.ToString(), id = BillingHandler.FesSelectTicketItemId, amount = (long)count } }
                });
            }

            if (request.SendToMail)
            {
                var mail = await BillingHandler.DeliverCashShopProductToMailAsync(
                    db, account, _excel, request.ShopCashId, selectionDBs: null, repeatCount: count);
                if (mail == null)
                    return NotFound(new { error = $"Cash shop product {request.ShopCashId} not found" });

                return Ok(new
                {
                    success = true,
                    mode = "mail",
                    mailServerId = mail.ServerId,
                    shopCashId = request.ShopCashId,
                    count,
                    granted = (mail.ParcelInfos ?? []).Select(p => new
                    {
                        type = p.Key.Type.ToString(),
                        id = p.Key.Id,
                        amount = p.Amount
                    })
                });
            }

            var result = await BillingHandler.GrantCashShopProductAsync(
                db, account, _excel, _parcelHandler, request.ShopCashId, selectionDBs: null, repeatCount: count);
            await db.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                mode = "inventory",
                shopCashId = request.ShopCashId,
                count,
                granted = (result.ParcelForMission ?? []).Select(p => new
                {
                    type = p.Key.Type.ToString(),
                    id = p.Key.Id,
                    amount = p.Amount
                })
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.GetBaseException().Message });
        }
    }

    public sealed class GrantSpecialTicketRequest
    {
        public long AccountServerId { get; set; }
        public long ItemUniqueId { get; set; }
        public int Count { get; set; } = 1;
        public bool SendToMail { get; set; } = true;
    }

    [HttpPost("/api/trainer/special-ticket/grant")]
    public async Task<IActionResult> GrantSpecialTicket([FromBody] GrantSpecialTicketRequest request)
    {
        if (request == null || request.AccountServerId <= 0 || request.ItemUniqueId <= 0)
            return BadRequest(new { error = "AccountServerId and ItemUniqueId are required" });

        var itemExcel = _excel.GetTable<ItemExcelT>().FirstOrDefault(x => x.Id == request.ItemUniqueId);
        if (itemExcel == null)
            return NotFound(new { error = $"Item {request.ItemUniqueId} not found in ItemExcel" });

        var count = Math.Clamp(request.Count, 1, 100);
        await using var db = await _dbFactory.CreateDbContextAsync();
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.ServerId == request.AccountServerId);
        if (account == null)
            return NotFound(new { error = "Account not found" });

        if (request.SendToMail)
        {
            var mail = await BillingHandler.DeliverSpecialTicketToMailAsync(
                db, account, _excel, request.ItemUniqueId, count);
            return Ok(new
            {
                success = true,
                mode = "mail",
                mailServerId = mail.ServerId,
                itemUniqueId = request.ItemUniqueId,
                count
            });
        }

        await _parcelHandler.BuildParcel(db, account, new ParcelResult(ParcelType.Item, request.ItemUniqueId, count));
        await db.SaveChangesAsync();
        var total = await db.Items
            .Where(i => i.AccountServerId == account.ServerId && i.UniqueId == request.ItemUniqueId)
            .SumAsync(i => i.StackCount);
        return Ok(new
        {
            success = true,
            mode = "inventory",
            itemUniqueId = request.ItemUniqueId,
            count,
            stackCount = total
        });
    }

    public sealed class ResetShopRequest
    {
        public long AccountServerId { get; set; }
    }

    [HttpPost("/api/trainer/shop/reset")]
    public async Task<IActionResult> ResetShopLimits([FromBody] ResetShopRequest request)
    {
        if (request == null || request.AccountServerId <= 0)
            return BadRequest(new { error = "AccountServerId is required" });

        await using var db = await _dbFactory.CreateDbContextAsync();
        var rows = await db.ShopPurchaseHistories
            .Where(x => x.AccountServerId == request.AccountServerId)
            .ToListAsync();
        db.ShopPurchaseHistories.RemoveRange(rows);
        await db.SaveChangesAsync();
        return Ok(new { success = true, cleared = rows.Count });
    }

    [HttpGet("/api/trainer/static/students")]
    public IActionResult GetStudentsZh([FromQuery] string? search = null, [FromQuery] int limit = 500)
    {
        var etc = BuildLocalizeEtcZhMap();
        var rows = _excel.GetTable<CharacterExcelT>()
            .Where(x => x.IsPlayable && x.IsPlayableCharacter && !x.IsNPC && !x.IsDummy)
            .Select(x => new
            {
                id = x.Id,
                name = ResolveName(etc, x.LocalizeEtcId, x.DevName),
                devName = x.DevName ?? "",
                defaultStar = x.DefaultStarGrade,
                elephId = x.CharacterPieceItemId,
            });

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            rows = rows.Where(x =>
                x.name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.devName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.id.ToString().Contains(q));
        }

        return Ok(rows.OrderBy(x => x.id).Take(Math.Clamp(limit, 1, 2000)).ToList());
    }

    [HttpGet("/api/trainer/static/items")]
    public IActionResult GetItemsZh([FromQuery] string? search = null, [FromQuery] int limit = 300)
    {
        var etc = BuildLocalizeEtcZhMap();
        var rows = _excel.GetTable<ItemExcelT>()
            .Select(x => new
            {
                id = x.Id,
                name = ResolveName(etc, x.LocalizeEtcId, x.Icon),
                icon = x.Icon ?? "",
            });

        if (!string.IsNullOrWhiteSpace(search))
        {
            var q = search.Trim();
            rows = rows.Where(x =>
                x.name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.icon.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                x.id.ToString().Contains(q));
        }

        return Ok(rows.OrderBy(x => x.id).Take(Math.Clamp(limit, 1, 1000)).ToList());
    }

    private Dictionary<uint, string> BuildLocalizeZhMap() =>
        _excel.GetTable<LocalizeExcelT>()
            .GroupBy(l => l.Key)
            .ToDictionary(
                g => g.Key,
                g => FirstNonBlank(g.First().Tw, g.First().En, g.First().Jp, g.First().Kr));

    private Dictionary<uint, string> BuildLocalizeEtcZhMap() =>
        _excel.GetTable<LocalizeEtcExcelT>()
            .GroupBy(x => x.Key)
            .ToDictionary(
                g => g.Key,
                g => FirstNonBlank(g.First().NameTw, g.First().NameEn, g.First().NameJp, g.First().NameKr));

    private static string FirstNonBlank(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return "";
    }

    private static string ResolveName(Dictionary<uint, string> loc, uint localizeId, string? fallback)
    {
        if (loc.TryGetValue(localizeId, out var n) && !string.IsNullOrWhiteSpace(n))
            return n;
        return string.IsNullOrWhiteSpace(fallback) ? $"#{localizeId}" : fallback;
    }
}
