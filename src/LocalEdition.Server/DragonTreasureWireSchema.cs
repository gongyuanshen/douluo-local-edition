namespace LocalEdition.Server;

// Shared finite wire numbers and pinned source digest for F04 (DT-personal-local-v1).
// Native client patchers may read or link this file without server dependencies.
public static class DragonTreasureWireSchema
{
    public const string Version = "DT-personal-local-v1";
    public const string RankVersion = "DT-rank-local-v1";
    public const string ActivityKey = "five_treasure_glaze";
    public const string SourceSha256 = "6ABEC0B5C5B39CDB4946034DC88BDB577F7A02614FD7788512ABA2806C4CF2C2";

    public const ulong HighRankThreshold = 42_000UL;
    public const int MaxRankRows = 100;

    public const ushort GetStateCommand = 194;
    public const ushort ExecuteCommand = 195;
    public const ushort ListRankCommand = 196;
    public const ushort ClaimRankCommand = 197;

    public const int OpIdField = 1;
    public const uint OpIdTag = 0x0A;
    public const int ActionField = 2;
    public const uint ActionTag = 0x10;
    public const int WindowIdField = 3;
    public const uint WindowIdTag = 0x1A;

    public const int ScopeField = 1;
    public const uint ScopeTag = 0x08;
    public const int ClaimWindowIdField = 2;
    public const uint ClaimWindowIdTag = 0x12;

    public const string WindowIdPrefix = "DT-personal-local-v1:";
    public const string TestVectorHex = "0A100102030405060708090A0B0C0D0E0F1010031A1D44542D706572736F6E616C2D6C6F63616C2D76313A3230323631313136";
}
