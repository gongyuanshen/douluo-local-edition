using System.Text.Json;

namespace LocalEdition.Server;

public sealed record NightMarketActivation(string Version, string SourceSha256, string BeforeSaveSha256,
    long AtMs, int BeforeAuditCount, string BeforeAuditSha256);

public static class NightMarketMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Night market activation requires the exact save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.RecoveryRulesVersion != ResourceRecovery.Version || before.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException("Night market requires the existing audited resource and recovery rules.");
        var audit = before.FormationReceiptAudit!;
        if (audit.NightMarket is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Night market activation must follow prior operations and role observations.");
        NightMarketService.RequireSource();
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "night-market"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var activation = new NightMarketActivation(NightMarketService.Version, NightMarketService.SourceSha256, expectedSha256,
            at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(data => { FormationReceiptPolicy.ActivateNightMarket(data, activation); return true; });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-night-market", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-night-market", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-night-market <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        if (audit?.NightMarket is not { } activation)
        {
            if (data.Operations.Values.Any(NightMarketService.IsReceipt))
                throw new InvalidDataException("Night market history requires explicit signed activation.");
            return;
        }
        if (data.FormationReceiptAuthority is null || activation.Version != NightMarketService.Version ||
            activation.SourceSha256 != NightMarketService.SourceSha256 || activation.AtMs <= 0 ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Night market activation differs from its source or prior signed receipt prefix.");
        NightMarketService.RequireSource();
        var last = new Dictionary<ulong, long>();
        var counts = new Dictionary<(ulong Owner, uint Day, uint Fair, uint Position), uint>();
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var operation = data.Operations[entry.OperationKey];
            if (operation.NightMarketTransaction is not { } fact) continue;
            if (index < activation.BeforeAuditCount || operation.CommittedAtMs < activation.AtMs ||
                operation.CommittedAtMs < last.GetValueOrDefault(entry.AccountId))
                throw new InvalidDataException($"Night market receipt {entry.OperationKey} crosses its activation or clock boundary.");
            NightMarketService.ValidateOperation(operation, entry.OperationKey, entry.Command);
            var response = DLHH.Protocol.Activity.V1.ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (response.ActionKind == DLHH.Protocol.Activity.V1.ActivityActionKind.NightMarketBuy)
            {
                var key = (entry.AccountId, fact.WindowId, response.TargetType, response.ActionId);
                if (fact.BoughtBefore != counts.GetValueOrDefault(key))
                    throw new InvalidDataException($"Night market receipt {entry.OperationKey} changed the real purchase prefix.");
                counts[key] = checked(fact.BoughtBefore + fact.Quantity);
            }
            last[entry.AccountId] = operation.CommittedAtMs;
        }
    }
}
