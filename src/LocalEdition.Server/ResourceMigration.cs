using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ResourceMigrationRole(ulong AccountId, uint PreviousLevel, ulong PreviousExperience,
    uint Level, ulong Experience, ulong StaminaGranted, ulong EnergyGranted);
public sealed record ResourceMigrationAudit(string FromVersion, string ToVersion, string SourceSha256,
    string OldExperienceSha256, string BeforeSnapshotSha256, long MigratedAtMs, IReadOnlyList<ResourceMigrationRole> Roles);
public sealed record RecoveryActivationRole(ulong AccountId, ulong PreviousStaminaBalance, ulong PreviousEnergyBalance,
    ulong StaminaBalance, ulong EnergyBalance, ulong PreviousStaminaAnchorMs, ulong PreviousEnergyAnchorMs,
    ulong StaminaAnchorMs, ulong EnergyAnchorMs);
public sealed record RecoveryActivationAudit(string RuleVersion, string BeforeSnapshotSha256,
    long ActivatedAtMs, IReadOnlyList<RecoveryActivationRole> Roles);
public sealed record ResourceMigrationResult(bool Applied, ResourceMigrationAudit? Audit, RecoveryActivationAudit? RecoveryActivation);

public static class ResourceMigration
{
    public const string LegacyVersion = "huanghun-resources-legacy";
    public const string LegacyExperienceHash = "ca7b8d6778385e5a3479b0a0cb27cf6740de3db094dfe7542f795ce0d0a757f8";

    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-resources", StringComparer.Ordinal)) return false;
        if (args.Length != 2 || args[0] != "--migrate-resources" || string.IsNullOrWhiteSpace(args[1]))
            throw new ArgumentException("Resource migration requires exactly --migrate-resources <explicit-save-path>.");
        var target = Path.GetFullPath(args[1]);
        using var lease = LocalStore.AcquireWriterLease(target);
        var store = MigrationStoreLoader.OpenForMigration(target);
        var current = store.Read();
        if (current.ResourceRulesVersion == BanxiaResourceCatalog.Version && current.RecoveryRulesVersion == ResourceRecovery.Version)
        {
            RequireCurrent(current);
            Console.WriteLine($"Save already uses {BanxiaResourceCatalog.Version} and {ResourceRecovery.Version}; no migration applied: {target}");
            return true;
        }
        var catalog = new DungeonCatalog(catalogRoot);
        var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        var backups = Path.Combine(Path.GetDirectoryName(target)!, "backups");
        var backup = new SaveManagement(store, backups, TimeProvider.System).CreateBackup();
        var result = Apply(store, catalog, growth, TimeProvider.System.GetUtcNow());
        Console.WriteLine(JsonSerializer.Serialize(new { save = target, backup = Path.Combine(backups, backup.BackupId), result }));
        return true;
    }

    public static void RequireCurrent(SaveData data)
    {
        ValidateMetadata(data);
        if (data.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException("This save uses the legacy resource rules. Run --migrate-resources explicitly before starting the Banxia service.");
        if (data.RecoveryRulesVersion != ResourceRecovery.Version)
            throw new InvalidDataException("This save has not explicitly enabled resource recovery. Run --migrate-resources before starting the service; historical elapsed time will not be backfilled.");
    }

    public static void ValidateMetadata(SaveData data)
    {
        if (data.ResourceRulesVersion is not null && data.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException($"Unknown saved resource rules version: {data.ResourceRulesVersion}.");
        if (data.RecoveryRulesVersion is not null && data.RecoveryRulesVersion != ResourceRecovery.Version)
            throw new InvalidDataException($"Unknown saved recovery rules version: {data.RecoveryRulesVersion}.");
        if (data.RecoveryActivation is { } activation)
        {
            if (data.RecoveryRulesVersion != ResourceRecovery.Version || activation.RuleVersion != ResourceRecovery.Version ||
                activation.BeforeSnapshotSha256 is not { Length: 64 } || !activation.BeforeSnapshotSha256.All(char.IsAsciiHexDigit) ||
                activation.ActivatedAtMs <= 0 || activation.Roles is null ||
                activation.Roles.Any(row => row is null || row.AccountId == 0 ||
                    row.StaminaBalance < row.PreviousStaminaBalance || row.EnergyBalance < row.PreviousEnergyBalance ||
                    row.StaminaAnchorMs != 0 && row.StaminaAnchorMs != (ulong)activation.ActivatedAtMs ||
                    row.EnergyAnchorMs != 0 && row.EnergyAnchorMs != (ulong)activation.ActivatedAtMs) ||
                activation.Roles.Select(row => row.AccountId).Distinct().Count() != activation.Roles.Count ||
                activation.Roles.Any(row => !data.Accounts.Any(account => account.AccountId == row.AccountId && account.World is not null)))
                throw new InvalidDataException("Saved recovery activation receipt has an invalid rule, timestamp, role, balance or anchor.");
            foreach (var role in activation.Roles)
            {
                ResourceRecovery.ValidateCursor(5, role.StaminaBalance, role.StaminaAnchorMs, (ulong)activation.ActivatedAtMs);
                ResourceRecovery.ValidateCursor(8, role.EnergyBalance, role.EnergyAnchorMs, (ulong)activation.ActivatedAtMs);
            }
        }
        if (data.ResourceMigration is not { } audit) return; // New current saves and historical saves have no migration receipt.
        if (data.ResourceRulesVersion != BanxiaResourceCatalog.Version || audit.FromVersion != LegacyVersion ||
            audit.ToVersion != BanxiaResourceCatalog.Version || audit.SourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            audit.OldExperienceSha256 != LegacyExperienceHash || audit.BeforeSnapshotSha256 is not { Length: 64 } ||
            !audit.BeforeSnapshotSha256.All(char.IsAsciiHexDigit) || audit.MigratedAtMs < 0 || audit.Roles is null ||
            audit.Roles.Any(row => row is null || row.AccountId == 0 || row.PreviousLevel is < 1 or > 180 ||
                row.Level < row.PreviousLevel || row.Level > 180 || row.Level == 180 && row.Experience != 0) ||
            audit.Roles.Select(row => row.AccountId).Distinct().Count() != audit.Roles.Count ||
            audit.Roles.Any(row => !data.Accounts.Any(account => account.AccountId == row.AccountId && account.World is not null)))
            throw new InvalidDataException("Saved resource migration receipt has an invalid version, source, role or progression result.");
    }

    public static void ValidateOperationResources(OperationRecord operation)
    {
        // Both absent is the exact pre-migration receipt format; it is never rewritten.
        if (operation.ResourceRuleVersion is null && operation.ResourceSourceSha256 is null) return;
        if (operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Committed resource operation has an unknown or incomplete rules source.");
    }

    public static ResourceMigrationResult Apply(LocalStore store, DungeonCatalog catalog, HeroGrowth growth, DateTimeOffset now)
    {
        if (now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Explicit resource/recovery activation requires a positive server timestamp.");
        var legacyBytes = File.ReadAllBytes(Path.Combine(catalog.CatalogRoot, "PlayerExperienceCatalog.bytes"));
        if (!Convert.ToHexString(SHA256.HashData(legacyBytes)).Equals(LegacyExperienceHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Legacy experience catalog does not match the approved migration baseline.");
        var legacy = PlayerExperienceCatalog.Parser.ParseFrom(legacyBytes);
        return store.Commit(data =>
        {
            ValidateMetadata(data);
            var migrateExperience = data.ResourceRulesVersion != BanxiaResourceCatalog.Version;
            var activateRecovery = data.RecoveryRulesVersion != ResourceRecovery.Version;
            if (!migrateExperience && !activateRecovery)
                return new ResourceMigrationResult(false, data.ResourceMigration, data.RecoveryActivation);
            var experienceCatalog = migrateExperience ? legacy : catalog.Experience;
            var before = JsonSerializer.SerializeToUtf8Bytes(data, new JsonSerializerOptions { WriteIndented = true });
            var beforeHash = Convert.ToHexString(SHA256.HashData(before)).ToLowerInvariant();
            var results = new List<ResourceMigrationRole>();
            var activated = new List<RecoveryActivationRole>();
            foreach (var account in data.Accounts.Where(account => account.World is not null).OrderBy(account => account.AccountId))
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                if ((ulong)now.ToUnixTimeMilliseconds() < world.Ready.ServerTimeMs)
                    throw new InvalidDataException($"Account {account.AccountId}: migration time moved backwards from {world.Ready.ServerTimeMs}; the save was not changed.");
                var profile = world.Profile.Baseline;
                var level = profile.Role.Level;
                var experience = profile.Experience;
                if (level is < 1 or > 180 || (level == 180 ? experience != 0 :
                        experience >= experienceCatalog.Levels.Single(row => row.Level == level + 1).EffectiveExperience))
                    throw new InvalidDataException($"Account {account.AccountId}: experience cursor is invalid under its {(migrateExperience ? "legacy" : "current Banxia")} rules; migration cannot repair it.");
                var stamina = Balance(world, 5);
                var energy = Balance(world, 8);
                var oldStaminaAnchor = Anchor(world, 5);
                var oldEnergyAnchor = Anchor(world, 8);
                var progressionChanged = migrateExperience && level < 180 &&
                    experience >= catalog.Experience.Levels.Single(row => row.Level == level + 1).EffectiveExperience;
                if (progressionChanged)
                {
                    var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
                    PlayerProgression.AddExperience(world, partners, catalog, growth, 0, HeartMethodService.Context(account, now));
                }
                if (migrateExperience)
                    results.Add(new(account.AccountId, level, experience, profile.Role.Level, profile.Experience,
                        checked(Balance(world, 5) - stamina), checked(Balance(world, 8) - energy)));
                if (activateRecovery)
                {
                    ResourceRecovery.Initialize(world, now);
                    ResourceRecovery.Validate(world);
                    activated.Add(new(account.AccountId, stamina, energy, Balance(world, 5), Balance(world, 8),
                        oldStaminaAnchor, oldEnergyAnchor, Anchor(world, 5), Anchor(world, 8)));
                }
                if (progressionChanged || activateRecovery) account.World = world.ToByteArray();
            }
            if (migrateExperience)
            {
                data.ResourceRulesVersion = BanxiaResourceCatalog.Version;
                data.ResourceMigration = new(LegacyVersion, BanxiaResourceCatalog.Version, catalog.Resources.SourceSha256,
                    LegacyExperienceHash, beforeHash, now.ToUnixTimeMilliseconds(), results);
            }
            if (activateRecovery)
            {
                data.RecoveryRulesVersion = ResourceRecovery.Version;
                data.RecoveryActivation = new(ResourceRecovery.Version, beforeHash, now.ToUnixTimeMilliseconds(), activated);
            }
            return new ResourceMigrationResult(true, data.ResourceMigration, data.RecoveryActivation);
        });
    }

    private static ulong Balance(EnterWorldResponse world, uint currency) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == currency).Balance;
    private static ulong Anchor(EnterWorldResponse world, uint currency) =>
        world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == currency).RecoveryAnchorMs;
}
