using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record DragonLegendPurchaseActivation(string Version, string ContractSha256, string BeforeSaveSha256,
    ulong BeforeDragonSequence, string BeforeDragonSha256, long AtMs, string Signature);

public sealed record DragonLegendPurchaseDay(DateOnly Day, uint Count);

public sealed record DragonLegendPurchaseFact(DateOnly Day, uint VipLevel, uint Count, uint BoughtBefore, uint RemainingBefore,
    uint Cost, ulong DiamondsBefore, ulong DiamondsAfter, ulong? WorldObservedBefore, byte[] WorldBefore, string WorldAfterSha256);

public sealed partial class DragonLegendService
{
    public const string PurchaseVersion = "DL-attempt-v1";
    private const string PurchaseContractSha256 = "1C5D7412C06103A8AE9135E9D48203AAF58B16D1159C6F8C9E83AC22B61F3589";
    private const uint DiamondsCurrency = 3;
    private const int HighPurchaseLimit = 10;
    internal static IReadOnlyList<uint> PurchasePrices { get; } =
        Array.AsReadOnly(new uint[HighPurchaseLimit] { 100, 250, 400, 600, 700, 800, 900, 1000, 1000, 1200 });

    internal static void ActivatePurchases(SaveData data, string beforeSaveSha256, long at)
    {
        var dragon = RequireState(data);
        var activation = new DragonLegendPurchaseActivation(PurchaseVersion, PurchaseContractSha256, beforeSaveSha256,
            dragon.Sequence, DomainHash(dragon), at, "");
        data.DragonLegendPurchaseActivation = activation with { Signature = Convert.ToHexString(SignPurchases(data, activation)) };
    }

    private static byte[] SignPurchases(SaveData data, DragonLegendPurchaseActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend purchase activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidatePurchaseActivation(SaveData data, DragonLegendWorldState? dragon,
        (ulong Sequence, long AtMs, string DomainSha256)? boundary)
    {
        var activation = data.DragonLegendPurchaseActivation;
        if (data.Accounts.Any(account => account.DragonLegendPurchaseRuleVersion !=
                (activation is not null && account.World is not null ? PurchaseVersion : null)))
            throw new InvalidDataException("DragonLegend purchase activation and account version markers disagree.");
        if (activation is null) return;
        if (dragon is null || activation.Version != PurchaseVersion || activation.ContractSha256 != PurchaseContractSha256 ||
            !Hex(activation.BeforeSaveSha256) || !Hex(activation.BeforeDragonSha256) || !Hex(activation.Signature) ||
            boundary is not { } original || original.Sequence != activation.BeforeDragonSequence ||
            original.AtMs > activation.AtMs || original.DomainSha256 != activation.BeforeDragonSha256 ||
            !CryptographicOperations.FixedTimeEquals(SignPurchases(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("DragonLegend purchase activation has no exact signed N12b prefix.");
    }

    private static DragonLegendPurchaseActivation RequirePurchases(SaveData data) => data.DragonLegendPurchaseActivation ??
        throw Reject(Closed, "龙神传说购买次数尚未显式启用。");

    private static uint PurchaseLimit(uint vip) => vip switch
    {
        <= 20 => PurchaseLimitForTier(vip),
        _ => throw new InvalidDataException("DragonLegend purchase source VIP must be in 0–20.")
    };

    internal static uint PurchaseLimitForTier(uint vip) => vip <= 15 ? 9u : HighPurchaseLimit;

    private static uint Bought(DragonLegendPlayerRecord? player, DateOnly day) =>
        player?.Purchases is { } purchase && purchase.Day == day ? purchase.Count : 0;

    private static string DayText(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static bool PurchaseDay(string value) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) && value == DayText(day);

    internal static uint PurchaseCost(uint bought, uint count)
    {
        uint cost = 0;
        for (var index = bought; index < bought + count; index++) cost = checked(cost + PurchasePrices[checked((int)index)]);
        return cost;
    }

    private static CurrencyBalance Diamonds(EnterWorldResponse world) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == DiamondsCurrency);

    private static DragonLegendPurchaseFact PurchaseAttempts(SaveData data, AccountRecord account,
        ExecuteDragonLegendRequest request, ulong sequence, long at)
    {
        var activation = RequirePurchases(data);
        if (at < activation.AtMs || sequence <= activation.BeforeDragonSequence)
            throw new InvalidDataException("DragonLegend purchase predates its activation.");
        var state = RequireState(data);
        var world = EligibleRole(data, account.AccountId);
        var vip = world.Profile.Baseline.VipLevel;
        var limit = PurchaseLimit(vip);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(at);
        var day = BusinessDay(now);
        var player = state.Players.GetValueOrDefault(account.AccountId);
        var bought = Bought(player, day);
        if (request.TargetUuid != DayText(day) || request.Selection != bought)
            throw Reject(Changed, "龙神传说报价已变化，请刷新后重新确认。");
        if (bought + request.Count > limit)
            throw Reject(ResultCode.ShopPurchaseLimit, "龙神传说今日购买次数不足。");
        var cost = PurchaseCost(bought, request.Count);
        var diamonds = Diamonds(world);
        var balance = diamonds.Balance;
        if (balance < cost) throw Reject((ResultCode)32, "钻石不足。");

        var observedBefore = account.ObservedWorldInteractionAtMs;
        var worldBefore = account.World!;
        diamonds.Balance -= cost;
        account.World = world.ToByteArray();
        account.ObservedWorldInteractionAtMs = checked((ulong)at);
        var purchase = new DragonLegendPurchaseFact(day, vip, request.Count, bought, Remaining(player, now), cost, balance,
            diamonds.Balance, observedBefore, worldBefore, FormationReceiptPolicy.Hash(account.World));
        ApplyPurchaseQuota(state, account.AccountId, purchase);
        return purchase;
    }

    private static void ApplyPurchaseQuota(DragonLegendWorldState state, ulong id, DragonLegendPurchaseFact purchase)
    {
        if (!state.Players.TryGetValue(id, out var player))
        {
            player = new();
            state.Players.Add(id, player);
        }
        player.Day = purchase.Day;
        player.Remaining = checked(purchase.RemainingBefore + purchase.Count);
        player.Purchases = new(purchase.Day, checked(purchase.BoughtBefore + purchase.Count));
    }

    private static void ReplayPurchase(DragonLegendWorldState rebuilt, DragonLegendReceipt receipt,
        ExecuteDragonLegendRequest request, DragonLegendPurchaseFact purchase)
    {
        var id = receipt.AccountId;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
        var day = BusinessDay(now);
        var player = rebuilt.Players.GetValueOrDefault(id);
        var bought = Bought(player, day);
        var world = EnterWorldResponse.Parser.ParseFrom(purchase.WorldBefore);
        var diamonds = Diamonds(world);
        if (world.Profile.Baseline.Role.Level < MinimumLevel || world.Profile.Baseline.Role.PlayerId != id ||
            purchase.WorldObservedBefore > (ulong)receipt.AtMs || world.Ready.ServerTimeMs > (ulong)receipt.AtMs ||
            world.Profile.Baseline.VipLevel != purchase.VipLevel || request.TargetUuid != DayText(day) ||
            request.Selection != bought || request.Count != purchase.Count || purchase.Day != day || purchase.BoughtBefore != bought ||
            purchase.RemainingBefore != Remaining(player, now) || bought + purchase.Count > PurchaseLimit(purchase.VipLevel) ||
            purchase.Cost != PurchaseCost(bought, purchase.Count) || diamonds.Balance != purchase.DiamondsBefore ||
            diamonds.Balance < purchase.Cost || diamonds.Balance - purchase.Cost != purchase.DiamondsAfter)
            throw new InvalidDataException("DragonLegend purchase source quote, quota or balance differs.");
        diamonds.Balance -= purchase.Cost;
        if (FormationReceiptPolicy.Hash(world.ToByteArray()) != purchase.WorldAfterSha256)
            throw new InvalidDataException("DragonLegend purchase did not reconstruct the exact wallet debit.");
        ApplyPurchaseQuota(rebuilt, id, purchase);
    }

    private ExecuteDragonLegendResponse PurchaseReply(SaveData data, ulong id, long at,
        DragonLegendPurchaseFact purchase, bool replayed)
    {
        var state = RequireState(data);
        var world = EligibleRole(data, id);
        var response = new ExecuteDragonLegendResponse
        {
            ResultJson = Json(new
            {
                activity_state = "open", server_time = Seconds(at), action = "buy-attempt", cost = purchase.Cost,
                counters = Counters(data, state, id, at)
            }),
            Replayed = replayed
        };
        response.CurrencyBalances.Add(Diamonds(world));
        return response;
    }
}
