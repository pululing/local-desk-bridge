using System.Text.Json;
using AutoMapper;
using BlueArchiveAPI.Configuration;
using BlueArchiveAPI.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Controllers;
using Shittim_Server.Core;
using Shittim_Server.Managers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class TrainerQuickToolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-quicktools-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;
    private readonly string? _originalSqlKeyEnv = Environment.GetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY");

    public TrainerQuickToolsTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        ExcelTableService.DumpedDir = _originalDumpedDir;
        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", _originalSqlKeyEnv);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [Fact]
    public void AllQuickToolIdsExistAndChoiceBoxesResolveValidRecipesIn196()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var items = excels.GetTable<ItemExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var recipes = excels.GetTable<RecipeExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());
        var selectionGroups = excels.GetTable<RecipeSelectionGroupExcelT>()
            .GroupBy(x => x.RecipeSelectionGroupId)
            .ToDictionary(g => g.Key, g => g.Count());

        Assert.True(items.TryGetValue(TrainerController.BeautifulBouquetItemUniqueId, out var bouquet));
        Assert.Equal(ItemCategory.Favor, bouquet.ItemCategory);
        Assert.Equal(999999, bouquet.StackableMax);

        var allBoxes = TrainerController.OopartsChoiceBoxItemIds
            .Concat(TrainerController.EquipmentBlueprintChoiceBoxItemIds)
            .ToList();
        Assert.Equal(13, allBoxes.Count);

        foreach (var boxId in allBoxes)
        {
            Assert.True(items.TryGetValue(boxId, out var box), $"Choice box {boxId} missing from ItemExcel");
            Assert.Equal(ItemCategory.Consumable, box.ItemCategory);
            Assert.True(recipes.TryGetValue(box.UsingResultId, out var recipe), $"Choice box {boxId} missing RecipeExcel {box.UsingResultId}");
            Assert.True(
                selectionGroups.TryGetValue(recipe.RecipeSelectionGroupId, out var optionCount) && optionCount > 0,
                $"Choice box {boxId} has empty RecipeSelectionGroup {recipe.RecipeSelectionGroupId}");
        }

        var furnitures = excels.GetTable<FurnitureExcelT>().Select(f => f.Id).Distinct().ToList();
        Assert.Equal(1100, furnitures.Count);
    }

    [Fact]
    public async Task TrainerQuickTools_AdjustsBouquetOopartsEquipmentBoxesAndReportsInState()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var dbPath = Path.Combine(_dir, "quick_items.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);
        await using (var initDb = await factory.CreateDbContextAsync())
        {
            initDb.Database.EnsureCreated();
            initDb.Accounts.Add(new AccountDBServer { ServerId = 1, Nickname = "Sensei", Level = 90 });
            initDb.Currencies.Add(new AccountCurrencyDBServer(1));
            // Seed duplicate rows for Beautiful Bouquet to test consolidation.
            initDb.Items.Add(new ItemDBServer { AccountServerId = 1, UniqueId = TrainerController.BeautifulBouquetItemUniqueId, StackCount = 10 });
            initDb.Items.Add(new ItemDBServer { AccountServerId = 1, UniqueId = TrainerController.BeautifulBouquetItemUniqueId, StackCount = 25 });
            await initDb.SaveChangesAsync();
        }

        var controller = new TrainerController(factory, excels, new ParcelHandler(excels, Mapper), new DummyLifetime());

        // Set Beautiful Bouquet (with overflow > StackableMax=999999 to verify clamp), 4 Ooparts boxes, and 9 Equipment boxes.
        var batch = new Dictionary<long, long>
        {
            [TrainerController.BeautifulBouquetItemUniqueId] = 2_000_000,
            [150008] = 111,
            [150009] = 222,
            [150010] = 333,
            [150011] = 444,
        };
        foreach (var eqBoxId in TrainerController.EquipmentBlueprintChoiceBoxItemIds)
            batch[eqBoxId] = 777;

        var setRes = Assert.IsType<OkObjectResult>(await controller.SetItemStacksBatch(new TrainerController.BatchItemStackRequest
        {
            AccountServerId = 1,
            Items = batch,
            SetExact = true
        }));
        Assert.NotNull(setRes.Value);

        await using (var checkDb = await factory.CreateDbContextAsync())
        {
            var bouquetRows = await checkDb.Items
                .Where(i => i.AccountServerId == 1 && i.UniqueId == TrainerController.BeautifulBouquetItemUniqueId)
                .ToListAsync();
            Assert.Single(bouquetRows);
            Assert.Equal(999999, bouquetRows[0].StackCount);
        }

        // Verify GET /api/trainer/state reports every tracked item count accurately.
        var stateRes = Assert.IsType<OkObjectResult>(await controller.GetState());
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(stateRes.Value));
        var acc = doc.RootElement.GetProperty("accounts")[0];
        Assert.Equal(999999, acc.GetProperty("beautifulBouquet").GetInt64());
        Assert.Equal(111, acc.GetProperty("oopartsChoiceBoxes").GetProperty("150008").GetInt64());
        Assert.Equal(444, acc.GetProperty("oopartsChoiceBoxes").GetProperty("150011").GetInt64());
        foreach (var eqBoxId in TrainerController.EquipmentBlueprintChoiceBoxItemIds)
            Assert.Equal(777, acc.GetProperty("equipmentChoiceBoxes").GetProperty(eqBoxId.ToString()).GetInt64());

        // Setting a choice box to 0 removes the row cleanly.
        await controller.SetItemStacksBatch(new TrainerController.BatchItemStackRequest
        {
            AccountServerId = 1,
            Items = new Dictionary<long, long> { [150008] = 0 },
            SetExact = true
        });
        await using (var verifyZeroDb = await factory.CreateDbContextAsync())
        {
            Assert.Empty(verifyZeroDb.Items.Where(i => i.AccountServerId == 1 && i.UniqueId == 150008));
        }
    }

    [Fact]
    public async Task TrainerQuickTools_UnlockAllFurnituresPreservesCafePlacementAndHighStacks()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var dbPath = Path.Combine(_dir, "quick_furnitures.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);
        await using (var initDb = await factory.CreateDbContextAsync())
        {
            initDb.Database.EnsureCreated();
            initDb.Accounts.Add(new AccountDBServer { ServerId = 1, Nickname = "Sensei", Level = 90 });
            initDb.Currencies.Add(new AccountCurrencyDBServer(1));
            // Placed Cafe furniture that must NOT be modified.
            initDb.Furnitures.Add(new FurnitureDBServer
            {
                AccountServerId = 1,
                UniqueId = 5,
                Location = FurnitureLocation.Floor,
                CafeDBId = 1,
                PositionX = 3.5f,
                PositionY = 4.5f,
                Rotation = 90f,
                ItemDeploySequence = 1,
                StackCount = 1
            });
            // Pre-existing higher inventory stack that must NOT be downgraded when SetExact=false.
            initDb.Furnitures.Add(new FurnitureDBServer
            {
                AccountServerId = 1,
                UniqueId = 1,
                Location = FurnitureLocation.Inventory,
                CafeDBId = 0,
                ItemDeploySequence = 0,
                StackCount = 500
            });
            await initDb.SaveChangesAsync();
        }

        var controller = new TrainerController(factory, excels, new ParcelHandler(excels, Mapper), new DummyLifetime());

        var firstRes = Assert.IsType<OkObjectResult>(await controller.UnlockAllFurnitures(new TrainerController.UnlockAllFurnituresRequest
        {
            AccountServerId = 1,
            StackCount = 99,
            SetExact = false
        }));
        using (var doc1 = JsonDocument.Parse(JsonSerializer.Serialize(firstRes.Value)))
        {
            Assert.Equal(1100, doc1.RootElement.GetProperty("totalFurnitures").GetInt32());
            Assert.Equal(1099, doc1.RootElement.GetProperty("addedCount").GetInt32());
            Assert.Equal(0, doc1.RootElement.GetProperty("updatedCount").GetInt32());
            Assert.Equal(1100, doc1.RootElement.GetProperty("ownedUniqueCount").GetInt32());
        }

        // Second call with same stackCount must be idempotent.
        var secondRes = Assert.IsType<OkObjectResult>(await controller.UnlockAllFurnitures(new TrainerController.UnlockAllFurnituresRequest
        {
            AccountServerId = 1,
            StackCount = 99,
            SetExact = false
        }));
        using (var doc2 = JsonDocument.Parse(JsonSerializer.Serialize(secondRes.Value)))
        {
            Assert.Equal(0, doc2.RootElement.GetProperty("addedCount").GetInt32());
            Assert.Equal(0, doc2.RootElement.GetProperty("updatedCount").GetInt32());
        }

        await using (var checkDb = await factory.CreateDbContextAsync())
        {
            var placed = checkDb.Furnitures.Single(f => f.AccountServerId == 1 && f.Location == FurnitureLocation.Floor);
            Assert.Equal(5, placed.UniqueId);
            Assert.Equal(1, placed.CafeDBId);
            Assert.Equal(3.5f, placed.PositionX);
            Assert.Equal(4.5f, placed.PositionY);
            Assert.Equal(1, placed.StackCount);

            var inv1 = checkDb.Furnitures.Single(f => f.AccountServerId == 1 && f.Location == FurnitureLocation.Inventory && f.UniqueId == 1);
            Assert.Equal(500, inv1.StackCount);

            var inv5 = checkDb.Furnitures.Single(f => f.AccountServerId == 1 && f.Location == FurnitureLocation.Inventory && f.UniqueId == 5);
            Assert.Equal(99, inv5.StackCount);

            var invTotal = checkDb.Furnitures.Count(f => f.AccountServerId == 1 && f.Location == FurnitureLocation.Inventory);
            Assert.Equal(1100, invTotal);
        }

        var stateRes = Assert.IsType<OkObjectResult>(await controller.GetState());
        using var stateDoc = JsonDocument.Parse(JsonSerializer.Serialize(stateRes.Value));
        var acc = stateDoc.RootElement.GetProperty("accounts")[0];
        Assert.Equal(1100, acc.GetProperty("furnitureOwnedCount").GetInt32());
        Assert.Equal(1100, acc.GetProperty("furnitureTotalCount").GetInt32());
    }

    [Fact]
    public async Task GuaranteedCharacterAppliesExactlyOnceAndPreservesCustomRates()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var tempConfigPath = Path.Combine(_dir, "gacha_config.json");
        var prevOverride = GachaCommand.ConfigPathOverride;

        try
        {
            GachaCommand.ConfigPathOverride = tempConfigPath;
            GachaCommand.ClearCache();

            // Pick a real 3★ SSR character and set custom_rates to 100% SR (0% SSR) so the ONLY way
            // this SSR character can appear is via the one-time guarantee.
            var targetSsr = excels.GetTable<CharacterExcelT>()
                .First(c => c.IsPlayable && c.IsPlayableCharacter && !c.IsNPC && !c.IsDummy && c.Rarity == Rarity.SSR);
            var normalBanner = excels.GetTable<ShopRecruitExcelT>()
                .First(b => b.CategoryType is ShopCategoryType.NormalGacha or ShopCategoryType.PickupGacha or ShopCategoryType.FesGacha
                    && b.TenGachaGoodsId > 0);
            var charsById = excels.GetTable<CharacterExcelT>().GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());

            File.WriteAllText(tempConfigPath, JsonSerializer.Serialize(new
            {
                custom_rates = new Dictionary<string, double> { ["ssr"] = 0, ["sr"] = 100, ["r"] = 0 },
                guaranteed_character = targetSsr.Id
            }));
            GachaCommand.ClearCache();

            Assert.Equal(targetSsr.Id, GachaCommand.GetGuaranteedCharacterId());

            var dbPath = Path.Combine(_dir, "guaranteed_once.sqlite3");
            var factory = new SimpleDbContextFactory(dbPath);
            await using var db = await factory.CreateDbContextAsync();
            db.Database.EnsureCreated();
            var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei", Level = 90 };
            db.Accounts.Add(account);
            db.Currencies.Add(new AccountCurrencyDBServer(1));
            await db.SaveChangesAsync();

            var parcelHandler = new ParcelHandler(excels, Mapper);
            var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
            var req = new ShopBuyGacha3Request
            {
                ShopUniqueId = normalBanner.Id,
                GoodsId = normalBanner.TenGachaGoodsId,
            };

            // Pull #1 (10-pull): slot 0 MUST be targetSsr; slots 1..9 MUST all be SR (guaranteed used only once!).
            var pull1 = await shopManager.ExecuteGacha(db, account, req, gachaAmount: 10);
            Assert.Equal(10, pull1.GachaResults.Count);
            Assert.Equal(targetSsr.Id, pull1.GachaResults[0].CharacterId);
            Assert.All(pull1.GachaResults.Skip(1), r => Assert.Equal(Rarity.SR, charsById[r.CharacterId].Rarity));

            // Immediately cleared in memory AND persisted as null in gacha_config.json (while keeping custom_rates!).
            Assert.Null(GachaCommand.GetGuaranteedCharacterId());
            using (var cfgDoc = JsonDocument.Parse(File.ReadAllText(tempConfigPath)))
            {
                Assert.Equal(JsonValueKind.Null, cfgDoc.RootElement.GetProperty("guaranteed_character").ValueKind);
                Assert.Equal(100, cfgDoc.RootElement.GetProperty("custom_rates").GetProperty("sr").GetDouble());
            }

            // Even after clearing cache and reloading from disk, guarantee stays null and custom_rates stay intact.
            GachaCommand.ClearCache();
            Assert.Null(GachaCommand.GetGuaranteedCharacterId());
            Assert.Equal(100, GachaCommand.GetCustomRates()[2]);

            // Pull #2 (10-pull): ALL 10 slots MUST be SR (targetSsr NEVER repeats!).
            var pull2 = await shopManager.ExecuteGacha(db, account, req, gachaAmount: 10);
            Assert.Equal(10, pull2.GachaResults.Count);
            Assert.All(pull2.GachaResults, r => Assert.Equal(Rarity.SR, charsById[r.CharacterId].Rarity));
            Assert.DoesNotContain(pull2.GachaResults, r => r.CharacterId == targetSsr.Id);
        }
        finally
        {
            GachaCommand.ConfigPathOverride = prevOverride;
            GachaCommand.ClearCache();
        }
    }

    [Fact]
    public async Task FavorExpService_Matches196GiftMultipliersAndLevelsHoshinoArmedFrom70To100()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var itemsById = excels.GetTable<ItemExcelT>().GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());

        // Verify live parsing of 1.96 constcommonexceltable.bytes (slot 108 via global-metadata.dat) without fallback.
        var parsedCommonTags = FavorExpService.TryReadCommonFavorItemTagsFromBytes(
            Path.Join(ExcelTableService.DumpedDir, "Excel", "constcommonexceltable.bytes"));
        Assert.NotNull(parsedCommonTags);
        Assert.Equal([Tag.BC, Tag.Bc, Tag.ew], parsedCommonTags);

        // Exact 1.96 gift favor EXP checks:
        // - 5997 Beautiful Bouquet: StackFunc=60, Tags=[BC,Bc,ew] -> 4x = 240 for all students
        // - 5999 Shiny Bouquet: StackFunc=20, Tags=[BC,Bc] -> 3x = 60 for all students
        // - 5100 Lace Pillow: StackFunc=60, Tags include BC + Bf + de -> 4x=240 for 10005 Hoshino, 2x=120 for 10000 Aru
        Assert.Equal(240, FavorExpService.CalculateSingleGiftFavorExp(excels, 10098, itemsById[5997]));
        Assert.Equal(240, FavorExpService.CalculateSingleGiftFavorExp(excels, 10000, itemsById[5997]));
        Assert.Equal(60, FavorExpService.CalculateSingleGiftFavorExp(excels, 10098, itemsById[5999]));
        Assert.Equal(240, FavorExpService.CalculateSingleGiftFavorExp(excels, 10005, itemsById[5100]));
        Assert.Equal(120, FavorExpService.CalculateSingleGiftFavorExp(excels, 10000, itemsById[5100]));

        // Reproduce exact user screenshot: 星野(武裝) (10098, 5★) Lv.70 (with 800 EXP) + 659 x 美麗的花束 (5997) -> Lv.100!
        var dbPath = Path.Combine(_dir, "favor_gift_fix.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);
        await using var db = await factory.CreateDbContextAsync();
        db.Database.EnsureCreated();
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei", Level = 90 };
        db.Accounts.Add(account);
        db.Currencies.Add(new AccountCurrencyDBServer(1));
        var hoshinoArmed = new CharacterDBServer
        {
            AccountServerId = 1,
            UniqueId = 10098,
            StarGrade = 5,
            Level = 90,
            FavorRank = 70,
            FavorExp = 800
        };
        var aru3Star = new CharacterDBServer
        {
            AccountServerId = 1,
            UniqueId = 10000,
            StarGrade = 3,
            Level = 90,
            FavorRank = 19,
            // Lv.19 -> Lv.20 requires 255 EXP: old +60 bug stays at Lv.19 (160/255), fixed +240 reaches Lv.20 (340 >= 255) and clamps overflow to 0.
            FavorExp = 100
        };
        var bouquetStack = new ItemDBServer
        {
            AccountServerId = 1,
            UniqueId = 5997,
            StackCount = 8630
        };
        var lastSingleBouquet = new ItemDBServer
        {
            AccountServerId = 1,
            UniqueId = 5996,
            StackCount = 1
        };
        db.Characters.AddRange(hoshinoArmed, aru3Star);
        db.Items.AddRange(bouquetStack, lastSingleBouquet);
        await db.SaveChangesAsync();

        var parcelHandler = new ParcelHandler(excels, Mapper);
        var consumeHandler = new ConsumeHandler(excels, Mapper);
        var cafeManager = new CafeManager(excels, parcelHandler, consumeHandler, Mapper);

        var (consumeRes, parcelRes) = await cafeManager.CafeGiveGift(db, account, new CafeGiveGiftRequest
        {
            CharacterUniqueId = 10098,
            ConsumeRequestDB = new ConsumeRequestDB
            {
                ConsumeItemServerIdAndCounts = new Dictionary<long, long> { [bouquetStack.ServerId] = 659 },
                ConsumeEquipmentServerIdAndCounts = new(),
                ConsumeFurnitureServerIdAndCounts = new()
            }
        });

        Assert.Equal(100, hoshinoArmed.FavorRank);
        Assert.Equal(0, hoshinoArmed.FavorExp);
        Assert.Equal(7971, bouquetStack.StackCount);
        Assert.Equal(7971, consumeRes.UsedItemServerIdAndRemainingCounts[bouquetStack.ServerId]);
        Assert.Equal(100, parcelRes.CharacterDBs!.Single(c => c.UniqueId == 10098).FavorRank);

        // CharacterFavorGrowth consuming the very last item (stack 1 -> removed) on a 3★ Lv.19 student must grant 240 EXP and cap cleanly at 3★ max FavorRank 20.
        var charManager = new CharacterManager(excels, parcelHandler, consumeHandler, Mapper);
        var (updatedAru, _, _) = await charManager.CharacterFavorGrowth(db, account, new CharacterFavorGrowthRequest
        {
            TargetCharacterDBId = aru3Star.ServerId,
            ConsumeItemDBIdsAndCounts = new Dictionary<long, int> { [lastSingleBouquet.ServerId] = 1 }
        });
        Assert.Equal(20, updatedAru.FavorRank);
        Assert.Equal(0, updatedAru.FavorExp);
        Assert.Empty(db.Items.Where(i => i.ServerId == lastSingleBouquet.ServerId));
    }

    [Fact]
    public async Task TrainerQuickTools_AdjustsTitaniumFiringPinWithoutTouchingBoundEquipment()
    {
        var excels = LoadRealExcels();
        if (excels == null)
            return;

        var firingPinExcel = excels.GetTable<EquipmentExcelT>()
            .Single(e => e.Id == TrainerController.TitaniumFiringPinEquipmentUniqueId);
        Assert.Equal(EquipmentCategory.WeaponExpGrowthZ, firingPinExcel.EquipmentCategory);
        Assert.Equal(999999, firingPinExcel.StackableMax);

        var dbPath = Path.Combine(_dir, "firing_pin.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);
        await using (var initDb = await factory.CreateDbContextAsync())
        {
            initDb.Database.EnsureCreated();
            initDb.Accounts.Add(new AccountDBServer { ServerId = 1, Nickname = "Sensei", Level = 90 });
            initDb.Currencies.Add(new AccountCurrencyDBServer(1));
            // Bound equipment must stay untouched; duplicate unbound stacks must consolidate.
            initDb.Equipments.Add(new EquipmentDBServer { AccountServerId = 1, UniqueId = 43, StackCount = 1, BoundCharacterServerId = 99 });
            initDb.Equipments.Add(new EquipmentDBServer { AccountServerId = 1, UniqueId = 43, StackCount = 10, BoundCharacterServerId = 0 });
            initDb.Equipments.Add(new EquipmentDBServer { AccountServerId = 1, UniqueId = 43, StackCount = 20, BoundCharacterServerId = 0 });
            await initDb.SaveChangesAsync();
        }

        var controller = new TrainerController(factory, excels, new ParcelHandler(excels, Mapper), new DummyLifetime());

        await controller.SetEquipmentStacksBatch(new TrainerController.BatchEquipmentStackRequest
        {
            AccountServerId = 1,
            Equipments = new Dictionary<long, long> { [43] = 2_000_000 },
            SetExact = true
        });

        await using (var checkDb = await factory.CreateDbContextAsync())
        {
            var unbound = checkDb.Equipments.Where(e => e.AccountServerId == 1 && e.UniqueId == 43 && e.BoundCharacterServerId == 0).ToList();
            Assert.Single(unbound);
            Assert.Equal(999999, unbound[0].StackCount);

            var bound = checkDb.Equipments.Single(e => e.AccountServerId == 1 && e.UniqueId == 43 && e.BoundCharacterServerId == 99);
            Assert.Equal(1, bound.StackCount);
        }

        var stateRes = Assert.IsType<OkObjectResult>(await controller.GetState());
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(stateRes.Value)))
        {
            Assert.Equal(999999, doc.RootElement.GetProperty("accounts")[0].GetProperty("titaniumFiringPin").GetInt64());
        }

        await controller.SetEquipmentStacksBatch(new TrainerController.BatchEquipmentStackRequest
        {
            AccountServerId = 1,
            Equipments = new Dictionary<long, long> { [43] = 0 },
            SetExact = true
        });
        await using (var zeroDb = await factory.CreateDbContextAsync())
        {
            Assert.Empty(zeroDb.Equipments.Where(e => e.AccountServerId == 1 && e.UniqueId == 43 && e.BoundCharacterServerId == 0));
            Assert.Single(zeroDb.Equipments.Where(e => e.AccountServerId == 1 && e.UniqueId == 43 && e.BoundCharacterServerId == 99));
        }
    }

    private static ExcelTableService? LoadRealExcels()
    {
        string? found = null;
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null && found == null; i++)
        {
            string[] candidates =
            [
                Path.Combine(dir, "server_standalone", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
                Path.Combine(dir, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            ];
            found = candidates.FirstOrDefault(d => File.Exists(Path.Combine(d, "ExcelDB.db")));
            dir = Path.GetDirectoryName(dir);
        }
        if (found == null)
            return null;

        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", null);
        _ = Config.Instance.ServerConfiguration.ExcelDbSqlCipherKey;
        ExcelTableService.DumpedDir = found;
        return new ExcelTableService();
    }

    private static readonly IMapper Mapper = new ServiceCollection()
        .AddLogging()
        .AddAutoMapper(cfg => { }, typeof(GameModelsMappingProfile).Assembly)
        .BuildServiceProvider()
        .GetRequiredService<IMapper>();

    private sealed class SimpleDbContextFactory(string dbPath) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() =>
            new(new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={dbPath}").Options);

        public Task<SchaleDataContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    private sealed class DummyLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
