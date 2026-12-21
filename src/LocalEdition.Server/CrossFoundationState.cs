using System.Globalization;
using System.Text.Json.Serialization;

namespace LocalEdition.Server;

public static class CrossRoleKey
{
    internal static ulong ForHomeRole(uint zoneId, ulong roleOrBaseAccountId)
    {
        if (roleOrBaseAccountId <= uint.MaxValue) return Encode(zoneId, roleOrBaseAccountId);
        if (!TryDecode(roleOrBaseAccountId, out var encodedZone, out _, out _) || encodedZone != zoneId)
            throw new InvalidDataException("Cross-role ID does not belong to the selected home zone.");
        return roleOrBaseAccountId;
    }

    public static ulong Encode(uint zoneId, ulong baseAccountId)
    {
        if (zoneId == 0)
            throw new InvalidDataException("CrossRoleKey requires a positive ZoneId.");
        if (baseAccountId == 0 || baseAccountId > uint.MaxValue)
            throw new InvalidDataException($"CrossRoleKey baseAccountId {baseAccountId} must fall within [1, {uint.MaxValue}].");
        return zoneId == 1 ? baseAccountId : ((ulong)zoneId << 32) | (uint)baseAccountId;
    }

    public static (uint ZoneId, ulong BaseAccountId, ulong RoleAccountId) Decode(ulong crossOrRoleId)
    {
        if (crossOrRoleId == 0)
            throw new InvalidDataException("CrossRoleKey cannot decode zero identity.");
        var high = (uint)(crossOrRoleId >> 32);
        if (high == 0)
            return (1u, crossOrRoleId, crossOrRoleId);
        if (high == 1)
            throw new InvalidDataException("Zone 1 role identities must keep upper 32 bits zero.");
        var low = crossOrRoleId & 0xFFFF_FFFFUL;
        if (low == 0)
            throw new InvalidDataException($"Encoded CrossRoleKey 0x{crossOrRoleId:X16} has zero baseAccountId.");
        return (high, low, crossOrRoleId);
    }

    public static bool TryDecode(ulong crossOrRoleId, out uint zoneId, out ulong baseAccountId, out ulong roleAccountId)
    {
        zoneId = 0;
        baseAccountId = 0;
        roleAccountId = 0;
        if (crossOrRoleId == 0) return false;
        var high = (uint)(crossOrRoleId >> 32);
        if (high == 0)
        {
            zoneId = 1u;
            baseAccountId = crossOrRoleId;
            roleAccountId = crossOrRoleId;
            return true;
        }
        if (high == 1) return false;
        var low = crossOrRoleId & 0xFFFF_FFFFUL;
        if (low == 0) return false;
        zoneId = high;
        baseAccountId = low;
        roleAccountId = crossOrRoleId;
        return true;
    }
}

public sealed record ZoneCatalogEntry(
    uint ZoneId,
    string Name,
    uint RegionId,
    string RegionName,
    string RegionPrefix,
    ulong OpensAtMs,
    bool Selectable,
    string RelativeSavePath);

public sealed record CrossParticipantSnapshot(
    uint ZoneId,
    ulong BaseAccountId,
    ulong CrossPlayerId,
    string ZoneName,
    string RoleName,
    uint Level,
    uint VipLevel,
    uint AvatarId,
    uint AvatarFrameId,
    uint Quality,
    uint Sex,
    uint ModelId,
    ulong CombatPower,
    uint TitleId);

public sealed record CrossFoundationActivation(
    string Version,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256,
    ZoneCatalogEntry[] Zones,
    string CrossStoreIdentity);

public sealed record CrossHomeZoneBinding(
    uint ZoneId,
    string PrimaryStoreIdentity,
    string CrossStoreIdentity,
    long ActivatedAtMs);

public sealed record DragonTreasureRankActivation(
    string Version,
    string SourceSha256,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256);

public sealed record CrossFieldFightClaimFact(
    byte[] RewardWire,
    ulong SoulCoins,
    ulong Diamonds);

public sealed record CrossHomeMirrorReceipt(
    string Version,
    string Feature,
    string CrossOperationKey,
    string CrossOperationSha256,
    uint HomeZoneId,
    ulong RoleAccountId,
    long CommittedAtMs,
    byte[] BeforeAccount,
    byte[] AfterAccount,
    int BeforeReceiptCount,
    string BeforeReceiptSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CrossFieldFightClaimFact? FieldFightClaim = null);

public sealed record CrossOperationRecord(
    string Key,
    string Feature,
    string RuleVersion,
    long CommittedAtMs,
    string PayloadSha256,
    byte[] Payload,
    string Signature,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] P3cOperationAudit? TourneyAudit = null);

public sealed record DragonTreasureFrozenRow(
    uint Rank,
    ulong CrossPlayerId,
    uint ZoneId,
    string ZoneName,
    string PlayerName,
    uint Level,
    uint AvatarId,
    uint AvatarFrameId,
    ulong CombatPower,
    ulong Score,
    long PointsReachedAtMs);

public sealed class DragonTreasureFrozenWindow
{
    public required string RuleVersion { get; set; }
    public required string SourceSha256 { get; set; }
    public required string WindowId { get; set; }
    public required ulong StartsAtMs { get; set; }
    public required ulong EndsAtMs { get; set; }
    public required ulong ClosesAtMs { get; set; }
    public required long FrozenAtMs { get; set; }
    public required DragonTreasureFrozenRow[] HighRows { get; set; }
    public required Dictionary<string, DragonTreasureFrozenRow[]> NormalRowsByZone { get; set; }
    public required string SnapshotSha256 { get; set; }
    public required string Signature { get; set; }

    public DragonTreasureFrozenRow[] GetNormalRows(uint zoneId) =>
        NormalRowsByZone.TryGetValue(zoneId.ToString(CultureInfo.InvariantCulture), out var rows) ? rows : [];
}

public sealed class CrossSaveData
{
    public required int SchemaVersion { get; set; }
    public required string RuleVersion { get; set; }
    public required string PrimaryStoreIdentity { get; set; }
    public required string CrossStoreIdentity { get; set; }
    public required long ActivatedAtMs { get; set; }
    public required long LastUpdatedAtMs { get; set; }
    public required ZoneCatalogEntry[] Zones { get; set; }
    public required Dictionary<string, CrossOperationRecord> Operations { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DragonTreasureRankActivation? DragonTreasureRank { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, DragonTreasureFrozenWindow>? DragonTreasureFrozenWindows { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossGroupDupState? GroupDup { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossGroupDupArchiveSegment[]? GroupDupArchive { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossSeaTrialTeamState? SeaTrialTeam { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossDragonLegendState? DragonLegend { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossFieldFightState? FieldFight { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long LastObservedAtMs { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public P3cFeatureActivation? PeakArenaActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public P3cFeatureActivation? CrossHegemonyActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public P3cFeatureActivation? ChampionNoticeActivation { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PeakArenaCrossState? PeakArena { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossHegemonyWorldState? CrossHegemony { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CrossChampionNoticeWorldState? ChampionNotices { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScopedPurchaseGlobalState? ScopedPurchaseLimits { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WeekTargetCrossState? WeekTarget { get; set; }

    public required string Signature { get; set; }

    // Signing reads the same frozen graph, but must not clear the committed signature.
    internal CrossSaveData UnsignedView()
    {
        var view = (CrossSaveData)MemberwiseClone();
        view.Signature = "";
        return view;
    }
}
