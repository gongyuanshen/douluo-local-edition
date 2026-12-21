using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record HorseRacingState(string Version, string SourceSha256, string BeforeSaveSha256,
    long ActivatedAtMs, int PriorCount, string PriorSha256, HorseRacingSettlement[] Settlements, string Signature);

public sealed record HorseRacingBet(uint WindowId, uint HorseId, uint Amount, byte[] BeforeWorld, string AfterWorldSha256);
public sealed record HorseRacingAward(ulong AccountId, string BetKey, ulong MailId, byte[] Mail);
public sealed record HorseRacingSettlement(uint WindowId, long AtMs, HorseRacingAward[] Awards);

public static class HorseRacingMigration
{
    public const string SourceSha256 = "DC77E7436101424EA8F44376815E2B4DF37C2CA4F59E9DDD5B047F8CD7A25B37";

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Horse racing activation requires the exact current pair and timestamp.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.HorseRacing is not null) return new(false, null);
        var at = now.ToUnixTimeMilliseconds();
        if (before.ResourceRulesVersion != BanxiaResourceCatalog.Version ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Horse racing activation requires current resources and a current clock.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "horse-racing"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var rows = data.FormationReceiptAudit!.CurrentReceipts;
            data.HorseRacing = Seal(data, new(HorseRacingRules.Version, SourceSha256, expectedSha256, at,
                rows.Length, FormationReceiptPolicy.RegistryHash(rows), [], ""));
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-horse-racing", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-horse-racing", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-horse-racing <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static HorseRacingState Seal(SaveData data, HorseRacingState state) => state with { Signature = Convert.ToHexString(Sign(data, state)) };

    internal static void Validate(SaveData data)
    {
        if (data.HorseRacing is not { } state)
        {
            if (data.Operations.Values.Any(HorseRacingService.IsReceipt))
                throw new InvalidDataException("Horse racing receipts require signed activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || state.Version != HorseRacingRules.Version || state.SourceSha256 != SourceSha256 ||
            !Hex(state.BeforeSaveSha256) || state.ActivatedAtMs <= 0 || state.PriorCount < 0 || state.PriorCount > audit.CurrentReceipts.Length ||
            state.PriorSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.PriorCount]) || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Horse racing activation or settlement signature differs from its original paired ledger.");
    }

    internal static byte[] Authority(SaveData data) => (data.FormationReceiptAuthority ??
        throw new InvalidDataException("Horse racing requires the independent paired authority.")).SigningKey;

    private static byte[] Sign(SaveData data, HorseRacingState state) => HMACSHA256.HashData(Authority(data),
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
