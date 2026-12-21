using System.Text.Json;

namespace LocalEdition.Server;

public static class ZeroPurchaseMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Zero-purchase activation requires exact current SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var data = store.Read();
        _ = WorldPublicationPolicy.RequireActive(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.OpeningFund is null) throw new InvalidDataException("Zero-purchase requires delivered opening-fund activation.");
        if (audit.ZeroPurchase is not null) return new(false, null);
        if (at < audit.OpeningFund.AtMs || data.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            data.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Zero-purchase activation predates actual source observations.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "zero-purchase"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var activation = new ZeroPurchaseActivation(ZeroPurchaseCatalog.Version, ZeroPurchaseCatalog.SourceSha256, expectedSha256,
            at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
            data.Accounts.Where(row => row.World is not null).Select(row => row.AccountId).Order().ToArray());
        store.Commit(next =>
        {
            FormationReceiptPolicy.ActivateZeroPurchase(next, activation);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-zero-purchase", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-zero-purchase", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-zero-purchase <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    public static ZeroPurchaseActivation RequireCurrent(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.ZeroPurchase ?? throw new CommandRejectedException(
            DLHH.Protocol.Boot.V1.ResultCode.ActivityUnavailable, "零元购尚未显式启用。");
        ValidateActivation(data, activation);
        return activation;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.FormationReceiptAudit?.ZeroPurchase is not { } activation)
        {
            if (data.Accounts.Any(row => row.ZeroPurchase is not null) || data.Operations.Values.Any(ZeroPurchaseService.IsReceipt))
                throw new InvalidDataException("Zero-purchase state/receipt exists without independent explicit activation.");
            return;
        }
        ValidateActivation(data, activation);
        ZeroPurchaseService.ValidateState(data);
    }

    private static void ValidateActivation(SaveData data, ZeroPurchaseActivation activation)
    {
        _ = ZeroPurchaseCatalog.Shared;
        var audit = data.FormationReceiptAudit!;
        if (audit.OpeningFund is null || activation.Version != ZeroPurchaseCatalog.Version || activation.SourceSha256 != ZeroPurchaseCatalog.SourceSha256 ||
            activation.AtMs < audit.OpeningFund.AtMs || activation.AtMs <= 0 || activation.BeforeSaveSha256 is not { Length: 64 } ||
            !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) || activation.BeforeReceiptCount < 0 ||
            activation.BeforeReceiptCount > audit.CurrentReceipts.Length || activation.ExistingRoleIds is null ||
            !activation.ExistingRoleIds.SequenceEqual(activation.ExistingRoleIds.Distinct().Order()) ||
            activation.ExistingRoleIds.Any(id => !data.Accounts.Any(row => row.AccountId == id && row.World is not null)) ||
            activation.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeReceiptCount]))
            throw new InvalidDataException("Zero-purchase activation lost its pinned source, real old-role set, clock or exact signed prefix.");
    }
}
