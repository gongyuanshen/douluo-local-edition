using System.Text.Json;

namespace LocalEdition.Server;

internal static class CrossP3bMigrationCommon
{
    public static void RequirePortableShared(CrossWorldStore store)
    {
        if (store.ReadArchiveFiles().Length != 0)
            throw new InvalidDataException("Legacy cross migrations cannot back up archived history. Use the complete cross-save set.");
    }

    public static void BackupCrossStore(string crossPath, string backupRoot, DateTimeOffset now)
    {
        RequirePortableShared(CrossWorldStore.Open(crossPath));
        Directory.CreateDirectory(backupRoot);
        var stamp = $"{now:yyyyMMddTHHmmssfff}-{Guid.NewGuid():N}";
        var bakPath = Path.Combine(backupRoot, $"cross-save-{stamp}.json");
        File.Copy(crossPath, bakPath, overwrite: false);
        var authSrc = crossPath + CrossWorldStore.AuthoritySuffix;
        if (File.Exists(authSrc))
            File.Copy(authSrc, bakPath + CrossWorldStore.AuthoritySuffix, overwrite: false);
    }

    public static void BindFixedClocks(LocalStore store, DateTimeOffset now, string domainName)
    {
        var fixedClock = new FixedClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, (data, t) =>
        {
            if (DressService.HasTimedDue(data, t))
                throw new InvalidDataException($"Unexpected due timed dress inside {domainName} activation.");
        });
    }

    public static void EnsureNoDueAcrossZones(SaveData primaryBefore, IReadOnlyList<(ZoneCatalogEntry Entry, LocalStore Store)> secondaryZones, DateTimeOffset now, string domainName)
    {
        var at = now.ToUnixTimeMilliseconds();
        CheckZone(1u, primaryBefore, at, now, domainName);
        foreach (var (entry, zStore) in secondaryZones)
            CheckZone(entry.ZoneId, zStore.Read(), at, now, domainName);
    }

    private static void CheckZone(uint zoneId, SaveData data, long at, DateTimeOffset now, string domainName)
    {
        if (data.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            data.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException($"{domainName} activation cannot predate committed operations or observed world timestamps in Zone {zoneId}.");

        if (TemporaryVipService.HasDue(data, now))
            throw new InvalidDataException($"Settle due temporary-VIP layers in Zone {zoneId} normally before capturing {domainName} activation SHA256.");
        if (DressService.HasTimedDue(data, now))
            throw new InvalidDataException($"Settle due timed dresses in Zone {zoneId} normally before capturing {domainName} activation SHA256.");
    }

    public static bool IsHex64(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public static class CrossGroupDupMigration
{
    public const string Version = CrossGroupDupService.Version;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Cross GroupDup activation requires the explicit current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FormationReceiptAudit?.CrossGroupDup is not null)
            return new(false, null);

        var foundation = before.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Cross GroupDup activation requires prior --activate-cross-foundation.");
        if (before.GroupDup is null)
            throw new InvalidDataException("Cross GroupDup activation requires GroupDup activated on Zone 1.");

        var saveDir = Path.GetDirectoryName(path)!;
        var primaryIdentity = FormationReceiptPolicy.Identity(before);
        var crossPath = CrossWorldStore.DefaultPathForPrimary(path);
        var crossStore = CrossWorldStore.Open(crossPath, primaryIdentity);
        CrossP3bMigrationCommon.RequirePortableShared(crossStore);
        if (crossStore.Read().CrossStoreIdentity != foundation.CrossStoreIdentity)
            throw new InvalidDataException("CrossWorldStore identity disagrees with Zone 1 CrossFoundationActivation.");

        static string Sha(string p) => FormationReceiptPolicy.Hash(File.ReadAllBytes(p));
        var secondary = foundation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId)
            .Select(z => (Entry: z, Store: LocalStore.Open(Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath))))).ToList();
        CrossP3bMigrationCommon.EnsureNoDueAcrossZones(before, secondary, now, "CrossGroupDup");
        for (var i = 0; i < secondary.Count; i++)
        {
            var z = secondary[i].Entry;
            var zPath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            var zSnap = LocalStore.Open(zPath).Read();
            if (zSnap.GroupDup is null)
                _ = GroupDupMigration.Apply(zPath, Sha(zPath), now);
            if (before.GroupDupMatch is not null && LocalStore.Open(zPath).Read().GroupDupMatch is null)
                _ = GroupDupMatchMigration.Apply(zPath, Sha(zPath), now);
            if (before.GroupDupPurchaseActivation is not null && LocalStore.Open(zPath).Read().GroupDupPurchaseActivation is null)
                _ = GroupDupPurchaseMigration.Apply(zPath, Sha(zPath), now);
            if (before.GroupDupWeekMail is not null && LocalStore.Open(zPath).Read().GroupDupWeekMail is null)
                _ = GroupDupWeekMailMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegend is not null && LocalStore.Open(zPath).Read().DragonLegend is null)
                _ = DragonLegendMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendPurchaseActivation is not null && LocalStore.Open(zPath).Read().DragonLegendPurchaseActivation is null)
                _ = DragonLegendPurchaseMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendShopActivation is not null && LocalStore.Open(zPath).Read().DragonLegendShopActivation is null)
                _ = DragonLegendShopMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendWeekMail is not null && LocalStore.Open(zPath).Read().DragonLegendWeekMail is null)
                _ = DragonLegendWeekMailMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendTitleActivation is not null && LocalStore.Open(zPath).Read().DragonLegendTitleActivation is null)
                _ = DragonLegendTitleMigration.Apply(zPath, Sha(zPath), now);
            if (before.GroupDupTitleActivation is not null && LocalStore.Open(zPath).Read().GroupDupTitleActivation is null)
                _ = GroupDupTitleMigration.Apply(zPath, Sha(zPath), now);
            secondary[i] = (z, LocalStore.Open(zPath));
        }

        var backupDir = Path.Combine(saveDir, "backups", "cross-group-dup");
        var backup = SaveManagement.WriteExactBackup(bytes, backupDir, now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        CrossP3bMigrationCommon.BackupCrossStore(crossPath, backupDir, now);

        CrossP3bMigrationCommon.BindFixedClocks(store, now, "CrossGroupDup");
        crossStore.CommitWithZones([(1u, store)], (crossData, zones) =>
        {
            var z1 = zones[1u];
            var audit = z1.FormationReceiptAudit!;
            var act = new CrossGroupDupActivation(
                Version,
                expectedSha256,
                at,
                audit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
                crossData.CrossStoreIdentity);
            FormationReceiptPolicy.ActivateCrossGroupDup(z1, act);
            crossData.GroupDup = new CrossGroupDupState
            {
                Version = Version,
                SourceSha256 = GroupDupCatalog.SourceSha256,
                ActivatedAtMs = at,
                ObservedAtMs = at,
                Sequence = 0
            };
            if (at > crossData.LastUpdatedAtMs)
                crossData.LastUpdatedAtMs = at;
            return true;
        });

        return new(true, backup);
    }

    public static void ValidateState(SaveData data)
    {
        var act = data.FormationReceiptAudit?.CrossGroupDup;
        if (act is null)
        {
            if (data.FormationReceiptAudit?.CrossHomeZone is null && data.Operations.Values.Any(op => op.GroupDupCrossSettlement is not null))
                throw new InvalidDataException("Unactivated save cannot contain CrossGroupDup settlement mirrors.");
            return;
        }
        if (data.FormationReceiptAudit?.CrossFoundation is not { } cf || data.GroupDup is null ||
            act.Version != Version || !CrossP3bMigrationCommon.IsHex64(act.BeforeSaveSha256) || act.AtMs <= 0 ||
            act.BeforeAuditCount < 0 || !CrossP3bMigrationCommon.IsHex64(act.BeforeAuditSha256) ||
            act.CrossStoreIdentity != cf.CrossStoreIdentity)
            throw new InvalidDataException("CrossGroupDup activation metadata is invalid.");
        var audit = data.FormationReceiptAudit!;
        if (act.BeforeAuditCount > audit.CurrentReceipts.Length ||
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..act.BeforeAuditCount]) != act.BeforeAuditSha256)
            throw new InvalidDataException("CrossGroupDup activation receipt prefix hash was altered.");
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-cross-group-dup", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-cross-group-dup", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-cross-group-dup <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}

public static class CrossDragonLegendMigration
{
    public const string Version = CrossDragonLegendService.Version;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Cross DragonLegend activation requires the explicit current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FormationReceiptAudit?.CrossDragonLegend is not null)
            return new(false, null);

        var foundation = before.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Cross DragonLegend activation requires prior --activate-cross-foundation.");
        if (before.DragonLegend is null)
            throw new InvalidDataException("Cross DragonLegend activation requires DragonLegend activated on Zone 1.");

        var saveDir = Path.GetDirectoryName(path)!;
        var primaryIdentity = FormationReceiptPolicy.Identity(before);
        var crossPath = CrossWorldStore.DefaultPathForPrimary(path);
        var crossStore = CrossWorldStore.Open(crossPath, primaryIdentity);
        CrossP3bMigrationCommon.RequirePortableShared(crossStore);
        if (crossStore.Read().CrossStoreIdentity != foundation.CrossStoreIdentity)
            throw new InvalidDataException("CrossWorldStore identity disagrees with Zone 1 CrossFoundationActivation.");

        static string Sha(string p) => FormationReceiptPolicy.Hash(File.ReadAllBytes(p));
        var secondary = foundation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId)
            .Select(z => (Entry: z, Store: LocalStore.Open(Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath))))).ToList();
        CrossP3bMigrationCommon.EnsureNoDueAcrossZones(before, secondary, now, "CrossDragonLegend");
        if (before.DragonLegend!.Teams.Count > 0 || secondary.Any(z => z.Store.Read().DragonLegend?.Teams.Count > 0))
            throw new InvalidDataException("CrossDragonLegend activation requires all local teams to disband first.");

        var week = DragonLegendService.BusinessWeek(now);
        var seededPlayers = new Dictionary<ulong, CrossDragonLegendPlayerRecord>();
        // The local and cross protocols both use decimal battle IDs and sequence-based membership generations.
        ulong lastLocalSequence = 0;
        SeedFromZone(1u, before);
        foreach (var (entry, zStore) in secondary)
            SeedFromZone(entry.ZoneId, zStore.Read());

        void SeedFromZone(uint zoneId, SaveData home)
        {
            if (home.DragonLegend is not { } local) return;
            lastLocalSequence = Math.Max(lastLocalSequence, local.Sequence);
            // LocalStore.Open verifies the home HMAC over Battles and Players. Honor time is the latest
            // positive award on that role's tracked week, not the last observation of any zone action.
            var awards = new Dictionary<(ulong PlayerId, DateOnly Week), CrossDragonLegendTitleSeed>();
            foreach (var battle in local.Battles.Values)
            {
                if (battle.AtMs < local.ActivatedAtMs || battle.AtMs > local.ObservedAtMs || battle.AtMs > at)
                    throw new InvalidDataException($"CrossDragonLegend activation found an invalid battle clock in Zone {zoneId}, battle {battle.Id}.");
                var awardedWeek = DragonLegendService.BusinessWeek(DateTimeOffset.FromUnixTimeMilliseconds(battle.AtMs));
                foreach (var seat in battle.First.Concat(battle.Second))
                {
                    if (seat.Award == 0) continue;
                    var key = (seat.Fighter.AccountId, awardedWeek);
                    var prior = awards.GetValueOrDefault(key);
                    awards[key] = new(checked((prior?.Honor ?? 0) + seat.Award), Math.Max(prior?.UpdatedAtMs ?? 0, battle.AtMs));
                }
            }

            foreach (var (pid, role) in local.Players)
            {
                var source = awards.GetValueOrDefault((pid, role.Week));
                if (role.Honor != (source?.Honor ?? 0))
                    throw new InvalidDataException($"CrossDragonLegend activation cannot reconcile signed local honor for Zone {zoneId}, role {pid}, week {role.Week:yyyy-MM-dd}.");
                seededPlayers.Add(pid, new CrossDragonLegendPlayerRecord
                {
                    ZoneId = zoneId,
                    Week = role.Week,
                    Honor = role.Honor,
                    HonorUpdatedAtMs = source?.UpdatedAtMs ?? 0,
                    Wins = role.Wins,
                    Losses = role.Losses
                });
            }
        }
        for (var i = 0; i < secondary.Count; i++)
        {
            var z = secondary[i].Entry;
            var zPath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            if (LocalStore.Open(zPath).Read().DragonLegend is null)
                _ = DragonLegendMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendPurchaseActivation is not null && LocalStore.Open(zPath).Read().DragonLegendPurchaseActivation is null)
                _ = DragonLegendPurchaseMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendShopActivation is not null && LocalStore.Open(zPath).Read().DragonLegendShopActivation is null)
                _ = DragonLegendShopMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendWeekMail is not null && LocalStore.Open(zPath).Read().DragonLegendWeekMail is null)
                _ = DragonLegendWeekMailMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendTitleActivation is not null && LocalStore.Open(zPath).Read().DragonLegendTitleActivation is null)
                _ = DragonLegendTitleMigration.Apply(zPath, Sha(zPath), now);
            if (before.DragonLegendTeamP2bActivation is not null && LocalStore.Open(zPath).Read().DragonLegendTeamP2bActivation is null)
                _ = DragonLegendTeamP2bMigration.Apply(zPath, Sha(zPath), now);
            secondary[i] = (z, LocalStore.Open(zPath));
        }

        var backupDir = Path.Combine(saveDir, "backups", "cross-dragon-legend");
        var backup = SaveManagement.WriteExactBackup(bytes, backupDir, now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        CrossP3bMigrationCommon.BackupCrossStore(crossPath, backupDir, now);

        CrossP3bMigrationCommon.BindFixedClocks(store, now, "CrossDragonLegend");

        crossStore.CommitWithZones([(1u, store)], (crossData, zones) =>
        {
            var z1 = zones[1u];
            var audit = z1.FormationReceiptAudit!;
            var act = new CrossDragonLegendActivation(
                Version,
                expectedSha256,
                at,
                audit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
                crossData.CrossStoreIdentity);
            FormationReceiptPolicy.ActivateCrossDragonLegend(z1, act);
            crossData.DragonLegend = new CrossDragonLegendState
            {
                Version = Version,
                ActivatedAtMs = at,
                ObservedAtMs = at,
                Sequence = lastLocalSequence,
                NextChatSequence = 1,
                FirstWeek = week,
                NextWeek = week,
                Players = seededPlayers,
                FrozenTitleWeeks = [],
                InitialWeekHonor = seededPlayers.Where(row => row.Value.Week == week && row.Value.Honor > 0)
                    .ToDictionary(row => row.Key, row => new CrossDragonLegendTitleSeed(row.Value.Honor, row.Value.HonorUpdatedAtMs))
            };
            if (at > crossData.LastUpdatedAtMs)
                crossData.LastUpdatedAtMs = at;
            return true;
        });

        return new(true, backup);
    }

    public static void ValidateState(SaveData data)
    {
        var act = data.FormationReceiptAudit?.CrossDragonLegend;
        if (act is null)
        {
            if (data.FormationReceiptAudit?.CrossHomeZone is null && data.Operations.Values.Any(op => op.CrossDragonLegendMirror is not null))
                throw new InvalidDataException("Unactivated save cannot contain CrossDragonLegend mirror receipts.");
            return;
        }
        if (data.FormationReceiptAudit?.CrossFoundation is not { } cf || data.DragonLegend is null ||
            act.Version != Version || !CrossP3bMigrationCommon.IsHex64(act.BeforeSaveSha256) || act.AtMs <= 0 ||
            act.BeforeAuditCount < 0 || !CrossP3bMigrationCommon.IsHex64(act.BeforeAuditSha256) ||
            act.CrossStoreIdentity != cf.CrossStoreIdentity)
            throw new InvalidDataException("CrossDragonLegend activation metadata is invalid.");
        var audit = data.FormationReceiptAudit!;
        if (act.BeforeAuditCount > audit.CurrentReceipts.Length ||
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..act.BeforeAuditCount]) != act.BeforeAuditSha256)
            throw new InvalidDataException("CrossDragonLegend activation receipt prefix hash was altered.");
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-cross-dragon-legend", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-cross-dragon-legend", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-cross-dragon-legend <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }
}

public static class CrossFieldFightMigration
{
    public const string Version = CrossFieldFightService.Version;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now, string? catalogRoot = null)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Cross FieldFight activation requires the explicit current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FormationReceiptAudit?.CrossFieldFight is not null)
            return new(false, null);

        var foundation = before.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Cross FieldFight activation requires prior --activate-cross-foundation.");
        if (before.FieldFight is null)
            throw new InvalidDataException("Cross FieldFight activation requires FieldFight activated on Zone 1.");

        var saveDir = Path.GetDirectoryName(path)!;
        var primaryIdentity = FormationReceiptPolicy.Identity(before);
        var crossPath = CrossWorldStore.DefaultPathForPrimary(path);
        var crossStore = CrossWorldStore.Open(crossPath, primaryIdentity);
        CrossP3bMigrationCommon.RequirePortableShared(crossStore);
        if (crossStore.Read().CrossStoreIdentity != foundation.CrossStoreIdentity)
            throw new InvalidDataException("CrossWorldStore identity disagrees with Zone 1 CrossFoundationActivation.");

        var resolvedCatalog = catalogRoot ?? CrossFoundationMigration.ResolveDefaultCatalogRoot();
        static string Sha(string p) => FormationReceiptPolicy.Hash(File.ReadAllBytes(p));
        var secondary = foundation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId)
            .Select(z => (Entry: z, Store: LocalStore.Open(Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath))))).ToList();
        CrossP3bMigrationCommon.EnsureNoDueAcrossZones(before, secondary, now, "CrossFieldFight");
        for (var i = 0; i < secondary.Count; i++)
        {
            var z = secondary[i].Entry;
            var zPath = Path.GetFullPath(Path.Combine(saveDir, z.RelativeSavePath));
            if (LocalStore.Open(zPath).Read().FieldFight is null)
                _ = FieldFightMigration.Apply(zPath, Sha(zPath), now, resolvedCatalog);
            secondary[i] = (z, LocalStore.Open(zPath));
        }

        var backupDir = Path.Combine(saveDir, "backups", "cross-field-fight");
        var backup = SaveManagement.WriteExactBackup(bytes, backupDir, now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        CrossP3bMigrationCommon.BackupCrossStore(crossPath, backupDir, now);

        var rules = new FieldFightCatalog();
        CrossP3bMigrationCommon.BindFixedClocks(store, now, "CrossFieldFight");
        crossStore.CommitWithZones([(1u, store)], (crossData, zones) =>
        {
            var z1 = zones[1u];
            var audit = z1.FormationReceiptAudit!;
            var act = new CrossFieldFightActivation(
                Version,
                FieldFightCatalog.SourceSha256,
                expectedSha256,
                at,
                audit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
                crossData.CrossStoreIdentity);
            FormationReceiptPolicy.ActivateCrossFieldFight(z1, act);
            crossData.FieldFight = new CrossFieldFightState
            {
                Version = Version,
                SourceSha256 = FieldFightCatalog.SourceSha256,
                ActivatedAtMs = at,
                LastAtMs = at,
                Sequence = 0,
                Slots = rules.Slots.Select(row => new CrossFieldFightSlot(
                    row.AreaType, row.Index, 0, 0, 0, 0, "", "", "", 0, 0, 0)).ToArray()
            };
            if (at > crossData.LastUpdatedAtMs)
                crossData.LastUpdatedAtMs = at;
            return true;
        });

        return new(true, backup);
    }

    public static void ValidateState(SaveData data)
    {
        var act = data.FormationReceiptAudit?.CrossFieldFight;
        if (act is null)
        {
            if (data.FormationReceiptAudit?.CrossHomeZone is null && data.Operations.Values.Any(CrossFieldFightService.IsHomeReceipt))
                throw new InvalidDataException("Unactivated Zone 1 save cannot contain CrossFieldFight receipts.");
            return;
        }
        if (data.FormationReceiptAudit?.CrossFoundation is not { } cf || data.FieldFight is null ||
            act.Version != Version || act.SourceSha256 != FieldFightCatalog.SourceSha256 ||
            !CrossP3bMigrationCommon.IsHex64(act.BeforeSaveSha256) || act.AtMs <= 0 ||
            act.BeforeAuditCount < 0 || !CrossP3bMigrationCommon.IsHex64(act.BeforeAuditSha256) ||
            act.CrossStoreIdentity != cf.CrossStoreIdentity)
            throw new InvalidDataException("CrossFieldFight activation metadata is invalid.");
        var audit = data.FormationReceiptAudit!;
        if (act.BeforeAuditCount > audit.CurrentReceipts.Length ||
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..act.BeforeAuditCount]) != act.BeforeAuditSha256)
            throw new InvalidDataException("CrossFieldFight activation receipt prefix hash was altered.");
    }

    public static bool TryRun(string[] args, string? catalogRoot = null)
    {
        if (!args.Contains("--activate-cross-field-fight", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-cross-field-fight", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-cross-field-fight <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow, catalogRoot)));
        return true;
    }
}
