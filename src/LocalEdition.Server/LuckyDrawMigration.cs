using System.Text.Json;
using DLHH.Protocol.Boot.V1;

namespace LocalEdition.Server;

public sealed record LuckyDrawMigrationResult(bool Activated, string BackupPath, uint? ActiveWindowId);

public static class LuckyDrawMigration
{
    public static LuckyDrawMigrationResult Apply(string savePath, string backupSourcePath, string expectedSha256, DateTimeOffset now)
    {
        var fullSavePath = Path.GetFullPath(savePath);
        var fullBackupSource = Path.GetFullPath(backupSourcePath);
        if (!File.Exists(fullBackupSource))
            throw new FileNotFoundException("LuckyDraw activation requires an existing trusted backup file.", fullBackupSource);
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
        if (audit.LuckyDraw is not null)
            throw new InvalidDataException("LuckyDraw is already activated on this save.");

        var atMs = now.ToUnixTimeMilliseconds();
        if (atMs <= 0 || atMs < audit.ActivatedAtMs ||
            data.Operations.Values.Any(row => row.CommittedAtMs > atMs) ||
            data.Accounts.Where(a => a.World is not null).Any(a =>
                a.ObservedWorldInteractionAtMs > (ulong)atMs ||
                DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(a.World).Ready.ServerTimeMs > (ulong)atMs))
            throw new InvalidDataException("LuckyDraw activation clock predates existing committed operations or world observations.");
        if (TemporaryVipService.HasDue(data, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the LuckyDraw activation SHA256.");
        if (DressService.HasTimedDue(data, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the LuckyDraw activation SHA256.");

        var backupDir = Path.Combine(Path.GetDirectoryName(fullSavePath)!, "backups", "lucky-draw");
        var retainedBackup = SaveManagement.WriteExactBackup(original, backupDir, now);
        store.CopyFormationAuthorityTo(retainedBackup);
        _ = LocalStore.Open(retainedBackup);
        var fixedClock = new ActivationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside LuckyDraw activation.");
        });

        var activation = new LuckyDrawActivation(
            LuckyDrawCatalog.Version,
            LuckyDrawCatalog.SourceSha256,
            expectedSha256.ToUpperInvariant(),
            retainedBackup,
            atMs,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));

        store.Commit(next =>
        {
            FormationReceiptPolicy.ActivateLuckyDraw(next, activation);
            return true;
        });

        var eval = LuckyDrawCatalog.Shared.EvaluateWindow(now);
        return new LuckyDrawMigrationResult(true, retainedBackup, eval.IsOpen ? eval.WindowId : null);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-lucky-draw", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-lucky-draw", var savePath, var backupPath, var sha] ||
            string.IsNullOrWhiteSpace(savePath) || string.IsNullOrWhiteSpace(backupPath) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-lucky-draw <save-path> <backup-path> <expected-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(savePath, backupPath, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    public static bool IsActivated(SaveData data) => data.FormationReceiptAudit?.LuckyDraw is not null;

    public static LuckyDrawActivation RequireActivated(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.LuckyDraw
            ?? throw new CommandRejectedException(ResultCode.ActivityUnavailable, "至尊抽奖尚未在当前存档显式激活。");
        ValidateActivation(data, activation);
        return activation;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.FormationReceiptAudit?.LuckyDraw is not { } activation)
        {
            if (data.Operations.Values.Any(row =>
                    LuckyDrawService.IsReceipt(row) ||
                    (LuckyDrawService.IsBoxUseReceipt(row) && row.LuckyDrawBoxUseReceipt?.HomePublicationRetired != true) ||
                    row.LuckyDrawStageDrop is not null ||
                    (row.PrivilegeSweepAudit?.Runs.Any(r => r.LuckyDrawDrop is not null) ?? false)))
                throw new InvalidDataException("LuckyDraw receipt or stage-drop audit exists without explicit domain activation.");
            LuckyDrawService.ValidateState(data);
            return;
        }
        ValidateActivation(data, activation);
        LuckyDrawService.ValidateState(data);
    }

    internal static void ValidateActivation(SaveData data, LuckyDrawActivation activation)
    {
        _ = LuckyDrawCatalog.Shared;
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("LuckyDraw activation requires signed formation audit.");
        if (activation.Version != LuckyDrawCatalog.Version ||
            activation.SourceSha256 != LuckyDrawCatalog.SourceSha256 ||
            activation.AtMs <= 0 ||
            activation.AtMs < audit.ActivatedAtMs ||
            activation.BeforeSaveSha256 is not { Length: 64 } ||
            !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            string.IsNullOrWhiteSpace(activation.BackupPath) ||
            !Path.IsPathFullyQualified(activation.BackupPath) ||
            activation.BeforeReceiptCount < 0 ||
            activation.BeforeReceiptCount > audit.CurrentReceipts.Length ||
            activation.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeReceiptCount]))
            throw new InvalidDataException("LuckyDraw activation lost its pinned source, backup provenance, clock or signed receipt prefix.");
    }

    private sealed class ActivationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
