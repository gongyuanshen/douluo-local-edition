namespace LocalEdition.Server;

// The approved local daily contract. Graph ownership remains Forbidden.Friends;
// these are directed block/gift facts, never a replacement friend graph.
public sealed class FriendEnergyState
{
    public required string Version { get; set; }
    public required FriendEnergyActivation Activation { get; set; }
    public required List<FriendEnergyBlock> Blocks { get; set; }
    public required List<FriendEnergyGift> Gifts { get; set; }
}
public sealed record FriendEnergyActivation(long AtMs, string SaveSha256, string AuthoritySha256, string BackupPath, ulong InitialGraphSequence, ulong[] AccountIds);
public sealed record FriendEnergyBlock(ulong AccountId, ulong TargetId, long AtMs);
public sealed record FriendEnergyGift(ulong SenderId, ulong RecipientId, uint BusinessDay, long SentAtMs, long? ClaimedAtMs, long? CancelledAtMs);
public sealed class FriendEnergyReceipt
{
    public required ushort Command { get; set; }
    public required ulong AccountId { get; set; }
    public required ulong TargetId { get; set; }
    public required ulong Sequence { get; set; }
    public required long AtMs { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
    public required ForbiddenFriendGraph BeforeGraph { get; set; }
    public required ForbiddenFriendGraph AfterGraph { get; set; }
    public required FriendEnergyState Before { get; set; }
    public required FriendEnergyState After { get; set; }
    public required AccountRecord[] BeforeAccounts { get; set; }
    public required AccountRecord[] AfterAccounts { get; set; }
}
