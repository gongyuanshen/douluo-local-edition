using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class GuildAutoDissolveMigration
{
    public const string Version = "GD-autodissolve-local-v1";

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (!FormationReceiptPolicy.Hash(original).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase) || at <= 0)
            throw new InvalidDataException("Guild auto-dissolve activation requires the exact current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.Guilds is not { Version: GuildService.Version } guilds)
            throw new InvalidDataException("Guild auto-dissolve activation requires an already-activated guild organization domain.");
        GuildService.ValidateState(before);

        var audit = before.FormationReceiptAudit!;
        if (audit.GuildAutoDissolve is not null)
        {
            ValidateState(before);
            return new(false, null);
        }
        if (guilds.AutoDissolveReceipts is { Count: > 0 })
            throw new InvalidDataException("Guild auto-dissolve receipts already exist before explicit domain activation.");
        if (at < audit.ActivatedAtMs || at < guilds.ObservedAtMs ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Where(account => account.World is not null).Any(account =>
                account.ObservedWorldInteractionAtMs > (ulong)at ||
                EnterWorldResponse.Parser.ParseFrom(account.World).Ready.ServerTimeMs > (ulong)at))
            throw new InvalidDataException("Guild auto-dissolve activation clock must follow prior operations, guild transitions and role observations.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the guild auto-dissolve activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the guild auto-dissolve activation SHA256.");

        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "guild-autodissolve"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var fixedClock = new FixedMigrationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside guild auto-dissolve activation.");
        });

        var activation = new GuildAutoDissolveActivation(
            Version,
            expectedSha256.ToUpperInvariant(),
            at,
            guilds.NextSequence,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));

        store.Commit(data =>
        {
            FormationReceiptPolicy.ActivateGuildAutoDissolve(data, activation);
            GuildService.ValidateState(data);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-guild-autodissolve", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-guild-autodissolve", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-guild-autodissolve <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        if (audit?.GuildAutoDissolve is not { } activation)
        {
            if (data.Guilds?.AutoDissolveReceipts is { Count: > 0 })
                throw new InvalidDataException("Guild auto-dissolve receipts require explicit signed GD-autodissolve-local-v1 activation.");
            return;
        }
        if (data.FormationReceiptAuthority is null ||
            data.Guilds is not { Version: GuildService.Version } guilds ||
            activation.Version != Version ||
            activation.AtMs <= 0 ||
            activation.AtMs < audit.ActivatedAtMs ||
            activation.AtMs < guilds.ActivatedAtMs ||
            activation.BeforeSaveSha256 is not { Length: 64 } ||
            !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeSaveSha256 != activation.BeforeSaveSha256.ToUpperInvariant() ||
            activation.GuildSequenceFloor == 0 ||
            activation.GuildSequenceFloor > guilds.NextSequence ||
            activation.BeforeAuditCount < 0 ||
            activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Guild auto-dissolve activation differs from its signed authority, organization floor or prior receipt prefix.");

        foreach (var receipt in data.Operations.Values.Where(GuildService.IsReceipt).Select(op => op.GuildReceipt!))
        {
            if (receipt.Sequence < activation.GuildSequenceFloor && receipt.AtMs > activation.AtMs)
                throw new InvalidDataException("Pre-activation guild organization receipt postdates GD-autodissolve-local-v1 activation.");
            if (receipt.Sequence >= activation.GuildSequenceFloor && receipt.AtMs < activation.AtMs)
                throw new InvalidDataException("Post-activation guild organization receipt predates GD-autodissolve-local-v1 activation.");
        }
    }
}
