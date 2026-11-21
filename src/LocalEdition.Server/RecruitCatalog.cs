using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Shop.V1;

namespace LocalEdition.Server;

public sealed record RecruitCandidate(uint DefinitionId, uint Quality, uint Faction);
public sealed record RecruitPool(uint PoolId, uint TokenItemId, uint FreeDailyLimit, uint FreeCooldownSeconds,
    ulong SingleDiamondCost, ulong TenDiamondCost, uint GuaranteeCycle, uint GuaranteeMinimumQuality,
    uint FirstFreeHeroDefinitionId, RecruitCandidate[] Candidates)
{
    public ShopRuntimeRecruitPool Runtime() => new()
    {
        PoolId = PoolId, DiamondCost = TenDiamondCost, FreeDailyLimit = FreeDailyLimit,
        FreeCooldownSeconds = FreeCooldownSeconds, GuaranteeCycle = GuaranteeCycle,
        GuaranteeMinimumQuality = GuaranteeMinimumQuality, FirstFreeHeroDefinitionId = FirstFreeHeroDefinitionId,
        Candidates = { Candidates.Select(row => new ShopRuntimeCandidate
            { HeroDefinitionId = row.DefinitionId, Weight = 1 }) }
    };
}

public sealed class RecruitCatalog
{
    public const string Version = "banxia-recruit-v1";
    public const string ManifestSha256 = "B17CEC4C5A44D57D386E0CA382B8F5BE398E407610E6225BB638C9D56A74B706";
    public IReadOnlyDictionary<uint, RecruitPool> Pools { get; }

    public RecruitCatalog(string catalogRoot)
    {
        var bytes = File.ReadAllBytes(Path.Combine(catalogRoot, "banxia-recruit", "manifest.json"));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != ManifestSha256)
            throw new InvalidDataException("Recruit catalog differs from the reviewed source and approved personal policy.");
        using var source = JsonDocument.Parse(bytes);
        Pools = source.RootElement.GetProperty("pools").EnumerateArray().Select(row => new RecruitPool(
            row.GetProperty("poolId").GetUInt32(), row.GetProperty("tokenItemId").GetUInt32(),
            row.GetProperty("freeDailyLimit").GetUInt32(), row.GetProperty("freeCooldownSeconds").GetUInt32(),
            row.GetProperty("singleDiamondCost").GetUInt64(), row.GetProperty("tenDiamondCost").GetUInt64(),
            row.GetProperty("guaranteeCycle").GetUInt32(), row.GetProperty("guaranteeMinimumQuality").GetUInt32(),
            row.GetProperty("firstFreeHeroDefinitionId").GetUInt32(), row.GetProperty("candidates").EnumerateArray()
                .Select(candidate => new RecruitCandidate(candidate.GetProperty("definitionId").GetUInt32(),
                    candidate.GetProperty("quality").GetUInt32(), candidate.GetProperty("faction").GetUInt32())).ToArray()))
            .ToDictionary(row => row.PoolId);
    }

    public static void ValidateOperationSource(string? version, string? sourceSha256)
    {
        if (version is null && sourceSha256 is null) return;
        if (version != Version || sourceSha256 != ManifestSha256)
            throw new InvalidDataException("Recruit operation has an unknown or incomplete rules source.");
    }
}
