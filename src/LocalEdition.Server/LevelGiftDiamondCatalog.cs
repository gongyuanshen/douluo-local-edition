using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

internal sealed record LevelGiftDiamondTier(uint TierId, uint Level, LevelGiftReward[] Rewards)
{
    internal IEnumerable<ResourceRewardSummary> Summaries() => Rewards.Select(r => new ResourceRewardSummary
        { RewardType = r.RewardType, DefinitionId = r.DefinitionId, Quantity = r.Quantity });
    internal ValueSaleOffer Project(bool available, uint bought) => new()
    {
        OfferId = 1, Price = Configured(new(95, 0, LevelGiftDiamondCatalog.Price, 3)), PersonalLimit = 1,
        PurchasedCount = bought, Purchasable = available, Rewards = { Rewards.Select(Configured) }
    };
    private static ActivityConfiguredReward Configured(LevelGiftReward r) => new()
    {
        Kind = r.CurrencyId == 0 ? ActivityConfiguredReward.Types.Kind.Item : ActivityConfiguredReward.Types.Kind.Currency,
        RewardType = r.RewardType, DefinitionId = r.CurrencyId == 0 ? r.DefinitionId : r.CurrencyId, Quantity = r.Quantity
    };
}

internal sealed class LevelGiftDiamondCatalog
{
    internal const ulong Price = 300;
    internal const string SourceSha256 = "99950DE56118FCC5DB1A6AA7B1DAF5135362E31F9629155F256C5F64ED7766A5";
    internal static LevelGiftDiamondCatalog Shared { get; } = new();
    internal LevelGiftDiamondTier[] Tiers { get; }
    private LevelGiftDiamondCatalog()
    {
        using var input = typeof(LevelGiftDiamondCatalog).Assembly.GetManifestResourceStream("LevelGiftDiamond.source.json")
            ?? throw new InvalidDataException("Level gift diamond source is not embedded.");
        using var buffer = new MemoryStream(); input.CopyTo(buffer); var bytes = buffer.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Level gift diamond source digest differs.");
        using var doc = JsonDocument.Parse(bytes); var root = doc.RootElement;
        if (root.GetProperty("version").GetString() != LevelGiftDiamondProtocol.Version || root.GetProperty("ruleId").GetString() != LevelGiftDiamondProtocol.RuleId ||
            root.GetProperty("sourceLevelGiftSha256").GetString() != "A44500B0C8DA50972AD52EA711FC86E0212200100558A10BC4EF6B98E151D3DB" ||
            root.GetProperty("diamondPrice").GetUInt64() != Price || root.GetProperty("perRoleLimit").GetUInt32() != 1 || !root.GetProperty("lifetime").GetBoolean() ||
            root.GetProperty("requiresEarlierTier").GetBoolean() || root.GetProperty("countsAsRecharge").GetBoolean())
            throw new InvalidDataException("Level gift diamond catalog is not its exact independent local contract.");
        Tiers = root.GetProperty("tiers").EnumerateArray().Select(row => new LevelGiftDiamondTier(row.GetProperty("tierId").GetUInt32(), row.GetProperty("level").GetUInt32(),
            row.GetProperty("rewards").EnumerateArray().Select(r =>
            {
                var type = r.GetProperty("type").GetUInt32(); var id = r.GetProperty("definitionId").GetUInt32(); var quantity = r.GetProperty("quantity").GetUInt64();
                var currency = type switch { 51 => 3u, 61 => 61u, 3 or 4 => 0u, _ => throw new InvalidDataException("Level gift diamond reward type is unsupported.") };
                if (quantity == 0 || (currency == 0 ? id == 0 : id != 0)) throw new InvalidDataException("Level gift diamond reward identity is invalid.");
                return new LevelGiftReward(type == 51 ? 95u : type, id, quantity, currency);
            }).ToArray())).ToArray();
        if (!Tiers.Select(t => t.Level).SequenceEqual(new uint[] { 10, 20, 30, 35, 40, 45, 50, 55, 60 }) ||
            !Tiers.Select(t => t.TierId).SequenceEqual(Enumerable.Range(1, 9).Select(i => (uint)i)) || Tiers.Sum(t => t.Rewards.Length) != 34)
            throw new InvalidDataException("Level gift diamond source lost an original tier or reward row.");
    }
    internal LevelGiftDiamondTier Tier(uint id) => Tiers[checked((int)id - 1)];
}
