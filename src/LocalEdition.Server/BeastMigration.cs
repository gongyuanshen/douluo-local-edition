using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record BeastActivationAudit(string RuleVersion, string SourceSha256, long ActivatedAtMs,
    string CanonicalBeforeSha256, ulong[] ActivatedAccountIds, uint InitialAttempts);

public static class BeastMigration
{
    public static void ValidateMetadata(SaveData data)
    {
        var audit = data.BeastActivation;
        if (audit is null) return; // New saves are activated at creation without a legacy migration.
        if (data.Beasts is null || audit.RuleVersion != BeastCatalog.Version || audit.SourceSha256 != BeastCatalog.ManifestSha256 ||
            audit.ActivatedAtMs < 0 || audit.InitialAttempts != 10 || audit.CanonicalBeforeSha256 is not { Length: 64 } ||
            !audit.CanonicalBeforeSha256.All(char.IsAsciiHexDigit) || audit.ActivatedAccountIds is null ||
            audit.ActivatedAccountIds.Distinct().Count() != audit.ActivatedAccountIds.Length ||
            audit.ActivatedAccountIds.Any(id => !data.Accounts.Any(account => account.AccountId == id && account.World is not null)))
            throw new InvalidDataException("Beast activation audit has invalid source, initial-attempt contract or historical account identities.");
    }

    public static void RequireCurrent(SaveData data)
    {
        if (data.Beasts is null)
            throw new InvalidDataException("This save has no beast activation. Run --migrate-beast-invasion <explicit-save-path>; existing roles will receive the approved initial10 attempts without retroactive credit.");
        if (data.Beasts.RuleVersion != BeastCatalog.Version || data.Beasts.SourceSha256 != BeastCatalog.ManifestSha256)
            throw new InvalidDataException("Beast activation has an unknown or incomplete source policy.");
        foreach (var account in data.Accounts.Where(value => value.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            if (account.BeastDay is null || world.Wallet.Baseline.Currencies.Count(value => value.CurrencyId == 9) != 1)
                throw new InvalidDataException($"Account {account.AccountId} has an incomplete beast activation; no currency or daily state was synthesized.");
        }
    }

    public static IReadOnlyList<ulong> Apply(LocalStore store, TimeProvider clock)
    {
        var snapshot = store.Read();
        if (snapshot.Beasts is not null) { RequireCurrent(snapshot); return Array.Empty<ulong>(); }
        MigrationStoreLoader.BindTemporaryVipClock(store, clock);
        var beforeHash = Convert.ToHexString(SHA256.HashData(store.ExportSnapshot()));
        return store.Commit(data =>
        {
            var now = clock.GetUtcNow();
            if (data.BeastActivation is not null || data.Accounts.Any(account => account.BeastDay is not null ||
                account.World is not null && EnterWorldResponse.Parser.ParseFrom(account.World).Wallet.Baseline.Currencies.Any(value => value.CurrencyId == 9)))
                throw new InvalidDataException("Legacy beast migration found partial activation; historical balances will not be guessed.");
            data.Beasts = BeastService.NewWorld();
            var accounts = new List<ulong>();
            foreach (var account in data.Accounts.Where(value => value.World is not null))
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                ResourceRecovery.Settle(world, now);
                world.Wallet.Baseline.Currencies.Add(new CurrencyBalance { CurrencyId = 9, Balance = 10 });
                account.BeastDay = BeastService.NewDay(now);
                account.World = world.ToByteArray();
                accounts.Add(account.AccountId);
            }
            data.BeastActivation = new(BeastCatalog.Version, BeastCatalog.ManifestSha256, now.ToUnixTimeMilliseconds(), beforeHash, accounts.ToArray(), 10);
            return (IReadOnlyList<ulong>)accounts;
        });
    }

    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-beast-invasion", StringComparer.Ordinal)) return false;
        if (args.Length != 2 || args[0] != "--migrate-beast-invasion" || string.IsNullOrWhiteSpace(args[1]))
            throw new ArgumentException("Beast migration requires exactly --migrate-beast-invasion <explicit-save-path>.");
        _ = new BeastCatalog(catalogRoot);
        var path = Path.GetFullPath(args[1]);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = MigrationStoreLoader.OpenForMigration(path);
        ResourceMigration.RequireCurrent(store.Read());
        DailyTaskMigration.RequireCurrent(store.Read());
        if (store.Read().Beasts is not null)
        {
            RequireCurrent(store.Read());
            Console.WriteLine($"Beast rules already use {BeastCatalog.Version}; no migration applied: {path}");
            return true;
        }
        var backups = Path.Combine(Path.GetDirectoryName(path)!, "backups");
        var backup = new SaveManagement(store, backups, TimeProvider.System).CreateBackup();
        var accounts = Apply(store, TimeProvider.System);
        Console.WriteLine(JsonSerializer.Serialize(new { save = path, backup = Path.Combine(backups, backup.BackupId),
            ruleVersion = BeastCatalog.Version, activatedAccountIds = accounts, initialAttempts = 10,
            contract = "Preserve existing accounts, resources, cultivation and operation receipts; explicitly activate beast state and currency9 without historical recovery credit." }));
        return true;
    }
}
