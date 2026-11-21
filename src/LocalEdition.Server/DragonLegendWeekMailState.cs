using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record DragonLegendWeekMailWorldState
{
    [JsonRequired] public required string Version { get; init; }
    [JsonRequired] public required string SourceSha256 { get; init; }
    [JsonRequired] public required string ContractSha256 { get; init; }
    [JsonRequired] public required string BeforeSaveSha256 { get; init; }
    [JsonRequired] public required long ActivatedAtMs { get; init; }
    [JsonRequired] public required DateOnly FirstWeek { get; init; }
    [JsonRequired] public required DateOnly NextWeek { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public List<DragonLegendWeekMailSettlement> Settlements { get; init; } = [];
    [JsonRequired] public required string Signature { get; set; }
}

public sealed record DragonLegendWeekMailBattle(string OperationKey, string RecordSha256, ulong Sequence, long AtMs);
public sealed record DragonLegendWeekMailAward(DragonLegendRankEntry Rank, byte[] Mail);
public sealed record DragonLegendWeekMailSettlement(DateOnly Week, long CutoffMs, long CommittedAtMs,
    DragonLegendWeekMailBattle[] Battles, DragonLegendWeekMailAward[] Awards);
