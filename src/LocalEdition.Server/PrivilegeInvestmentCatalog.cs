using System.Text.Json;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Activity.V1;

namespace LocalEdition.Server;

public sealed class PrivilegeInvestmentCatalog
{
    public const string Version = "PI-local-v1";
    public const string SourceSha256 = "3D67F2A5013F94B12C63B1B5E46586191905745C03200F201B040D7FA884AB1C";
    private static readonly Lazy<PrivilegeInvestmentCatalog> Instance = new(() => new());
    public static PrivilegeInvestmentCatalog Shared => Instance.Value;
    public DayRow[] Days { get; }
    private PrivilegeInvestmentCatalog()
    {
        using var stream = typeof(PrivilegeInvestmentCatalog).Assembly.GetManifestResourceStream("PrivilegeInvestment.source.json")
            ?? throw new InvalidDataException("Privilege investment source is missing.");
        using var copy = new MemoryStream(); stream.CopyTo(copy); var bytes = copy.ToArray();
        if (FormationReceiptPolicy.Hash(bytes) != SourceSha256) throw new InvalidDataException("Privilege investment source SHA256 changed.");
        var source = JsonSerializer.Deserialize<Source>(bytes) ?? throw new InvalidDataException("Privilege investment source is malformed.");
        if (source.RuleVersion != Version || source.BanxiaLuaSha256 != "EDA497A0CEE6FF44426AF3E5779A090ABB9BB0F1221F845A1D933282F2C41898" ||
            source.TargetActivityId != PrivilegeInvestmentService.ActivityId || source.TargetDefinitionId != 42 || source.ActivationItem != 64077 ||
            !source.Days.Select(row => row.Day).SequenceEqual([1u,2u,3u,4u,5u,6u,7u]) ||
            source.Days.Sum(row => row.Vip5.Length + row.Vip8.Length) != 30)
            throw new InvalidDataException("Privilege investment source closure differs from its seven-day, two-tier contract.");
        Days = source.Days;
    }
    public ResourceRewardSummary[] Rewards(uint tier, uint day, uint multiplier) =>
        (tier == 1 ? Days[(int)day-1].Vip5 : Days[(int)day-1].Vip8).Select(row => new ResourceRewardSummary
        {
            // Source51 is diamonds; acquisition95 is the existing target diamond-wallet mapping.
            RewardType = row.RewardType == 51 ? 95u : row.RewardType, DefinitionId = row.DefinitionId, Quantity = checked(row.Quantity*multiplier)
        }).ToArray();
    public static RechargeEventReward Project(ResourceRewardSummary row) => new()
        { RewardType = row.RewardType == 95 ? 51u : row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity };
    public sealed record Reward(uint RewardType,uint DefinitionId,ulong Quantity);
    public sealed record DayRow(uint Day,Reward[] Vip5,Reward[] Vip8);
    private sealed record Source(string RuleVersion,string BanxiaLuaSha256,uint TargetDefinitionId,ulong TargetActivityId,uint ActivationItem,DayRow[] Days);
}
