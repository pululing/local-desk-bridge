using AutoMapper;
using BlueArchiveAPI.Services;
using Google.FlatBuffers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.FlatData;
using Schale.MappingProfiles;
using Schale.MX.Core.Math;
using Schale.MX.Data;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Shittim_Server.Controllers;
using Shittim_Server.Controllers.Api;
using Shittim_Server.Core;
using Shittim_Server.Core.NetworkProtocol.Handlers;
using Shittim_Server.Managers;
using Shittim_Server.Services;
using Xunit;

namespace Shittim_Server.Tests;

[Collection("exceldb-paths")]
public class RecruitAndCashShopFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"shittim-fixes-{Guid.NewGuid():N}");
    private readonly string _originalDumpedDir = ExcelTableService.DumpedDir;

    public RecruitAndCashShopFixTests()
    {
        Directory.CreateDirectory(_dir);
    }

    [Fact]
    public void RecruitMileageEvaluatesNonLoopAndLoopMilestonesAccurately()
    {
        var excels = LoadRealExcels();
        var mileageRows = excels.GetTable<ShopRecruitMileageExcelT>();
        Assert.NotEmpty(mileageRows);

        // Group 3: non-loop 10,30,...,390; loop 20,40,...,200 starting after 390 (410,430,...,590,610...)
        Assert.NotEmpty(ShopManager.EvaluateMileageRewards(mileageRows, 3, 0, 10));
        Assert.Empty(ShopManager.EvaluateMileageRewards(mileageRows, 3, 10, 20));
        Assert.NotEmpty(ShopManager.EvaluateMileageRewards(mileageRows, 3, 20, 30));
        Assert.NotEmpty(ShopManager.EvaluateMileageRewards(mileageRows, 3, 380, 390));
        Assert.Empty(ShopManager.EvaluateMileageRewards(mileageRows, 3, 390, 400));

        var firstLoop = ShopManager.EvaluateMileageRewards(mileageRows, 3, 400, 410);
        Assert.NotEmpty(firstLoop);
        Assert.All(firstLoop, p =>
        {
            Assert.Equal(BasisPoint.One, p.Multiplier);
            Assert.Equal(BasisPoint.One, p.Probability);
        });

        // 580 -> 610 crosses 590 (cycle 0, req=200) and 610 (cycle 1, req=20)
        var crossCycle = ShopManager.EvaluateMileageRewards(mileageRows, 3, 580, 610);
        Assert.True(crossCycle.Count >= 2, $"Expected >=2 rewards crossing 590 and 610, got {crossCycle.Count}");
    }

    [Fact]
    public async Task ShopBuyGacha3SyncsPyroxeneStackAndMileageRewardsAndPersistsAcrossLoginSync()
    {
        var excels = LoadRealExcels();
        var banner = excels.GetTable<ShopRecruitExcelT>().First(x => x.Id == 90050754);
        Assert.Equal(90075000, banner.RecruitStackItemId);
        Assert.Equal(3, banner.RecruitMileageGroupId);

        var dbPath = Path.Combine(_dir, "gacha.sqlite3");
        var sessionKey = new SessionKey { AccountServerId = 1, MxToken = "tok" };

        using (var db = NewContext(dbPath))
        {
            var account = NewAccount(db, gemBonus: 24000);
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

            var response = await handler.BuyGacha3(db, new ShopBuyGacha3Request
            {
                SessionKey = sessionKey,
                ShopUniqueId = banner.Id,
                GoodsId = banner.TenGachaGoodsId,
                Cost = new ParcelCost
                {
                    ParcelInfos =
                    [
                        new ParcelInfo
                        {
                            Key = new ParcelKeyPair { Type = ParcelType.Currency, Id = (long)CurrencyTypes.Gem },
                            Amount = 1200
                        }
                    ]
                }
            }, new ShopBuyGacha3Response());

            // 1. Live currency sync required by 1.96 ShopBuyGacha3NetworkTask.SyncCurrencyAndItemInventory
            Assert.NotNull(response.AccountCurrencyDB);
            Assert.Equal(22800, response.AccountCurrencyDB!.CurrencyDict[CurrencyTypes.Gem]);
            Assert.Equal(22800, response.AccountCurrencyDB.CurrencyDict[CurrencyTypes.GemBonus]);
            Assert.Equal(22800, response.GemBonusRemain);

            // 2. 1.96 RecruitStackItemId (90075000) incremented to 10 in AcquiredItems
            Assert.NotNull(response.AcquiredItems);
            Assert.Contains(response.AcquiredItems!, x => x.UniqueId == 90075000 && x.StackCount == 10);

            // 3. 1.96 RecruitMileage updated to 10 and first milestone reward granted + returned
            Assert.NotNull(response.ShopRecruitMileageHistoryDB);
            Assert.Equal(3, response.ShopRecruitMileageHistoryDB!.MileageGroupId);
            Assert.Equal(10, response.ShopRecruitMileageHistoryDB.RecruitMileageCount);
            Assert.NotNull(response.ShopRecruitMileageRewardList);
            Assert.NotEmpty(response.ShopRecruitMileageRewardList!);

            var firstReward = response.ShopRecruitMileageRewardList![0];
            Assert.Equal(BasisPoint.One, firstReward.Multiplier);
            if (firstReward.Key.Type == ParcelType.Item)
            {
                Assert.Contains(db.Items, x => x.AccountServerId == 1 && x.UniqueId == firstReward.Key.Id && x.StackCount >= firstReward.Amount);
                Assert.Contains(response.AcquiredItems!, x => x.UniqueId == firstReward.Key.Id && x.StackCount >= firstReward.Amount);
            }

            // Wire JSON must contain AccountCurrencyDB and ShopRecruitMileageHistoryDB
            var wire = JObject.Parse(JsonConvert.SerializeObject(response, GatewayController.OfficialPacketJsonSettings));
            Assert.NotNull(wire["AccountCurrencyDB"]);
            Assert.Equal(10, (long)wire["ShopRecruitMileageHistoryDB"]!["RecruitMileageCount"]!);
        }

        // Verify persistence across fresh DB context (LoginSync reads ContentInfo JSON column)
        using (var verifyDb = NewContext(dbPath))
        {
            var reloaded = verifyDb.Accounts.Single(a => a.ServerId == 1);
            Assert.Equal(10, reloaded.ContentInfo.RecruitMileageCounts[3]);
        }
    }

    [Fact]
    public async Task PaidCashShopDeliversSemiPermanentMailAndSettlesPyroxeneOnClaim()
    {
        var excels = LoadRealExcels();
        var products = excels.GetTable<ProductExcelT>();
        var paidShopCash = excels.GetTable<ShopCashExcelT>().First(sc =>
            sc.PackageType == PurchaseSourceType.Product &&
            products.Any(p => p.Id == sc.CashProductId
                && p.ParcelType != null
                && p.ParcelType.Contains(ParcelType.Currency)
                && p.ParcelId != null
                && p.ParcelId.Any(id => id is (long)CurrencyTypes.GemPaid or (long)CurrencyTypes.GemBonus or (long)CurrencyTypes.Gem)));

        var dbPath = Path.Combine(_dir, "billing.sqlite3");
        using var db = NewContext(dbPath);
        var account = NewAccount(db, gemBonus: 1000, gemPaid: 0);
        var sessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" };
        var session = new FixedSessionService(account.ServerId);
        var parcelHandler = new ParcelHandler(excels, Mapper);

        var billingHandler = new BillingHandler(null!, session, excels, parcelHandler, Mapper);
        var mailHandler = new MailHandler(null!, session, Mapper, parcelHandler);
        var notifHandler = new NotificationHandler(null!, session, excels);

        // 1. Purchase paid product -> delivered as Semi-Permanent Cash Mail (NOT dumped directly into inventory)
        var buyResp = await billingHandler.PurchaseCashShopVerifyByNexon(db, new BillingPurchaseCashShopVerifyByNexonRequest
        {
            SessionKey = sessionKey,
            ShopCashId = paidShopCash.Id,
            CurrencyCode = "USD",
            CurrencyValue = 100
        }, new BillingPurchaseCashShopVerifyByNexonResponse());

        Assert.Null(buyResp.ParcelResult);
        Assert.NotNull(buyResp.MailDB);
        Assert.True(buyResp.MailDB!.IsCashMail);
        Assert.Equal(MailType.CashShopBuy, buyResp.MailDB.Type);
        Assert.NotEmpty(buyResp.MailDB.ParcelInfos!);
        Assert.True(buyResp.ServerNotification.HasFlag(ServerNotificationFlag.NewMailArrived));
        Assert.True(buyResp.ServerNotification.HasFlag(ServerNotificationFlag.HasUnreadSemiPermanentMail));

        // Client 1.96 MailObject..ctor (VA 0x181FF6A80 +0x1A5/+0x208) calls LocalizedSender.TryGetValue and
        // LocalizedComment.TryGetValue without null checks; wire JSON MUST carry empty {} objects (never null/omitted)
        // so TryGetValue returns false cleanly and falls back to Sender/Comment localization keys without throwing NRE.
        var buyWire = JObject.Parse(JsonConvert.SerializeObject(buyResp, GatewayController.OfficialPacketJsonSettings));
        var wireMail = (JObject)buyWire["MailDB"]!;
        Assert.Equal(JTokenType.Object, wireMail["LocalizedSender"]?.Type);
        Assert.Empty((JObject)wireMail["LocalizedSender"]!);
        Assert.Equal(JTokenType.Object, wireMail["LocalizedComment"]?.Type);
        Assert.Empty((JObject)wireMail["LocalizedComment"]!);

        // Gems have not changed before claiming the cash mail
        Assert.Equal(1000, db.Currencies.Single().CurrencyDict[CurrencyTypes.Gem]);

        // 2. Mail_Check, Mail_List, Mail_ListSemiPermanent, and Notification_LobbyCheck split tabs accurately
        var checkResp = await mailHandler.Check(db, new MailCheckRequest { SessionKey = sessionKey }, new MailCheckResponse());
        Assert.Equal(0, checkResp.CommonMailCount);
        Assert.Equal(1, checkResp.SemiPermanentMailCount);

        var commonList = await mailHandler.List(db, new MailListRequest { SessionKey = sessionKey, IsDescending = true }, new MailListResponse());
        Assert.Equal(0, commonList.Count);

        var semiList = await mailHandler.ListSemiPermanent(db, new MailListSemiPermanentRequest { SessionKey = sessionKey, IsDescending = true }, new MailListSemiPermanentResponse());
        Assert.Equal(1, semiList.Count);
        Assert.Single(semiList.MailDBs!);
        Assert.Equal(buyResp.MailDB.ServerId, semiList.MailDBs![0].ServerId);

        var lobbyNotif = await notifHandler.LobbyCheck(db, new NotificationLobbyCheckRequest { SessionKey = sessionKey }, new NotificationLobbyCheckResponse());
        Assert.Equal(0, lobbyNotif.UnreadCommonMailCount);
        Assert.Equal(1, lobbyNotif.UnreadSemiPermanentMailCount);
        Assert.Equal(1, lobbyNotif.UnreadMailCount);

        // 3. Claim via Mail_ReceiveSemiPermanent -> settles Pyroxene immediately and returns ParcelResultDB
        var claimResp = await mailHandler.ReceiveSemiPermanent(db, new MailReceiveSemiPermanentRequest
        {
            SessionKey = sessionKey,
            MailDBId = buyResp.MailDB.ServerId,
            ProductId = paidShopCash.CashProductId
        }, new MailReceiveSemiPermanentResponse());

        Assert.Equal(buyResp.MailDB.ServerId, claimResp.MailDBId);
        Assert.NotNull(claimResp.ParcelResultDB);
        Assert.NotNull(claimResp.ParcelResultDB!.AccountCurrencyDB);
        Assert.True(claimResp.ParcelResultDB.AccountCurrencyDB!.CurrencyDict[CurrencyTypes.Gem] > 1000);
        Assert.Equal(claimResp.ParcelResultDB.AccountCurrencyDB.CurrencyDict[CurrencyTypes.Gem], db.Currencies.Single().CurrencyDict[CurrencyTypes.Gem]);

        // Semi-permanent mailbox is now empty
        var afterCheck = await mailHandler.Check(db, new MailCheckRequest { SessionKey = sessionKey }, new MailCheckResponse());
        Assert.Equal(0, afterCheck.SemiPermanentMailCount);

        // 4. Free cash-shop purchase still settles directly via ParcelResult without creating semi-permanent mail
        var gemsBeforeFree = db.Currencies.Single().CurrencyDict[CurrencyTypes.Gem];
        var freeResp = await billingHandler.PurchaseFreeProduct(db, new BillingPurchaseFreeProductRequest
        {
            SessionKey = sessionKey,
            ShopCashId = paidShopCash.Id
        }, new BillingPurchaseFreeProductResponse());

        Assert.NotNull(freeResp.ParcelResult);
        Assert.True(db.Currencies.Single().CurrencyDict[CurrencyTypes.Gem] > gemsBeforeFree);
        Assert.Empty(db.Mails);
    }

    [Fact]
    public async Task PaidCashShopInsertsCleanlyIntoLegacyNotNullMailsTable()
    {
        var excels = LoadRealExcels();
        var paidShopCash = excels.GetTable<ShopCashExcelT>().First(sc => sc.PackageType == PurchaseSourceType.Product);
        var dbPath = Path.Combine(_dir, "legacy_notnull.sqlite3");

        using (var db = NewContext(dbPath))
        {
            NewAccount(db, gemBonus: 500);
        }

        // Verify the actual SQLite DDL generated for Mails has NOT NULL on LocalizedSender and LocalizedComment
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA table_info(Mails)";
            var notNullCols = new HashSet<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.GetInt32(3) == 1)
                    notNullCols.Add(reader.GetString(1));
            }
            Assert.Contains("LocalizedSender", notNullCols);
            Assert.Contains("LocalizedComment", notNullCols);
        }

        using (var db = NewContext(dbPath))
        {
            var session = new FixedSessionService(1);
            var parcelHandler = new ParcelHandler(excels, Mapper);
            var billingHandler = new BillingHandler(null!, session, excels, parcelHandler, Mapper);

            var resp = await billingHandler.PurchaseCashShopVerifyByNexon(db, new BillingPurchaseCashShopVerifyByNexonRequest
            {
                SessionKey = new SessionKey { AccountServerId = 1, MxToken = "tok" },
                ShopCashId = paidShopCash.Id,
                CurrencyCode = "USD",
                CurrencyValue = 100
            }, new BillingPurchaseCashShopVerifyByNexonResponse());

            Assert.NotNull(resp.MailDB);
            Assert.True(resp.MailDB!.IsCashMail);
        }
    }

    [Fact]
    public async Task ManagementBannerListEmitsOnlyOfficialGachaBannersAndResolvesLocaleVariants()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "banners.sqlite3");
        using var db = NewContext(dbPath);
        var account = NewAccount(db, gemBonus: 0);

        var handler = new ManagementHandler(null!, new FixedSessionService(account.ServerId), excels);
        var resp = await handler.BannerList(db, new ManagementBannerListRequest
        {
            SessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" }
        }, new ManagementBannerListResponse());

        Assert.NotNull(resp.BannerDBs);
        var gachaBanners = resp.BannerDBs!.Where(b => b.BannerDisplayType == BannerDisplayType.Gacha).ToList();

        // Only the 4 active 1.96 banners with authentic official 612x288 cached PNGs (742..745) are emitted; no synthetic PNGs!
        Assert.Equal(4, gachaBanners.Count);
        foreach (var (recruitId, linkedId) in new[] { (90050754L, 742), (90050755L, 743), (90050756L, 744), (90050757L, 745) })
        {
            var entry = Assert.Single(gachaBanners, b => b.LinkedLobbyBannerId == linkedId);
            Assert.Equal($"official_gacha_{recruitId}.png", entry.FileName);
            Assert.Contains($"official_gacha_{recruitId}", entry.Url);
            Assert.Equal(EventContentType.Gacha, entry.BannerType);
        }

        // Verify BannerController resolves localized Tw/En and default paths to distinct official PNGs
        var bannerDir = Path.Combine(RepoRoot(), "Shittim-Server", "Data", "Banner");
        Assert.Empty(Directory.GetFiles(bannerDir, "gacha_recruit_*.png"));
        var resolvedTw = BannerController.ResolveBannerFile(bannerDir, "official_gacha_90050754/official_gacha_90050754_Tw.png");
        var resolvedEn = BannerController.ResolveBannerFile(bannerDir, "official_gacha_90050754/official_gacha_90050754_En.png");
        var resolvedDefault = BannerController.ResolveBannerFile(bannerDir, "official_gacha_90050755/");

        Assert.NotNull(resolvedTw);
        Assert.NotNull(resolvedEn);
        Assert.NotNull(resolvedDefault);
        Assert.EndsWith("official_gacha_90050754_Tw.png", resolvedTw!);
        Assert.EndsWith("official_gacha_90050754_En.png", resolvedEn!);
        Assert.EndsWith("official_gacha_90050755.png", resolvedDefault!);
        Assert.NotEqual(File.ReadAllBytes(resolvedTw!), File.ReadAllBytes(resolvedEn!));
        Assert.NotEqual(File.ReadAllBytes(resolvedTw!), File.ReadAllBytes(resolvedDefault!));
    }

    [Fact]
    public async Task TrainerUpdatesEligmaAndSwitchesTotalAndGrandAssaultSeasonsWithPersistence()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "trainer_raids.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);

        await using (var initDb = await factory.CreateDbContextAsync())
        {
            var acc = NewAccount(initDb, gemBonus: 1000);
            initDb.SingleRaidLobbyInfos.Add(new SingleRaidLobbyInfoDBServer
            {
                AccountServerId = acc.ServerId,
                SeasonId = 1,
                PlayableHighestDifficulty = new Dictionary<string, Difficulty> { { "Binah", Difficulty.Normal } },
                ReceiveRewardIds = [],
                SweepPointByRaidUniqueId = [],
                ParticipateCharacterServerIds = []
            });
            initDb.EliminateRaidLobbyInfos.Add(new EliminateRaidLobbyInfoDBServer
            {
                AccountServerId = acc.ServerId,
                SeasonId = 1,
                OpenedBossGroups = ["Binah_Outdoor_LightArmor"],
                PlayableHighestDifficulty = new Dictionary<string, Difficulty> { { "Binah_Outdoor_LightArmor", Difficulty.Normal } },
                BestRankingPointPerBossGroup = new Dictionary<string, long> { { "Binah_Outdoor_LightArmor", 0 } },
                ReceiveRewardIds = [],
                ParticipateCharacterServerIds = []
            });
            await initDb.SaveChangesAsync();
        }

        var controller = new TrainerController(factory, excels, new ParcelHandler(excels, Mapper), null!);

        // 1. Set Eligma (Item #23) and grant a student's Eleph
        var eligmaRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await controller.UpdateEligma(new TrainerController.UpdateEligmaRequest
            {
                AccountServerId = 1,
                Amount = 88888,
                SetExact = true
            }));
        var eligmaJson = JObject.FromObject(eligmaRes.Value!);
        Assert.Equal(23L, (long)eligmaJson["itemUniqueId"]!);
        Assert.Equal(88888L, (long)eligmaJson["stackCount"]!);

        var student = excels.GetTable<CharacterExcelT>().First(c => c.IsPlayable && c.CharacterPieceItemId > 0);
        var elephRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await controller.UpdateEligma(new TrainerController.UpdateEligmaRequest
            {
                AccountServerId = 1,
                CharacterId = student.Id,
                Amount = 500,
                SetExact = false
            }));
        Assert.Equal(student.CharacterPieceItemId, (long)JObject.FromObject(elephRes.Value!)["itemUniqueId"]!);

        // 2. GetRaids lists Total Assault & Grand Assault with localized Chinese boss names
        var raidsRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.GetRaids(uid: 1));
        var raidsJson = JObject.FromObject(raidsRes.Value!);
        var totalList = (JArray)raidsJson["total"]!;
        var grandList = (JArray)raidsJson["grand"]!;
        Assert.NotEmpty(totalList);
        Assert.NotEmpty(grandList);
        Assert.False(string.IsNullOrWhiteSpace((string)totalList[0]["bossName"]!));
        Assert.False(string.IsNullOrWhiteSpace((string)grandList[0]["bossName"]!));

        var targetTotalSeason = (long)totalList[0]["seasonId"]!;
        var targetGrandSeason = (long)grandList[0]["seasonId"]!;

        // 3. Switch both Total Assault and Grand Assault seasons + refill tickets
        var setTotalRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await controller.SetRaidSeason(new TrainerController.SetRaidSeasonRequest
            {
                AccountServerId = 1,
                Type = "total",
                SeasonId = targetTotalSeason,
                RefillTickets = true
            }));
        Assert.Equal(targetTotalSeason, (long)JObject.FromObject(setTotalRes.Value!)["seasonId"]!);

        var setGrandRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await controller.SetRaidSeason(new TrainerController.SetRaidSeasonRequest
            {
                AccountServerId = 1,
                Type = "grand",
                SeasonId = targetGrandSeason,
                RefillTickets = true
            }));
        Assert.Equal(targetGrandSeason, (long)JObject.FromObject(setGrandRes.Value!)["seasonId"]!);

        // 4. Verify persistence across fresh DbContext
        await using (var verifyDb = await factory.CreateDbContextAsync())
        {
            var reloadedAcc = await verifyDb.Accounts.SingleAsync(a => a.ServerId == 1);
            Assert.Equal(targetTotalSeason, reloadedAcc.ContentInfo.RaidDataInfo.SeasonId);
            Assert.Equal(targetGrandSeason, reloadedAcc.ContentInfo.EliminateRaidDataInfo.SeasonId);

            var reloadedEligma = await verifyDb.Items.SingleAsync(i => i.AccountServerId == 1 && i.UniqueId == 23);
            Assert.Equal(88888, reloadedEligma.StackCount);

            var reloadedTotalLobby = await verifyDb.SingleRaidLobbyInfos.SingleAsync(l => l.AccountServerId == 1);
            Assert.Equal(targetTotalSeason, reloadedTotalLobby.SeasonId);
            Assert.Equal(targetTotalSeason + 1, reloadedTotalLobby.NextSeasonId);

            var reloadedGrandLobby = await verifyDb.EliminateRaidLobbyInfos.SingleAsync(l => l.AccountServerId == 1);
            Assert.Equal(targetGrandSeason, reloadedGrandLobby.SeasonId);
            Assert.Equal(targetGrandSeason + 1, reloadedGrandLobby.NextSeasonId);

            var cur = await verifyDb.Currencies.SingleAsync(c => c.AccountServerId == 1);
            Assert.Equal(99, cur.CurrencyDict[CurrencyTypes.RaidTicket]);
            Assert.Equal(99, cur.CurrencyDict[CurrencyTypes.EliminateTicketA]);
        }
    }

    [Fact]
    public async Task ClientExcelBannerPatchServiceRepairsStaleLinkedFallbackAndLeavesLinkedBannersClean()
    {
        const string key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var clientDb = Path.Combine(_dir, "client_excel.db");

        SqliteProvider.EnsureInitialized();
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = clientDb, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
        {
            conn.Open();
            using (var k = conn.CreateCommand()) { k.CommandText = $"PRAGMA key = \"x'{key}'\";"; k.ExecuteNonQuery(); }
            using (var c = conn.CreateCommand()) { c.CommandText = "CREATE TABLE ShopRecruitDBSchema (Bytes BLOB)"; c.ExecuteNonQuery(); }

            var rows = new List<ShopRecruitExcelT>
            {
                new() { Id = 90000003, CategoryType = ShopCategoryType.PickupGacha, LinkedRobbyBannerId = 0, GachaBannerPath = "uis/00_images/banner/Event_Banner_3", SalePeriodTo = "2099-12-31 00:00:00", VideoId = [], InfoCharacterId = [] },
                new() { Id = 90050754, CategoryType = ShopCategoryType.PickupGacha, LinkedRobbyBannerId = 742, GachaBannerPath = "uis/00_images/banner/Event_Banner_3", SalePeriodTo = "2099-12-31 00:00:00", VideoId = [], InfoCharacterId = [10113] },
                new() { Id = 90050755, CategoryType = ShopCategoryType.PickupGacha, LinkedRobbyBannerId = 743, GachaBannerPath = "", SalePeriodTo = "2099-12-31 00:00:00", VideoId = [], InfoCharacterId = [10114] },
            };

            foreach (var row in rows)
            {
                var fbb = new FlatBufferBuilder(512);
                fbb.Finish(ShopRecruitExcel.Pack(fbb, row).Value);
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO ShopRecruitDBSchema (Bytes) VALUES (@b)";
                ins.Parameters.Add("@b", SqliteType.Blob).Value = fbb.SizedByteArray();
                ins.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools();

        Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", key);
        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", clientDb);
        try
        {
            var svc = new ClientExcelBannerPatchService(new NullLogger<ClientExcelBannerPatchService>());
            await svc.StartAsync(CancellationToken.None);

            SqliteConnection.ClearAllPools();
            using var conn = ExcelTableService.OpenExcelDbConnection(clientDb);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Bytes FROM ShopRecruitDBSchema ORDER BY rowid";
            var readBack = new List<ShopRecruitExcelT>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                readBack.Add(ShopRecruitExcel.GetRootAsShopRecruitExcel(new ByteBuffer((byte[])r[0])).UnPack());

            // Stale Event_Banner_3 on linked banner 90050754 must be cleared back to "", and 90050755 stays ""
            Assert.Equal("", readBack.Single(x => x.Id == 90050754).GachaBannerPath ?? "");
            Assert.Equal("", readBack.Single(x => x.Id == 90050755).GachaBannerPath ?? "");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHITTIM_EXCELDB_SQLCIPHER_KEY", null);
            Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", null);
        }
    }

    [Fact]
    public async Task GuaranteedThreeStarTicketBannersAlwaysYieldOfficialThreeStars()
    {
        var excels = LoadRealExcels();
        var charsById = excels.GetTable<CharacterExcelT>().GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First());
        var gachaElems = excels.GetTable<GachaElementExcelT>();
        var startDashPool = gachaElems.Where(e => e.GachaGroupID == 180113).Select(e => e.ParcelID).ToHashSet();
        var pcOnlyPool = gachaElems.Where(e => e.GachaGroupID == 700081).Select(e => e.ParcelID).ToHashSet();
        var specialLimitedPool = gachaElems.Where(e => e.GachaGroupID == 1200010).Select(e => e.ParcelID).ToHashSet();

        Assert.Equal(8, startDashPool.Count);
        Assert.Equal(112, pcOnlyPool.Count);
        Assert.Equal(34, specialLimitedPool.Count);

        var dbPath = Path.Combine(_dir, "guaranteed_gacha.sqlite3");
        using var db = NewContext(dbPath);
        var account = NewAccount(db, gemBonus: 0);
        var sessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" };
        var parcelHandler = new ParcelHandler(excels, Mapper);
        var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
        var handler = new ShopHandler(
            null!,
            new FixedSessionService(account.ServerId),
            excels,
            Mapper,
            shopManager,
            new MissionService(excels, Mapper),
            parcelHandler);

        var cases = new (long ShopId, long GoodsId, long TicketId, int ExpectedCount, HashSet<long> GuaranteedPool)[]
        {
            (90070001, 90100101, 911000001, 10, startDashPool),       // Start Dash II!
            (90060096, 90120096, 90016103, 10, pcOnlyPool),           // PC 專用 ★3 保證招募！
            (900100000, 9123000, 90008201, 1, specialLimitedPool),    // 特別 ★3 保證招募！
        };

        foreach (var (shopId, goodsId, ticketId, expectedCount, guaranteedPool) in cases)
        {
            db.Items.Add(new ItemDBServer { AccountServerId = account.ServerId, UniqueId = ticketId, StackCount = 25 });
            await db.SaveChangesAsync();

            for (int trial = 0; trial < 25; trial++)
            {
                var resp = await handler.BuyGacha3(db, new ShopBuyGacha3Request
                {
                    SessionKey = sessionKey,
                    ShopUniqueId = shopId,
                    GoodsId = goodsId,
                    Cost = new ParcelCost
                    {
                        ParcelInfos = [new ParcelInfo { Key = new ParcelKeyPair { Type = ParcelType.Item, Id = ticketId }, Amount = 1 }]
                    }
                }, new ShopBuyGacha3Response());

                Assert.NotNull(resp.GachaResults);
                Assert.Equal(expectedCount, resp.GachaResults!.Count);
                Assert.Contains(resp.GachaResults, g => charsById[g.CharacterId].Rarity == Rarity.SSR);
                var guaranteedSlot = resp.GachaResults[^1];
                Assert.Equal(Rarity.SSR, charsById[guaranteedSlot.CharacterId].Rarity);
                Assert.Contains(guaranteedSlot.CharacterId, guaranteedPool);
            }
        }
    }

    [Fact]
    public async Task TicketConsumptionSyncsDepletionAndRejectsReuseOnSelectTicketAndBuyGacha3()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "ticket_sync.sqlite3");
        using var db = NewContext(dbPath);
        var account = NewAccount(db, gemBonus: 0);
        var sessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" };
        var session = new FixedSessionService(account.ServerId);
        var parcelHandler = new ParcelHandler(excels, Mapper);
        var itemHandler = new ItemHandler(null!, session, Mapper, new ItemManager(excels, parcelHandler));
        var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
        var shopHandler = new ShopHandler(null!, session, excels, Mapper, shopManager, new MissionService(excels, Mapper), parcelHandler);

        // 1. Select Recruitment III (Item 912000004): stack 2 -> 1 returns non-null UsedItemDB; stack 1 -> 0 returns null UsedItemDB so client calls Remove().
        var selectTicket = new ItemDBServer { AccountServerId = account.ServerId, UniqueId = 912000004, StackCount = 2 };
        db.Items.Add(selectTicket);
        await db.SaveChangesAsync();

        var firstPick = await itemHandler.SelectTicket(db, new ItemSelectTicketRequest
        {
            SessionKey = sessionKey,
            TicketItemServerId = selectTicket.ServerId,
            SelectItemUniqueId = 10000,
            ConsumeCount = 1
        }, new ItemSelectTicketResponse());

        Assert.NotNull(firstPick.UsedItemDB);
        Assert.Equal(1, firstPick.UsedItemDB!.StackCount);
        Assert.Contains(db.Characters, c => c.AccountServerId == account.ServerId && c.UniqueId == 10000);

        // Second pick (same student -> duplicate): ticket hits 0, UsedItemDB MUST be null, and duplicate grants 100 Eleph (30+70) + 50 Eligma.
        var secondPick = await itemHandler.SelectTicket(db, new ItemSelectTicketRequest
        {
            SessionKey = sessionKey,
            TicketItemServerId = selectTicket.ServerId,
            SelectItemUniqueId = 10000,
            ConsumeCount = 1
        }, new ItemSelectTicketResponse());

        Assert.Null(secondPick.UsedItemDB);
        Assert.Contains(selectTicket.ServerId, secondPick.ParcelResultDB!.RemovedItemIds);
        Assert.DoesNotContain(db.Items, i => i.ServerId == selectTicket.ServerId);
        var selectWire = JObject.Parse(JsonConvert.SerializeObject(secondPick, GatewayController.OfficialPacketJsonSettings));
        Assert.False(selectWire.ContainsKey("UsedItemDB"));
        Assert.Equal(100, db.Items.Single(i => i.AccountServerId == account.ServerId && i.UniqueId == 10000).StackCount);
        Assert.Equal(50, db.Items.Single(i => i.AccountServerId == account.ServerId && i.UniqueId == 23).StackCount);

        // Third pick with depleted ticket ServerId MUST throw ItemNotFound.
        await Assert.ThrowsAsync<WebAPIException>(() => itemHandler.SelectTicket(db, new ItemSelectTicketRequest
        {
            SessionKey = sessionKey,
            TicketItemServerId = selectTicket.ServerId,
            SelectItemUniqueId = 10000,
            ConsumeCount = 1
        }, new ItemSelectTicketResponse()));

        // 2. Start Dash II (Item 911000001) via Shop_BuyGacha3: stack 1 -> 0 MUST report 0-stack ItemDB in ConsumedItems and reject reuse.
        var startDashTicket = new ItemDBServer { AccountServerId = account.ServerId, UniqueId = 911000001, StackCount = 1 };
        db.Items.Add(startDashTicket);
        await db.SaveChangesAsync();

        var pullResp = await shopHandler.BuyGacha3(db, new ShopBuyGacha3Request
        {
            SessionKey = sessionKey,
            ShopUniqueId = 90070001,
            GoodsId = 90100101,
            Cost = new ParcelCost
            {
                ParcelInfos = [new ParcelInfo { Key = new ParcelKeyPair { Type = ParcelType.Item, Id = 911000001 }, Amount = 1 }]
            }
        }, new ShopBuyGacha3Response());

        Assert.NotNull(pullResp.ConsumedItems);
        var consumed = Assert.Single(pullResp.ConsumedItems!, i => i.ServerId == startDashTicket.ServerId);
        Assert.Equal(911000001, consumed.UniqueId);
        Assert.Equal(0, consumed.StackCount);
        Assert.DoesNotContain(db.Items, i => i.ServerId == startDashTicket.ServerId);

        var pullWire = JObject.Parse(JsonConvert.SerializeObject(pullResp, GatewayController.OfficialPacketJsonSettings));
        var wireConsumed = Assert.Single((JArray)pullWire["ConsumedItems"]!);
        Assert.Equal(startDashTicket.ServerId, (long)wireConsumed["ServerId"]!);
        Assert.Equal(911000001L, (long)wireConsumed["UniqueId"]!);

        // Retrying Start Dash II without a ticket MUST fail instead of granting another 10-pull.
        await Assert.ThrowsAsync<WebAPIException>(() => shopHandler.BuyGacha3(db, new ShopBuyGacha3Request
        {
            SessionKey = sessionKey,
            ShopUniqueId = 90070001,
            GoodsId = 90100101,
            Cost = new ParcelCost
            {
                ParcelInfos = [new ParcelInfo { Key = new ParcelKeyPair { Type = ParcelType.Item, Id = 911000001 }, Amount = 1 }]
            }
        }, new ShopBuyGacha3Response()));
    }

    [Fact]
    public async Task FesThreeStarSelectTicketDeliversOnceToMailboxPopulatesTicketListAndTrainerGrants()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "fes_ticket.sqlite3");
        var factory = new SimpleDbContextFactory(dbPath);
        var sessionKey = new SessionKey { AccountServerId = 1, MxToken = "tok" };
        var session = new FixedSessionService(1);
        var parcelHandler = new ParcelHandler(excels, Mapper);

        long mailServerId;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var account = NewAccount(db, gemBonus: 0);
            var giftMail = await BillingHandler.EnsureFesSelectTicketGiftMailAsync(db, account, excels);
            Assert.NotNull(giftMail);
            mailServerId = giftMail!.ServerId;
            Assert.False(giftMail.IsCashMail);
            Assert.Contains(giftMail.ParcelInfos!, p => p.Key.Type == ParcelType.Item && p.Key.Id == BillingHandler.FesSelectTicketItemId && p.Amount == 1);

            // Billing_PurchaseListByNexon must advertise the unclaimed Fes ticket in GachaTicketItemIdList.
            var billingHandler = new BillingHandler(null!, session, excels, parcelHandler, Mapper);
            var listResp = await billingHandler.PurchaseListByNexon(db, new BillingPurchaseListByNexonRequest { SessionKey = sessionKey }, new BillingPurchaseListByNexonResponse());
            Assert.Contains(BillingHandler.FesSelectTicketItemId, listResp.GachaTicketItemIdList!);

            // Claiming the mail grants Item 913000003 and clears GachaTicketItemIdList.
            var mailHandler = new MailHandler(null!, session, Mapper, parcelHandler);
            var claimResp = await mailHandler.Receive(db, new MailReceiveRequest
            {
                SessionKey = sessionKey,
                MailServerIds = [mailServerId]
            }, new MailReceiveResponse());
            Assert.NotNull(claimResp.ParcelResultDB);
            var ticketRow = db.Items.Single(i => i.AccountServerId == 1 && i.UniqueId == BillingHandler.FesSelectTicketItemId);
            Assert.Equal(1, ticketRow.StackCount);

            // Redeem on Banner 90080007 for Wakamo (10033).
            var itemHandler = new ItemHandler(null!, session, Mapper, new ItemManager(excels, parcelHandler));
            var selectResp = await itemHandler.SelectTicket(db, new ItemSelectTicketRequest
            {
                SessionKey = sessionKey,
                TicketItemServerId = ticketRow.ServerId,
                SelectItemUniqueId = 10033,
                ConsumeCount = 1
            }, new ItemSelectTicketResponse());
            Assert.Null(selectResp.UsedItemDB);
            Assert.Contains(db.Characters, c => c.AccountServerId == 1 && c.UniqueId == 10033);
        }

        // Fresh DbContext (simulating relogin) must NOT re-send the one-time gift mail.
        await using (var db2 = await factory.CreateDbContextAsync())
        {
            var acc2 = await db2.Accounts.SingleAsync(a => a.ServerId == 1);
            Assert.Contains(BillingHandler.FesSelectTicketItemId, acc2.ContentInfo.GrantedSpecialMailIds);
            var secondGift = await BillingHandler.EnsureFesSelectTicketGiftMailAsync(db2, acc2, excels);
            Assert.Null(secondGift);
        }

        // TrainerController exposes 913000003 in GetCashShop and supports on-demand mail & direct-inventory grant.
        var trainer = new TrainerController(factory, excels, parcelHandler, null!);
        var searchRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(trainer.GetCashShop(search: "慶典"));
        var searchJson = JArray.FromObject(searchRes.Value!);
        Assert.Contains(searchJson, x => (long)x["id"]! == BillingHandler.FesSelectTicketItemId);

        var grantMailRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await trainer.GrantSpecialTicket(new TrainerController.GrantSpecialTicketRequest
            {
                AccountServerId = 1,
                ItemUniqueId = BillingHandler.FesSelectTicketItemId,
                Count = 2,
                SendToMail = true
            }));
        Assert.Equal("mail", (string)JObject.FromObject(grantMailRes.Value!)["mode"]!);

        var grantInvRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await trainer.GrantSpecialTicket(new TrainerController.GrantSpecialTicketRequest
            {
                AccountServerId = 1,
                ItemUniqueId = BillingHandler.FesSelectTicketItemId,
                Count = 3,
                SendToMail = false
            }));
        Assert.Equal(3L, (long)JObject.FromObject(grantInvRes.Value!)["stackCount"]!);

        // GrantCashShop for 913000003 defaults to Mail delivery so live sessions receive a mailbox red dot immediately.
        var grantCashMailRes = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(
            await trainer.GrantCashShop(new TrainerController.GrantCashShopRequest
            {
                AccountServerId = 1,
                ShopCashId = BillingHandler.FesSelectTicketItemId,
                Count = 2
            }));
        var grantCashJson = JObject.FromObject(grantCashMailRes.Value!);
        Assert.Equal("mail", (string)grantCashJson["mode"]!);
        Assert.True((long)grantCashJson["mailServerId"]! > 0);

        await using (var db3 = await factory.CreateDbContextAsync())
        {
            var mailHandler = new MailHandler(null!, session, Mapper, parcelHandler);
            var check = await mailHandler.Check(db3, new MailCheckRequest { SessionKey = sessionKey }, new MailCheckResponse());
            Assert.True(check.CommonMailCount >= 2);
            Assert.True(check.ServerNotification.HasFlag(ServerNotificationFlag.NewMailArrived));
        }
    }

    [Fact]
    public void RecruitScheduleEnablesAllPlayableBannersClearsNewbieFlagsFillsAuthenticArtAndRestoresCleanly()
    {
        var excels = LoadRealExcels();
        var realDb = Path.Combine(ExcelTableService.DumpedDir, "ExcelDB.db");
        if (!File.Exists(realDb))
            return;

        var clientDb = Path.Combine(_dir, "real_copy_ExcelDB.db");
        File.Copy(realDb, clientDb);

        var recruitStateFile = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "recruit_schedule.json"));
        var savedState = File.Exists(recruitStateFile) ? File.ReadAllText(recruitStateFile) : null;

        var allPlayable = RecruitScheduleService.GetAllPlayableBannerIds(excels, includeWeeklyDuplicates: false, new DateTime(2026, 11, 28, 12, 0, 0));
        // Must exclude tutorial/beforehand banners and include every distinct playable category in 1.96
        Assert.DoesNotContain(1L, allPlayable);
        Assert.DoesNotContain(2L, allPlayable);
        Assert.DoesNotContain(90000003L, allPlayable);
        foreach (var mustHave in new[]
        {
            90050748L, 90050749L,                     // Limited
            90050750L, 90050751L, 90050752L, 90050753L, // Fes
            90050754L, 90050755L, 90050756L, 90050757L, // Pickup
            90070000L, 90070001L, 90071000L,          // StartDash I, II, PremiumDash
            900700000L, 900800001L, 900900000L,       // Encore, Revival, Archive
            90080004L, 90080005L, 90080006L, 90080007L, 90080101L, // 3* Select series + Fes Select + Archive Select
            90060006L, 90060096L, 900100000L          // Active 3* Guaranteed / PC-Only / Special 3*
        })
        {
            Assert.Contains(mustHave, allPlayable);
        }

        Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", clientDb);
        try
        {
            RecruitScheduleService.Set(allPlayable, excels);

            var rowsAfterEnable = ReadRealShopRecruitRows(clientDb);
            var byId = rowsAfterEnable.ToDictionary(x => x.Id);

            // IsNewbie and IsOverrideSalePeriodTo must be cleared so client UIService.GetActiveGachaList shows 90070000/90070001/90071000
            Assert.False(byId[90070000].IsNewbie);
            Assert.False(byId[90070001].IsNewbie);
            Assert.False(byId[90071000].IsNewbie);
            Assert.False(byId[90071000].IsOverrideSalePeriodTo);
            Assert.Equal("2020-01-01 00:00:00", byId[90071000].SalePeriodFrom);
            Assert.Equal("2099-12-31 23:59:59", byId[90071000].SalePeriodTo);

            // Empty-art Limited/Fes banners receive authentic built-in Event_Banner_52000 / Event_Banner_51000 art
            Assert.Equal("uis/00_images/banner/Event_Banner_52000", byId[90050748].GachaBannerPath);
            Assert.Equal("uis/00_images/banner/Event_Banner_52000", byId[90050749].GachaBannerPath);
            Assert.Equal("uis/00_images/banner/Event_Banner_51000", byId[90050750].GachaBannerPath);
            Assert.Equal("uis/00_images/banner/Event_Banner_51000", byId[90050753].GachaBannerPath);

            // Official-PNG Pickup banners keep GachaBannerPath empty so Management_BannerList serves official_gacha_*.png
            foreach (var id in new[] { 90050754L, 90050755L, 90050756L, 90050757L })
                Assert.Equal("", byId[id].GachaBannerPath ?? "");

            // Second apply must be idempotent (0 rows rewritten)
            Assert.Equal(0, RecruitScheduleService.Apply(excels));

            // Disabling restores IsNewbie / IsOverrideSalePeriodTo / dates / empty art cleanly
            RecruitScheduleService.Set([], excels);
            var restored = ReadRealShopRecruitRows(clientDb).ToDictionary(x => x.Id);
            Assert.True(restored[90070000].IsNewbie);
            Assert.True(restored[90070001].IsNewbie);
            Assert.True(restored[90071000].IsNewbie);
            Assert.True(restored[90071000].IsOverrideSalePeriodTo);
            Assert.Equal("", restored[90050748].GachaBannerPath ?? "");
            Assert.Equal("", restored[90050750].GachaBannerPath ?? "");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHITTIM_CLIENT_EXCELDB_PATH", null);
            if (savedState != null)
                File.WriteAllText(recruitStateFile, savedState);
            else if (File.Exists(recruitStateFile))
                File.Delete(recruitStateFile);
        }
    }

    [Fact]
    public async Task PickupSelectionGachaPersistsSelectionAndPopulatesAccountLimitedGachaDBs()
    {
        var excels = LoadRealExcels();
        var dbPath = Path.Combine(_dir, "pickup_select.sqlite3");
        using var db = NewContext(dbPath);
        var account = NewAccount(db, gemBonus: 24000);
        var sessionKey = new SessionKey { AccountServerId = account.ServerId, MxToken = "tok" };
        var session = new FixedSessionService(account.ServerId);
        var parcelHandler = new ParcelHandler(excels, Mapper);
        var shopManager = new ShopManager(excels, new SharedDataCacheService(excels), parcelHandler, Mapper);
        var handler = new ShopHandler(null!, session, excels, Mapper, shopManager, new MissionService(excels, Mapper), parcelHandler);

        // 1. Shop_GachaRecruitList emits AccountLimitedGachaDB for 90071000 (PremiumDash)
        var listResp = await handler.GachaRecruitList(db, new ShopGachaRecruitListRequest { SessionKey = sessionKey }, new ShopGachaRecruitListResponse());
        Assert.NotNull(listResp.AccountLimitedGachaDBs);
        Assert.Contains(listResp.AccountLimitedGachaDBs!, x => x.Id == 90071000);

        // 2. Shop_PickupSelectionGachaSet persists chosen student and Shop_PickupSelectionGachaGet returns it
        await handler.PickupSelectionGachaSet(db, new ShopPickupSelectionGachaSetRequest
        {
            SessionKey = sessionKey,
            ShopRecruitID = 90071000,
            PickupCharacterSelection = new Dictionary<long, long> { [1] = 10033 }
        }, new ShopPickupSelectionGachaSetResponse());

        var getResp = await handler.PickupSelectionGachaGet(db, new ShopPickupSelectionGachaGetRequest
        {
            SessionKey = sessionKey,
            ShopRecruitId = 90071000
        }, new ShopPickupSelectionGachaGetResponse());
        Assert.Equal(10033L, getResp.PickupCharacterSelection![1]);

        // 3. Pulling on 90071000 (PremiumDash) and 900700000 (Encore) and 900800001 (Revival) succeeds with 10 results
        foreach (var shopId in new[] { 90071000L, 900700000L, 900800001L })
        {
            var banner = excels.GetTable<ShopRecruitExcelT>().First(x => x.Id == shopId);
            var buyResp = await handler.PickupSelectionGachaBuy(db, new ShopPickupSelectionGachaBuyRequest
            {
                SessionKey = sessionKey,
                ShopUniqueId = shopId,
                GoodsId = banner.TenGachaGoodsId,
                Cost = new ParcelCost
                {
                    ParcelInfos = [new ParcelInfo { Key = new ParcelKeyPair { Type = ParcelType.Currency, Id = (long)CurrencyTypes.Gem }, Amount = 1200 }]
                }
            }, new ShopPickupSelectionGachaBuyResponse());
            Assert.NotNull(buyResp.GachaResults);
            Assert.Equal(10, buyResp.GachaResults!.Count);
        }
    }

    private static List<ShopRecruitExcelT> ReadRealShopRecruitRows(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        using var conn = ExcelTableService.OpenExcelDbConnection(dbPath);
        var raw = new List<(long RowId, byte[] Bytes)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT rowid, Bytes FROM [ShopRecruitDBSchema] ORDER BY rowid";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                raw.Add((r.GetInt64(0), (byte[])r[1]));
        }
        var props = typeof(ShopRecruitExcelT).GetProperties();
        var slots = RecruitScheduleService.SelectSlotsForRows(typeof(ShopRecruitExcelT), "ShopRecruitExcel", props, raw);
        return raw.Select(x => (ShopRecruitExcelT)RealignedRowReader.Read(x.Bytes, typeof(ShopRecruitExcelT), slots)).ToList();
    }

    private static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !Directory.Exists(Path.Combine(dir, "Shittim-Server")))
            dir = Path.GetDirectoryName(dir);
        return dir!;
    }

    private static ExcelTableService LoadRealExcels()
    {
        var root = RepoRoot();
        var candidates = new[]
        {
            Path.Combine(root, "Shittim-Server", "Resources", "Dumped"),
            Path.Combine(root, "Shittim-Server", "bin", "Debug", "net10.0", "Resources", "Dumped"),
            Path.Combine(root, "Shittim-Server", "bin", "Release", "net10.0", "Resources", "Dumped"),
            Path.Combine(Directory.GetParent(root)!.FullName, "server_standalone", "Resources", "Dumped"),
        };
        ExcelTableService.DumpedDir = candidates.First(Directory.Exists);
        return new ExcelTableService();
    }

    private static SchaleDataContext NewContext(string path)
    {
        var context = new SchaleDataContext(
            new DbContextOptionsBuilder<SchaleDataContext>().UseSqlite($"Data Source={path}").Options);
        context.Database.EnsureCreated();
        return context;
    }

    private static AccountDBServer NewAccount(SchaleDataContext db, long gemBonus, long gemPaid = 0)
    {
        var account = new AccountDBServer { ServerId = 1, Nickname = "Sensei" };
        var currency = new AccountCurrencyDBServer(1);
        currency.CurrencyDict[CurrencyTypes.GemBonus] = gemBonus;
        currency.CurrencyDict[CurrencyTypes.GemPaid] = gemPaid;
        currency.CurrencyDict[CurrencyTypes.Gem] = gemBonus + gemPaid;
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

    private sealed class SimpleDbContextFactory(string path) : IDbContextFactory<SchaleDataContext>
    {
        public SchaleDataContext CreateDbContext() => NewContext(path);
        public Task<SchaleDataContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(NewContext(path));
    }

    private sealed class NullLogger<T> : ILogger<T>
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null!;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
