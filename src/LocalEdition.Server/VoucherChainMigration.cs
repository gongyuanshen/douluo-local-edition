using System.Text.Json;

namespace LocalEdition.Server;

public sealed record VoucherChainActivation(string Version, string MonthCardSourceSha256,
    string InvestmentSourceSha256, string RecipeSourceSha256, string BeforeSaveSha256,
    long AtMs, int BeforeAuditCount, string BeforeAuditSha256);

public static class VoucherChainMigration
{
    public const string Version = "NM-local-vouchers-v1";

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Voucher activation requires the exact save SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var data = store.Read();
        _ = WorldPublicationPolicy.RequireActive(data);
        var audit = data.FormationReceiptAudit!;
        if (audit.NightMarket is null || audit.NightMarketBuffs is null)
            throw new InvalidDataException("Voucher extension requires the delivered food and Buff activations.");
        if (audit.NightMarketVouchers is not null) return new(false, null);
        if (data.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            data.Accounts.Any(row => row.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Voucher activation predates actual role or receipt observations.");
        var backup = SaveManagement.WriteExactBackup(original,
            Path.Combine(Path.GetDirectoryName(path)!, "backups", "night-market-vouchers"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var activation = new VoucherChainActivation(Version, MonthCardCatalog.SourceSha256,
            PrivilegeInvestmentCatalog.SourceSha256, NightMarketVoucherCatalog.SourceSha256,
            expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(next => { FormationReceiptPolicy.ActivateNightMarketVouchers(next, activation); return true; });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-night-market-vouchers", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-night-market-vouchers", var path, var sha] ||
            string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-night-market-vouchers <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    public static VoucherChainActivation RequireCurrent(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.NightMarketVouchers ??
            throw new CommandRejectedException(DLHH.Protocol.Boot.V1.ResultCode.ActivityUnavailable,
                "月卡及特权投资券权益尚未显式启用。");
        ValidateActivation(data, activation);
        return activation;
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.FormationReceiptAudit?.NightMarketVouchers is not { } activation)
        {
            if (data.Accounts.Any(row => row.MonthCard is not null || row.PrivilegeInvestment is not null) ||
                data.Operations.Values.Any(row => MonthCardService.IsReceipt(row) ||
                    PrivilegeInvestmentService.IsReceipt(row) || NightMarketVoucherService.IsReceipt(row)))
                throw new InvalidDataException("Voucher state requires an independent signed activation.");
            return;
        }
        ValidateActivation(data, activation);
        MonthCardService.ValidateState(data);
        PrivilegeInvestmentService.ValidateState(data);
        NightMarketVoucherService.ValidateState(data);
    }

    private static void ValidateActivation(SaveData data, VoucherChainActivation activation)
    {
        var audit = data.FormationReceiptAudit!;
        if (audit.NightMarket is null || audit.NightMarketBuffs is null || activation.Version != Version ||
            activation.MonthCardSourceSha256 != MonthCardCatalog.SourceSha256 ||
            activation.InvestmentSourceSha256 != PrivilegeInvestmentCatalog.SourceSha256 ||
            activation.RecipeSourceSha256 != NightMarketVoucherCatalog.SourceSha256 || activation.AtMs <= 0 ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Voucher activation changed a reviewed source, clock or signed original prefix.");
    }
}
