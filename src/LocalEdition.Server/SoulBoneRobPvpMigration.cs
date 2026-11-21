using System.Text.Json;

namespace LocalEdition.Server;

public sealed record SoulBoneRobPvpActivation(
    string Version,
    string ContractSha256,
    string SourceSha256,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256);

public static class SoulBoneRobPvpMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Soul-bone PvP activation requires the exact save SHA256 and a positive clock.");
        var store = LocalStore.Open(path);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        SoulBoneRobService.RequireCurrent(before);
        if (before.RecoveryRulesVersion != ResourceRecovery.Version || before.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException("Soul-bone PvP activation requires the existing source-audited resource and recovery rules.");
        var audit = before.FormationReceiptAudit!;
        if (audit.SoulBonePvp is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Where(account => account.World is not null).Any(account =>
                account.ObservedWorldInteractionAtMs > (ulong)at ||
                DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World).Ready.ServerTimeMs > (ulong)at))
            throw new InvalidDataException("Soul-bone PvP activation must follow prior operations and role observations.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the soul-bone PvP activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the soul-bone PvP activation SHA256.");

        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "soul-bone-pvp"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var fixedClock = new FixedMigrationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside soul-bone PvP activation.");
        });

        var activation = new SoulBoneRobPvpActivation(
            SoulBoneRobWireSchema.Version,
            SoulBoneRobWireSchema.ContractSha256,
            SoulBoneRobCatalog.ManifestSha256,
            expectedSha256,
            at,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));

        store.Commit(data =>
        {
            FormationReceiptPolicy.ActivateSoulBonePvp(data, activation);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-soul-bone-pvp", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-soul-bone-pvp", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-soul-bone-pvp <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        var saved = data.SoulBoneRob?.PvpActivation;
        if (audit?.SoulBonePvp != saved)
            throw new InvalidDataException("Soul-bone PvP activation in SoulBoneRob state disagrees with FormationReceiptAudit.");
        if (saved is not { } activation)
        {
            if (data.Operations.Values.Any(SoulBoneRobService.IsPvpReceipt) ||
                data.Accounts.Any(a => a.SoulBoneRob?.CandidatePlayerAccountIds is not null))
                throw new InvalidDataException("Soul-bone PvP receipts or real-player candidates require explicit signed F09 activation.");
            return;
        }
        if (data.FormationReceiptAuthority is null || data.SoulBoneRob is null ||
            activation.Version != SoulBoneRobWireSchema.Version ||
            activation.ContractSha256 != SoulBoneRobWireSchema.ContractSha256 ||
            activation.SourceSha256 != SoulBoneRobCatalog.ManifestSha256 ||
            activation.AtMs <= 0 ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit!.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Soul-bone PvP activation differs from its signed contract, source or prior receipt prefix.");

        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var record = data.Operations[entry.OperationKey];
            if (index < activation.BeforeAuditCount)
            {
                if (SoulBoneRobService.IsPvpReceipt(record))
                    throw new InvalidDataException($"Pre-activation receipt {entry.OperationKey} cannot use F09 PvP format.");
                continue;
            }
            if (SoulBoneRobService.IsPvpReceipt(record) && record.CommittedAtMs < activation.AtMs)
                throw new InvalidDataException($"Soul-bone PvP receipt {entry.OperationKey} predates signed F09 activation.");
        }
    }

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
