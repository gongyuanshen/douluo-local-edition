using System.Text.Json;

namespace LocalEdition.Server;

public sealed record FestivalExchangeActivation(
    string Version,
    string SourceSha256,
    string BeforeSaveSha256,
    long AtMs,
    int BeforeAuditCount,
    string BeforeAuditSha256);

public static class FestivalActivityMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Festival exchange activation requires the exact save SHA256 and a positive clock.");
        var store = LocalStore.Open(path);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.RecoveryRulesVersion != ResourceRecovery.Version || before.ResourceRulesVersion != BanxiaResourceCatalog.Version)
            throw new InvalidDataException("Festival exchange activation requires the existing source-audited resource and recovery rules.");
        var audit = before.FormationReceiptAudit!;
        if (audit.FestivalExchange is not null) return new(false, null);
        if (before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Where(account => account.World is not null).Any(account =>
                account.ObservedWorldInteractionAtMs > (ulong)at ||
                DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World).Ready.ServerTimeMs > (ulong)at))
            throw new InvalidDataException("Festival exchange activation must follow prior operations and role observations.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the festival exchange activation SHA256.");
        if (DressService.HasTimedDue(before, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the festival exchange activation SHA256.");
        _ = FestivalActivityCatalog.Shared;
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "festival-exchange"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        var fixedClock = new FixedMigrationClock(now);
        store.BindTemporaryVipClock(fixedClock);
        store.BindTimedDressClock(fixedClock, static (d, t) =>
        {
            if (DressService.HasTimedDue(d, t))
                throw new InvalidDataException("Unexpected due timed dress inside festival exchange activation.");
        });
        var activation = new FestivalExchangeActivation(
            FestivalActivityCatalog.Version,
            FestivalActivityCatalog.SourceSha256,
            expectedSha256,
            at,
            audit.CurrentReceipts.Length,
            FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts));
        store.Commit(data =>
        {
            FormationReceiptPolicy.ActivateFestivalExchange(data, activation);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-festival-exchange", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-festival-exchange", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-festival-exchange <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ValidateState(SaveData data)
    {
        var audit = data.FormationReceiptAudit;
        if (audit?.FestivalExchange is not { } activation)
        {
            if (audit?.BanxiaRetirement is not null || data.Operations.Values.Any(FestivalActivityService.HasAnyFestivalEvidence))
                throw new InvalidDataException("Festival exchange or SpecialReward (2000-2003) receipts require explicit signed F06 activation.");
            return;
        }
        if (data.FormationReceiptAuthority is null || activation.Version != FestivalActivityCatalog.Version ||
            activation.SourceSha256 != FestivalActivityCatalog.SourceSha256 || activation.AtMs <= 0 ||
            activation.BeforeSaveSha256 is not { Length: 64 } || !activation.BeforeSaveSha256.All(char.IsAsciiHexDigit) ||
            activation.BeforeAuditCount < 0 || activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]))
            throw new InvalidDataException("Festival exchange activation differs from its signed source or prior receipt prefix.");

        BanxiaRetirement.Validate(data, audit, activation);
        var catalog = FestivalActivityCatalog.Shared;
        var cumulative = new Dictionary<(ulong AccountId, uint WindowId, uint OfferId), uint>();
        var lastAtByAccount = new Dictionary<ulong, long>();

        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            var record = data.Operations[entry.OperationKey];
            if (index < activation.BeforeAuditCount)
            {
                if (FestivalActivityService.HasAnyFestivalEvidence(record))
                    throw new InvalidDataException($"Pre-activation receipt {entry.OperationKey} cannot carry F06 exchange or drop evidence.");
                continue;
            }
            if (record.FestivalExchangeTransaction is { } tx)
            {
                if (entry.Command != 158 || record.CommittedAtMs < activation.AtMs || BanxiaRetirement.ClosedWeek(data, record.CommittedAtMs) ||
                    record.CommittedAtMs < lastAtByAccount.GetValueOrDefault(entry.AccountId))
                    throw new InvalidDataException($"Festival exchange receipt {entry.OperationKey} violates signed activation/clock chronology.");
                var window = catalog.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs));
                var offer = window.Cycle.Offers.SingleOrDefault(o => o.OfferId == tx.OfferId)
                    ?? throw new InvalidDataException($"Festival exchange receipt {entry.OperationKey} references an offer outside active cycle {window.CycleIndex}.");
                var key = (entry.AccountId, tx.WindowId, tx.OfferId);
                var prior = cumulative.GetValueOrDefault(key);
                if (tx.WindowId != window.WindowId || tx.CycleIndex != window.CycleIndex ||
                    tx.SourceActivityId != window.Cycle.SourceActivityId || tx.PurchasedBefore != prior ||
                    tx.Quantity == 0 || checked(prior + tx.Quantity) != tx.PurchasedAfter || tx.PurchasedAfter > offer.PersonalLimit)
                    throw new InvalidDataException($"Festival exchange receipt {entry.OperationKey} violates personal window quota or active window identity.");
                cumulative[key] = tx.PurchasedAfter;
                lastAtByAccount[entry.AccountId] = record.CommittedAtMs;
            }
            bool OpenAt(long at) => at >= activation.AtMs && !BanxiaRetirement.ClosedWeek(data, at);
            if (record.FestivalDrop is not null && !OpenAt(record.CommittedAtMs))
                throw new InvalidDataException($"Festival dungeon drop receipt {entry.OperationKey} is outside an open F06 window.");
            if (record.PrivilegeSweepAudit is { } sweep && sweep.Runs.Any(r => (r.FestivalDrop is not null) != OpenAt(r.AtMs)))
                throw new InvalidDataException($"Privilege sweep receipt {entry.OperationKey} has the wrong F06 evidence for its run times.");
            if (record.ArenaReceipt is { FestivalWindowId: not null } arena && !OpenAt(arena.AtMs))
                throw new InvalidDataException($"Arena receipt {entry.OperationKey} carries F06 drops outside an open window.");
            if (FestivalActivityService.HasSoulBoneRobDrop(record) && !OpenAt(record.CommittedAtMs))
                throw new InvalidDataException($"SoulBoneRob receipt {entry.OperationKey} carries F06 drops outside an open window.");
        }
        ActivityReceiptReadIndex.RecordFestival(data, cumulative);
    }

    private sealed class FixedMigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
