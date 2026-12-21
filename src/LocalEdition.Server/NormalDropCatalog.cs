using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Dungeon.V1;

namespace LocalEdition.Server;

public sealed record NormalDropReward(uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record NormalDropDraw(string Kind, uint SourceIndex, int Maximum, int Value);
public sealed record NormalDropSale(uint DefinitionId, ulong Quantity, ulong UnitSoulCoins);
public sealed record NormalDropAudit(uint StageId, bool Won, bool AutoSell, NormalDropDraw[] Draws,
    NormalDropReward[] RawRewards, NormalDropSale[] SoldPartners, NormalDropReward[] NetRewards);
public sealed record WhitePartnerRule(uint DefinitionId, uint InitialLevel, ulong BaseExperience, ulong SellSoulCoins);

public sealed class NormalDropCatalog
{
    public const string Version = "personal-banxia-normal-drops-v1";
    public const string ManifestSha256 = "6324D68795C6891DA2EA5EB7E7599B3E9E4B81FE37E2DF7367470D8365B04621";
    private readonly Dictionary<uint, Stage> _stages;
    public IReadOnlyDictionary<uint, WhitePartnerRule> WhitePartners { get; }

    public NormalDropCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "banxia-normal-drops");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        if (manifest.RootElement.GetProperty("version").GetString() != Version)
            throw new InvalidDataException("Normal-drop bundle has a different approved policy version.");
        byte[] Output(string name) => Read(root, name, manifest.RootElement.GetProperty("outputs").GetProperty(name).GetString()!.ToUpperInvariant());
        using var source = JsonDocument.Parse(Output("NormalDrops.json"));
        static Row Reward(JsonElement row) => new(row.GetProperty("source_index").GetUInt32(),
            row.GetProperty("reward_type").GetUInt32(), row.GetProperty("definition_id").GetUInt32(),
            row.GetProperty("amount").GetUInt64(), row.GetProperty("odds").GetInt32());
        _stages = source.RootElement.EnumerateArray().Concat(NormalChapterExtension.Rows("normalDrops")).ToDictionary(row => row.GetProperty("stage_id").GetUInt32(),
            row => new Stage(row.GetProperty("sortilege").EnumerateArray().Select(Reward).ToArray(),
                row.GetProperty("roulette").EnumerateArray().Select(group => new Group(group.GetProperty("source_index").GetUInt32(),
                    group.GetProperty("rows").EnumerateArray().Select(Reward).ToArray())).ToArray()));
        using var white = JsonDocument.Parse(Output("WhitePartners.json"));
        WhitePartners = white.RootElement.EnumerateArray().Select(row => new WhitePartnerRule(row.GetProperty("definition_id").GetUInt32(),
            row.GetProperty("initial_level").GetUInt32(), row.GetProperty("base_experience").GetUInt64(), row.GetProperty("sell_soul_coins").GetUInt64()))
            .ToDictionary(row => row.DefinitionId);
    }

    internal bool DropsItem(uint stageId, uint itemId)
    {
        var stage = _stages[stageId];
        bool Match(Row row) => row.Kind == 4 && row.Definition == itemId && row.Amount > 0 && row.Odds > 0;
        return stage.Sortilege.Any(Match) || stage.Roulette.Any(group => group.Rows.Any(Match));
    }

    public NormalDropAudit Roll(uint stageId, bool won, bool autoSell, Func<int, int> random)
    {
        var stage = _stages[stageId];
        var draws = new List<NormalDropDraw>();
        var raw = new List<NormalDropReward>();
        int Draw(string kind, uint sourceIndex, int maximum)
        {
            var value = random(maximum);
            if (value < 0 || value >= maximum) throw new InvalidDataException($"Normal-drop random source returned {value} outside [0,{maximum}).");
            draws.Add(new NormalDropDraw(kind, sourceIndex, maximum, value));
            return value;
        }
        if (won)
        {
            foreach (var row in stage.Sortilege)
                if (Draw("Sortilege", row.Index, 10000) < row.Odds) raw.Add(new(row.Kind, row.Definition, row.Amount));
            foreach (var group in stage.Roulette)
            {
                var value = Draw("Roulette", group.Index, group.Rows.Sum(row => row.Odds));
                var cumulative = 0;
                foreach (var row in group.Rows)
                {
                    cumulative = checked(cumulative + row.Odds);
                    if (value >= cumulative) continue;
                    if (row.Amount != 0) raw.Add(new(row.Kind, row.Definition, row.Amount));
                    break;
                }
            }
        }
        var rewards = Aggregate(raw);
        var sales = autoSell ? rewards.Where(row => row.RewardType == 1)
            .Select(row => new NormalDropSale(row.DefinitionId, row.Quantity, WhitePartners[row.DefinitionId].SellSoulCoins)).ToArray() : [];
        var net = rewards.Where(row => !autoSell || row.RewardType != 1).ToList();
        var saleCoins = sales.Aggregate(0uL, (total, sale) => checked(total + sale.Quantity * sale.UnitSoulCoins));
        if (saleCoins != 0) net.Add(new NormalDropReward(52, 0, saleCoins));
        return new NormalDropAudit(stageId, won, autoSell, draws.ToArray(), rewards, sales, Aggregate(net));
    }

    public NormalDropAudit ReadAudit(OperationRecord operation, uint stageId, bool won, bool autoSell)
    {
        ValidateOperationSource(operation);
        var audit = JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit!)!;
        if (audit.StageId != stageId || audit.Won != won || audit.AutoSell != autoSell)
            throw new InvalidDataException("Recorded normal-drop identity differs from its battle or sweep request.");
        var index = 0;
        var expected = Roll(stageId, won, autoSell, maximum =>
        {
            if (index >= audit.Draws.Length || audit.Draws[index].Maximum != maximum)
                throw new InvalidDataException("Recorded normal-drop draws do not match the source sampling intervals.");
            return audit.Draws[index++].Value;
        });
        if (!audit.Draws.SequenceEqual(expected.Draws) || !audit.RawRewards.SequenceEqual(expected.RawRewards) ||
            !audit.SoldPartners.SequenceEqual(expected.SoldPartners) || !audit.NetRewards.SequenceEqual(expected.NetRewards))
            throw new InvalidDataException("Recorded normal-drop source draws, sales or rewards are inconsistent.");
        return audit;
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.DropRuleVersion == MemoryDungeonCatalog.Version) { MemoryDungeonCatalog.ValidateDropSource(operation); return; }
        if (operation.DropRuleVersion == EliteDungeonCatalog.Version) { EliteDungeonCatalog.ValidateDropSource(operation); return; }
        if (operation.DropRuleVersion is null && operation.DropSourceSha256 is null && operation.DropAudit is null) return;
        if (operation.DropRuleVersion != Version || operation.DropAudit is not { Length: > 0 })
            throw new InvalidDataException("Normal-drop operation has incomplete or changed policy/source/audit identity.");
        NormalDropAudit? audit;
        try { audit = JsonSerializer.Deserialize<NormalDropAudit>(operation.DropAudit); }
        catch (JsonException error) { throw new InvalidDataException("Normal-drop operation audit is invalid JSON.", error); }
        if (audit is null || audit.StageId == 0 || operation.DropSourceSha256 != NormalChapterExtension.DropSource(audit.StageId) ||
            audit.Draws is null || audit.RawRewards is null || audit.SoldPartners is null || audit.NetRewards is null ||
            audit.Draws.Any(row => row is null || row.Kind is not ("Sortilege" or "Roulette") || row.SourceIndex == 0 || row.Maximum <= 0 || row.Value < 0 || row.Value >= row.Maximum) ||
            audit.RawRewards.Concat(audit.NetRewards).Any(row => row is null || row.Quantity == 0 || row.RewardType is not (1 or 2 or 4 or 52)) ||
            audit.SoldPartners.Any(row => row is null || !PartnerCatalog.IsWhiteMaterialDefinition(row.DefinitionId) || row.Quantity == 0 || row.UnitSoulCoins == 0) ||
            !audit.Won && (audit.Draws.Length != 0 || audit.RawRewards.Length != 0 || audit.SoldPartners.Length != 0 || audit.NetRewards.Length != 0) ||
            !audit.AutoSell && audit.SoldPartners.Length != 0)
            throw new InvalidDataException("Normal-drop operation contains incomplete or invalid reward/draw/sale audit fields.");
    }

    public static DungeonRewardSummary[] Summaries(IEnumerable<NormalDropReward> rewards) => rewards.Select(row => new DungeonRewardSummary
        { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }).ToArray();
    private static NormalDropReward[] Aggregate(IEnumerable<NormalDropReward> rewards) => rewards.GroupBy(row => (row.RewardType, row.DefinitionId))
        .OrderBy(group => group.Key.RewardType).ThenBy(group => group.Key.DefinitionId)
        .Select(group => new NormalDropReward(group.Key.RewardType, group.Key.DefinitionId, group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)))).ToArray();
    private static byte[] Read(string root, string name, string hash)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != hash) throw new InvalidDataException($"Normal-drop source {name} differs from its pinned hash.");
        return bytes;
    }
    private sealed record Row(uint Index, uint Kind, uint Definition, ulong Amount, int Odds);
    private sealed record Group(uint Index, Row[] Rows);
    private sealed record Stage(Row[] Sortilege, Group[] Roulette);
}
