using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

public sealed class HistoricalInventoryBoxCatalog
{
    public const string AwakeningVersion = "historical-awakening-boxes-v1";
    public const string AwakeningManifestSha256 = "BF0BE35BBC59BF718401FB038A55E2276638BFA5363FD2E0A8169DEE58D241DB";
    public const string SupplyVersion = "historical-supply-boxes-v1";
    public const string SupplyManifestSha256 = "02684204901F64D5D63585312F7352314B0BC23465400363B3CECC6A5970D58E";
    public IReadOnlyDictionary<uint, RandomBoxRule> Boxes { get; }

    public HistoricalInventoryBoxCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "historical-awakening-boxes");
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", AwakeningManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        var itemBytes = ReadVerified(root, "ItemCatalog.bytes", outputs.GetProperty("ItemCatalog.bytes").GetString()!);
        if (!itemBytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(catalogRoot, "banxia-random-boxes/ItemCatalog.bytes"))))
            throw new InvalidDataException("Historical box rules changed the preserved original client catalog.");
        var items = ClientItemCatalog.Parser.ParseFrom(itemBytes).Definitions.ToDictionary(row => row.DefinitionId);
        ReadVerified(root, "identity-audit.json", outputs.GetProperty("identity-audit.json").GetString()!);
        using var rules = JsonDocument.Parse(ReadVerified(root, "RandomBoxRules.json", outputs.GetProperty("RandomBoxRules.json").GetString()!));
        if (rules.RootElement.GetProperty("ruleVersion").GetString() != AwakeningVersion)
            throw new InvalidDataException("Historical awakening-box source version is inconsistent.");
        Boxes = rules.RootElement.GetProperty("boxes").EnumerateArray().Select(row => new RandomBoxRule(
            row.GetProperty("itemId").GetUInt32(), row.GetProperty("rewards").EnumerateArray().Select(reward => new RandomBoxReward(
                reward.GetProperty("rewardType").GetUInt32(), reward.GetProperty("definitionId").GetUInt32(), reward.GetProperty("quantity").GetUInt64(),
                reward.GetProperty("weight").GetInt32(), reward.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row => row.ItemId);
        if (!Boxes.Keys.SequenceEqual(new uint[] {40053,40054}))
            throw new InvalidDataException("Historical awakening boxes must retain the exact two reviewed source IDs.");
        foreach (var rule in Boxes.Values)
        {
            var first = rule.ItemId == 40053 ? 49401u : 49501u;
            if (items[rule.ItemId].UseMode != ItemUseMode.WeightedOne || items[rule.ItemId].QuickUseType != 2 ||
                rule.TotalWeight != 9999 || !rule.Rewards.Select(row => (row.SourceOptionId,row.DefinitionId,row.RewardType,row.Quantity,row.Weight))
                    .SequenceEqual(Enumerable.Range(1,9).Select(option => ((uint)option,first+(uint)option-1,4u,1uL,1111))))
                throw new InvalidDataException("A complete nine-option awakening-box source or native56 entry point changed.");
        }
        var supplyRoot = Path.Combine(catalogRoot,"historical-supply-boxes");
        using var supplyManifest = JsonDocument.Parse(ReadVerified(supplyRoot,"manifest.json",SupplyManifestSha256));
        var supplyOutputs = supplyManifest.RootElement.GetProperty("outputs");
        var supplyItems = ReadVerified(supplyRoot,"ItemCatalog.bytes",supplyOutputs.GetProperty("ItemCatalog.bytes").GetString()!);
        if (!supplyItems.AsSpan().SequenceEqual(itemBytes))
            throw new InvalidDataException("Historical supply rules changed the preserved client catalog.");
        ReadVerified(supplyRoot,"identity-audit.json",supplyOutputs.GetProperty("identity-audit.json").GetString()!);
        using var supplyRules=JsonDocument.Parse(ReadVerified(supplyRoot,"RandomBoxRules.json",supplyOutputs.GetProperty("RandomBoxRules.json").GetString()!));
        if(supplyRules.RootElement.GetProperty("ruleVersion").GetString()!=SupplyVersion)
            throw new InvalidDataException("Historical supply source version is inconsistent.");
        var supply=supplyRules.RootElement.GetProperty("boxes").EnumerateArray().Select(row=>new RandomBoxRule(
            row.GetProperty("itemId").GetUInt32(),row.GetProperty("rewards").EnumerateArray().Select(reward=>new RandomBoxReward(
                reward.GetProperty("rewardType").GetUInt32(),reward.GetProperty("definitionId").GetUInt32(),reward.GetProperty("quantity").GetUInt64(),
                reward.GetProperty("weight").GetInt32(),reward.GetProperty("sourceOptionId").GetUInt32())).ToArray())).ToDictionary(row=>row.ItemId);
        if(!supply.Keys.SequenceEqual(new uint[]{40020,40021,40022,40077}))
            throw new InvalidDataException("Historical supply rules must retain the exact four complete pools.");
        foreach(var rule in supply.Values)
        {
            var count=rule.ItemId switch {40020=>50,40077=>20,_=>60};
            if(rule.TotalWeight!=10000 || rule.Rewards.Count!=count || items[rule.ItemId].UseMode!=ItemUseMode.WeightedOne ||
                items[rule.ItemId].QuickUseType!=(rule.ItemId==40077?0u:2u) ||
                !rule.Rewards.Select(row=>row.SourceOptionId).SequenceEqual(Enumerable.Range(1,count).Select(option=>(uint)option)) ||
                rule.Rewards.Any(row=>row.Weight<=0 || row.Quantity==0 || row.RewardType is not(2 or 4) || row.DefinitionId==0 ||
                    row.RewardType==4 && !items.ContainsKey(row.DefinitionId)))
                throw new InvalidDataException("A complete supply pool, source interval or native56 route changed.");
        }
        Boxes=Boxes.Concat(supply).ToDictionary(row=>row.Key,row=>row.Value);
    }

    public static string SourceVersion(uint id)=>id switch
    {40053 or 40054=>AwakeningVersion,40020 or 40021 or 40022 or 40077=>SupplyVersion,_=>throw new InvalidDataException("Item has no historical box source.")};
    public static string SourceSha256(uint id)=>id switch
    {40053 or 40054=>AwakeningManifestSha256,40020 or 40021 or 40022 or 40077=>SupplyManifestSha256,_=>throw new InvalidDataException("Item has no historical box source.")};

    private static byte[] ReadVerified(string root, string name, string sha)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root,name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Historical box source {name} differs from its reviewed policy.");
        return bytes;
    }
}
