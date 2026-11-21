using System.Text.Json.Serialization;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightSlot(uint AreaType, uint Index, ulong Revision, ulong OwnerId, string OwnerName,
    string OccupationKey, long StartedAtMs, long EndsAtMs, long ProtectUntilMs);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightDailyUse(ulong Owner, long Day, uint Used);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightState(string Version, string SourceSha256, string BeforeSaveSha256, long ActivatedAtMs,
    string[] BaselineOperationKeys, long LastAtMs, FieldFightSlot[] Slots, FieldFightDailyUse[] DailyUses, string Signature);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightBattle(long AtMs, ulong BattleId, SoulCoreBattleRoleInputs AttackerSource,
    SoulCoreBattleRoleInputs DefenderSource, GuildResearchEffectContext? AttackerResearch,
    GuildResearchEffectContext? DefenderResearch, DungeonBattleActorSnapshot[] Actors,
    DungeonBattleRandomDraw[] Draws, byte[] Script, byte[] ScriptGzip, byte[] Result);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightTransaction(string SourceSha256, ulong Owner, byte[] Request, byte[] BeforeAccount,
    byte[]? BeforeDefender, FieldFightState BeforeState, int BeforeReceiptCount, string BeforeReceiptSha256,
    FieldFightBattle? Battle, string AfterStateSha256);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FieldFightEvent(string SourceSha256, string Kind, byte[] BeforeAccount, FieldFightState BeforeState,
    FieldFightSlot EndedSlot, long TerminalAtMs, string CauseOperationKey, int BeforeReceiptCount, string BeforeReceiptSha256, string AfterAccountSha256);
public sealed record FieldFightClaimSource(ulong Owner, CommunityClaimReward Reward, ResourceRewardSummary[] Rewards,
    byte[] BeforeAccount, int BeforeReceiptCount, string BeforeReceiptSha256);
