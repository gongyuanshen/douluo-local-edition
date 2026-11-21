using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record FestivalSendShopSupplyRow(
    uint OfferId,
    uint ItemId,
    string Name,
    ulong DiamondPrice,
    uint MinimumLevel,
    uint DailyLimit,
    uint SortWeight);

public sealed record FestivalSendRewardSpec(
    uint RewardType,
    uint DefinitionId,
    ulong Quantity);

public sealed record FestivalSendItemRule(
    uint ItemId,
    string Name,
    IReadOnlyList<FestivalSendRewardSpec> SenderRewards,
    IReadOnlyList<FestivalSendRewardSpec> ReceiverMailAttachments,
    string MailTitle,
    string MailSender,
    string MailBodyTemplate,
    IReadOnlyList<uint> Pool999,
    IReadOnlyList<uint> Pool998);

public sealed record FestivalCandyUseRule(
    uint ItemId,
    string Name,
    IReadOnlyList<FestivalSendRewardSpec> RewardsPerCandy);

public sealed class FestivalPlayerSendCatalog
{
    public const string Version = "FS-player-send-local-v1";
    public const string SupplyVersion = "FS-supply-local-v1";
    public const string CandyUseVersion = "FS-candy-use-local-v1";
    public const string LuckyDrawBarrageVersion = "SE-luckydraw-local-v1";
    public const uint LuckyDrawTemplateId = 20006;
    public const uint FestivalPlayerTemplateId = 20007;
    public const uint MinimumViewerLevel = 15;
    public const string SourceSha256 = "EBAAA0CB91D8F4B49C5471CCBB5AC669E92496E865853847C054AAC8E7A14D3B";

    public static FestivalPlayerSendCatalog Shared { get; } = LoadEmbedded();

    public int SurpriseBaseBp { get; }
    public int SurprisePerFriendBp { get; }
    public int SurpriseMaxBp { get; }
    public ulong MailValidityMs { get; }
    public IReadOnlyList<FestivalSendShopSupplyRow> ShopSupply { get; }
    public IReadOnlyDictionary<uint, FestivalSendItemRule> SendItems { get; }
    public FestivalCandyUseRule CandyUse { get; }

    private FestivalPlayerSendCatalog(
        int surpriseBaseBp,
        int surprisePerFriendBp,
        int surpriseMaxBp,
        ulong mailValidityMs,
        IReadOnlyList<FestivalSendShopSupplyRow> shopSupply,
        IReadOnlyDictionary<uint, FestivalSendItemRule> sendItems,
        FestivalCandyUseRule candyUse)
    {
        SurpriseBaseBp = surpriseBaseBp;
        SurprisePerFriendBp = surprisePerFriendBp;
        SurpriseMaxBp = surpriseMaxBp;
        MailValidityMs = mailValidityMs;
        ShopSupply = shopSupply;
        SendItems = sendItems;
        CandyUse = candyUse;
    }

    public int SurpriseThresholdBp(int eligibleFriendCount)
    {
        if (eligibleFriendCount <= 0) return 0;
        var raw = checked((long)SurpriseBaseBp + (long)SurprisePerFriendBp * eligibleFriendCount);
        return (int)Math.Min(SurpriseMaxBp, raw);
    }

    public static bool IsSendItem(uint itemId) => Shared.SendItems.ContainsKey(itemId);

    public static bool IsCandyItem(uint itemId) => itemId == Shared.CandyUse.ItemId;

    public static bool IsHandledItem(uint itemId) => IsSendItem(itemId) || IsCandyItem(itemId);

    private static FestivalPlayerSendCatalog LoadEmbedded()
    {
        using var stream = typeof(FestivalPlayerSendCatalog).Assembly.GetManifestResourceStream("FestivalPlayerSend.source.json")
            ?? throw new InvalidDataException("Embedded FestivalPlayerSend.source.json is missing.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var bytes = ms.ToArray();
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes));
        if (!actualHash.Equals(SourceSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"FestivalPlayerSend.source.json SHA256 mismatch: expected {SourceSha256}, actual {actualHash}.");

        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        if (root.GetProperty("schema").GetString() != "festival-player-send-rules-v1" ||
            root.GetProperty("ruleVersion").GetString() != Version ||
            root.GetProperty("supplyVersion").GetString() != SupplyVersion ||
            root.GetProperty("candyUseVersion").GetString() != CandyUseVersion ||
            root.GetProperty("luckyDrawBarrageVersion").GetString() != LuckyDrawBarrageVersion ||
            root.GetProperty("luckyDrawTemplateId").GetUInt32() != LuckyDrawTemplateId ||
            root.GetProperty("festivalPlayerTemplateId").GetUInt32() != FestivalPlayerTemplateId ||
            root.GetProperty("minimumViewerLevel").GetUInt32() != MinimumViewerLevel)
            throw new InvalidDataException("FestivalPlayerSend.source.json header constants differ from compiled contract.");

        var baseBp = root.GetProperty("surpriseBaseBp").GetInt32();
        var perFriendBp = root.GetProperty("surprisePerFriendBp").GetInt32();
        var maxBp = root.GetProperty("surpriseMaxBp").GetInt32();
        var validityMs = root.GetProperty("mailValidityMs").GetUInt64();
        if (baseBp <= 0 || perFriendBp <= 0 || maxBp != 10000 || baseBp > maxBp || validityMs == 0)
            throw new InvalidDataException("FestivalPlayerSend surprise or mail validity parameters are invalid.");

        var supply = root.GetProperty("shopSupply").EnumerateArray().Select(row => new FestivalSendShopSupplyRow(
            row.GetProperty("offerId").GetUInt32(),
            row.GetProperty("itemId").GetUInt32(),
            row.GetProperty("name").GetString()!,
            row.GetProperty("diamondPrice").GetUInt64(),
            row.GetProperty("minimumLevel").GetUInt32(),
            row.GetProperty("dailyLimit").GetUInt32(),
            row.GetProperty("sortWeight").GetUInt32())).ToArray();
        if (supply.Length != 3 || supply.Select(x => x.OfferId).Distinct().Count() != 3)
            throw new InvalidDataException("FestivalPlayerSend shopSupply must define exact 3 distinct offers.");

        var sendDict = new Dictionary<uint, FestivalSendItemRule>();
        foreach (var row in root.GetProperty("sendItems").EnumerateArray())
        {
            var itemId = row.GetProperty("itemId").GetUInt32();
            var name = row.GetProperty("name").GetString()!;
            var senderRewards = ReadRewards(row.GetProperty("senderRewards"));
            var mailAttachments = ReadRewards(row.GetProperty("receiverMailAttachments"));
            var mailTitle = row.GetProperty("mailTitle").GetString()!;
            var mailSender = row.GetProperty("mailSender").GetString()!;
            var mailBodyTemplate = row.GetProperty("mailBodyTemplate").GetString()!;
            var pool999 = row.GetProperty("pool999").EnumerateArray().Select(x => x.GetUInt32()).ToArray();
            var pool998 = row.GetProperty("pool998").EnumerateArray().Select(x => x.GetUInt32()).ToArray();

            if (pool999.Length == 0 || pool998.Length == 0 ||
                pool999.Any(id => FestivalNoticeCatalog.Require(id).Dmtype is not (1 or 2 or 3)) ||
                pool998.Any(id => FestivalNoticeCatalog.Require(id).Dmtype != 3))
                throw new InvalidDataException($"FestivalPlayerSend item {itemId} template pools conflict with FestivalNoticeCatalog.");
            if (mailAttachments.Count == 0 || string.IsNullOrWhiteSpace(mailTitle) || string.IsNullOrWhiteSpace(mailSender) || !mailBodyTemplate.Contains("{0}", StringComparison.Ordinal))
                throw new InvalidDataException($"FestivalPlayerSend item {itemId} mail rule is incomplete.");

            // Anti-arbitrage invariant: shop diamond cost must strictly exceed any diamond mail payout.
            var shopRow = supply.Single(x => x.ItemId == itemId);
            var maxDiamondGrant = mailAttachments.Where(x => x.RewardType == 95).Aggregate(0UL, (s, x) => checked(s + x.Quantity));
            if (shopRow.DiamondPrice <= maxDiamondGrant)
                throw new InvalidDataException($"FestivalPlayerSend item {itemId} violates anti-arbitrage pricing.");

            sendDict.Add(itemId, new FestivalSendItemRule(
                itemId,
                name,
                new ReadOnlyCollection<FestivalSendRewardSpec>(senderRewards),
                new ReadOnlyCollection<FestivalSendRewardSpec>(mailAttachments),
                mailTitle,
                mailSender,
                mailBodyTemplate,
                new ReadOnlyCollection<uint>(pool999),
                new ReadOnlyCollection<uint>(pool998)));
        }
        if (sendDict.Count != 3)
            throw new InvalidDataException("FestivalPlayerSend must define exact 3 usetype=7 items (40203, 40393, 40278).");

        var candyNode = root.GetProperty("candyUse");
        var candyRule = new FestivalCandyUseRule(
            candyNode.GetProperty("itemId").GetUInt32(),
            candyNode.GetProperty("name").GetString()!,
            new ReadOnlyCollection<FestivalSendRewardSpec>(ReadRewards(candyNode.GetProperty("rewardsPerCandy"))));
        if (candyRule.ItemId != 40282 || candyRule.RewardsPerCandy.Count != 2)
            throw new InvalidDataException("FestivalPlayerSend candy rule must define 40282 -> 40314x1 + 40005x60.");

        return new FestivalPlayerSendCatalog(
            baseBp,
            perFriendBp,
            maxBp,
            validityMs,
            new ReadOnlyCollection<FestivalSendShopSupplyRow>(supply),
            new ReadOnlyDictionary<uint, FestivalSendItemRule>(sendDict),
            candyRule);
    }

    private static List<FestivalSendRewardSpec> ReadRewards(JsonElement array) =>
        array.EnumerateArray().Select(x => new FestivalSendRewardSpec(
            x.GetProperty("rewardType").GetUInt32(),
            x.GetProperty("definitionId").GetUInt32(),
            x.GetProperty("quantity").GetUInt64())).ToList();
}
