using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Data.ModelMapping;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Shittim.GameMasters;
using Shittim_Server.Controllers;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Managers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class EligmaShopAndTranscendenceFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-eligma-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;

    public EligmaShopAndTranscendenceFixTests()
    {
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public async Task SecretStoneShopListAndBuyEligmaPreservePurchaseCountLimitWhenUnlimitedShopIsOn()
    {
        var excels = LoadRealExcels();
        var shopRows = excels.GetTable<ShopExcelT>();
        var goodsRows = excels.GetTable<GoodsExcelT>();
        var secretStone = shopRows.First(x => x.CategoryType == ShopCategoryType.SecretStone && x.PurchaseCountLimit > 20 && x.GoodsId is { Count: > 0 });
        var generalLimited = shopRows.FirstOrDefault(x => x.CategoryType != ShopCategoryType.SecretStone && x.PurchaseCountLimit > 0);
        var goods = goodsRows.First(g => g.Id == secretStone.GoodsId[0]);

        var dbPath = Path.Combine(_dir, "eligma_shop.sqlite3");
        var sessionKey = new SessionKey { AccountServerId = 1, MxToken = "tok" };

        try
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: true, unlimitedCashShop: true, persist: false);

            using var db = NewContext(dbPath);
            var account = NewAccount(db);

            // Seed enough consume items (Eligma) to buy the entire PurchaseCountLimit in a single request.
            long buyCount = secretStone.PurchaseCountLimit;
            for (int i = 0; i < (goods.ConsumeParcelType ?? []).Count; i++)
            {
                if (goods.ConsumeParcelType[i] == ParcelType.Item)
                {
                    db.Items.Add(new ItemDBServer
                    {
                        AccountServerId = account.ServerId,
                        UniqueId = goods.ConsumeParcelId[i],
                        StackCount = goods.ConsumeParcelAmount[i] * buyCount + 100
                    });
                }
            }
            await db.SaveChangesAsync();

            var parcelHandler = new ParcelHandler(excels, Mapper);
            var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
            var missionService = new MissionService(excels, Mapper);
            var handler = new ShopHandler(
                null!,
                new FixedSessionService(account.ServerId),
                excels,
                Mapper,
                shopManager,
                missionService,
                parcelHandler);

            // 1. Shop_List must preserve PurchaseCountLimit for SecretStone even under UnlimitedShop=true.
            var categories = generalLimited != null
                ? new List<ShopCategoryType> { ShopCategoryType.SecretStone, generalLimited.CategoryType }
                : new List<ShopCategoryType> { ShopCategoryType.SecretStone };

            var list = await shopManager.GetShopList(db, account, shopRows, categories);
            var ssInfo = list.Single(c => c.Category == ShopCategoryType.SecretStone);
            var ssProduct = ssInfo.ShopProductList.Single(p => p.ShopExcelId == secretStone.Id);
            Assert.Equal(secretStone.PurchaseCountLimit, ssProduct.PurchaseCountLimit);
            Assert.Equal(0, ssProduct.PurchaseCount);
            Assert.False(ssProduct.SoldOut);

            if (generalLimited != null)
            {
                var otherInfo = list.FirstOrDefault(c => c.Category == generalLimited.CategoryType);
                var otherProduct = otherInfo?.ShopProductList.FirstOrDefault(p => p.ShopExcelId == generalLimited.Id);
                if (otherProduct != null)
                    Assert.Equal(0, otherProduct.PurchaseCountLimit);
            }

            // 2. Shop_BuyEligma must accept buying up to PurchaseCountLimit (e.g. 900) in one call and preserve PurchaseCountLimit.
            var buyResp = await handler.BuyEligma(db, new ShopBuyEligmaRequest
            {
                SessionKey = sessionKey,
                ShopUniqueId = secretStone.Id,
                GoodsUniqueId = goods.Id,
                PurchaseCount = buyCount
            }, new ShopBuyEligmaResponse());

            Assert.NotNull(buyResp.ShopProductDB);
            Assert.Equal(secretStone.PurchaseCountLimit, buyResp.ShopProductDB.PurchaseCountLimit);
            Assert.Equal(0, buyResp.ShopProductDB.PurchaseCount);
            Assert.False(buyResp.ShopProductDB.SoldOut);

            var rewardId = goods.ParcelId[0];
            var rewardAmount = goods.ParcelAmount[0] * buyCount;
            var granted = db.Items.Single(x => x.AccountServerId == account.ServerId && x.UniqueId == rewardId);
            Assert.Equal(rewardAmount, granted.StackCount);
        }
        finally
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: false, unlimitedCashShop: true, persist: false);
        }
    }

    [Fact]
    public async Task ParcelResolverOmitsStaleEntriesWhenItemsOrEquipmentsAreFullyConsumed()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "parcel_remove.sqlite3");

        using var db = NewContext(dbPath);
        var account = NewAccount(db);

        var fullItem = new ItemDBServer { AccountServerId = account.ServerId, UniqueId = 10089, StackCount = 120 };
        var partialItem = new ItemDBServer { AccountServerId = account.ServerId, UniqueId = 10000, StackCount = 120 };
        var fullEquip = new EquipmentDBServer { AccountServerId = account.ServerId, UniqueId = 1000, StackCount = 5 };
        db.Items.AddRange(fullItem, partialItem);
        db.Equipments.Add(fullEquip);
        await db.SaveChangesAsync();

        var parcelHandler = new ParcelHandler(excels, Mapper);
        var resolver = await parcelHandler.BuildParcel(db, account,
        [
            new ParcelResult(ParcelType.Item, 10089, 120),
            new ParcelResult(ParcelType.Item, 10000, 100),
            new ParcelResult(ParcelType.Equipment, 1000, 5),
        ], isConsume: true);

        // Fully consumed item must appear in RemovedItemIds and MUST NOT remain in ItemDBs with stale StackCount.
        Assert.Contains(fullItem.ServerId, resolver.ParcelResult.RemovedItemIds);
        Assert.DoesNotContain(fullItem.ServerId, resolver.ParcelResult.ItemDBs.Keys);

        // Partially consumed item remains in ItemDBs with updated StackCount and is NOT in RemovedItemIds.
        Assert.DoesNotContain(partialItem.ServerId, resolver.ParcelResult.RemovedItemIds);
        Assert.True(resolver.ParcelResult.ItemDBs.TryGetValue(partialItem.ServerId, out var remainingItem));
        Assert.Equal(20, remainingItem!.StackCount);

        // Fully consumed equipment must appear in RemovedEquipmentIds and MUST NOT remain in EquipmentDBs.
        Assert.Contains(fullEquip.ServerId, resolver.ParcelResult.RemovedEquipmentIds);
        Assert.DoesNotContain(fullEquip.ServerId, resolver.ParcelResult.EquipmentDBs.Keys);
    }

    [Fact]
    public void CharacterAssistAndArenaDBsAlwaysSerializeDefaultEngraveFlagByTreeTypeForClient196()
    {
        var serverChar = new CharacterDBServer(1, 10113)
        {
            ServerId = 40,
            StarGrade = 4,
            Level = 1,
        };

        var mapped = serverChar.ToMap(Mapper)!;
        var direct = new CharacterDB { ServerId = 41, UniqueId = 10089 };
        var assist = new AssistCharacterDB { ServerId = 42, UniqueId = 10089 };
        var arena = new ArenaCharacterDB { ServerId = 43, UniqueId = 10089 };

        foreach (var dict in new[] { mapped.EngraveFlagByTreeType, direct.EngraveFlagByTreeType, assist.EngraveFlagByTreeType, arena.EngraveFlagByTreeType })
        {
            Assert.NotNull(dict);
            Assert.Equal(3, dict.Count);
            Assert.Equal(0, dict[1]);
            Assert.Equal(0, dict[2]);
            Assert.Equal(0, dict[3]);
        }

        // Verify the exact wire JSON emitted by GatewayController.OfficialPacketJsonSettings includes EngraveFlagByTreeType.
        var transcendenceResp = new CharacterTranscendenceResponse { CharacterDB = mapped };
        var json = JObject.Parse(JsonConvert.SerializeObject(transcendenceResp, GatewayController.OfficialPacketJsonSettings));
        var engrave = json["CharacterDB"]?["EngraveFlagByTreeType"] as JObject;
        Assert.NotNull(engrave);
        Assert.Equal(0, (int)engrave!["1"]!);
        Assert.Equal(0, (int)engrave["2"]!);
        Assert.Equal(0, (int)engrave["3"]!);

        var arenaJson = JObject.Parse(JsonConvert.SerializeObject(arena, GatewayController.OfficialPacketJsonSettings));
        var arenaEngrave = arenaJson["EngraveFlagByTreeType"] as JObject;
        Assert.NotNull(arenaEngrave);
        Assert.Equal(0, (int)arenaEngrave!["1"]!);
        Assert.Equal(0, (int)arenaEngrave["2"]!);
        Assert.Equal(0, (int)arenaEngrave["3"]!);
    }

    [Fact]
    public async Task CharacterGmAddCharacterUsesDefaultStarGradeForBareboneAndAllowsTranscendence()
    {
        var excels = LoadRealExcels();
        var prevChar = CharacterGM.characterExcel;
        var prevLevel = CharacterGM.characterLevelExcel;
        var prevWeapon = CharacterGM.weaponExcel;
        var prevEquip = CharacterGM.equipmentExcel;
        var prevGear = CharacterGM.uniqueGearExcel;

        try
        {
            CharacterGM.characterExcel = excels.GetTable<CharacterExcelT>();
            CharacterGM.characterLevelExcel = excels.GetTable<CharacterLevelExcelT>();
            CharacterGM.weaponExcel = excels.GetTable<CharacterWeaponExcelT>();
            CharacterGM.equipmentExcel = excels.GetTable<EquipmentExcelT>();
            CharacterGM.uniqueGearExcel = excels.GetTable<CharacterGearExcelT>();

            // Native 3★ student (20022 = Fuuka New Year, fallback to any playable 3★ student)
            var native3 = CharacterGM.characterExcel.FirstOrDefault(x => x.Id == 20022)
                ?? CharacterGM.characterExcel.First(x => x.IsPlayable && x.IsPlayableCharacter && x.DefaultStarGrade == 3 && x.CharacterPieceItemId > 0);
            var native1 = CharacterGM.characterExcel.First(x => x.IsPlayable && x.IsPlayableCharacter && x.DefaultStarGrade == 1 && x.CharacterPieceItemId > 0);

            var dbPath = Path.Combine(_dir, "gm_add_char.sqlite3");
            using var db = NewContext(dbPath);
            var account = NewAccount(db);

            // 1. "barebone" (default when Trainer clicks 获得) must write DefaultStarGrade (never 0) and lv1 / 1-1-1-1 skills.
            await CharacterGM.AddCharacter(db, account, (uint)native3.Id, "barebone");
            var added3 = db.Characters.Single(c => c.AccountServerId == account.ServerId && c.UniqueId == native3.Id);
            Assert.Equal(native3.DefaultStarGrade, added3.StarGrade);
            Assert.Equal(1, added3.Level);
            Assert.Equal(1, added3.ExSkillLevel);
            Assert.Equal(1, added3.PublicSkillLevel);
            Assert.Equal(1, added3.PassiveSkillLevel);
            Assert.Equal(1, added3.ExtraPassiveSkillLevel);
            Assert.Equal(1, added3.FavorRank);

            // 2. CharacterTranscendence must succeed immediately on the newly added student (3★ -> 4★).
            db.Items.Add(new ItemDBServer
            {
                AccountServerId = account.ServerId,
                UniqueId = native3.CharacterPieceItemId,
                StackCount = 500
            });
            await db.SaveChangesAsync();

            var parcelHandler = new ParcelHandler(excels, Mapper);
            var consumeHandler = new ConsumeHandler(excels, Mapper);
            var charManager = new CharacterManager(excels, parcelHandler, consumeHandler, Mapper);
            var (transcended, _) = await charManager.CharacterTranscendence(db, account, new CharacterTranscendenceRequest
            {
                TargetCharacterServerId = added3.ServerId
            });
            Assert.Equal(native3.DefaultStarGrade + 1, transcended.StarGrade);

            // 3. "ue30" / "max" must grant 5★ (not DefaultStarGrade), and "basic" must grant at least 3★.
            await CharacterGM.AddCharacter(db, account, (uint)native1.Id, "basic");
            var addedBasic = db.Characters.Single(c => c.AccountServerId == account.ServerId && c.UniqueId == native1.Id);
            Assert.Equal(3, addedBasic.StarGrade);
            Assert.Equal(5, addedBasic.ExSkillLevel);
            Assert.Equal(10, addedBasic.PublicSkillLevel);

            await CharacterGM.AddCharacter(db, account, (uint)native1.Id, "ue30");
            var addedUe = db.Characters.Single(c => c.AccountServerId == account.ServerId && c.UniqueId == native1.Id);
            Assert.Equal(5, addedUe.StarGrade);
        }
        finally
        {
            CharacterGM.characterExcel = prevChar;
            CharacterGM.characterLevelExcel = prevLevel;
            CharacterGM.weaponExcel = prevWeapon;
            CharacterGM.equipmentExcel = prevEquip;
            CharacterGM.uniqueGearExcel = prevGear;
        }
    }

    [Fact]
    public async Task RaidAndEliminateRaidShopsAreAlwaysUnlimitedAndSyncConsumedCoins()
    {
        var excels = LoadRealExcels();
        var shopRows = excels.GetTable<ShopExcelT>();
        var goodsRows = excels.GetTable<GoodsExcelT>();

        var raidShop = shopRows.First(x => x.CategoryType == ShopCategoryType.Raid && x.PurchaseCountLimit > 0 && x.GoodsId is { Count: > 0 });
        var raidGoods = goodsRows.First(g => g.Id == raidShop.GoodsId[0]);
        var grandShop = shopRows.First(x => x.CategoryType == ShopCategoryType.EliminateRaid && x.PurchaseCountLimit > 0 && x.GoodsId is { Count: > 0 });
        var grandGoods = goodsRows.First(g => g.Id == grandShop.GoodsId[0]);

        var dbPath = Path.Combine(_dir, "raid_shops_unlimited.sqlite3");
        var sessionKey = new SessionKey { AccountServerId = 1, MxToken = "tok" };

        try
        {
            // Explicitly turn global UnlimitedShop OFF: Raid and EliminateRaid must STILL be unlimited.
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: false, unlimitedCashShop: true, persist: false);

            using var db = NewContext(dbPath);
            var account = NewAccount(db);

            // Seed Raid Coins (7, 9) and Grand Assault Coins (70, 71)
            foreach (var coinId in new[] { TrainerController.RaidCoinItemUniqueId, TrainerController.RaidCoinHighItemUniqueId, TrainerController.EliminateRaidCoinItemUniqueId, TrainerController.EliminateRaidCoinHighItemUniqueId })
            {
                db.Items.Add(new ItemDBServer { AccountServerId = account.ServerId, UniqueId = coinId, StackCount = 99999 });
            }
            await db.SaveChangesAsync();

            var parcelHandler = new ParcelHandler(excels, Mapper);
            var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
            var missionService = new MissionService(excels, Mapper);
            var handler = new ShopHandler(
                null!,
                new FixedSessionService(account.ServerId),
                excels,
                Mapper,
                shopManager,
                missionService,
                parcelHandler);

            // 1. Shop_List must report PurchaseCountLimit=500, PurchaseCount=0, SoldOut=false for Raid & EliminateRaid even with UnlimitedShop=false.
            var list = await shopManager.GetShopList(db, account, shopRows, [ShopCategoryType.Raid, ShopCategoryType.EliminateRaid]);
            Assert.NotEmpty(list);
            foreach (var info in list)
            {
                Assert.All(info.ShopProductList, p =>
                {
                    Assert.Equal(ShopManager.RaidShopPurchaseCountLimit, p.PurchaseCountLimit);
                    Assert.Equal(0, p.PurchaseCount);
                    Assert.False(p.SoldOut);
                });
            }

            // 2. Buying 500 in one request in both Raid and EliminateRaid shops must succeed and populate ConsumeResultDB.
            foreach (var (shop, goods) in new[] { (raidShop, raidGoods), (grandShop, grandGoods) })
            {
                const long buyQty = ShopManager.RaidShopPurchaseCountLimit;
                var coinId = goods.ConsumeParcelId[0];
                var expectedCost = goods.ConsumeParcelAmount[0] * buyQty;
                var beforeCoin = db.Items.Single(x => x.AccountServerId == account.ServerId && x.UniqueId == coinId);
                beforeCoin.StackCount = expectedCost + 1000;
                await db.SaveChangesAsync();
                var beforeCount = beforeCoin.StackCount;

                var resp = await handler.BuyMerchandise(db, new ShopBuyMerchandiseRequest
                {
                    SessionKey = sessionKey,
                    ShopUniqueId = shop.Id,
                    GoodsId = goods.Id,
                    PurchaseCount = buyQty
                }, new ShopBuyMerchandiseResponse());

                Assert.NotNull(resp.ShopProductDB);
                Assert.Equal(ShopManager.RaidShopPurchaseCountLimit, resp.ShopProductDB!.PurchaseCountLimit);
                Assert.Equal(0, resp.ShopProductDB.PurchaseCount);
                Assert.False(resp.ShopProductDB.SoldOut);

                Assert.NotNull(resp.ConsumeResultDB);
                Assert.True(resp.ConsumeResultDB!.UsedItemServerIdAndRemainingCounts.TryGetValue(beforeCoin.ServerId, out var remaining));
                Assert.Equal(beforeCount - expectedCost, remaining);
            }
        }
        finally
        {
            TrainerStateService.Update(infiniteAp: false, unlimitedShop: false, unlimitedCashShop: true, persist: false);
        }
    }

    [Fact]
    public async Task TrainerBatchItemsModifiesAndReportsRaidAndGrandAssaultCoins()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "trainer_raid_coins.sqlite3");
        using (var init = NewContext(dbPath))
            NewAccount(init);

        var options = new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={dbPath}").Options;
        var factory = new SimpleDbFactory(options);
        var controller = new TrainerController(factory, excels, new ParcelHandler(excels, Mapper), null!);

        var setRes = await controller.SetItemStacksBatch(new TrainerController.BatchItemStackRequest
        {
            AccountServerId = 1,
            SetExact = true,
            Items = new Dictionary<long, long>
            {
                [TrainerController.RaidCoinItemUniqueId] = 12345,
                [TrainerController.RaidCoinHighItemUniqueId] = 23456,
                [TrainerController.EliminateRaidCoinItemUniqueId] = 34567,
                [TrainerController.EliminateRaidCoinHighItemUniqueId] = 45678,
            }
        });
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(setRes);

        using var verifyDb = new SchaleDataContext(options);
        Assert.Equal(12345, verifyDb.Items.Single(x => x.UniqueId == 7).StackCount);
        Assert.Equal(23456, verifyDb.Items.Single(x => x.UniqueId == 9).StackCount);
        Assert.Equal(34567, verifyDb.Items.Single(x => x.UniqueId == 70).StackCount);
        Assert.Equal(45678, verifyDb.Items.Single(x => x.UniqueId == 71).StackCount);

        var stateRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.GetState());
        var stateJson = JObject.Parse(JsonConvert.SerializeObject(stateRes.Value));
        var acc = stateJson["accounts"]![0]!;
        Assert.Equal(12345L, (long)acc["raidCoin"]!);
        Assert.Equal(23456L, (long)acc["raidCoinHigh"]!);
        Assert.Equal(34567L, (long)acc["eliminateRaidCoin"]!);
        Assert.Equal(45678L, (long)acc["eliminateRaidCoinHigh"]!);
    }

    private sealed class SimpleDbFactory(DbContextOptions<SchaleDataContext> options) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() => new(options);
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
        currency.CurrencyDict[CurrencyTypes.Gold] = 10_000_000;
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
