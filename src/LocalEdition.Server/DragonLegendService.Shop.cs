using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DragonLegendShopActivation(string Version, string ContractSha256, string SourceRowsSha256,
    string BeforeSaveSha256, ulong BeforeDragonSequence, string BeforeDragonSha256, long AtMs, string Signature);

public sealed class DragonLegendShopCounters
{
    public DateOnly DailyDay { get; set; }
    public Dictionary<uint, uint> Daily { get; init; } = [];
    public Dictionary<uint, uint> Lifetime { get; init; } = [];
}

public sealed record DragonLegendShopPurchaseFact(DateOnly Day, DateOnly Week, uint Level, uint Honor, uint OfferId,
    uint Count, uint BoughtBefore, uint BoughtAfter, ulong Cost, ulong PointsBefore, ulong PointsAfter,
    ulong? WorldObservedBefore, byte[] WorldBefore, byte[] PartnerBefore, byte[] Grant, string WorldAfterSha256, string PartnerAfterSha256);

public sealed partial class DragonLegendService
{
    public const string ShopVersion = "DL-shop-v1";
    private const string ShopContractSha256 = "F3E3C0032956665C298A18793082BC54C40083FEEB358C488E8C45CE0EEC6537";

    internal static void ActivateShop(SaveData data, string beforeSaveSha256, long at)
    {
        var dragon = RequireState(data);
        var activation = new DragonLegendShopActivation(ShopVersion, ShopContractSha256, DragonLegendShopCatalog.SourceRowsSha256,
            beforeSaveSha256, dragon.Sequence, DomainHash(dragon), at, "");
        data.DragonLegendShopActivation = activation with { Signature = Convert.ToHexString(SignShop(data, activation)) };
    }

    private static byte[] SignShop(SaveData data, DragonLegendShopActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend shop requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidateShopActivation(SaveData data, DragonLegendWorldState? dragon,
        (ulong Sequence, long AtMs, string DomainSha256)? boundary)
    {
        var activation = data.DragonLegendShopActivation;
        if (data.Accounts.Any(account => account.DragonLegendShopRuleVersion !=
                (activation is not null && account.World is not null ? ShopVersion : null)))
            throw new InvalidDataException("DragonLegend shop activation and account version markers disagree.");
        if (activation is null)
        {
            if (dragon?.Players.Values.Any(player => player.Shop is not null) == true)
                throw new InvalidDataException("DragonLegend shop counters have no signed activation.");
            return;
        }
        if (dragon is null || data.DragonLegendPurchaseActivation is not { } purchases ||
            activation.AtMs < purchases.AtMs || activation.BeforeDragonSequence < purchases.BeforeDragonSequence ||
            activation.Version != ShopVersion || activation.ContractSha256 != ShopContractSha256 ||
            activation.SourceRowsSha256 != DragonLegendShopCatalog.SourceRowsSha256 ||
            !Hex(activation.BeforeSaveSha256) || !Hex(activation.BeforeDragonSha256) || !Hex(activation.Signature) ||
            boundary is not { } original || original.Sequence != activation.BeforeDragonSequence ||
            original.AtMs > activation.AtMs || original.DomainSha256 != activation.BeforeDragonSha256 ||
            !CryptographicOperations.FixedTimeEquals(SignShop(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("DragonLegend shop activation has no exact signed source prefix.");
        foreach (var player in dragon.Players.Values)
        {
            if (player.Shop is not { } book) continue;
            if (book.Daily.Count == 0 && book.Lifetime.Count == 0 ||
                (book.Daily.Count == 0) != (book.DailyDay == default) ||
                book.DailyDay > BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(dragon.ObservedAtMs)) ||
                book.Daily.Any(row => !DragonLegendShopCatalog.Contains(row.Key) ||
                    row.Value == 0 || row.Value > DragonLegendShopCatalog.Get(row.Key).DailyLimit) ||
                book.Lifetime.Any(row => !DragonLegendShopCatalog.Contains(row.Key) ||
                    row.Value == 0 || row.Value > DragonLegendShopCatalog.Get(row.Key).LifetimeLimit))
                throw new InvalidDataException("DragonLegend shop has a counter outside its daily or lifetime source limit.");
        }
    }

    private static DragonLegendShopActivation RequireShop(SaveData data) => data.DragonLegendShopActivation ??
        throw Reject(Closed, "龙王积分商店尚未显式启用。");

    private static bool ShopOrdinal(uint selection, string text) => uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
        value <= DragonLegendShopCatalog.Get(selection).Limit && text == Number(value);

    private static uint StoreBought(DragonLegendShopCounters? book, DragonLegendShopOffer offer, DateOnly day)
    {
        if (book is null) return 0;
        if (offer.LifetimeLimit != 0) return book.Lifetime.GetValueOrDefault(offer.Id);
        return offer.DailyLimit != 0 && book.DailyDay == day ? book.Daily.GetValueOrDefault(offer.Id) : 0;
    }

    private static uint WeeklyHonor(DragonLegendPlayerRecord? player, DateTimeOffset now) =>
        player is not null && player.Week == BusinessWeek(now) ? player.Honor : 0;

    private static bool ShopRewardAvailable(DragonLegendPlayerRecord? player, uint level, uint honor, DateOnly day, ulong points) =>
        DragonLegendShopCatalog.Rows.Any(offer => offer.Tab == 2 &&
            DragonLegendShopCatalog.Quote(offer, level, honor, StoreBought(player?.Shop, offer, day), points).Maximum != 0);

    private object ShopProjection(SaveData data, ulong id, long at)
    {
        _ = RequireShop(data);
        var world = EligibleRole(data, id);
        var level = world.Profile.Baseline.Role.Level;
        var state = RequireState(data);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var day = BusinessDay(now);
        var player = state.Players.GetValueOrDefault(id);
        var honor = WeeklyHonor(player, now);
        var points = Points(world);
        return new
        {
            activity_state = "open", server_time = Seconds(at), mode = "dragon-score", view = "store",
            title = "龙王积分商店", business_day = DayText(day), store_balance = ShopDisplay(points),
            store_reward_available = ShopRewardAvailable(player, level, honor, day, points),
            counters = new { dragon_honor = ShopDisplay(honor) },
            goods = DragonLegendShopCatalog.Rows.Select(offer =>
            {
                var purchased = StoreBought(player?.Shop, offer, day);
                var quote = DragonLegendShopCatalog.Quote(offer, level, honor, purchased, points);
                var owned = offer.RewardWallet is { } currency
                    ? world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == currency)?.Balance ?? 0
                    : world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == offer.DefinitionId)?.Quantity ?? 0;
                return new
                {
                    id = offer.Id, tab = offer.Tab, sort_weight = offer.Id, item_type = offer.RewardType,
                    item_id = offer.DefinitionId, name = offer.Name, quantity = offer.Quantity, owned = ShopDisplay(owned),
                    compose_required = 0, need_level = DragonLegendShopCatalog.MinimumLevel, condition = offer.Honor,
                    costs = new[] { new { reward_type = DragonPoints, definition_id = 0, quantity = offer.Price } },
                    purchased, purchase_limit = offer.Limit, max_purchase_count = quote.Maximum, available = quote.Maximum != 0,
                    unavailable_reason = quote.Reason, lifetime_limit = offer.LifetimeLimit != 0
                };
            }).ToArray()
        };
    }

    private static int ShopDisplay(ulong amount) => checked((int)Math.Min(amount, int.MaxValue));

    private DragonLegendShopPurchaseFact BuyStoreItem(SaveData data, AccountRecord account,
        ExecuteDragonLegendRequest request, ulong sequence, long at)
    {
        var activation = RequireShop(data);
        if (at < activation.AtMs || sequence <= activation.BeforeDragonSequence)
            throw new InvalidDataException("DragonLegend shop purchase predates its activation.");
        var state = RequireState(data);
        var world = EligibleRole(data, account.AccountId);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var day = BusinessDay(now);
        var player = state.Players.GetValueOrDefault(account.AccountId);
        var offer = DragonLegendShopCatalog.Get(request.Selection);
        var bought = StoreBought(player?.Shop, offer, day);
        if (request.TargetUuid != DayText(day) || request.TargetId != Number(bought))
            throw Reject(Changed, "龙王积分商店报价已变化，请刷新后重新确认。");
        var level = world.Profile.Baseline.Role.Level;
        var honor = WeeklyHonor(player, now);
        var points = Points(world);
        var quote = DragonLegendShopCatalog.Quote(offer, level, honor, bought, points);
        if (quote.Rejection is { } reason) throw Reject(reason, quote.Reason);
        if (offer.Limit != 0 && request.Count > offer.Limit - bought)
            throw Reject(ResultCode.ShopPurchaseLimit, "超过龙王积分商店剩余限购。");
        if (request.Count > quote.Maximum) throw Reject((ResultCode)103, "龙王积分不足。");

        var cost = checked((ulong)offer.Price * request.Count);
        var worldBefore = account.World!;
        var partnerBefore = account.PartnerState!;
        var observedBefore = account.ObservedWorldInteractionAtMs;
        var reward = GrantStoreItem(account, world, offer, request.Count, cost, now);
        account.ObservedWorldInteractionAtMs = checked((ulong)at);
        var afterBought = offer.Limit == 0 ? 0 : checked(bought + request.Count);
        var purchase = new DragonLegendShopPurchaseFact(day, BusinessWeek(now), level, honor, offer.Id, request.Count, bought,
            afterBought, cost, points, Points(world), observedBefore, worldBefore, partnerBefore, reward.ToByteArray(),
            FormationReceiptPolicy.Hash(account.World!), FormationReceiptPolicy.Hash(account.PartnerState!));
        ApplyShopPurchase(state, account.AccountId, offer, purchase);
        return purchase;
    }

    private ResourceRewardSummary GrantStoreItem(AccountRecord account, EnterWorldResponse world,
        DragonLegendShopOffer offer, uint count, ulong cost, DateTimeOffset now)
    {
        var reward = offer.Reward(count);
        var acquisition = rewards.Value;
        acquisition.Validate([reward]);
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == DragonPoints).Balance -= cost;
        var actual = acquisition.Grant(account, world, now, [reward]).Rewards.Single();
        account.World = world.ToByteArray();
        return actual;
    }

    private static void ApplyShopPurchase(DragonLegendWorldState state, ulong id, DragonLegendShopOffer offer, DragonLegendShopPurchaseFact purchase)
    {
        if (offer.Limit == 0) return;
        if (!state.Players.TryGetValue(id, out var player))
        {
            player = new();
            state.Players.Add(id, player);
        }
        var book = player.Shop ??= new();
        if (offer.LifetimeLimit != 0)
        {
            book.Lifetime[offer.Id] = purchase.BoughtAfter;
            return;
        }
        if (book.DailyDay != purchase.Day)
        {
            book.DailyDay = purchase.Day;
            book.Daily.Clear();
        }
        book.Daily[offer.Id] = purchase.BoughtAfter;
    }

    private void ReplayShopPurchase(DragonLegendWorldState rebuilt, DragonLegendReceipt receipt,
        ExecuteDragonLegendRequest request, DragonLegendShopPurchaseFact purchase)
    {
        var id = receipt.AccountId;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
        var day = BusinessDay(now);
        var player = rebuilt.Players.GetValueOrDefault(id);
        var offer = DragonLegendShopCatalog.Get(request.Selection);
        var bought = StoreBought(player?.Shop, offer, day);
        var honor = WeeklyHonor(player, now);
        var account = new AccountRecord
        {
            AccountId = id, Username = "dragon-shop-source", PasswordSalt = [], PasswordHash = [],
            ResumeCredential = [], RegistrationId = [], RegistrationRequestHash = "",
            World = purchase.WorldBefore, PartnerState = purchase.PartnerBefore
        };
        var world = WorldService.ReadSavedWorld(account);
        var level = world.Profile.Baseline.Role.Level;
        var points = Points(world);
        var quote = DragonLegendShopCatalog.Quote(offer, level, honor, bought, points);
        if (world.Profile.Baseline.Role.PlayerId != id || purchase.WorldObservedBefore > (ulong)receipt.AtMs ||
            world.Ready.ServerTimeMs > (ulong)receipt.AtMs || request.TargetUuid != DayText(day) || request.TargetId != Number(bought) ||
            request.Count != purchase.Count || request.Selection != purchase.OfferId || purchase.Day != day || purchase.Week != BusinessWeek(now) ||
            purchase.Level != level || purchase.Honor != honor || purchase.BoughtBefore != bought || purchase.Count > quote.Maximum ||
            purchase.BoughtAfter != (offer.Limit == 0 ? 0 : checked(bought + purchase.Count)) ||
            purchase.Cost != checked((ulong)offer.Price * purchase.Count) ||
            points != purchase.PointsBefore || points - purchase.Cost != purchase.PointsAfter)
            throw new InvalidDataException("DragonLegend shop source quote, honor, limit or balance differs.");
        var reward = GrantStoreItem(account, world, offer, purchase.Count, purchase.Cost, now);
        if (!purchase.Grant.AsSpan().SequenceEqual(reward.ToByteArray()) ||
            FormationReceiptPolicy.Hash(account.World!) != purchase.WorldAfterSha256 ||
            FormationReceiptPolicy.Hash(account.PartnerState!) != purchase.PartnerAfterSha256)
            throw new InvalidDataException("DragonLegend shop could not reconstruct the exact typed grant and wallet debit.");
        ApplyShopPurchase(rebuilt, id, offer, purchase);
    }

    private ExecuteDragonLegendResponse ShopReply(SaveData data, ulong id, long at,
        DragonLegendShopPurchaseFact purchase, bool replayed)
    {
        var offer = DragonLegendShopCatalog.Get(purchase.OfferId);
        var world = EligibleRole(data, id);
        var response = new ExecuteDragonLegendResponse
        {
            ResultJson = Json(new
            {
                activity_state = "open", server_time = Seconds(at), mode = "dragon-score", action = "buy-store-item",
                cost = purchase.Cost, projection = ShopProjection(data, id, at)
            }),
            Replayed = replayed
        };
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Where(row =>
            row.CurrencyId == DragonPoints || row.CurrencyId == offer.RewardWallet));
        if (offer.RewardType == 4)
            response.ItemStacks.Add(world.Inventory.Baseline.Items.Where(row => row.ItemId == offer.DefinitionId && row.Quantity > 0));
        return response;
    }
}
