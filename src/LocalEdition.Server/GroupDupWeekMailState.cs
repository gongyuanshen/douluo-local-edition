using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public sealed record GroupDupWeekMailWorldState
{
    [JsonRequired] public required string Version { get; init; }
    [JsonRequired] public required string SourceSha256 { get; init; }
    [JsonRequired] public required string ContractSha256 { get; init; }
    [JsonRequired] public required string BeforeSaveSha256 { get; init; }
    [JsonRequired] public required long ActivatedAtMs { get; init; }
    [JsonRequired] public required DateOnly FirstWeek { get; init; }
    [JsonRequired] public required DateOnly NextWeek { get; set; }
    [JsonRequired] public required long ObservedAtMs { get; set; }
    [JsonRequired] public List<GroupDupWeekMailSettlement> Settlements { get; init; } = [];
    [JsonRequired] public required string Signature { get; set; }
}

public sealed record GroupDupWeekMailBattle(string OperationKey, string RecordSha256, ulong Sequence, long AtMs);
public sealed record GroupDupWeekMailAward(ulong AccountId, ulong Score, uint Rank, byte[] Mail);
public sealed record GroupDupWeekMailSettlement(DateOnly Week, long CutoffMs, long CommittedAtMs,
    GroupDupWeekMailBattle[] Battles, GroupDupWeekMailAward[] Awards);
