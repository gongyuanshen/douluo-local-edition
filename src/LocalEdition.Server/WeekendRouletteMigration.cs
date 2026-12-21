using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public static class WeekendRouletteMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Weekend roulette activation requires the exact save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.WeekendRouletteActivation is not null) return new(false, null);
        if (before.Operations.Values.Any(operation => operation.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Weekend roulette activation must follow the saved operation and role observations.");
        _ = WeekendRouletteCatalog.Shared;
        var audit = before.FormationReceiptAudit!;
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "weekend-roulette"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var activation = new PremiumRouletteActivation(PremiumRouletteService.WeekendVersion, WeekendRouletteCatalog.SourceSha256,
                expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.WeekendRouletteActivation = activation with { Signature = Convert.ToHexString(Sign(data, activation)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-weekend-roulette", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-weekend-roulette", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-weekend-roulette <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.WeekendRouletteActivation is not { } activation)
        {
            if (data.Operations.Values.Any(PremiumRouletteService.IsWeekendReceipt))
                throw new InvalidDataException("Weekend roulette receipts require explicit signed activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || activation.Version != PremiumRouletteService.WeekendVersion ||
            activation.SourceSha256 != WeekendRouletteCatalog.SourceSha256 || !Hex(activation.BeforeSaveSha256) || activation.AtMs <= 0 ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) ||
            !Hex(activation.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("Weekend roulette activation differs from its independently signed prior receipt prefix.");
        var last = new Dictionary<ulong, long>();
        var claimedDays = new HashSet<(ulong, uint)>();
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var record = data.Operations[entry.OperationKey];
            if (!PremiumRouletteService.IsWeekendReceipt(record)) continue;
            if (index < activation.BeforeAuditCount || record.CommittedAtMs < activation.AtMs || record.CommittedAtMs < last.GetValueOrDefault(entry.AccountId))
                throw new InvalidDataException("Weekend roulette receipt crosses its signed activation or role clock boundary.");
            if (!claimedDays.Add((entry.AccountId, record.WeekendRouletteDraw!.DayId)))
                throw new InvalidDataException("Weekend roulette contains more than one signed free draw for one role/day.");
            last[entry.AccountId] = record.CommittedAtMs;
        }
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, PremiumRouletteActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Weekend roulette activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));
}
