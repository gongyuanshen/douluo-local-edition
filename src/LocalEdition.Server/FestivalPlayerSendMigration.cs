using System.Text.Json;
using DLHH.Protocol.Boot.V1;

namespace LocalEdition.Server;

public sealed record FestivalPlayerSendMigrationResult(bool Activated, string BackupPath);

public static class FestivalPlayerSendMigration
{
    public static FestivalPlayerSendMigrationResult Apply(string savePath, string backupSourcePath, string expectedSha256, DateTimeOffset now)
    {
        var fullSavePath = Path.GetFullPath(savePath);
        var fullBackupSource = Path.GetFullPath(backupSourcePath);
        if (!File.Exists(fullBackupSource))
            throw new FileNotFoundException("Festival player-send activation requires an existing trusted backup file.", fullBackupSource);
        var backupSourceBytes = File.ReadAllBytes(fullBackupSource);
        if (!FormationReceiptPolicy.Hash(backupSourceBytes).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Trusted backup SHA256 does not match the supplied digest.");

        using var lease = LocalStore.AcquireWriterLease(fullSavePath);
        var original = File.ReadAllBytes(fullSavePath);
        if (!FormationReceiptPolicy.Hash(original).Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Save file bytes differ from the verified backup SHA256.");

        var store = LocalStore.Open(fullSavePath);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.FestivalSend is not null)
            throw new InvalidDataException("Festival player-send is already activated on this save.");

        var atMs = now.ToUnixTimeMilliseconds();
        if (atMs <= 0 || atMs < audit.ActivatedAtMs ||
            data.Operations.Values.Any(row => row.CommittedAtMs > atMs) ||
            data.Accounts.Where(a => a.World is not null).Any(a =>
                a.ObservedWorldInteractionAtMs > (ulong)atMs ||
                DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(a.World).Ready.ServerTimeMs > (ulong)atMs))
            throw new InvalidDataException("Festival player-send activation clock predates existing committed operations or world observations.");
        if (TemporaryVipService.HasDue(data, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the festival-send activation SHA256.");
        if (DressService.HasTimedDue(data, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the festival-send activation SHA256.");

        var backupDir = Path.Combine(Path.GetDirectoryName(fullSavePath)!, "backups", "festival-send");
        var retainedBackup = SaveManagement.WriteExactBackup(original, backupDir, now);
        store.CopyFormationAuthorityTo(retainedBackup);
        _ = LocalStore.Open(retainedBackup);
        var fixedClock = new ActivationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside festival-send activation.");
        });

        var activation = new FestivalSendActivation(
            FestivalPlayerSendCatalog.Version,
            FestivalPlayerSendCatalog.SourceSha256,
            FestivalNoticeCatalog.SourceSha256,
            expectedSha256.ToUpperInvariant(),
            retainedBackup,
            atMs,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));

        store.Commit(next =>
        {
            FormationReceiptPolicy.ActivateFestivalSend(next, activation);
            return true;
        });

        return new FestivalPlayerSendMigrationResult(true, retainedBackup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-festival-send", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-festival-send", var savePath, var backupPath, var sha] ||
            string.IsNullOrWhiteSpace(savePath) || string.IsNullOrWhiteSpace(backupPath) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-festival-send <save-path> <backup-path> <expected-sha256>.");
        var result = Apply(savePath, backupPath, sha, TimeProvider.System.GetUtcNow());
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            activated = result.Activated,
            ruleVersion = FestivalPlayerSendCatalog.Version,
            sourceSha256 = FestivalPlayerSendCatalog.SourceSha256,
            backupPath = result.BackupPath
        }));
        return true;
    }

    public static bool IsActivated(SaveData data) => data.FormationReceiptAudit?.FestivalSend is not null;

    public static FestivalSendActivation RequireActivated(SaveData data)
    {
        if (data.FormationReceiptAudit?.FestivalSend is not { } activation)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Festival player-send requires explicit --activate-festival-send activation.");
        ValidateActivation(data, activation);
        return activation;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.FormationReceiptAudit?.FestivalSend is not { } activation)
        {
            if (data.Operations.Values.Any(FestivalPlayerSendService.IsAnyReceipt))
                throw new InvalidDataException("Festival player-send receipts exist without signed domain activation.");
            return;
        }
        ValidateActivation(data, activation);
    }

    private static void ValidateActivation(SaveData data, FestivalSendActivation activation)
    {
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("Festival-send activation requires receipt audit.");
        if (activation.Version != FestivalPlayerSendCatalog.Version ||
            activation.SourceSha256 != FestivalPlayerSendCatalog.SourceSha256 ||
            activation.NoticeSourceSha256 != FestivalNoticeCatalog.SourceSha256 ||
            activation.BackupSha256 is not { Length: 64 } || !activation.BackupSha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(activation.BackupPath) || !Path.IsPathFullyQualified(activation.BackupPath) ||
            activation.ActivatedAtMs < audit.ActivatedAtMs ||
            activation.ReceiptCountAtActivation < 0 || activation.ReceiptCountAtActivation > audit.CurrentReceipts.Length ||
            activation.ReceiptRegistrySha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.ReceiptCountAtActivation]))
            throw new InvalidDataException("Festival-send activation metadata, source digest or prefix registry anchor is invalid.");

        for (var i = 0; i < activation.ReceiptCountAtActivation; i++)
        {
            var pre = data.Operations[audit.CurrentReceipts[i].OperationKey];
            if (FestivalPlayerSendService.IsAnyReceipt(pre))
                throw new InvalidDataException("Festival-send receipt precedes its own signed activation anchor.");
        }
    }

    private sealed class ActivationClock(DateTimeOffset fixedNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedNow;
    }
}
