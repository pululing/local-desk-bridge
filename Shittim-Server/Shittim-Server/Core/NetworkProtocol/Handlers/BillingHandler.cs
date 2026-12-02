using AutoMapper;
using BlueArchiveAPI.Services;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.MX.Core.Math;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;
using Schale.FlatData;
using Serilog;
using Shittim_Server.Core;
using Shittim_Server.Services;

namespace Shittim_Server.Core.NetworkProtocol.Handlers;

public class BillingHandler : ProtocolHandlerBase
{
    private readonly ISessionKeyService _sessionService;
    private readonly ExcelTableService _excelTableService;
    private readonly ParcelHandler _parcelHandler;
    private readonly IMapper _mapper;

    public BillingHandler(
        IProtocolHandlerRegistry registry,
        ISessionKeyService sessionService,
        ExcelTableService excelTableService,
        ParcelHandler parcelHandler,
        IMapper mapper) : base(registry)
    {
        _sessionService = sessionService;
        _excelTableService = excelTableService;
        _parcelHandler = parcelHandler;
        _mapper = mapper;
    }

    // Official 1.96 5th-Anniversary Fes 3-star select ticket (ItemExcel 913000003, Banner 90080007, DisplayTag=13 IsNotForSale).
    public const long FesSelectTicketItemId = 913000003;

    [ProtocolHandler(Protocol.Billing_PurchaseListByNexon)]
    public async Task<BillingPurchaseListByNexonResponse> PurchaseListByNexon(
        SchaleDataContext db,
        BillingPurchaseListByNexonRequest request,
        BillingPurchaseListByNexonResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.CountList = [];
        response.OrderList = [];
        response.MonthlyProductList = [];
        response.BlockedProductDBs = [];
        response.GachaTicketItemIdList = GetUnclaimedGachaTicketIdsInMail(db, _excelTableService, account.ServerId, account.GameSettings.ServerDateTime());
        response.ProductMonthlyIdInMailList = [];
        // Official's standalone response carries this (as [] when empty) and has no IsTeenage key - that's a request-side field.
        response.DailyRecordIdInMailList = [];
        
        var battlePasses = db.BattlePasses.Where(x => x.AccountServerId == account.ServerId && x.PurchaseGroupId != 0).ToList();
        var battlePassProductList = new List<BattlePassProductPurchaseDB>();

        if (battlePasses.Any())
        {
            var productExcels = _excelTableService.GetTable<ProductExcelT>();
            var shopCashExcels = _excelTableService.GetTable<ShopCashExcelT>();

            foreach (var bp in battlePasses)
            {
                Log.Debug("[BillingHandler] BattlePassId: {BattlePassId}. Total Products: {ProductCount}", bp.BattlePassId, productExcels.Count);

                var battlePassProducts = productExcels.Where(x => x.ParcelType.Contains(ParcelType.ProductBattlePass)).ToList();
                Log.Debug("[BillingHandler] Found {MatchCount} products containing ProductBattlePass type.", battlePassProducts.Count);

                ProductExcelT product = null;
                
                product = battlePassProducts.FirstOrDefault(x => {
                    var idx = x.ParcelType.IndexOf(ParcelType.ProductBattlePass);
                    return idx >= 0 && idx < x.ParcelId.Count && x.ParcelId[idx] == bp.BattlePassId;
                });

                if (product != null)
                {
                    var shopCash = shopCashExcels.FirstOrDefault(x => x.CashProductId == product.Id);
                    
                    if (shopCash != null)
                    {
                        battlePassProductList.Add(new BattlePassProductPurchaseDB
                        {
                            ProductId = shopCash.Id, // Billing response expects ShopCashId as ProductId
                            BattlePassId = bp.BattlePassId,
                            PurchaseBattlePassGroupId = bp.PurchaseGroupId
                        });
                        Log.Debug("[BillingHandler] Mapped BattlePassId {BattlePassId} to ShopCashId {ShopCashId} via ProductId {ProductId}",
                            bp.BattlePassId, shopCash.Id, product.Id);
                    }
                    else
                    {
                        Log.Warning("[BillingHandler] ShopCash not found for ProductId: {ProductId} (BattlePassId: {BattlePassId})", product.Id, bp.BattlePassId);
                    }
                }
                else
                {
                    Log.Warning("[BillingHandler] No product found for BattlePassId: {BattlePassId} among {CandidateCount} candidates.", bp.BattlePassId, battlePassProducts.Count);
                }
            }
        }
        else
        {
            Log.Debug("[BillingHandler] No BattlePasses found for Account: {AccountServerId} with PurchaseGroupId != 0", account.ServerId);
        }

        response.BattlePassProductList = battlePassProductList;
        response.BattlePassIdInMailList = [];
        response.StreakRecordIdInMailList = [];

        return response;
    }

    [ProtocolHandler(Protocol.Billing_PurchaseListByYostar)]
    public async Task<BillingPurchaseListByYostarResponse> PurchaseListByYostar(
        SchaleDataContext db,
        BillingPurchaseListByYostarRequest request,
        BillingPurchaseListByYostarResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.CountList = [];
        response.OrderList = [];
        response.MonthlyProductList = [];
        response.BlockedProductDBs = [];

        var battlePasses = db.BattlePasses.Where(x => x.AccountServerId == account.ServerId && x.PurchaseGroupId != 0).ToList();
        var battlePassProductList = new List<BattlePassProductPurchaseDB>();
        if (battlePasses.Any())
        {
            var productExcels = _excelTableService.GetTable<ProductExcelT>();
            var shopCashExcels = _excelTableService.GetTable<ShopCashExcelT>();
            foreach (var bp in battlePasses)
            {
                var product = productExcels.FirstOrDefault(x => {
                    var idx = x.ParcelType.IndexOf(ParcelType.ProductBattlePass);
                    return idx >= 0 && idx < x.ParcelId.Count && x.ParcelId[idx] == bp.BattlePassId;
                });
                var shopCash = product == null ? null : shopCashExcels.FirstOrDefault(x => x.CashProductId == product.Id);
                if (shopCash == null) continue;

                battlePassProductList.Add(new BattlePassProductPurchaseDB
                {
                    ProductId = shopCash.Id, // Billing response expects ShopCashId as ProductId
                    BattlePassId = bp.BattlePassId,
                    PurchaseBattlePassGroupId = bp.PurchaseGroupId
                });
            }
        }
        response.BattlePassProductList = battlePassProductList;

        return response;
    }

    // there is no billing backend to hand the order to, so the ShopCashId doubles as the order id and TransactionEnd grants straight off it
    [ProtocolHandler(Protocol.Billing_TransactionStartByYostar)]
    public async Task<BillingTransactionStartByYostarResponse> TransactionStartByYostar(
        SchaleDataContext db,
        BillingTransactionStartByYostarRequest request,
        BillingTransactionStartByYostarResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.PurchaseCount = 1;
        response.PurchaseResetDate = DateTime.MinValue;
        response.PurchaseOrderId = request.ShopCashId;
        response.PurchaseServerTag = PurchaseServerTag.Production;

        return response;
    }

    [ProtocolHandler(Protocol.Billing_TransactionEndByYostar)]
    public async Task<BillingTransactionEndByYostarResponse> TransactionEndByYostar(
        SchaleDataContext db,
        BillingTransactionEndByYostarRequest request,
        BillingTransactionEndByYostarResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        response.CountList = [];
        response.MonthlyProductList = [];
        response.BattlePassProductList = [];

        if (request.EndType != BillingTransactionEndType.Success)
            return response;

        var shopCash = _excelTableService.GetTable<ShopCashExcelT>().FirstOrDefault(x => x.Id == request.PurchaseOrderId);
        var product = shopCash == null ? null : _excelTableService.GetTable<ProductExcelT>().FirstOrDefault(x => x.Id == shopCash.CashProductId);
        if (product == null)
            return response;

        var parcelTypes = product.ParcelType ?? [];
        var parcelIds = product.ParcelId ?? [];
        var parcelAmounts = product.ParcelAmount ?? [];

        var parcels = new List<ParcelInfo>();
        for (int i = 0; i < parcelTypes.Count; i++)
        {
            parcels.Add(new ParcelInfo
            {
                Key = new ParcelKeyPair { Type = parcelTypes[i], Id = parcelIds[i] },
                Amount = parcelAmounts[i]
            });
        }

        var parcelResultDB = new ParcelResultDB();
        await _parcelHandler.BuildParcel(db, account, parcels, parcelResultDB);

        response.ParcelResult = parcelResultDB;
        response.PurchaseCount = 1;
        response.CountList = [new PurchaseCountDB
        {
            ShopCashId = shopCash.Id,
            PurchaseCount = 1,
            ResetDate = DateTime.MinValue,
            PurchaseDate = account.GameSettings.ServerDateTime(),
            ManualResetDate = null
        }];

        return response;
    }

    [ProtocolHandler(Protocol.Billing_PurchaseFreeProduct)]
    public async Task<BillingPurchaseFreeProductResponse> PurchaseFreeProduct(
        SchaleDataContext db,
        BillingPurchaseFreeProductRequest request,
        BillingPurchaseFreeProductResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        var parcelResultDB = await GrantCashShopProductAsync(
            db, account, _excelTableService, _parcelHandler, request.ShopCashId);

        response.ParcelResult = parcelResultDB;
        response.PurchaseProduct = new PurchaseCountDB
        {
            ShopCashId = request.ShopCashId,
            PurchaseCount = TrainerStateService.UnlimitedCashShop ? 0 : 1,
            ResetDate = DateTime.MinValue,
            PurchaseDate = account.GameSettings.ServerDateTime(),
            ManualResetDate = null
        };

        await db.SaveChangesAsync();
        return response;
    }

    [ProtocolHandler(Protocol.Billing_CheckConditionCashShopGoods)]
    public async Task<BillingCheckConditionCashGoodsResponse> CheckConditionCashShopGoods(
        SchaleDataContext db,
        BillingCheckConditionCashGoodsRequest request,
        BillingCheckConditionCashGoodsResponse response)
    {
        // Always allow
        response.result = true;
        return response;
    }

    [ProtocolHandler(Protocol.Billing_PurchaseCashShopVerifyByNexon)]
    public async Task<BillingPurchaseCashShopVerifyByNexonResponse> PurchaseCashShopVerifyByNexon(
        SchaleDataContext db,
        BillingPurchaseCashShopVerifyByNexonRequest request,
        BillingPurchaseCashShopVerifyByNexonResponse response)
    {
        var account = await _sessionService.GetAuthenticatedUser(db, request.SessionKey);

        // Nexon Global / Steam client ignores ParcelResult on Billing_PurchaseCashShopVerifyByNexon (never calls SyncParcelResultDB);
        // paid cash-shop products are delivered as Semi-Permanent Cash Mail and settled immediately when claimed via Mail_ReceiveSemiPermanent.
        var mail = await DeliverCashShopProductToMailAsync(
            db, account, _excelTableService, request.ShopCashId, request.SelectionDBs);

        response.ParcelResult = null;
        response.MailDB = mail != null ? _mapper.Map<MailDB>(mail) : null;
        response.PurchaseCount = TrainerStateService.UnlimitedCashShop ? 0 : 1;
        response.CountList = [];
        response.MonthlyProductList = [];
        response.ProductMonthlyIdInMailList = mail != null && mail.Type == MailType.MonthlyProductPackage && mail.ProductId.HasValue
            ? [mail.ProductId.Value]
            : [];
        response.GachaTicketItemIdList = GetUnclaimedGachaTicketIdsInMail(db, _excelTableService, account.ServerId, account.GameSettings.ServerDateTime());
        response.BattlePassIdInMailList = [];
        response.DailyRecordIdInMailList = [];
        response.StreakRecordIdInMailList = [];
        response.stampId = "shittim-stamp-00000000-0000-0000-0000-000000000001";

        if (mail != null)
            response.ServerNotification |= ServerNotificationFlag.NewMailArrived | ServerNotificationFlag.HasUnreadSemiPermanentMail;

        // Basic response fields to satisfy client
        response.shopId = request.ShopCashId.ToString();
        response.currency = string.IsNullOrWhiteSpace(request.CurrencyCode) ? "USD" : request.CurrencyCode;
        response.itemPrice = request.CurrencyValue;

        return response;
    }

    internal readonly record struct ResolvedCashShopProduct(
        ShopCashExcelT ShopCash,
        List<ParcelInfo> Parcels,
        List<(long BattlePassId, long GroupId)> BattlePassUnlocks,
        bool IsMonthly,
        bool IsBattlePass);

    internal static ResolvedCashShopProduct? ResolveCashShopProduct(
        ExcelTableService excelService,
        long shopCashId,
        List<ShopCashProductSelectionDB>? selectionDBs = null,
        int repeatCount = 1)
    {
        var count = Math.Clamp(repeatCount, 1, 100);
        var shopCash = excelService.GetTable<ShopCashExcelT>().FirstOrDefault(x => x.Id == shopCashId);
        if (shopCash == null)
            return null;

        var parcels = new List<ParcelInfo>();
        var battlePassUnlocks = new List<(long BattlePassId, long GroupId)>();
        var isMonthly = false;
        var isBattlePass = false;

        static void AppendParcels(
            List<ParcelInfo> dst,
            List<(long BattlePassId, long GroupId)> bpDst,
            List<ParcelType>? types,
            List<long>? ids,
            List<long>? amounts,
            int multiplier)
        {
            if (types == null || ids == null || amounts == null)
                return;
            var n = Math.Min(types.Count, Math.Min(ids.Count, amounts.Count));
            for (var i = 0; i < n; i++)
            {
                if (types[i] == ParcelType.None || amounts[i] <= 0)
                    continue;
                if (types[i] == ParcelType.ProductBattlePass)
                {
                    bpDst.Add((ids[i], 1));
                    continue;
                }
                dst.Add(new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = types[i], Id = ids[i] },
                    Amount = amounts[i] * multiplier,
                    Multiplier = BasisPoint.One,
                    Probability = BasisPoint.One
                });
            }
        }

        var productId = shopCash.CashProductId;
        var matched = false;

        if (shopCash.PackageType == PurchaseSourceType.ProductMonthly || shopCash.PackageClientType == PurchaseSourceType.ProductMonthly)
        {
            var monthly = excelService.GetTable<ProductMonthlyExcelT>().FirstOrDefault(x => x.Id == productId);
            if (monthly != null)
            {
                AppendParcels(parcels, battlePassUnlocks, monthly.ParcelType, monthly.ParcelId, monthly.ParcelAmount, count);
                AppendParcels(parcels, battlePassUnlocks, monthly.DailyParcelType, monthly.DailyParcelId, monthly.DailyParcelAmount, count);
                isMonthly = true;
                matched = true;
            }
        }
        else if (shopCash.PackageType == PurchaseSourceType.ProductBattlePass || shopCash.PackageClientType == PurchaseSourceType.ProductBattlePass)
        {
            var bpProduct = excelService.GetTable<ProductBattlePassExcelT>().FirstOrDefault(x => x.Id == productId);
            if (bpProduct != null)
            {
                AppendParcels(parcels, battlePassUnlocks, bpProduct.ParcelType, bpProduct.ParcelId, bpProduct.ParcelAmount, count);
                var groupId = bpProduct.BattlePassProductGroupId > 0 ? bpProduct.BattlePassProductGroupId : 1;
                foreach (var season in excelService.GetTable<BattlePassInfoExcelT>())
                    battlePassUnlocks.Add((season.Id, groupId));
                isBattlePass = true;
                matched = true;
            }
        }
        else if (shopCash.PackageType == PurchaseSourceType.ProductSelect || shopCash.PackageClientType == PurchaseSourceType.ProductSelect)
        {
            var selectProduct = excelService.GetTable<ProductSelectExcelT>().FirstOrDefault(x => x.Id == productId);
            if (selectProduct != null)
            {
                AppendParcels(parcels, battlePassUnlocks, selectProduct.ParcelType, selectProduct.ParcelId, selectProduct.ParcelAmount, count);
                matched = true;
            }
        }

        if (!matched)
        {
            var product = excelService.GetTable<ProductExcelT>().FirstOrDefault(x => x.Id == productId);
            if (product != null)
            {
                AppendParcels(parcels, battlePassUnlocks, product.ParcelType, product.ParcelId, product.ParcelAmount, count);
                matched = true;
            }
            else
            {
                var monthly = excelService.GetTable<ProductMonthlyExcelT>().FirstOrDefault(x => x.Id == productId);
                if (monthly != null)
                {
                    AppendParcels(parcels, battlePassUnlocks, monthly.ParcelType, monthly.ParcelId, monthly.ParcelAmount, count);
                    AppendParcels(parcels, battlePassUnlocks, monthly.DailyParcelType, monthly.DailyParcelId, monthly.DailyParcelAmount, count);
                    isMonthly = true;
                    matched = true;
                }
                else
                {
                    var bpProduct = excelService.GetTable<ProductBattlePassExcelT>().FirstOrDefault(x => x.Id == productId);
                    if (bpProduct != null)
                    {
                        AppendParcels(parcels, battlePassUnlocks, bpProduct.ParcelType, bpProduct.ParcelId, bpProduct.ParcelAmount, count);
                        var groupId = bpProduct.BattlePassProductGroupId > 0 ? bpProduct.BattlePassProductGroupId : 1;
                        foreach (var season in excelService.GetTable<BattlePassInfoExcelT>())
                            battlePassUnlocks.Add((season.Id, groupId));
                        isBattlePass = true;
                        matched = true;
                    }
                    else
                    {
                        var selectProduct = excelService.GetTable<ProductSelectExcelT>().FirstOrDefault(x => x.Id == productId);
                        if (selectProduct != null)
                        {
                            AppendParcels(parcels, battlePassUnlocks, selectProduct.ParcelType, selectProduct.ParcelId, selectProduct.ParcelAmount, count);
                            matched = true;
                        }
                    }
                }
            }
        }

        if (selectionDBs != null && selectionDBs.Count > 0)
        {
            var selectionGroups = excelService.GetTable<ProductSelectionGroupExcelT>();
            var autoSelectionGroups = excelService.GetTable<ProductAutoSelectionGroupExcelT>();
            foreach (var sel in selectionDBs)
            {
                var entry = selectionGroups.FirstOrDefault(x =>
                    x.ProductSelectionGroupId == sel.SlotGroupId &&
                    x.ProductSelectionGroupComponentId == sel.SelectionId);
                if (entry != null && entry.ParcelType != ParcelType.None && entry.ResultAmount > 0)
                {
                    parcels.Add(new ParcelInfo
                    {
                        Key = new ParcelKeyPair { Type = entry.ParcelType, Id = entry.ParcelId },
                        Amount = entry.ResultAmount * count,
                        Multiplier = BasisPoint.One,
                        Probability = BasisPoint.One
                    });
                    continue;
                }

                // 1.96 auto-select packages (e.g. 81700 Favorite Gift Select, 81711 Eleph Auto-Select) send CharacterId as SelectionId.
                var autoEntry = autoSelectionGroups.FirstOrDefault(x =>
                    x.ProductAutoSelectionGroupId == sel.SlotGroupId &&
                    x.CharacterId == sel.SelectionId);
                if (autoEntry != null)
                {
                    AppendParcels(parcels, battlePassUnlocks, autoEntry.RewardParcelType, autoEntry.RewardParcelId, autoEntry.ResultAmount, count);
                }
            }
        }

        return new ResolvedCashShopProduct(shopCash, parcels, battlePassUnlocks, isMonthly, isBattlePass);
    }

    internal static async Task<MailDBServer?> DeliverCashShopProductToMailAsync(
        SchaleDataContext db,
        AccountDBServer account,
        ExcelTableService excelService,
        long shopCashId,
        List<ShopCashProductSelectionDB>? selectionDBs = null,
        int repeatCount = 1)
    {
        var resolvedOpt = ResolveCashShopProduct(excelService, shopCashId, selectionDBs, repeatCount);
        if (resolvedOpt == null)
            return null;

        var resolved = resolvedOpt.Value;
        var mailType = resolved.IsMonthly ? MailType.MonthlyProductPackage : MailType.CashShopBuy;
        var sysMail = excelService.GetTable<SystemMailExcelT>().FirstOrDefault(x => x.MailType == mailType);

        var sender = !string.IsNullOrWhiteSpace(sysMail?.Sender) ? sysMail.Sender : "UI_MAILBOX_POST_SENDER_SCHALE";
        var comment = !string.IsNullOrWhiteSpace(sysMail?.Comment) ? sysMail.Comment : "UI_MAILBOX_REWARD_Product_Cash_Type";
        var expireDays = sysMail != null && sysMail.ExpiredDay > 0 ? sysMail.ExpiredDay : 3650L;

        var mailParcels = new List<ParcelInfo>(resolved.Parcels);
        foreach (var (battlePassId, groupId) in resolved.BattlePassUnlocks.Distinct())
        {
            mailParcels.Add(new ParcelInfo
            {
                Key = new ParcelKeyPair { Type = ParcelType.ProductBattlePass, Id = battlePassId },
                Amount = groupId,
                Multiplier = BasisPoint.One,
                Probability = BasisPoint.One
            });
        }

        var now = account.GameSettings.ServerDateTime();
        var mail = new MailDBServer
        {
            AccountServerId = account.ServerId,
            Type = mailType,
            UniqueId = resolved.ShopCash.Id,
            OrderId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            ProductId = resolved.ShopCash.CashProductId,
            IsCashMail = true,
            Sender = sender,
            Comment = comment,
            // Existing SQLite schemas define Mails.LocalizedSender/LocalizedComment as TEXT NOT NULL;
            // store empty dictionaries ("{}") so inserts satisfy NOT NULL while ToOfficialLocalized + [OmitWhenEmpty]
            // omit them on the wire so the client resolves Sender/Comment localization keys cleanly.
            LocalizedSender = new Dictionary<Language, string>(),
            LocalizedComment = new Dictionary<Language, string>(),
            SendDate = now,
            ExpireDate = now.AddDays(expireDays),
            ParcelInfos = mailParcels,
            RemainParcelInfos = null
        };

        db.Mails.Add(mail);
        await db.SaveChangesAsync();
        MailNotificationService.MarkNewMail(account.ServerId);

        return mail;
    }

    internal static List<long> GetUnclaimedGachaTicketIdsInMail(
        SchaleDataContext db,
        ExcelTableService excelService,
        long accountServerId,
        DateTime now)
    {
        var gachaTicketItemIds = excelService.GetTable<ItemExcelT>()
            .Where(i => i.GachaTicket != GachaTicketType.None)
            .Select(i => i.Id)
            .ToHashSet();

        if (gachaTicketItemIds.Count == 0)
            return [];

        var unclaimed = db.GetAccountMails(accountServerId)
            .Where(m => m.ReceiptDate == null && (m.ExpireDate == null || m.ExpireDate > now))
            .ToList();

        var found = new HashSet<long>();
        foreach (var mail in unclaimed)
        {
            if (mail.ParcelInfos == null)
                continue;
            foreach (var parcel in mail.ParcelInfos)
            {
                if (parcel.Key.Type == ParcelType.Item && parcel.Amount > 0 && gachaTicketItemIds.Contains(parcel.Key.Id))
                    found.Add(parcel.Key.Id);
            }
        }

        return found.OrderBy(x => x).ToList();
    }

    internal static Task<MailDBServer> DeliverSpecialTicketToMailAsync(
        SchaleDataContext db,
        AccountDBServer account,
        ExcelTableService excelService,
        long itemUniqueId,
        long count = 1,
        bool isFesAnniversaryGift = false) =>
        DeliverItemToMailAsync(db, account, excelService, itemUniqueId, Math.Clamp(count, 1, 100), isFesAnniversaryGift);

    internal static async Task<MailDBServer> DeliverItemToMailAsync(
        SchaleDataContext db,
        AccountDBServer account,
        ExcelTableService excelService,
        long itemUniqueId,
        long count = 1,
        bool isFesAnniversaryGift = false)
    {
        var amount = Math.Clamp(count, 1, 100_000);
        var now = account.GameSettings.ServerDateTime();
        var itemExcel = excelService.GetTable<ItemExcelT>().FirstOrDefault(x => x.Id == itemUniqueId);
        var locEtc = itemExcel == null
            ? null
            : excelService.GetTable<LocalizeEtcExcelT>().FirstOrDefault(x => x.Key == itemExcel.LocalizeEtcId);
        var itemNameTw = locEtc?.NameTw ?? $"Item #{itemUniqueId}";
        var itemNameEn = locEtc?.NameEn ?? itemNameTw;
        var itemNameJp = locEtc?.NameJp ?? itemNameTw;
        var itemNameKr = locEtc?.NameKr ?? itemNameTw;

        var isGachaTicket = itemExcel != null && itemExcel.GachaTicket != GachaTicketType.None;
        var commentTw = isFesAnniversaryGift
            ? $"感謝老師一直以來的支持！附上「{itemNameTw}」，領取後可於招募頁面直接選擇一名慶典★3學生。"
            : isGachaTicket
                ? $"已為您發送「{itemNameTw}」×{amount}，領取後即可於招募頁面使用。"
                : $"已為您發送「{itemNameTw}」×{amount}，領取後立即同步至背包。";
        var commentEn = isFesAnniversaryGift
            ? $"Thank you for your continued support! Claim {itemNameEn} to select a Festival 3-star student."
            : isGachaTicket
                ? $"Delivered {itemNameEn} x{amount}. Claim from Mailbox to use in Recruitment."
                : $"Delivered {itemNameEn} x{amount}. Claim from Mailbox to sync immediately.";
        var commentJp = isFesAnniversaryGift
            ? $"いつも応援ありがとうございます！「{itemNameJp}」をお受け取りください。"
            : $"「{itemNameJp}」×{amount}をお送りしました。";
        var commentKr = isFesAnniversaryGift
            ? $"선생님께 감사의 마음을 담아 「{itemNameKr}」을(를) 보내드립니다."
            : $"「{itemNameKr}」×{amount}이(가) 우편으로 지급되었습니다.";

        var mail = new MailDBServer
        {
            AccountServerId = account.ServerId,
            Type = MailType.System,
            UniqueId = itemUniqueId,
            IsCashMail = false,
            Sender = "SCHALE",
            Comment = commentTw,
            LocalizedSender = new Dictionary<Language, string>
            {
                [Language.Tw] = "夏萊營運團隊",
                [Language.En] = "SCHALE",
                [Language.Jp] = "シャーレ運営",
                [Language.Kr] = "샬레 운영팀",
            },
            LocalizedComment = new Dictionary<Language, string>
            {
                [Language.Tw] = commentTw,
                [Language.En] = commentEn,
                [Language.Jp] = commentJp,
                [Language.Kr] = commentKr,
            },
            SendDate = now,
            ExpireDate = now.AddDays(365),
            ParcelInfos =
            [
                new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = ParcelType.Item, Id = itemUniqueId },
                    Amount = amount,
                    Multiplier = BasisPoint.One,
                    Probability = BasisPoint.One
                }
            ],
            RemainParcelInfos = null
        };

        db.Mails.Add(mail);
        await db.SaveChangesAsync();
        MailNotificationService.MarkNewMail(account.ServerId);
        return mail;
    }

    internal static async Task<MailDBServer?> EnsureFesSelectTicketGiftMailAsync(
        SchaleDataContext db,
        AccountDBServer account,
        ExcelTableService excelService)
    {
        account.ContentInfo.GrantedSpecialMailIds ??= [];
        if (account.ContentInfo.GrantedSpecialMailIds.Contains(FesSelectTicketItemId))
            return null;

        if (!excelService.GetTable<ItemExcelT>().Any(x => x.Id == FesSelectTicketItemId))
            return null;

        var alreadyOwned = db.Items.Any(i =>
            i.AccountServerId == account.ServerId && i.UniqueId == FesSelectTicketItemId && i.StackCount > 0);
        var now = account.GameSettings.ServerDateTime();
        var alreadyInMail = db.GetAccountMails(account.ServerId)
            .Where(m => m.ReceiptDate == null && (m.ExpireDate == null || m.ExpireDate > now))
            .AsEnumerable()
            .Any(m => m.ParcelInfos != null && m.ParcelInfos.Any(p => p.Key.Type == ParcelType.Item && p.Key.Id == FesSelectTicketItemId));

        account.ContentInfo.GrantedSpecialMailIds.Add(FesSelectTicketItemId);
        var trackedAccount = db.ChangeTracker.Entries<AccountDBServer>()
            .FirstOrDefault(e => e.Entity.ServerId == account.ServerId);
        if (trackedAccount != null)
            trackedAccount.Property(a => a.ContentInfo).IsModified = true;
        else
            db.Entry(account).Property(a => a.ContentInfo).IsModified = true;

        if (alreadyOwned || alreadyInMail)
        {
            await db.SaveChangesAsync();
            return null;
        }

        return await DeliverSpecialTicketToMailAsync(
            db, account, excelService, FesSelectTicketItemId, count: 1, isFesAnniversaryGift: true);
    }

    internal static List<BattlePassInfoDB> ApplyBattlePassUnlocks(
        SchaleDataContext db,
        AccountDBServer account,
        IEnumerable<(long BattlePassId, long GroupId)> battlePassUnlocks)
    {
        var unlocked = new List<BattlePassInfoDB>();
        var distinct = battlePassUnlocks.Distinct().ToList();
        if (distinct.Count == 0)
            return unlocked;

        var now = account.GameSettings.ServerDateTime();
        foreach (var (battlePassId, groupId) in distinct)
        {
            var bp = db.BattlePasses.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.BattlePassId == battlePassId);
            if (bp == null)
            {
                bp = new Schale.Data.GameModel.BattlePassDBServer
                {
                    AccountServerId = account.ServerId,
                    BattlePassId = battlePassId,
                    PassLevel = 1,
                    PassExp = 0,
                    PurchaseGroupId = groupId,
                    ReceiveRewardLevel = 0,
                    ReceivePurchaseRewardLevel = 0,
                    WeeklyPassExp = 0,
                    LastWeeklyPassExpLimitRefreshDate = now
                };
                db.BattlePasses.Add(bp);
            }
            else if (bp.PurchaseGroupId < groupId)
            {
                bp.PurchaseGroupId = groupId;
            }

            unlocked.Add(new BattlePassInfoDB
            {
                BattlePassId = bp.BattlePassId,
                PassLevel = bp.PassLevel,
                PassExp = bp.PassExp,
                PurchaseGroupId = bp.PurchaseGroupId,
                ReceiveRewardLevel = bp.ReceiveRewardLevel,
                ReceivePurchaseRewardLevel = bp.ReceivePurchaseRewardLevel,
                WeeklyPassExp = bp.WeeklyPassExp,
                LastWeeklyPassExpLimitRefreshDate = bp.LastWeeklyPassExpLimitRefreshDate
            });
        }

        return unlocked;
    }

    // Direct cash-shop fulfillment path used by Billing_PurchaseFreeProduct and the trainer direct-grant endpoint.
    // Supports regular packs, monthly packs, Battle Pass unlocks, and selection tickets.
    internal static async Task<ParcelResultDB> GrantCashShopProductAsync(
        SchaleDataContext db,
        AccountDBServer account,
        ExcelTableService excelService,
        ParcelHandler parcelHandler,
        long shopCashId,
        List<ShopCashProductSelectionDB>? selectionDBs = null,
        int repeatCount = 1)
    {
        var resolvedOpt = ResolveCashShopProduct(excelService, shopCashId, selectionDBs, repeatCount);
        if (resolvedOpt == null)
            return new ParcelResultDB();

        var resolved = resolvedOpt.Value;
        ApplyBattlePassUnlocks(db, account, resolved.BattlePassUnlocks);

        var parcelResultDB = new ParcelResultDB();
        if (resolved.Parcels.Count > 0)
            await parcelHandler.BuildParcel(db, account, resolved.Parcels, parcelResultDB);

        return parcelResultDB;
    }

    // Nexon validate/finish run over the stamp web endpoints (the client's BillingValidateNexonResponse is that JSON), so this gateway pair is dead in the retail client.
    [ProtocolHandler(Protocol.Billing_ValidateByNexon)]
    public async Task<BillingValidateByNexonResponse> ValidateByNexon(
        SchaleDataContext db,
        BillingValidateByNexonRequest request,
        BillingValidateByNexonResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }

    [ProtocolHandler(Protocol.Billing_FinishByNexon)]
    public async Task<BillingFinishByNexonResponse> FinishByNexon(
        SchaleDataContext db,
        BillingFinishByNexonRequest request,
        BillingFinishByNexonResponse response)
    {
        await _sessionService.GetAuthenticatedUser(db, request.SessionKey);
        return response;
    }
}
