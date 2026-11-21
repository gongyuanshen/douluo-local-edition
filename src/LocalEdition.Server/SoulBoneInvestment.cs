using DLHH.Protocol.SoulBone.V1;
using Google.Protobuf;
using System.Security.Cryptography;

namespace LocalEdition.Server;

public sealed class SoulBoneInvestment
{
    public uint OriginDefinitionId { get; set; }
    public ulong DirectSoulCoins { get; set; }
    public ulong DirectDiamonds { get; set; }
    public Dictionary<uint, ulong> Items { get; set; } = [];
    public List<SoulBoneConsumedMaterial> ConsumedMaterials { get; set; } = [];
    public List<string> PaidOperationIds { get; set; } = [];
    public List<SoulBoneTransformInvestment> Transforms { get; set; } = [];
    public string CurrentGrowthSha256 { get; set; } = "";
}

public sealed class SoulBoneConsumedMaterial
{
    // 1: strengthening, 2: refinement copy, 3: spirit core. Original state is frozen at consumption.
    public uint Purpose { get; set; }
    public uint TargetDefinitionId { get; set; }
    public uint TargetLevel { get; set; }
    public byte[] Instance { get; set; } = [];
    // Bytes intentionally preserve a nested ledger without nested JSON object depth or shared mutable references.
    public byte[] Investment { get; set; } = [];
}

public sealed record SoulBoneTransformInvestment(uint Type, uint SourceDefinitionId, uint TargetDefinitionId, uint RefineLevel);

public sealed partial class SoulBoneService
{
    public static SoulBoneInvestment CreateOrigin(uint definitionId) => new() { OriginDefinitionId = definitionId };

    public static void RegisterOrigin(AccountRecord account, SoulBoneInstance item)
    {
        account.SoulBoneInvestments ??= [];
        var origin = CreateOrigin(item.SoulBoneDefinitionId);
        origin.CurrentGrowthSha256 = GrowthHash(item);
        account.SoulBoneInvestments.Add(item.SoulBoneInstanceId, origin);
    }

    public static bool HasPaidInvestment(SoulBoneInvestment value) => value.DirectSoulCoins != 0 || value.DirectDiamonds != 0 ||
        value.Items.Count != 0 || value.ConsumedMaterials.Count != 0 || value.PaidOperationIds.Count != 0 || value.Transforms.Count != 0;

    private static string GrowthHash(SoulBoneInstance item)
    {
        var state = item.Clone();
        state.OwnerHeroInstanceId = 0; state.Attributes = null; state.ActivePassiveSkillIds.Clear();
        return Convert.ToHexString(SHA256.HashData(state.ToByteArray()));
    }
}
