#nullable enable
using System;
using System.Globalization;
using System.IO;
using DLHH.Protocol.Arena.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions;

public enum PeakMatchPlayerState
{
    Unplayed = 0,
    Won = 1,
    Lost = 2
}

public static class PeakArenaWire
{
    // Registry (#19): PeakArenaState extension fields allocated to events lane (50140-50149).
    public const int RegistrationRankLimitField = 50141;
    public const int ScopeZoneCountField = 50142;

    public const int SilentRefreshThrottleSeconds = 10;
    public const int DefaultLegacyRegistrationRankLimit = 10;
    public const int LastWinnerUiId = 10807;
    public const float ChampionModelScale = 0.42f;

    public const string MissingOpponentTip = "对阵数据未就绪，请稍后再试";
    public const string UnrevealedReplayTip = "该场结果尚未产生，暂不能观看";

    public static string[] GetLastWinnerBackNodes() =>
        new[] { "Panel_root", "Image_click_continue" };

    public static bool IsCheerMatchState(string? state) =>
        string.Equals(state, "cheer", StringComparison.Ordinal) ||
        string.Equals(state, "cheering", StringComparison.Ordinal);

    public static void AttachRegistrationMeta(PeakArenaState state, uint registrationRankLimit, uint scopeZoneCount)
    {
        if (state is null) throw new ArgumentNullException(nameof(state));
        using var buffer = new MemoryStream();
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            output.WriteTag(RegistrationRankLimitField, WireFormat.WireType.Varint);
            output.WriteUInt32(registrationRankLimit);
            output.WriteTag(ScopeZoneCountField, WireFormat.WireType.Varint);
            output.WriteUInt32(scopeZoneCount);
            output.Flush();
        }
        state.MergeFrom(buffer.ToArray());
    }

    public static bool TryReadRegistrationMeta(PeakArenaState? state, out uint registrationRankLimit, out uint scopeZoneCount)
    {
        registrationRankLimit = 0;
        scopeZoneCount = 0;
        if (state is null) return false;
        return TryReadRegistrationMeta(state.ToByteArray(), out registrationRankLimit, out scopeZoneCount);
    }

    public static bool TryReadRegistrationMeta(byte[]? wire, out uint registrationRankLimit, out uint scopeZoneCount)
    {
        registrationRankLimit = 0;
        scopeZoneCount = 0;
        if (wire is null || wire.Length == 0) return false;

        bool hasLimit = false;
        bool hasZones = false;
        using var input = new CodedInputStream(wire);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            int field = WireFormat.GetTagFieldNumber(tag);
            if (field == RegistrationRankLimitField)
            {
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.Varint)
                {
                    registrationRankLimit = 0;
                    scopeZoneCount = 0;
                    return false;
                }
                registrationRankLimit = input.ReadUInt32();
                hasLimit = true;
            }
            else if (field == ScopeZoneCountField)
            {
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.Varint)
                {
                    registrationRankLimit = 0;
                    scopeZoneCount = 0;
                    return false;
                }
                scopeZoneCount = input.ReadUInt32();
                hasZones = true;
            }
            else
            {
                input.SkipLastField();
            }
        }
        return hasLimit || hasZones;
    }

    public static string FormatRegistrationTip(int registrationRankLimit) =>
        registrationRankLimit > 0
            ? "本服斗魂场前" + registrationRankLimit.ToString(CultureInfo.InvariantCulture) + "名可确认报名"
            : "本服本届暂无报名名额";

    public static bool CanRegister(int phase, bool registered, int playerRank, int registrationRankLimit) =>
        phase == 2 && !registered && playerRank > 0 && registrationRankLimit > 0 && playerRank <= registrationRankLimit;

    public static bool IsLiveRefreshPhase(int phase) =>
        phase is 3 or 5 or 7 or 9 or 11 or 13 or 17;

    public static bool ShouldSilentRefresh(int phase, long nowSeconds, long lastRefreshSeconds)
    {
        if (!IsLiveRefreshPhase(phase)) return false;
        if (lastRefreshSeconds <= 0) return true;
        return nowSeconds - lastRefreshSeconds >= SilentRefreshThrottleSeconds;
    }

    public static bool IsValidPlayerId(string? playerId) =>
        !string.IsNullOrWhiteSpace(playerId) &&
        ulong.TryParse(playerId.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
        parsed > 0UL;

    public static bool HasValidMatchOpponents(string? matchId, string? playerOneId, string? playerTwoId) =>
        !string.IsNullOrWhiteSpace(matchId) &&
        IsValidPlayerId(playerOneId) &&
        IsValidPlayerId(playerTwoId);

    public static bool CanWatchReplay(string? matchId, string? playerOneId, string? playerTwoId, string? winnerId) =>
        HasValidMatchOpponents(matchId, playerOneId, playerTwoId) &&
        IsValidPlayerId(winnerId);

    public static PeakMatchPlayerState ResolvePlayerMatchState(
        string? playerId,
        string? playerOneId,
        string? playerTwoId,
        string? winnerId)
    {
        if (string.IsNullOrWhiteSpace(playerId) || string.IsNullOrWhiteSpace(winnerId))
            return PeakMatchPlayerState.Unplayed;

        bool isP1 = !string.IsNullOrWhiteSpace(playerOneId) && string.Equals(playerId, playerOneId, StringComparison.Ordinal);
        bool isP2 = !string.IsNullOrWhiteSpace(playerTwoId) && string.Equals(playerId, playerTwoId, StringComparison.Ordinal);
        if (!isP1 && !isP2)
            return PeakMatchPlayerState.Unplayed;

        bool p1Won = !string.IsNullOrWhiteSpace(playerOneId) && string.Equals(winnerId, playerOneId, StringComparison.Ordinal);
        bool p2Won = !string.IsNullOrWhiteSpace(playerTwoId) && string.Equals(winnerId, playerTwoId, StringComparison.Ordinal);
        if (!p1Won && !p2Won)
            return PeakMatchPlayerState.Unplayed;

        if ((isP1 && p1Won) || (isP2 && p2Won))
            return PeakMatchPlayerState.Won;

        return PeakMatchPlayerState.Lost;
    }
}
