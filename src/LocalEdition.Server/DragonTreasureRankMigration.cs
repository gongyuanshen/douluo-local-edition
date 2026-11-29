using System.Text.Json;

namespace LocalEdition.Server;

public static class DragonTreasureRankMigration
{
    public const string Version = DragonTreasureWireSchema.RankVersion;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("DragonTreasure rank activation requires the explicit current save SHA256 and a positive clock.");

        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FormationReceiptAudit?.DragonTreasureRank is not null)
            return new(false, null);

        var crossActivation = before.FormationReceiptAudit?.CrossFoundation
            ?? throw new InvalidDataException("Activate --activate-cross-foundation before enabling --activate-dragon-treasure-rank.");

        if (at < crossActivation.AtMs ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.World is not null &&
                (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
            throw new InvalidDataException("DragonTreasure rank activation cannot predate CrossFoundation or committed operations.");

        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the DragonTreasure rank activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the DragonTreasure rank activation SHA256.");

        var saveDir = Path.GetDirectoryName(path)!;
        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(saveDir, "backups", "dragon-treasure-rank"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);

        var primaryIdentity = FormationReceiptPolicy.Identity(before);
        var crossStore = CrossWorldStore.Open(CrossWorldStore.DefaultPathForPrimary(path), primaryIdentity);
        using var crossLeases = CrossHostWriterLeases.Acquire(store);
        var crossBefore = crossStore.Read();
        if (crossBefore.DragonTreasureRank is not null || !crossBefore.Zones.SequenceEqual(crossActivation.Zones))
            throw new InvalidDataException("DragonTreasure Rank found a mixed or inconsistent F14 save set.");
        var auditBefore = before.FormationReceiptAudit!;
        var activation = new DragonTreasureRankActivation(
            Version,
            DragonTreasureWireSchema.SourceSha256,
            expectedSha256,
            at,
            auditBefore.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(auditBefore.CurrentReceipts));

        var targets = new List<(uint ZoneId, LocalStore Store)> { (1u, store) };
        var activations = new Dictionary<uint, DragonTreasureRankActivation> { [1u] = activation };
        foreach (var zone in crossActivation.Zones.Where(z => z.ZoneId >= 2).OrderBy(z => z.ZoneId))
        {
            var zonePath = Path.GetFullPath(Path.Combine(saveDir, zone.RelativeSavePath));
            var zStore = LocalStore.Open(zonePath);
            var zData = zStore.Read();
            CrossFoundationMigration.RequireHomeZoneBinding(zData, zone.ZoneId, crossBefore);
            var zAudit = zData.FormationReceiptAudit!;
            if (zAudit.DragonTreasureRank is not null || TemporaryVipService.HasDue(zData, now) || DressService.HasTimedDue(zData, now) ||
                zData.Operations.Values.Any(row => row.CommittedAtMs > at) ||
                zData.Accounts.Any(account => account.World is not null &&
                    (account.ObservedWorldInteractionAtMs > (ulong)at || WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > (ulong)at)))
                throw new InvalidDataException("DragonTreasure rank activation requires a current, unactivated secondary zone without any due layers.");
            targets.Add((zone.ZoneId, zStore));
            activations.Add(zone.ZoneId, new DragonTreasureRankActivation(Version, DragonTreasureWireSchema.SourceSha256,
                FormationReceiptPolicy.Hash(File.ReadAllBytes(zonePath)), at, zAudit.CurrentReceipts.Length,
                FormationReceiptPolicy.RegistryHash(zAudit.CurrentReceipts)));
        }

        var fixedClock = new FixedMigrationClock(now);
        foreach (var (_, home) in targets)
        {
            home.BindTemporaryVipClock(fixedClock);
            home.BindTimedDressClock(fixedClock, static (d, t) =>
            {
                if (DressService.HasTimedDue(d, t))
                    throw new InvalidDataException("Unexpected due timed dress inside DragonTreasure rank activation.");
            });
        }
        crossStore.CommitWithZones(targets, (shared, homes) =>
        {
            foreach (var (id, zone) in homes) FormationReceiptPolicy.ActivateDragonTreasureRank(zone, activations[id]);
            shared.DragonTreasureRank = activation;
            shared.DragonTreasureFrozenWindows = new(StringComparer.Ordinal);
            shared.LastUpdatedAtMs = Math.Max(shared.LastUpdatedAtMs, at);
            return true;
        });

        return new(true, backup);
    }

    public static void ValidateState(SaveData data)
    {
        var activation = data.FormationReceiptAudit?.DragonTreasureRank;
        if (activation is null)
        {
            if (data.Operations.Values.Any(DragonTreasureService.IsRankReceipt))
                throw new InvalidDataException("Unactivated save cannot contain 197 DragonTreasure rank claim receipts.");
            return;
        }

        if (activation.Version != Version || activation.SourceSha256 != DragonTreasureWireSchema.SourceSha256 ||
            !IsHex64(activation.BeforeSaveSha256) || activation.AtMs <= 0 ||
            activation.BeforeAuditCount < 0 || !IsHex64(activation.BeforeAuditSha256))
            throw new InvalidDataException("DragonTreasureRank activation metadata is invalid.");

        var audit = data.FormationReceiptAudit!;
        if (activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) != activation.BeforeAuditSha256)
            throw new InvalidDataException("DragonTreasureRank activation receipt prefix hash was altered.");
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-dragon-treasure-rank", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-dragon-treasure-rank", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-dragon-treasure-rank <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    private static bool IsHex64(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
