using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record TianMaRacingAward(
    ulong AccountId,
    string BetKey,
    uint HorseId,
    uint BetAmount,
    int Rank,
    ulong ReturnedVouchers,
    ulong ReturnedDiamonds,
    string SettleEventKey);

public sealed record TianMaRacingSettlement(
    uint WindowId,
    long AtMs,
    uint[] Ranking,
    TianMaRacingAward[] Awards);

public sealed record TianMaRacingState(
    string Version,
    string SourceSha256,
    TianMaRacingSettlement[] Settlements,
    string Signature);

public sealed record TianMaRacingBetFact(
    string SourceSha256,
    uint WindowId,
    uint HorseId,
    uint Amount,
    ulong VoucherBalanceBefore,
    ulong VoucherBalanceAfter,
    byte[] Request,
    byte[] BeforeWorld,
    string AfterWorldSha256);

public sealed record TianMaRacingExtraFact(
    string SourceSha256,
    uint WindowId,
    string Action,
    int Sequence,
    uint HorseId,
    uint ItemId,
    string Content,
    byte[] Request,
    byte[] BeforeWorld,
    string AfterWorldSha256,
    int DrawBound,
    int Sample,
    int EventKey,
    int Squares);

public sealed record TianMaRacingSettleEventFact(
    string SourceSha256,
    uint WindowId,
    ulong AccountId,
    string BetKey,
    uint HorseId,
    uint BetAmount,
    int Rank,
    ulong ReturnedVouchers,
    ulong ReturnedDiamonds,
    ulong VoucherBalanceBefore,
    ulong VoucherBalanceAfter,
    byte[] BeforeWorld,
    string AfterWorldSha256);

internal static class TianMaRacingStatePolicy
{
    internal static TianMaRacingState CreateEmpty(SaveData data) =>
        Seal(data, new(TianMaRacingRules.StateVersion, TianMaRacingCatalog.Shared.SourceSha256, [], ""));

    internal static TianMaRacingState Seal(SaveData data, TianMaRacingState state) =>
        state with { Signature = Convert.ToHexString(Sign(data, state)) };

    internal static byte[] Authority(SaveData data) =>
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("TianMa racing requires the independent paired authority.")).SigningKey;

    internal static void Validate(SaveData data)
    {
        if (data.TianMaRacing is not { } state)
        {
            if (data.Operations.Values.Any(TianMaRacingService.IsReceipt))
                throw new InvalidDataException("TianMa racing receipts require signed TianMaRacing state.");
            return;
        }
        var catalog = TianMaRacingCatalog.Shared;
        if (data.FormationReceiptAudit is null || state.Version != TianMaRacingRules.StateVersion ||
            state.SourceSha256 != catalog.SourceSha256 || state.Settlements is null || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("TianMa racing state signature or version differs from its paired ledger.");
    }

    private static byte[] Sign(SaveData data, TianMaRacingState state) =>
        HMACSHA256.HashData(Authority(data), JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
