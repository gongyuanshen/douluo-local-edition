using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class WeekendDiamondRouletteMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path); var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Weekend diamond activation requires the exact current save SHA256 and positive clock.");
        var store = LocalStore.Open(path); var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.WeekendDiamondRouletteActivation is not null) return new(false, null);
        if (before.WeekendRouletteActivation is null)
            throw new InvalidDataException("Weekend diamond activation requires the independently activated original free weekend rule.");
        if (before.Operations.Values.Any(operation => operation.CommittedAtMs > at) || before.Accounts.Where(account => account.World is not null).Any(account =>
            account.ObservedWorldInteractionAtMs > (ulong)at || EnterWorldResponse.Parser.ParseFrom(account.World).Ready.ServerTimeMs > (ulong)at))
            throw new InvalidDataException("Weekend diamond activation predates a saved operation or world observation.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the weekend diamond activation SHA256.");
        _ = WeekendRouletteCatalog.Shared;
        var audit = before.FormationReceiptAudit!;
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "weekend-diamond-roulette"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.BindTemporaryVipClock(new MigrationClock(now));
        store.Commit(data =>
        {
            var activation = new PremiumRouletteActivation(PremiumRouletteService.WeekendDiamondVersion, PremiumRouletteService.WeekendDiamondSourceSha256,
                expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.WeekendDiamondRouletteActivation = activation with { Signature = Convert.ToHexString(Sign(data, activation)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-weekend-diamond-roulette", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-weekend-diamond-roulette", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-weekend-diamond-roulette <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.WeekendDiamondRouletteActivation is not { } activation)
        {
            if (data.Operations.Values.Any(PremiumRouletteService.IsWeekendDiamondReceipt))
                throw new InvalidDataException("Weekend diamond receipts require independent signed activation.");
            return;
        }
        if (data.WeekendRouletteActivation is null || data.FormationReceiptAudit is not { } audit ||
            activation.Version != PremiumRouletteService.WeekendDiamondVersion || activation.SourceSha256 != PremiumRouletteService.WeekendDiamondSourceSha256 ||
            !Hex(activation.BeforeSaveSha256) || activation.AtMs <= 0 || activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) ||
            !Hex(activation.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("Weekend diamond activation differs from its signed prior prefix or explicit local price contract.");
        var last = new Dictionary<ulong, long>();
        var claimed = new HashSet<(ulong, uint, uint)>();
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index]; var record = data.Operations[entry.OperationKey];
            if (!PremiumRouletteService.IsWeekendDiamondReceipt(record)) continue;
            PremiumRouletteService.ValidateWeekendDiamondOperation(record, entry.OperationKey, entry.Command);
            if (index < activation.BeforeAuditCount || record.CommittedAtMs < activation.AtMs || record.CommittedAtMs < last.GetValueOrDefault(entry.AccountId))
                throw new InvalidDataException("Weekend diamond receipt crosses its activation prefix or role clock boundary.");
            var fact = record.WeekendDiamondRouletteDraw!;
            if (!claimed.Add((entry.AccountId, fact.DayId, fact.TierId)))
                throw new InvalidDataException("Weekend diamond roulette contains repeated paid draws for one role/day/tier.");
            last[entry.AccountId] = record.CommittedAtMs;
        }
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, PremiumRouletteActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Weekend diamond activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));
    private sealed class MigrationClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
