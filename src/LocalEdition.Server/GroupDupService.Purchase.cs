using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    public const string PurchaseVersion = "GD-attempt-v1";
    private const string PurchaseContractSha256 = "7CEB373933EB40663B097542D4385AD370640A8BE8E23DA2BF9D21A20B3A7088";
    private const string PurchaseSourceSha256 = "DCB083330B63ECAC402B1E6FF63D71166AA6C168FAEBC90CB1ACF4A1E8CE183E";
    private static readonly uint[] PurchasePrices = [100, 250, 400, 600, 700, 800, 900, 1000, 1000];
    private const uint DiamondsCurrency = 3;

    internal static void ActivatePurchases(SaveData data, string beforeSaveSha256, long at)
    {
        var group = RequireState(data);
        var activation = new GroupDupPurchaseActivation(PurchaseVersion, PurchaseContractSha256, PurchaseSourceSha256,
            beforeSaveSha256, group.Sequence, DomainHash(group), at, "");
        data.GroupDupPurchaseActivation = activation with { Signature = Convert.ToHexString(SignPurchases(data, activation)) };
    }

    private static byte[] SignPurchases(SaveData data, GroupDupPurchaseActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("GroupDup purchases require the paired save authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));

    private static void ValidatePurchaseActivation(SaveData data, (long At, string Hash)? boundary)
    {
        var activation = data.GroupDupPurchaseActivation;
        if (data.Accounts.Any(account => account.GroupDupPurchaseRuleVersion !=
                (activation is not null && account.World is not null ? PurchaseVersion : null)))
            throw new InvalidDataException("GroupDup purchase activation and account version markers disagree.");
        if (activation is null) return;
        if (activation.Version != PurchaseVersion || activation.ContractSha256 != PurchaseContractSha256 ||
            activation.SourceSha256 != PurchaseSourceSha256 || !MatchHex(activation.BeforeSaveSha256) ||
            !MatchHex(activation.Signature) || boundary is not { } prefix || prefix.At > activation.AtMs ||
            activation.BeforeGroupDupSha256 != prefix.Hash ||
            !CryptographicOperations.FixedTimeEquals(SignPurchases(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("GroupDup purchase activation has no exact signed prior domain.");
    }

    private static uint PurchaseLimit(uint vip) => vip switch
    {
        <= 2 => 0,
        <= 9 => 1,
        <= 16 => 2,
        <= 20 => 3,
        _ => throw new InvalidDataException("GroupDup purchase source VIP must be in 0–20.")
    };

    private static uint Bought(GroupDupPlayerRecord? player, string day) =>
        player?.Purchases is { } purchase && purchase.Day == day ? purchase.Count : 0;

    private static uint PurchaseCost(uint bought, uint count)
    {
        uint cost = 0;
        for (var index = bought; index < bought + count; index++) cost = checked(cost + PurchasePrices[index]);
        return cost;
    }

    private static CurrencyBalance Diamonds(EnterWorldResponse world) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == DiamondsCurrency);

    private static void ProjectPurchases(SaveData data, GroupDupPlayerRecord? player, EnterWorldResponse world, string day, GroupDupState view)
    {
        if (data.GroupDupPurchaseActivation is null) return;
        view.BoughtTimes = Bought(player, day);
        view.MaximumBuyTimes = PurchaseLimit(world.Profile.Baseline.VipLevel);
        view.BuyRewardTimePrices.Add(PurchasePrices);
    }

    private static GroupDupPurchaseFact PurchaseAttempts(SaveData data, GroupDupWorldState state, ulong id,
        EnterWorldResponse world, ExecuteGroupDupActionRequest request, DateTimeOffset now)
    {
        var account = WorldService.RequireAccount(data, id);
        var day = Day(now);
        var player = state.Players.GetValueOrDefault(id);
        var bought = Bought(player, day);
        var quote = GroupDupPurchaseProtocol.Read(request);
        if (quote.Day != day || quote.Bought != bought)
            throw Reject(ResultCode.GroupDupStateChanged, "共战购次报价已变化，请刷新后重新确认。");
        var vip = world.Profile.Baseline.VipLevel;
        if (bought + request.Count > PurchaseLimit(vip))
            throw Reject(ResultCode.ShopPurchaseLimit, "共战今日购买次数不足。");
        var cost = PurchaseCost(bought, request.Count);
        var diamonds = Diamonds(world);
        var balance = diamonds.Balance;
        if (balance < cost) throw Reject((ResultCode)32, "钻石不足。");

        var worldBefore = account.World!;
        var observed = account.ObservedWorldInteractionAtMs;
        diamonds.Balance -= cost;
        account.World = world.ToByteArray();
        account.ObservedWorldInteractionAtMs = checked((ulong)now.ToUnixTimeMilliseconds());
        var purchase = new GroupDupPurchaseFact(day, vip, request.Count, bought, Times(player, day), WeeklyScore(player, now),
            cost, balance, diamonds.Balance, observed, worldBefore, FormationReceiptPolicy.Hash(account.World));
        ApplyPurchaseQuota(state.Players, id, purchase);
        return purchase;
    }

    private static void ApplyPurchaseQuota(Dictionary<ulong, GroupDupPlayerRecord> players, ulong id, GroupDupPurchaseFact purchase)
    {
        if (!players.TryGetValue(id, out var player))
        {
            player = new();
            players.Add(id, player);
        }
        player.Day = purchase.Day;
        player.Remaining = checked(purchase.RemainingBefore + purchase.Count);
        player.Score = purchase.ScoreBefore;
        player.Purchases = new(purchase.Day, checked(purchase.BoughtBefore + purchase.Count));
    }

    private static void ReplayPurchase(Dictionary<ulong, GroupDupPlayerRecord> players, GroupDupReceipt receipt,
        ExecuteGroupDupActionRequest request, GroupDupPurchaseFact purchase)
    {
        var id = receipt.AccountId;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs);
        var day = Day(now);
        var player = players.GetValueOrDefault(id);
        var bought = Bought(player, day);
        var quote = GroupDupPurchaseProtocol.Read(request);
        var world = EnterWorldResponse.Parser.ParseFrom(purchase.WorldBefore);
        var diamonds = Diamonds(world);
        if (world.Profile.Baseline.Role.Level < MinimumLevel || world.Profile.Baseline.Role.PlayerId != id ||
            purchase.WorldObservedBefore > (ulong)receipt.AtMs || world.Ready.ServerTimeMs > (ulong)receipt.AtMs ||
            world.Profile.Baseline.VipLevel != purchase.VipLevel || quote.Day != day || quote.Bought != bought ||
            request.Count != purchase.Count || purchase.Day != day || purchase.BoughtBefore != bought ||
            purchase.RemainingBefore != Times(player, day) || purchase.ScoreBefore != WeeklyScore(player, now) ||
            bought + purchase.Count > PurchaseLimit(purchase.VipLevel) || purchase.Cost != PurchaseCost(bought, purchase.Count) ||
            diamonds.Balance != purchase.DiamondsBefore || diamonds.Balance < purchase.Cost ||
            diamonds.Balance - purchase.Cost != purchase.DiamondsAfter)
            throw new InvalidDataException("GroupDup purchase source quote, quota, score or balance differs.");
        diamonds.Balance -= purchase.Cost;
        if (FormationReceiptPolicy.Hash(world.ToByteArray()) != purchase.WorldAfterSha256)
            throw new InvalidDataException("GroupDup purchase did not reconstruct the exact wallet debit.");
        ApplyPurchaseQuota(players, id, purchase);
    }
}
