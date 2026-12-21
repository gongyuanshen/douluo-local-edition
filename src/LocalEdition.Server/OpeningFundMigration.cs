using System.Text.Json;

namespace LocalEdition.Server;

public static class OpeningFundMigration
{
    public const string Version = OpeningFundCatalog.Version;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Opening-fund activation requires the exact save SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var data = store.Read();
        _ = WorldPublicationPolicy.RequireActive(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.NightMarketVouchers is null)
            throw new InvalidDataException("Opening-fund activation requires the delivered voucher activation.");
        if (audit.OpeningFund is not null) return new(false, null);
        if (at < audit.NightMarketVouchers.AtMs ||
            data.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            data.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Opening-fund activation predates actual activation, role or receipt observations.");
        var backup = SaveManagement.WriteExactBackup(original,
            Path.Combine(Path.GetDirectoryName(path)!, "backups", "opening-fund"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var activation = new OpeningFundActivation(Version, OpeningFundCatalog.SourceSha256,
            expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(next => { FormationReceiptPolicy.ActivateOpeningFund(next, activation); return true; });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-opening-fund", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-opening-fund", var path, var sha] ||
            string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-opening-fund <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    public static OpeningFundActivation RequireCurrent(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.OpeningFund ??
            throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.ActivityUnavailable,
                "开服基金尚未显式启用。");
        ValidateActivation(data, activation);
        return activation;
    }

    internal static void ValidateState(SaveData data)
    {
        foreach (var (key, record) in data.Operations)
            if ((key.Split('/') is [_, var command, _] && uint.TryParse(command, out var id) &&
                id is 245 or 246 or 247) != OpeningFundService.IsReceipt(record))
                throw new InvalidDataException("Opening-fund mutation and its protected245-247 receipt disagree.");
        if (data.FormationReceiptAudit?.OpeningFund is not { } activation)
        {
            if (data.Accounts.Any(row => row.OpeningFund is not null) ||
                data.Operations.Values.Any(OpeningFundService.IsReceipt))
                throw new InvalidDataException("Opening-fund state requires an independent signed activation.");
            return;
        }
        ValidateActivation(data, activation);
        OpeningFundService.ValidateState(data);
    }

    private static void ValidateActivation(SaveData data, OpeningFundActivation activation)
    {
        _ = OpeningFundCatalog.Shared;
        var audit = data.FormationReceiptAudit!;
        if (audit.NightMarketVouchers is null || activation.Version != Version ||
            activation.SourceSha256 != OpeningFundCatalog.SourceSha256 || activation.AtMs <= 0 ||
            activation.AtMs < audit.NightMarketVouchers.AtMs ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Opening-fund activation changed its source, clock or signed original prefix.");
    }
}
