using System.Text.Json;

namespace LocalEdition.Server;

public static class CrossFoundationMigration
{
    public const string Version = CrossWorldStore.RuleVersion;

    public static readonly ulong DefaultZone1OpensAtMs =
        (ulong)new DateTimeOffset(2026, 10, 14, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    public static readonly ulong DefaultZone2OpensAtMs =
        (ulong)new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();

    public static ZoneCatalogEntry[] DefaultZoneCatalog(string primarySaveFileName = "local-save.json", ulong? zone2OpensAtMs = null) =>
    [
        new ZoneCatalogEntry(1u, "本地区", 1u, "本地区", "local", DefaultZone1OpensAtMs, true, primarySaveFileName),
        new ZoneCatalogEntry(2u, "神界二区", 1u, "本地区", "local", zone2OpensAtMs ?? DefaultZone2OpensAtMs, true, "zones/zone-2/local-save.json")
    ];

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now, string? catalogRoot = null, ZoneCatalogEntry[]? customZones = null)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Cross-server foundation activation requires the explicit current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FormationReceiptAudit?.CrossFoundation is not null)
            return new(false, null);
        if (before.FormationReceiptAudit?.CrossHomeZone is not null)
            throw new InvalidDataException("A secondary home zone cannot activate as the primary cross-server store.");

        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("Cross-server foundation activation cannot predate committed operations or observed world timestamps.");

        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the CrossFoundation activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the CrossFoundation activation SHA256.");

        var saveDir = Path.GetDirectoryName(path)!;
        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(saveDir, "backups", "cross-foundation"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var zones = (customZones ?? DefaultZoneCatalog(Path.GetFileName(path)))
            .OrderBy(z => z.ZoneId)
            .ToArray();
        if (zones.Length < 2 || zones[0].ZoneId != 1u)
            throw new InvalidDataException("Cross-server foundation activation requires Zone 1 plus at least one additional real zone.");

        var primaryIdentity = FormationReceiptPolicy.Identity(before);
        var resolvedCatalogRoot = catalogRoot ?? ResolveDefaultCatalogRoot();
        foreach (var z in zones.Where(z => z.ZoneId >= 2))
        {
            var zonePath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            _ = ZoneStoreBootstrap.CreateSecondaryZoneStore(zonePath, before, now, resolvedCatalogRoot);
        }

        var crossPath = CrossWorldStore.DefaultPathForPrimary(path);
        var crossStore = File.Exists(crossPath)
            ? CrossWorldStore.Open(crossPath, primaryIdentity)
            : CrossWorldStore.Create(crossPath, primaryIdentity, zones, at);
        var crossData = crossStore.Read();
        if (!crossData.Zones.SequenceEqual(zones))
            throw new InvalidDataException("CrossWorldStore zone catalog differs from the requested activation.");

        var fixedClock = new FixedMigrationClock(now);
        void BindMigrationClock(LocalStore home)
        {
            home.BindTemporaryVipClock(fixedClock);
            home.BindTimedDressClock(fixedClock, static (d, t) =>
            {
                if (DressService.HasTimedDue(d, t))
                    throw new InvalidDataException("Unexpected due timed dress inside CrossFoundation activation.");
            });
        }

        foreach (var z in zones.Where(z => z.ZoneId >= 2))
        {
            var zonePath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            using var zoneLease = LocalStore.AcquireWriterLease(zonePath);
            var zoneStore = LocalStore.Open(zonePath);
            BindMigrationClock(zoneStore);
            var binding = ExpectedHomeZoneBinding(z.ZoneId, crossData);
            if (zoneStore.Read().FormationReceiptAudit?.CrossHomeZone != binding)
                zoneStore.Commit(data =>
                {
                    FormationReceiptPolicy.BindCrossHomeZone(data, binding);
                    return true;
                });
        }

        BindMigrationClock(store);
        store.Commit(data =>
        {
            var audit = data.FormationReceiptAudit!;
            var activation = new CrossFoundationActivation(
                Version,
                expectedSha256,
                at,
                audit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
                zones,
                crossData.CrossStoreIdentity);
            FormationReceiptPolicy.ActivateCrossFoundation(data, activation);
            return true;
        });

        return new(true, backup);
    }

    public static void ValidateState(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.CrossFoundation;
        if (data.FormationReceiptAudit?.CrossHomeZone is { } binding)
        {
            if (activation is not null || binding.ZoneId < 2 || binding.ActivatedAtMs <= 0 ||
                !IsHex64(binding.PrimaryStoreIdentity) || !IsHex64(binding.CrossStoreIdentity) ||
                binding.PrimaryStoreIdentity == FormationReceiptPolicy.Identity(data))
                throw new InvalidDataException("Cross-server home zone binding metadata is invalid.");
            foreach (var operation in data.Operations.Values.Where(CrossFoundationService.IsMirrorReceipt))
                if (operation.CrossMirrorReceipt is not { } mirror || mirror.HomeZoneId != binding.ZoneId ||
                    mirror.CommittedAtMs < binding.ActivatedAtMs ||
                    !CrossRoleKey.TryDecode(mirror.RoleAccountId, out var roleZone, out _, out _) || roleZone != binding.ZoneId)
                    throw new InvalidDataException("Cross-server mirror receipt does not belong to the bound home zone.");
            return;
        }
        if (activation is null)
        {
            if (data.Operations.Values.Any(CrossFoundationService.IsMirrorReceipt))
                throw new InvalidDataException("Unactivated save cannot contain cross-server home mirror receipts.");
            return;
        }

        if (activation.Version != Version || !IsHex64(activation.BeforeSaveSha256) || activation.AtMs <= 0 ||
            activation.BeforeAuditCount < 0 || !IsHex64(activation.BeforeAuditSha256) ||
            !IsHex64(activation.CrossStoreIdentity) || activation.Zones is not { Length: >= 2 })
            throw new InvalidDataException("CrossFoundation activation metadata is invalid.");

        var seenZoneIds = new HashSet<uint>();
        foreach (var z in activation.Zones)
        {
            if (z is null || z.ZoneId == 0 || !seenZoneIds.Add(z.ZoneId) || string.IsNullOrWhiteSpace(z.Name) ||
                z.RegionId == 0 || string.IsNullOrWhiteSpace(z.RegionName) || string.IsNullOrWhiteSpace(z.RegionPrefix) ||
                z.OpensAtMs == 0 || string.IsNullOrWhiteSpace(z.RelativeSavePath))
                throw new InvalidDataException("CrossFoundation zone catalog entry is invalid.");
        }
        if (!seenZoneIds.Contains(1u))
            throw new InvalidDataException("CrossFoundation zone catalog must contain Zone 1.");

        var audit = data.FormationReceiptAudit!;
        if (activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) != activation.BeforeAuditSha256)
            throw new InvalidDataException("CrossFoundation activation receipt prefix hash was altered.");
    }

    private static CrossHomeZoneBinding ExpectedHomeZoneBinding(uint zoneId, CrossSaveData crossData) =>
        new(zoneId, crossData.PrimaryStoreIdentity, crossData.CrossStoreIdentity, crossData.ActivatedAtMs);

    internal static void RequireHomeZoneBinding(SaveData data, uint zoneId, CrossSaveData crossData)
    {
        if (data.FormationReceiptAudit?.CrossHomeZone != ExpectedHomeZoneBinding(zoneId, crossData))
            throw new InvalidDataException($"Zone {zoneId} has no signed binding to the active CrossWorldStore.");
    }

    public static bool TryRun(string[] args, string? catalogRoot = null)
    {
        if (!args.Contains("--activate-cross-foundation", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-cross-foundation", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-cross-foundation <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow, catalogRoot)));
        return true;
    }

    internal static string ResolveDefaultCatalogRoot()
    {
        var candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "vendor"));
        if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "ItemCatalog.bytes")))
            return candidate;
        var envVendor = Environment.GetEnvironmentVariable("DOULUO_VENDOR_ROOT");
        if (!string.IsNullOrWhiteSpace(envVendor) && Directory.Exists(envVendor))
            return Path.GetFullPath(envVendor);
        throw new InvalidDataException("Unable to locate vendor catalogRoot for secondary zone initialization.");
    }

    private static bool IsHex64(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
