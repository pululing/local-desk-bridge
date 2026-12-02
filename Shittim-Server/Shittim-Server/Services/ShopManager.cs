using AutoMapper;
using BlueArchiveAPI.Services;
using Microsoft.EntityFrameworkCore;
using Schale.Data;
using Schale.Data.GameModel;
using Schale.Excel;
using Schale.Data.ModelMapping;
using Schale.FlatData;
using Schale.MX.Core.Math;
using Schale.MX.GameLogic.DBModel;
using Schale.MX.GameLogic.Parcel;
using Schale.MX.NetworkProtocol;

namespace Shittim_Server.Services;

public readonly record struct GachaExecutionResult(
    List<ItemDBServer> AcquiredItems,
    List<GachaResult> GachaResults,
    ShopRecruitMileageHistoryDB? MileageHistory,
    List<ParcelInfo>? MileageRewards,
    long ResolvedStackGachaGroupId,
    AccountCurrencyDB? UpdatedCurrency);

public class ShopManager
{
    private readonly ExcelTableService _excelTableService;
    private readonly SharedDataCacheService _sharedDataCacheService;
    private readonly ParcelHandler _parcelHandler;
    private readonly IMapper _mapper;

    private readonly List<ItemExcelT> _itemExcels;
    private readonly List<GoodsExcelT> _goodsExcels;
    private readonly List<PickupDuplicateBonusExcelT> _pickupDuplicateBonusExcels;
    private readonly List<ShopRecruitExcelT> _shopRecruitmentExcels;
    private readonly List<ShopRecruitMileageExcelT> _shopRecruitMileageExcels;
    private readonly List<ShopRecruitStackExcelT> _shopRecruitStackExcels;
    private readonly List<CharacterExcelT> _characterExcels;
    private readonly Dictionary<long, CharacterExcelT> _characterById;
    private readonly Dictionary<long, List<GachaElementExcelT>> _gachaElementsByGroup;
    private readonly Dictionary<long, List<GachaElementRecursiveExcelT>> _gachaRecursiveByGroup;

    public ShopManager(
        ExcelTableService excelTableService,
        SharedDataCacheService sharedDataCacheService,
        ParcelHandler parcelHandler,
        IMapper mapper)
    {
        _excelTableService = excelTableService;
        _sharedDataCacheService = sharedDataCacheService;
        _parcelHandler = parcelHandler;
        _mapper = mapper;

        _itemExcels = _excelTableService.GetTable<ItemExcelT>();
        _goodsExcels = _excelTableService.GetTable<GoodsExcelT>();
        _pickupDuplicateBonusExcels = _excelTableService.GetTable<PickupDuplicateBonusExcelT>();
        _shopRecruitmentExcels = _excelTableService.GetTable<ShopRecruitExcelT>();
        _shopRecruitMileageExcels = _excelTableService.GetTable<ShopRecruitMileageExcelT>();
        _shopRecruitStackExcels = _excelTableService.GetTable<ShopRecruitStackExcelT>();
        _characterExcels = _excelTableService.GetTable<CharacterExcelT>()
            .GetReleaseCharacters().ToList();
        _characterById = _excelTableService.GetTable<CharacterExcelT>()
            .GroupBy(x => x.Id)
            .ToDictionary(g => g.Key, g => g.First());
        _gachaElementsByGroup = _excelTableService.GetTable<GachaElementExcelT>()
            .GroupBy(x => x.GachaGroupID)
            .ToDictionary(g => g.Key, g => g.ToList());
        _gachaRecursiveByGroup = _excelTableService.GetTable<GachaElementRecursiveExcelT>()
            .GroupBy(x => x.GachaGroupID)
            .ToDictionary(g => g.Key, g => g.ToList());
    }

    private long ResolveGachaAmount(ShopBuyGacha3Request req, List<ParcelResult>? parcelConsume)
    {
        var banner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == req.ShopUniqueId);
        if (banner != null && req.GoodsId > 0)
        {
            if (req.GoodsId == banner.OneGachaGoodsId || req.GoodsId == banner.WishListOneGachaGoodsId)
                return 1;
            if (req.GoodsId == banner.TenGachaGoodsId || req.GoodsId == banner.WishListTenGachaGoodsId)
                return 10;
        }

        if (parcelConsume != null && parcelConsume.Count > 0)
        {
            long gemTotal = 0;
            long ticketTotal = 0;
            foreach (var parcel in parcelConsume)
            {
                if (parcel.Type == ParcelType.Currency && parcel.Id is (long)CurrencyTypes.Gem or (long)CurrencyTypes.GemBonus or (long)CurrencyTypes.GemPaid)
                    gemTotal += parcel.Amount;
                else if (parcel.Type == ParcelType.Item)
                    ticketTotal += GachaService.GetGachaAmountByItem(_itemExcels, parcel.Id) * Math.Max(1, parcel.Amount);
            }

            if (ticketTotal > 0)
                return ticketTotal;
            if (gemTotal > 0)
                return Math.Max(1, gemTotal / 120);
        }

        return 10;
    }

    public async Task<(AccountCurrencyDB, List<ItemDB>?, long)> ConsumeCurrency(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req)
    {
        List<ItemDB> consumedItems = [];

        if (req.Cost == null || req.Cost.ParcelInfos == null || req.Cost.ParcelInfos.Count == 0)
        {
            var currentCurrencyEntity = context.GetAccountCurrencies(account.ServerId).FirstOrDefault();
            var currentCurrencyDB = currentCurrencyEntity?.ToMap(_mapper) ?? new AccountCurrencyDB();
            return (currentCurrencyDB, consumedItems, ResolveGachaAmount(req, null));
        }

        var parcelConsume = ParcelResult.ConvertParcelResult(req.Cost.ParcelInfos);
        var gachaAmount = ResolveGachaAmount(req, parcelConsume);

        // Enforce item ownership before mutating DB so depleted tickets (e.g. Start Dash II, PC-Only, Special 3*)
        // cannot be reused infinitely, and snapshot ServerId -> UniqueId for removed-item sync below.
        var requiredItems = parcelConsume
            .Where(p => p.Type == ParcelType.Item && p.Amount > 0)
            .GroupBy(p => p.Id)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));

        var consumedServerIdToUniqueId = new Dictionary<long, long>();
        foreach (var (itemUniqueId, requiredAmount) in requiredItems)
        {
            var owned = context.Items.FirstOrDefault(x =>
                x.AccountServerId == account.ServerId && x.UniqueId == itemUniqueId);
            if (owned == null || owned.StackCount < requiredAmount)
            {
                throw new WebAPIException(WebAPIErrorCode.ItemNotFound,
                    $"Insufficient gacha ticket/item {itemUniqueId}: have {owned?.StackCount ?? 0}, need {requiredAmount}");
            }
            consumedServerIdToUniqueId[owned.ServerId] = owned.UniqueId;
        }

        var parcelResolver = await _parcelHandler.BuildParcel(context, account, parcelConsume, isConsume: true);
        if (parcelResolver.ParcelResult.ItemDBs.Count > 0)
            consumedItems.AddRange(parcelResolver.ParcelResult.ItemDBs.Values);

        // Client 1.96 ShopBuyGacha3NetworkTask.SyncCurrencyAndItemInventory (VA 0x18225F580) calls
        // ItemInventoryObject.Sync(response.ConsumedItems, false) (VA 0x181FEF770), whose predicate
        // <Sync>b__6_0 (VA 0x181FF2BE0) removes every ItemDB with StackCount == 0 by ServerId.
        foreach (var removedServerId in parcelResolver.ParcelResult.RemovedItemIds)
        {
            if (consumedServerIdToUniqueId.TryGetValue(removedServerId, out var uniqueId)
                && !consumedItems.Any(x => x.ServerId == removedServerId))
            {
                consumedItems.Add(new ItemDB
                {
                    ServerId = removedServerId,
                    UniqueId = uniqueId,
                    StackCount = 0
                });
            }
        }

        return (parcelResolver.ParcelResult.AccountCurrencyDB, consumedItems, gachaAmount);
    }

    // The recruit point exchange arrives on the gacha protocols, not Shop_BuyMerchandise: the client's ShopRecruitBuyStudentNetworkTask sends Shop_BuyGacha3 (Shop_PickupSelectionGachaBuy on selection banners) with GoodsId pointing at the RecruitSellection goods and Cost carrying the coins. That goods rewards the chosen character directly, so it must never be rolled as a ten-pull.
    public async Task<(AccountCurrencyDB, List<ItemDB>, List<GachaResult>)?> TryBuyStudent(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req)
    {
        var goods = _goodsExcels.FirstOrDefault(x => x.Id == req.GoodsId);
        if (goods == null || goods.ParcelType == null)
            return null;

        var characterSlot = goods.ParcelType.IndexOf(ParcelType.Character);
        if (characterSlot < 0)
            return null;

        var (accountCurrency, consumedItems, _) = await ConsumeCurrency(context, account, req);

        var character = _characterExcels.GetCharacter(goods.ParcelId[characterSlot]);
        var gachaList = new List<GachaResult>();
        var itemList = new List<ItemDBServer>();
        await GachaService.AddGachaResult(context, account, _mapper, character, gachaList, itemList);

        // the coin's post-consume stack rides AcquiredItems, same as the pull path reporting the coins it awards
        var acquired = itemList.ToMapList(_mapper);
        if (consumedItems != null)
            acquired.AddRange(consumedItems);

        return (accountCurrency, acquired, gachaList);
    }

    public async Task<(List<ItemDBServer>, List<GachaResult>)> CreateTenGacha(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req, long gachaAmount)
    {
        var result = await ExecuteGacha(context, account, req, gachaAmount);
        return (result.AcquiredItems, result.GachaResults);
    }

    // Matches 1.96.480345 MX.Data.ShopRecruitMileageInfo.BuildRewardData + GetRewardParcels:
    // Non-loop tiers accumulate offsets across MileageRewardGroupId changes (10,30,...,390 for groups 1..3),
    // and loop tiers (20,40,...,200) repeat in cycles of LoopRewardRecruitAmount (200) after LoopStartRewardRecruitAmount (390).
    public static List<ParcelInfo> EvaluateMileageRewards(
        List<ShopRecruitMileageExcelT> mileageExcels,
        long mileageGroupId,
        long previousCount,
        long newCount)
    {
        if (mileageGroupId <= 0 || newCount <= previousCount || mileageExcels == null || mileageExcels.Count == 0)
            return [];

        var groupRows = mileageExcels
            .Where(x => x.MileageGroupId == mileageGroupId)
            .OrderBy(x => x.MileageRewardGroupId)
            .ThenBy(x => x.RequiredRecruitAmount)
            .ToList();

        if (groupRows.Count == 0)
            return [];

        var nonLoop = new List<(long AccAmount, ShopRecruitMileageExcelT Row)>();
        var loopRows = new List<(long ReqAmount, ShopRecruitMileageExcelT Row)>();

        long prevRewardGroupId = 0;
        long lastReq = 0;
        long accOffset = 0;
        foreach (var row in groupRows)
        {
            if (row.MileageRewardGroupId != prevRewardGroupId)
            {
                prevRewardGroupId = row.MileageRewardGroupId;
                accOffset += lastReq;
            }
            lastReq = row.RequiredRecruitAmount;
            var accAmount = accOffset + row.RequiredRecruitAmount;

            if (row.IsLoop)
                loopRows.Add((row.RequiredRecruitAmount, row));
            else
                nonLoop.Add((accAmount, row));
        }

        var rewards = new List<ParcelInfo>();
        static void AppendRowRewards(List<ParcelInfo> dst, ShopRecruitMileageExcelT row)
        {
            var types = row.RewardParcelType;
            var ids = row.RewardParcelId;
            var amounts = row.RewardParcelAmount;
            if (types == null || ids == null || amounts == null)
                return;

            var count = Math.Min(types.Count, Math.Min(ids.Count, amounts.Count));
            for (var i = 0; i < count; i++)
            {
                if (types[i] == ParcelType.None || amounts[i] <= 0)
                    continue;
                dst.Add(new ParcelInfo
                {
                    Key = new ParcelKeyPair { Type = types[i], Id = ids[i] },
                    Amount = amounts[i],
                    Multiplier = BasisPoint.One,
                    Probability = BasisPoint.One
                });
            }
        }

        foreach (var (accAmount, row) in nonLoop)
        {
            if (previousCount < accAmount && accAmount <= newCount)
                AppendRowRewards(rewards, row);
        }

        var loopStart = nonLoop.Count > 0 ? nonLoop.Max(x => x.AccAmount) : 0;
        var loopLen = loopRows.Count > 0 ? loopRows.Max(x => x.ReqAmount) : 0;

        if (loopRows.Count > 0 && loopLen > 0 && newCount > loopStart)
        {
            var prevAfterStart = Math.Max(0, previousCount - loopStart);
            var newAfterStart = newCount - loopStart;
            var startCycle = prevAfterStart / loopLen;
            var endCycle = newAfterStart / loopLen;

            for (var cycle = startCycle; cycle <= endCycle; cycle++)
            {
                var cycleBase = cycle * loopLen;
                var cyclePrev = Math.Max(0, prevAfterStart - cycleBase);
                var cycleNew = Math.Min(loopLen, newAfterStart - cycleBase);

                foreach (var (reqAmount, row) in loopRows)
                {
                    if (cyclePrev < reqAmount && reqAmount <= cycleNew)
                        AppendRowRewards(rewards, row);
                }
            }
        }

        return rewards;
    }

    public async Task<GachaExecutionResult> ExecuteGacha(
        SchaleDataContext context, AccountDBServer account, ShopBuyGacha3Request req, long gachaAmount)
    {
        var dateTime = account.GameSettings.ServerDateTime();

        var ssrCharacterList = _sharedDataCacheService.CharaListSSRNormal;
        var srCharacterList = _sharedDataCacheService.CharaListSRNormal;
        var rCharacterList = _sharedDataCacheService.CharaListRNormal;
        var uniqCharacterList = _sharedDataCacheService.CharaListUnique;
        var festCharacterList = _sharedDataCacheService.CharaListFest;

        var characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == req.ShopUniqueId);
        if (characterBanner == null)
        {
            var availableIds = string.Join(", ", _shopRecruitmentExcels.Select(x => x.Id).OrderBy(x => x));
            Console.WriteLine($"[ShopManager] Shop ID {req.ShopUniqueId} not found. Available IDs: {availableIds}");
            
            characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.CategoryType == ShopCategoryType.NormalGacha);
            if (characterBanner == null)
            {
                throw new WebAPIException(WebAPIErrorCode.DataEntityNotFound, $"Shop recruitment with ID {req.ShopUniqueId} not found. Available shops: {availableIds}");
            }
            Console.WriteLine($"[ShopManager] Falling back to normal gacha banner ID: {characterBanner.Id}");
        }

        var rateUpPickUp = new PickupDuplicateBonusExcelT();
        CharacterExcelT? rateUpChar = null;
        var otherRateUpList = new List<CharacterExcelT>();

        if (characterBanner.CategoryType != ShopCategoryType.NormalGacha)
        {
            rateUpPickUp = _pickupDuplicateBonusExcels.FirstOrDefault(b => b.ShopId == req.ShopUniqueId);
            long pickupCharId = 0;
            if (characterBanner.CategoryType is ShopCategoryType.SelectPickupGacha
                or ShopCategoryType.SelectPickupLimitedGacha
                or ShopCategoryType.SelectPickupFesGacha
                && account.ContentInfo.PickupGachaSelections != null
                && account.ContentInfo.PickupGachaSelections.TryGetValue(characterBanner.Id, out var selectedMap)
                && selectedMap.Count > 0)
            {
                pickupCharId = selectedMap.OrderBy(kv => kv.Key).Select(kv => kv.Value).FirstOrDefault(id => id > 0);
            }

            if (pickupCharId <= 0)
                pickupCharId = rateUpPickUp?.PickupCharacterId ?? characterBanner.InfoCharacterId?.FirstOrDefault() ?? 0;

            if (pickupCharId > 0)
                rateUpChar = _characterExcels.FirstOrDefault(c => c.Id == pickupCharId);

            var categoryForPeers = rateUpPickUp?.ShopCategoryType ?? characterBanner.CategoryType;
            var otherShopRecruitChars = _shopRecruitmentExcels
                .GetAssignedCharacterIdShopRecruit()
                .Where(x => x.CategoryType == categoryForPeers &&
                    (RecruitScheduleService.Enabled.Contains(x.Id) ||
                     (DateTime.TryParse(x.SalePeriodFrom, out var from) && from <= dateTime &&
                      DateTime.TryParse(x.SalePeriodTo, out var to) && to >= dateTime)));
            var characterIds = otherShopRecruitChars.SelectMany(x => x.InfoCharacterId ?? []);
            foreach (long characterId in characterIds)
            {
                if (rateUpChar != null && characterId == rateUpChar.Id) continue;
                var character = _characterExcels.FirstOrDefault(c => c.Id == characterId);
                if (character != null) otherRateUpList.Add(character);
            }
        }

        // Pre-evaluate 1.96 recruit stack pity (HalfStack=100, FullStack=200) so the pull batch honours it cleanly.
        ShopRecruitStackExcelT? stackExcel = null;
        long prevStackCount = 0;
        long nextStackCount = 0;
        long resolvedStackGroupId = 0;
        bool triggerFullStack = false;
        bool triggerHalfStack = false;

        if (characterBanner.RecruitStackItemId > 0)
        {
            stackExcel = _shopRecruitStackExcels.FirstOrDefault(x =>
                (characterBanner.RecruitStackId > 0 && x.Id == characterBanner.RecruitStackId) ||
                x.RecruitStackItemId == characterBanner.RecruitStackItemId);

            var existingStack = context.Items.FirstOrDefault(x =>
                x.AccountServerId == account.ServerId && x.UniqueId == characterBanner.RecruitStackItemId);
            prevStackCount = existingStack?.StackCount ?? 0;
            nextStackCount = prevStackCount + gachaAmount;

            if (stackExcel != null && stackExcel.FullStack > 0 && nextStackCount >= stackExcel.FullStack)
            {
                triggerFullStack = true;
                resolvedStackGroupId = characterBanner.FullStackGachaGroupId;
                nextStackCount -= stackExcel.FullStack;
            }
            else if (stackExcel != null && stackExcel.HalfStack > 0 && prevStackCount < stackExcel.HalfStack && nextStackCount >= stackExcel.HalfStack)
            {
                triggerHalfStack = true;
                resolvedStackGroupId = characterBanner.HalfStackGachaGroupId;
            }
        }

        List<ShopCategoryType> allowedGachaTypes =
        [
            ShopCategoryType.PickupGacha,
            ShopCategoryType.LimitedGacha
        ];
        const int guaranteedSRIndex = 9;
        List<GachaResult> gachaList = new((int)gachaAmount);
        List<ItemDBServer> itemList = [];
        bool shouldDoGuaranteedSR = true;
        bool hasSSR = false;
        bool hasRateUp = false;

        var (rateUpSSRRate, fesSSRRate, limitedSSRRate, permanentSSRRate, SRRate, isSelector) = GachaService.InitializeGachaRates(characterBanner.CategoryType);

        var guaranteedCharIdOnce = gachaAmount > 0
            ? Core.GachaCommand.TryTakeGuaranteedCharacterId(id => _characterExcels.GetCharacter(id) != null)
            : null;
        bool guaranteedUsed = false;

        if (guaranteedCharIdOnce.HasValue)
        {
            Console.WriteLine($"[ShopManager] Guaranteed character active (single-use, consumed): {guaranteedCharIdOnce.Value}");
        }

        // For guaranteed 3-star banners (Start Dash I/II, PC-Only 3*, Special Limited 3*, Attribute/Academy 3*, etc.)
        // and TicketGacha banners, roll straight off GoodsExcel -> GachaGroup/GachaElement/GachaElementRecursive so
        // every guaranteed SSR slot yields a 3-star from the exact official pool.
        var goodsGachaSlots = TryBuildGoodsGachaSlots(characterBanner, req.GoodsId, gachaAmount);
        if (goodsGachaSlots != null)
        {
            var customRates = Core.GachaCommand.GetCustomRates();
            for (int i = 0; i < goodsGachaSlots.Count; i++)
            {
                if (guaranteedCharIdOnce.HasValue && !guaranteedUsed)
                {
                    var guaranteedChar = _characterExcels.GetCharacter(guaranteedCharIdOnce.Value);
                    if (guaranteedChar != null)
                    {
                        Console.WriteLine($"[ShopManager] Granting guaranteed character {guaranteedCharIdOnce.Value} on pull {i + 1}");
                        await GachaService.AddGachaResult(context, account, _mapper, guaranteedChar, gachaList, itemList);
                        hasSSR = true;
                        guaranteedUsed = true;
                        continue;
                    }
                }

                var rolled = RollGoodsGachaSlot(goodsGachaSlots[i], customRates);
                await GachaService.AddGachaResult(context, account, _mapper, rolled, gachaList, itemList);
                if (rolled.Rarity == Rarity.SSR)
                    hasSSR = true;
            }
        }
        else for (int i = 0; i < gachaAmount; i++)
        {
            if (guaranteedCharIdOnce.HasValue && !guaranteedUsed)
            {
                var guaranteedChar = _characterExcels.GetCharacter(guaranteedCharIdOnce.Value);
                if (guaranteedChar != null)
                {
                    Console.WriteLine($"[ShopManager] Granting guaranteed character {guaranteedCharIdOnce.Value} on pull {i + 1}");
                    await GachaService.AddGachaResult(context, account, _mapper, guaranteedChar, gachaList, itemList);
                    hasSSR = true;
                    if (rateUpChar != null && guaranteedChar.Id == rateUpChar.Id) hasRateUp = true;
                    guaranteedUsed = true;
                    continue;
                }
            }

            if (i == gachaAmount - 1 && triggerFullStack && !hasRateUp && rateUpChar != null)
            {
                await GachaService.AddGachaResult(context, account, _mapper, rateUpChar, gachaList, itemList);
                hasSSR = true;
                hasRateUp = true;
                continue;
            }

            if (i == gachaAmount - 1 && triggerHalfStack && !hasSSR)
            {
                var halfPick = rateUpChar != null && Random.Shared.Next(2) == 0
                    ? rateUpChar
                    : GachaService.GetRandomCharacterId(ssrCharacterList);
                await GachaService.AddGachaResult(context, account, _mapper, halfPick, gachaList, itemList);
                hasSSR = true;
                if (rateUpChar != null && halfPick.Id == rateUpChar.Id) hasRateUp = true;
                continue;
            }

            var randomNumber = Random.Shared.NextInt64(1000);
            var customRates = Core.GachaCommand.GetCustomRates();
            
            if (i == 0)
            {
                Console.WriteLine($"[ShopManager] Custom rates count: {customRates.Count}");
            }
            
            if (customRates.Count > 0)
            {
                double ssrThreshold = customRates.TryGetValue(3, out double ssrRate) ? ssrRate * 10 : 0;
                double srThreshold = ssrThreshold + (customRates.TryGetValue(2, out double srRate) ? srRate * 10 : 0);
                double rThreshold = srThreshold + (customRates.TryGetValue(1, out double rRate) ? rRate * 10 : 0);
                
                if (i == 0)
                {
                    Console.WriteLine($"[ShopManager] Using custom rates: SSR={ssrRate:F2}%, SR={srRate:F2}%, R={rRate:F2}%");
                    Console.WriteLine($"[ShopManager] Thresholds: SSR={ssrThreshold}, SR={srThreshold}, R={rThreshold}");
                    Console.WriteLine($"[ShopManager] Random number: {randomNumber}");
                }
                
                if (randomNumber < ssrThreshold)
                {
                    var currentSSRCharacterList = !characterBanner.CategoryType.Equals(ShopCategoryType.NormalGacha) && rateUpChar != null
                        ? ssrCharacterList.Concat([rateUpChar]).Concat(otherRateUpList).DistinctBy(x => x.Id).ToList()
                        : ssrCharacterList;
                    var rolled = GachaService.GetRandomCharacterId(currentSSRCharacterList);
                    await GachaService.AddGachaResult(context, account, _mapper, rolled, gachaList, itemList);
                    hasSSR = true;
                    if (rateUpChar != null && rolled.Id == rateUpChar.Id) hasRateUp = true;
                }
                else if (randomNumber < srThreshold)
                {
                    await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(srCharacterList), gachaList, itemList);
                }
                else
                {
                    await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(rCharacterList), gachaList, itemList);
                }
                continue;
            }

            if (randomNumber < rateUpSSRRate && !characterBanner.CategoryType.Equals(ShopCategoryType.NormalGacha) && rateUpChar != null)
            {
                await GachaService.AddGachaResult(context, account, _mapper, rateUpChar, gachaList, itemList);
                hasSSR = true;
                hasRateUp = true;
            }
            else if (randomNumber < rateUpSSRRate && allowedGachaTypes.Contains(characterBanner.CategoryType))
            {
                var currentFestCharacterList = festCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(currentFestCharacterList), gachaList, itemList);
                hasSSR = true;
            }
            else if (randomNumber < fesSSRRate && characterBanner.CategoryType is ShopCategoryType.FesGacha or ShopCategoryType.SelectPickupFesGacha)
            {
                var currentFestCharacterList = festCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(currentFestCharacterList), gachaList, itemList);
                hasSSR = true;
            }
            else if (randomNumber < limitedSSRRate && limitedSSRRate > 0)
            {
                var currentUniqCharacterList = uniqCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(currentUniqCharacterList), gachaList, itemList);
                hasSSR = true;
            }
            else if (randomNumber < permanentSSRRate)
            {
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(ssrCharacterList, rateUpChar?.Id ?? -1, rateUpChar != null), gachaList, itemList);
                hasSSR = true;
            }
            else if (randomNumber < SRRate || (i == guaranteedSRIndex && shouldDoGuaranteedSR))
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(srCharacterList), gachaList, itemList);
            else
                await GachaService.AddGachaResult(context, account, _mapper, GachaService.GetRandomCharacterId(rCharacterList), gachaList, itemList);
        }

        static void MergeAcquiredItem(List<ItemDBServer> dst, ItemDBServer item)
        {
            var existing = dst.FirstOrDefault(x => x.UniqueId == item.UniqueId);
            if (existing != null)
                existing.StackCount = item.StackCount;
            else
                dst.Add(item);
        }

        if (characterBanner.RecruitCoinId > 0)
        {
            var recruitCoinItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == characterBanner.RecruitCoinId);
            if (recruitCoinItem != null)
            {
                recruitCoinItem.StackCount += gachaAmount;
            }
            else
            {
                context.Items.Add(new ItemDBServer
                {
                    AccountServerId = account.ServerId,
                    UniqueId = characterBanner.RecruitCoinId,
                    StackCount = gachaAmount
                });
                await context.SaveChangesAsync();
                recruitCoinItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == characterBanner.RecruitCoinId);
            }

            if (recruitCoinItem != null)
                MergeAcquiredItem(itemList, recruitCoinItem);
        }

        if (characterBanner.RecruitStackItemId > 0)
        {
            var stackItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == characterBanner.RecruitStackItemId);
            if (stackItem != null)
            {
                stackItem.StackCount = nextStackCount;
            }
            else
            {
                context.Items.Add(new ItemDBServer
                {
                    AccountServerId = account.ServerId,
                    UniqueId = characterBanner.RecruitStackItemId,
                    StackCount = nextStackCount
                });
                await context.SaveChangesAsync();
                stackItem = context.Items.FirstOrDefault(x => x.AccountServerId == account.ServerId && x.UniqueId == characterBanner.RecruitStackItemId);
            }

            if (stackItem != null)
                MergeAcquiredItem(itemList, stackItem);
        }

        ShopRecruitMileageHistoryDB? mileageHistory = null;
        List<ParcelInfo>? mileageRewards = null;
        AccountCurrencyDB? updatedCurrency = null;

        if (characterBanner.RecruitMileageGroupId > 0 && (req.FreeRecruitId == 0 || characterBanner.MileageCountFreeRecruit))
        {
            account.ContentInfo.RecruitMileageCounts ??= [];
            var groupId = characterBanner.RecruitMileageGroupId;
            var prevMileage = account.ContentInfo.RecruitMileageCounts.GetValueOrDefault(groupId);
            var newMileage = prevMileage + gachaAmount;
            account.ContentInfo.RecruitMileageCounts[groupId] = newMileage;

            var trackedAccount = context.ChangeTracker.Entries<AccountDBServer>()
                .FirstOrDefault(e => e.Entity.ServerId == account.ServerId);
            if (trackedAccount != null)
                trackedAccount.Property(a => a.ContentInfo).IsModified = true;
            else
                context.Entry(account).Property(a => a.ContentInfo).IsModified = true;

            mileageHistory = new ShopRecruitMileageHistoryDB
            {
                MileageGroupId = groupId,
                RecruitMileageCount = newMileage
            };

            var triggeredRewards = EvaluateMileageRewards(_shopRecruitMileageExcels, groupId, prevMileage, newMileage);
            if (triggeredRewards.Count > 0)
            {
                mileageRewards = triggeredRewards;
                // Persist pending item/character mutations before BuildParcel opens its transaction.
                await context.SaveChangesAsync();
                var rewardResolver = await _parcelHandler.BuildParcel(context, account, triggeredRewards);
                updatedCurrency = rewardResolver.ParcelResult.AccountCurrencyDB;

                foreach (var rewardedItem in rewardResolver.ParcelResult.ItemDBs.Values)
                {
                    var dbItem = context.Items.FirstOrDefault(x =>
                        x.AccountServerId == account.ServerId && x.UniqueId == rewardedItem.UniqueId);
                    if (dbItem != null)
                        MergeAcquiredItem(itemList, dbItem);
                }
            }
        }

        return new GachaExecutionResult(
            itemList,
            gachaList,
            mileageHistory,
            mileageRewards,
            resolvedStackGroupId,
            updatedCurrency);
    }

    internal readonly record struct GachaSlotSpec(
        bool IsGuaranteedSsr,
        List<(CharacterExcelT Character, int Weight)> SsrPool,
        List<(CharacterExcelT Character, int Weight)> SrPool,
        List<(CharacterExcelT Character, int Weight)> RPool);

    internal List<GachaSlotSpec>? TryBuildGoodsGachaSlots(ShopRecruitExcelT banner, long requestGoodsId, long gachaAmount)
    {
        var goodsId = requestGoodsId > 0
            ? requestGoodsId
            : (gachaAmount == 1 && banner.OneGachaGoodsId > 0
                ? banner.OneGachaGoodsId
                : (banner.TenGachaGoodsId > 0 ? banner.TenGachaGoodsId : banner.OneGachaGoodsId));

        if (goodsId <= 0)
            return null;

        var goods = _goodsExcels.FirstOrDefault(g => g.Id == goodsId);
        if (goods?.ParcelType == null || goods.ParcelId == null || goods.ParcelAmount == null)
            return null;

        var slots = new List<GachaSlotSpec>();
        var hasGuaranteedSsr = false;
        var count = Math.Min(goods.ParcelType.Count, Math.Min(goods.ParcelId.Count, goods.ParcelAmount.Count));

        for (var i = 0; i < count; i++)
        {
            if (goods.ParcelType[i] != ParcelType.GachaGroup || goods.ParcelAmount[i] <= 0)
                continue;

            var slot = ResolveGachaGroupSlot(goods.ParcelId[i]);
            if (slot == null)
                continue;

            if (slot.Value.IsGuaranteedSsr)
                hasGuaranteedSsr = true;

            for (long k = 0; k < goods.ParcelAmount[i]; k++)
                slots.Add(slot.Value);
        }

        if (!hasGuaranteedSsr && banner.CategoryType != ShopCategoryType.TicketGacha)
            return null;

        return slots.Count > 0 ? slots : null;
    }

    private GachaSlotSpec? ResolveGachaGroupSlot(long gachaGroupId)
    {
        var ssr = new List<(CharacterExcelT, int)>();
        var sr = new List<(CharacterExcelT, int)>();
        var r = new List<(CharacterExcelT, int)>();
        var visited = new HashSet<long>();

        void CollectGroup(long gid)
        {
            if (!visited.Add(gid))
                return;

            if (_gachaElementsByGroup.TryGetValue(gid, out var elems))
            {
                foreach (var e in elems)
                {
                    if (e.ParcelType != ParcelType.Character || !_characterById.TryGetValue(e.ParcelID, out var ch))
                        continue;
                    var w = Math.Max(1, e.Prob);
                    switch (e.Rarity)
                    {
                        case Rarity.SSR: ssr.Add((ch, w)); break;
                        case Rarity.SR: sr.Add((ch, w)); break;
                        default: r.Add((ch, w)); break;
                    }
                }
            }

            if (_gachaRecursiveByGroup.TryGetValue(gid, out var recs))
            {
                foreach (var rec in recs)
                {
                    if (rec.ParcelType == ParcelType.GachaGroup)
                        CollectGroup(rec.ParcelID);
                }
            }
        }

        CollectGroup(gachaGroupId);
        if (ssr.Count == 0 && sr.Count == 0 && r.Count == 0)
            return null;

        var isGuaranteedSsr = ssr.Count > 0 && sr.Count == 0 && r.Count == 0;
        return new GachaSlotSpec(isGuaranteedSsr, ssr, sr, r);
    }

    private CharacterExcelT RollGoodsGachaSlot(GachaSlotSpec slot, IReadOnlyDictionary<long, double>? customRates)
    {
        if (slot.IsGuaranteedSsr)
            return PickWeightedCharacter(slot.SsrPool, _sharedDataCacheService.CharaListSSRNormal);

        var randomNumber = Random.Shared.NextInt64(1000);
        double ssrThreshold = 30;
        double srThreshold = 30 + 185;
        if (customRates != null && customRates.Count > 0)
        {
            ssrThreshold = customRates.TryGetValue(3, out var ssrRate) ? ssrRate * 10 : 0;
            srThreshold = ssrThreshold + (customRates.TryGetValue(2, out var srRate) ? srRate * 10 : 0);
        }

        if (randomNumber < ssrThreshold)
            return PickWeightedCharacter(slot.SsrPool, _sharedDataCacheService.CharaListSSRNormal);
        if (randomNumber < srThreshold)
            return PickWeightedCharacter(slot.SrPool, _sharedDataCacheService.CharaListSRNormal);
        return PickWeightedCharacter(slot.RPool, _sharedDataCacheService.CharaListRNormal);
    }

    private static CharacterExcelT PickWeightedCharacter(
        List<(CharacterExcelT Character, int Weight)> pool,
        IReadOnlyList<CharacterExcelT> fallback)
    {
        if (pool.Count == 0)
            return GachaService.GetRandomCharacterId(fallback);

        long totalWeight = 0;
        foreach (var (_, w) in pool)
            totalWeight += Math.Max(1, w);

        var roll = Random.Shared.NextInt64(totalWeight);
        long acc = 0;
        foreach (var (ch, w) in pool)
        {
            acc += Math.Max(1, w);
            if (roll < acc)
                return ch;
        }

        return pool[^1].Character;
    }

    // Audit_GachaStatistics: the client asks for a simulated run against a banner and renders the tally. Same ladder as CreateTenGacha minus the grants and the GUI cheat hooks - nothing here touches the account.
    public Dictionary<long, long> SimulateGacha(long shopUniqueId, long count)
    {
        var dateTime = DateTime.Now;

        var ssrCharacterList = _sharedDataCacheService.CharaListSSRNormal;
        var srCharacterList = _sharedDataCacheService.CharaListSRNormal;
        var rCharacterList = _sharedDataCacheService.CharaListRNormal;
        var uniqCharacterList = _sharedDataCacheService.CharaListUnique;
        var festCharacterList = _sharedDataCacheService.CharaListFest;

        var characterBanner = _shopRecruitmentExcels.FirstOrDefault(x => x.Id == shopUniqueId)
            ?? _shopRecruitmentExcels.First(x => x.CategoryType == ShopCategoryType.NormalGacha);

        // the client only ever asks for the odds-screen sizes; a hand-rolled request shouldn't be able to spin this loop forever
        if (count > 100000) count = 100000;

        var result = new Dictionary<long, long>();
        void Tally(CharacterExcelT character)
        {
            result.TryGetValue(character.Id, out var n);
            result[character.Id] = n + 1;
        }

        var goodsSlots = TryBuildGoodsGachaSlots(characterBanner, 0, count == 1 ? 1 : 10);
        if (goodsSlots != null)
        {
            for (long i = 0; i < count; i++)
                Tally(RollGoodsGachaSlot(goodsSlots[(int)(i % goodsSlots.Count)], null));
            return result;
        }

        CharacterExcelT? rateUpChar = null;
        var otherRateUpList = new List<CharacterExcelT>();

        if (characterBanner.CategoryType != ShopCategoryType.NormalGacha)
        {
            var rateUpPickUp = _pickupDuplicateBonusExcels.FirstOrDefault(b => b.ShopId == characterBanner.Id);
            var pickupCharId = rateUpPickUp?.PickupCharacterId ?? characterBanner.InfoCharacterId?.FirstOrDefault() ?? 0;
            if (pickupCharId > 0)
                rateUpChar = _characterExcels.FirstOrDefault(c => c.Id == pickupCharId);
            var categoryForPeers = rateUpPickUp?.ShopCategoryType ?? characterBanner.CategoryType;
            var otherShopRecruitChars = _shopRecruitmentExcels
                .GetAssignedCharacterIdShopRecruit()
                .Where(x => x.CategoryType == categoryForPeers &&
                    (RecruitScheduleService.Enabled.Contains(x.Id) ||
                     (DateTime.TryParse(x.SalePeriodFrom, out var from) && from <= dateTime &&
                      DateTime.TryParse(x.SalePeriodTo, out var to) && to >= dateTime)));
            var characterIds = otherShopRecruitChars.SelectMany(x => x.InfoCharacterId ?? []);
            foreach (long characterId in characterIds)
            {
                if (rateUpChar != null && characterId == rateUpChar.Id) continue;
                var character = _characterExcels.FirstOrDefault(c => c.Id == characterId);
                if (character != null) otherRateUpList.Add(character);
            }
        }

        List<ShopCategoryType> allowedGachaTypes =
        [
            ShopCategoryType.PickupGacha,
            ShopCategoryType.LimitedGacha
        ];
        const int guaranteedSRIndex = 9;
        var (rateUpSSRRate, fesSSRRate, limitedSSRRate, permanentSSRRate, SRRate, isSelector) = GachaService.InitializeGachaRates(characterBanner.CategoryType);

        for (long i = 0; i < count; i++)
        {
            var randomNumber = Random.Shared.NextInt64(1000);

            if (randomNumber < rateUpSSRRate && !characterBanner.CategoryType.Equals(ShopCategoryType.NormalGacha) && rateUpChar != null)
            {
                Tally(rateUpChar);
            }
            else if (randomNumber < rateUpSSRRate && allowedGachaTypes.Contains(characterBanner.CategoryType))
            {
                var currentFestCharacterList = festCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                Tally(GachaService.GetRandomCharacterId(currentFestCharacterList));
            }
            else if (randomNumber < fesSSRRate && characterBanner.CategoryType.Equals(ShopCategoryType.FesGacha))
            {
                var currentFestCharacterList = festCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                Tally(GachaService.GetRandomCharacterId(currentFestCharacterList));
            }
            else if (randomNumber < limitedSSRRate && limitedSSRRate > 0)
            {
                var currentUniqCharacterList = uniqCharacterList.Concat(otherRateUpList).DistinctBy(x => x.Id).ToList();
                Tally(GachaService.GetRandomCharacterId(currentUniqCharacterList));
            }
            else if (randomNumber < permanentSSRRate)
            {
                Tally(GachaService.GetRandomCharacterId(ssrCharacterList, rateUpChar?.Id ?? -1, rateUpChar != null));
            }
            else if (randomNumber < SRRate || i % 10 == guaranteedSRIndex)
                Tally(GachaService.GetRandomCharacterId(srCharacterList));
            else
                Tally(GachaService.GetRandomCharacterId(rCharacterList));
        }

        return result;
    }

    public const long RaidShopPurchaseCountLimit = 500;

    public static bool IsUnlimitedCategory(ShopCategoryType category) =>
        TrainerStateService.UnlimitedShop
        || category is ShopCategoryType.Raid or ShopCategoryType.EliminateRaid;

    public static long ResolveEffectivePurchaseCountLimit(ShopExcelT product)
    {
        if (product.CategoryType is ShopCategoryType.Raid or ShopCategoryType.EliminateRaid)
            return RaidShopPurchaseCountLimit;

        if (TrainerStateService.UnlimitedShop && product.CategoryType != ShopCategoryType.SecretStone)
            return 0;

        return product.PurchaseCountLimit;
    }

    public async Task<List<ShopInfoDB>> GetShopList(
        SchaleDataContext context,
        AccountDBServer account,
        List<ShopExcelT> shopExcel,
        List<ShopCategoryType> reqCategoryList)
    {
        var dateTime = account.GameSettings.ServerDateTime();
        var purchases = context.GetAccountShopPurchases(account.ServerId).ToList();

        List<ShopInfoDB> CategoryList = [];
        foreach (ShopCategoryType shopCategoryType in reqCategoryList)
        {
            var ShopProductList = new List<ShopProductDB>();
            var nonSaleProduct = shopExcel.GetNonSaleShopExcel();
            var saleProduct = shopExcel.GetAssignedSaleShopExcel().GetTimelinedShopExcel(dateTime);
            var combinedProduct = nonSaleProduct.Concat(saleProduct).DistinctBy(x => x.Id).ToList();
            var products = combinedProduct.GetCategorizedShopExcel(shopCategoryType).ToList();

            foreach (var product in products)
            {
                // Purchases made in an expired reset window don't count towards the current one.
                var history = purchases.FirstOrDefault(x => x.ShopUniqueId == product.Id);
                var purchased = history != null
                    && history.PeriodStart == PeriodStart(product.PurchaseCountResetType, dateTime)
                        ? history.PurchaseCount
                        : 0;

                var isUnlimited = IsUnlimitedCategory(product.CategoryType);
                ShopProductList.Add(new ShopProductDB
                {
                    ShopExcelId = product.Id,
                    Category = product.CategoryType,
                    DisplayOrder = product.DisplayOrder,
                    PurchaseCount = isUnlimited ? 0 : purchased,
                    SoldOut = !isUnlimited && product.PurchaseCountLimit > 0 && purchased >= product.PurchaseCountLimit,
                    PurchaseCountLimit = ResolveEffectivePurchaseCountLimit(product),
                    ProductType = ShopProductType.General
                    // No Price: across 876 products in the official Shop_List captures the key appears exactly once, and that one response came from our own local server.
                });
            }

            if (ShopProductList.Count != 0)
            {
                CategoryList.Add(new ShopInfoDB
                {
                    Category = shopCategoryType,
                    ShopProductList = ShopProductList
                });
            }
        }

        return CategoryList;
    }

    /// <summary>
    /// Loads (or creates) the account's purchase counter for a shop, rolls it over if its reset window has passed, and rejects the purchase when it would exceed the shop's PurchaseCountLimit.
    /// Returns the tracked row so the caller can increment it after the consume/reward succeeds.
    /// The row is added to the context but not saved - the caller's SaveChangesAsync commits the counter together with the parcels it paid for.
    /// </summary>
    public static async Task<ShopPurchaseHistoryDBServer> EnsurePurchasable(
        SchaleDataContext context,
        AccountDBServer account,
        long shopUniqueId,
        ShopExcelT shopExcel,
        long purchaseCount)
    {
        var periodStart = PeriodStart(shopExcel.PurchaseCountResetType, account.GameSettings.ServerDateTime());

        var history = await context.ShopPurchaseHistories
            .FirstOrDefaultAsync(x => x.AccountServerId == account.ServerId && x.ShopUniqueId == shopUniqueId);

        if (history == null)
        {
            history = new ShopPurchaseHistoryDBServer
            {
                AccountServerId = account.ServerId,
                ShopUniqueId = shopUniqueId,
                PurchaseCount = 0,
                PeriodStart = periodStart
            };
            context.ShopPurchaseHistories.Add(history);
        }
        else if (history.PeriodStart != periodStart)
        {
            history.PurchaseCount = 0;
            history.PeriodStart = periodStart;
        }

        if (!IsUnlimitedCategory(shopExcel.CategoryType)
            && shopExcel.PurchaseCountLimit > 0
            && history.PurchaseCount + purchaseCount > shopExcel.PurchaseCountLimit)
        {
            throw new WebAPIException(WebAPIErrorCode.ShopExceedPurchaseCountLimit,
                $"Shop {shopUniqueId}: {history.PurchaseCount} + {purchaseCount} exceeds limit {shopExcel.PurchaseCountLimit}");
        }

        return history;
    }

    /// <summary>
    /// Start of the reset window a purchase falls into. The game day rolls over at 04:00, so a purchase at 02:00 belongs to the previous calendar day's window. Weeks start Monday.
    /// </summary>
    internal static DateTime PeriodStart(PurchaseCountResetType resetType, DateTime now)
    {
        if (resetType == PurchaseCountResetType.None)
            return DateTime.MinValue;

        var gameDay = (now.TimeOfDay < TimeSpan.FromHours(4) ? now.AddDays(-1) : now).Date;

        return resetType switch
        {
            PurchaseCountResetType.Day => gameDay,
            PurchaseCountResetType.Week => gameDay.AddDays(-(((int)gameDay.DayOfWeek + 6) % 7)),
            PurchaseCountResetType.Month => new DateTime(gameDay.Year, gameDay.Month, 1),
            _ => DateTime.MinValue
        };
    }
}
