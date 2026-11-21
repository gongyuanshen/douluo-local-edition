using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Midas.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record MidasBase(uint Level, ulong SoulCoins);
public sealed record MidasStep(uint Step, uint Vip, ulong Price, IReadOnlyList<MidasBase> Bases, IReadOnlyList<ResourceRewardSummary> Box);
public sealed record MidasProbability(uint Vip, IReadOnlyList<uint> Cumulative);

public sealed class MidasCatalog
{
    public const string Version = "banxia-midas-v1";
    public const string ManifestSha256 = "1884B5CB8C500B54C2EE47663318C2241A1E6574A6128FD41D06DE039408ED1B";
    public IReadOnlyList<MidasStep> Steps { get; }
    public IReadOnlyList<IReadOnlyList<MidasProbability>> Probabilities { get; }
    public MidasCatalog(string catalogRoot)
    {
        var root = Path.Combine(catalogRoot, "midas");
        using var manifest = JsonDocument.Parse(Read(root, "manifest.json", ManifestSha256));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var rules = JsonDocument.Parse(Read(root, "MidasRules.json", outputs.GetProperty("MidasRules.json").GetString()!));
        Read(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        var data = rules.RootElement;
        if (data.GetProperty("ruleVersion").GetString() != Version || data.GetProperty("featureId").GetUInt32() != 69 || data.GetProperty("openLevel").GetUInt32() != 20)
            throw new InvalidDataException("Midas publication lost its exact69/level20 source identity.");
        Steps = data.GetProperty("steps").EnumerateArray().Select(row => new MidasStep(row.GetProperty("step").GetUInt32(), row.GetProperty("vip").GetUInt32(), row.GetProperty("price").GetUInt64(),
         row.GetProperty("base").EnumerateArray().Select(b => new MidasBase(b.GetProperty("level").GetUInt32(), b.GetProperty("soulCoins").GetUInt64())).ToArray(),
         row.GetProperty("box").EnumerateArray().Select(r => new ResourceRewardSummary { RewardType = r.GetProperty("rewardType").GetUInt32(), DefinitionId = r.GetProperty("definitionId").GetUInt32(), Quantity = r.GetProperty("quantity").GetUInt64() }).ToArray())).ToArray();
        Probabilities = data.GetProperty("probabilities").EnumerateArray().Select(group => (IReadOnlyList<MidasProbability>)group.GetProperty("vipTables").EnumerateArray().Select(row => new MidasProbability(row.GetProperty("vip").GetUInt32(), row.GetProperty("cumulative").EnumerateArray().Select(v => v.GetUInt32()).ToArray())).ToArray()).ToArray();
        if (Steps.Count != 30 || !Steps.Select(s => s.Step).SequenceEqual(Enumerable.Range(1, 30).Select(v => (uint)v)) || Steps.Any(s => s.Bases.Count != 14 || !s.Bases.Select(b => b.Level).SequenceEqual(new uint[] { 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 180 })) || Probabilities.Count != 14 ||
         Probabilities.Any(g => g.Count != 3 || !g.Select(r => r.Vip).SequenceEqual(new uint[] { 0, 6, 10 }) || g.Any(r => r.Cumulative.Count != 4 || r.Cumulative[^1] != 1000 || !r.Cumulative.SequenceEqual(r.Cumulative.Order()))) ||
         Probabilities.Any(g => !g.SelectMany(r => r.Cumulative).SequenceEqual(Probabilities[0].SelectMany(r => r.Cumulative))))
            throw new InvalidDataException("Midas source requires all30steps/420base rows and14 identical complete probability tables.");
    }
    public uint Maximum(uint vip) => (uint)Steps.Count(s => s.Vip <= vip);
    public ulong Base(uint step, uint level) => Steps[checked((int)step - 1)].Bases.Last(row => row.Level <= level).SoulCoins;
    public uint Multiplier(uint vip, uint roll)
    {
        if (roll is < 1 or > 1000) throw new InvalidDataException("A Midas draw must sample one uniform integer in1..1000.");
        var row = Probabilities[0].Last(r => r.Vip <= vip);
        return checked((uint)row.Cumulative.Select((threshold, index) => (threshold, index)).First(pair => roll <= pair.threshold).index + 1);
    }
    public void ValidateDraw(MidasDrawAudit draw)
    {
        if (draw.Step is < 1 or > 30 || draw.Level is < 20 or > 180 || draw.Step > Maximum(draw.Vip) || draw.DiamondCost != Steps[(int)draw.Step - 1].Price ||
         draw.BaseSoulCoins != Base(draw.Step, draw.Level) || draw.Multiplier != Multiplier(draw.Vip, draw.Roll) || draw.SoulCoins != checked(draw.BaseSoulCoins * draw.Multiplier))
            throw new InvalidDataException("Midas persisted sampling evidence differs from its complete published source.");
    }
    public static void ValidateOperation(OperationRecord operation, ushort command)
    {
        var native = command is 242 or 243;
        if (!native && operation.MidasRuleVersion is null && operation.MidasSourceSha256 is null && operation.MidasDraw is null) return;
        if (!native || operation.MidasRuleVersion != Version || operation.MidasSourceSha256 != ManifestSha256 || (command == 242) != (operation.MidasDraw is not null) ||
         command == 242 && !TaskCatalog.IsMidasSource(operation))
            throw new InvalidDataException("Midas receipt requires its exact command, complete source and draw evidence.");
        if (command == 242)
        {
            var response = DrawMidasResponse.Parser.ParseFrom(operation.Response); var draw = operation.MidasDraw!;
            if (draw.Roll is < 1 or > 1000 || draw.Multiplier is < 1 or > 4 || draw.SoulCoins != checked(draw.BaseSoulCoins * draw.Multiplier) || draw.CreatedAtMs != checked((ulong)operation.CommittedAtMs) ||
             response.OpId.Length != 16 || response.Grant is null || response.State is null || response.Replayed || response.Multiplier != draw.Multiplier || response.SoulCoins != draw.SoulCoins ||
             response.State.Count != draw.Step || response.State.Records.Count != draw.Step || response.Grant.Rewards.Count != 1 || response.Grant.Rewards[0].RewardType != 52 ||
             response.Grant.Rewards[0].DefinitionId != 0 || response.Grant.Rewards[0].Quantity != draw.SoulCoins ||
             !response.State.Records[^1].Equals(new MidasRecord { Multiplier = draw.Multiplier, DiamondCost = draw.DiamondCost, SoulCoins = draw.SoulCoins, CreatedAtMs = draw.CreatedAtMs }) ||
             response.State.BusinessDay != MidasService.Day(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs)))
                throw new InvalidDataException("Midas draw receipt lost its exact outcome or real source grant.");
        }
        else
        {
            var response = ClaimMidasBoxResponse.Parser.ParseFrom(operation.Response);
            if (response.OpId.Length != 16 || response.Grant is null || response.State is null || response.Replayed)
                throw new InvalidDataException("Midas box receipt is incomplete.");
        }
    }
    private static byte[] Read(string root, string name, string expected)
    {
        var raw = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(raw)).Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Midas catalog hash mismatch:" + name);
        return raw;
    }
}
