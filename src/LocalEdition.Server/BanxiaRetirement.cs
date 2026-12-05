using System.Text.Json;
using System.Security.Cryptography;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record BanxiaRetirementStamp(string Version, string SourceSha256, long AtMs, string BeforeSha256,
    int BeforeAuditCount, string BeforeAuditSha256);
public sealed record BanxiaRetirementResult(bool Applied, string? BackupPath, int RolesWithRemovedBox, ulong RemovedBoxes);
public sealed record BanxiaCrossRetirementResult(bool Applied, string? BackupPath, Dictionary<uint, ulong> RemovedBoxesByZone);

public static class BanxiaRetirement
{
    private const string Version = "banxia-403393-retirement-v1";
    public const uint BoxId = 100027;
    public const uint SourceActivityId = 403393;

    private const string Single = "--retire-banxia-403393";
    private const string Cross = "--retire-banxia-403393-cross";

    internal static bool TryRun(string[] args, string catalogRoot)
    {
        object result;
        if (args is [Single, var path, var sha])
            result = Apply(path, sha, DateTimeOffset.UtcNow);
        else if (args is [Cross, var primary, var expected, var backup])
            result = ApplyCross(primary, expected, backup, DateTimeOffset.UtcNow, catalogRoot);
        else if (args.Any(arg => arg is Single or Cross))
            throw new ArgumentException("Use --retire-banxia-403393 <single-save> <current-sha256> or --retire-banxia-403393-cross <primary-save> <current-sha256> <new-backup.zip>.");
        else return false;
        Console.WriteLine(JsonSerializer.Serialize(result));
        return true;
    }

    public static BanxiaRetirementResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        RequireExpected(path, expectedSha256);
        var store = LocalStore.Open(path);
        var data = store.Read();
        var audit = data.FormationReceiptAudit;
        if (audit?.CrossFoundation is not null || audit?.CrossHomeZone is not null)
            throw new InvalidDataException("Linked homes require --retire-banxia-403393-cross from the primary; no zone was changed.");
        if (audit?.BanxiaRetirement is not null) return new(false, null, 0, 0);
        RequireCutover(data, now);
        var backup = SaveManagement.WriteExactBackup(store.ExportBackupSnapshot(), Path.Combine(Path.GetDirectoryName(path)!, "backups", Version), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        BindCutoverClock(store, new RetirementClock(now));
        var (roles, boxes) = store.Commit(draft => RetireDraft(draft, expectedSha256, now.ToUnixTimeMilliseconds()));
        return new(true, backup, roles, boxes);
    }

    public static BanxiaCrossRetirementResult ApplyCross(string path, string expectedSha256, string backupPath,
        DateTimeOffset now, string catalogRoot)
    {
        path = Path.GetFullPath(path);
        using var primaryLease = LocalStore.AcquireWriterLease(path);
        RequireExpected(path, expectedSha256);
        var primary = LocalStore.Open(path);
        using var hostLeases = CrossHostWriterLeases.Acquire(primary);
        var frozen = new RetirementClock(now);
        var registry = ZoneRegistry.OpenFromPrimary(primary, frozen, catalogRoot);
        if (primary.Read().FormationReceiptAudit!.BanxiaRetirement is not null)
            return new(false, null, []);
        var homes = registry.Zones.Select(zone => (zone.Entry.ZoneId, zone.Store)).ToArray();
        var before = homes.ToDictionary(home => home.ZoneId, home => Sha(home.Store.SavePath));
        foreach (var home in homes)
        {
            try { RequireCutover(home.Store.Read(), now); }
            catch (InvalidDataException error)
            {
                throw new InvalidDataException($"Zone {home.ZoneId} is not ready for Banxia retirement: {error.Message}", error);
            }
        }
        var backup = Path.GetFullPath(backupPath);
        CrossSaveSet.BackupDurableOwned(LocalStore.Open(path), backup, catalogRoot);
        foreach (var home in homes)
        {
            RequireExpected(home.Store.SavePath, before[home.ZoneId]);
            BindCutoverClock(home.Store, frozen);
        }
        var removed = registry.CrossStore.CommitWithZones(homes, (_, drafts) =>
            drafts.ToDictionary(home => home.Key, home => RetireDraft(home.Value, before[home.Key], now.ToUnixTimeMilliseconds()).Boxes));
        return new(true, backup, removed);
    }

    private static void RequireCutover(SaveData data, DateTimeOffset now)
    {
        _ = WorldPublicationPolicy.RequireActive(data);
        FormationReceiptPolicy.RequireCurrent(data);
        var audit = data.FormationReceiptAudit!;
        var activation = audit.FestivalExchange ?? throw new InvalidDataException("Banxia retirement requires the original signed F06 activation.");
        var at = now.ToUnixTimeMilliseconds();
        if (at < activation.AtMs || data.Operations.Values.Any(op => op.CommittedAtMs >= at) ||
            data.Accounts.Where(row => row.World is not null).Any(row => row.ObservedWorldInteractionAtMs >= (ulong)at ||
                EnterWorldResponse.Parser.ParseFrom(row.World).Ready.ServerTimeMs >= (ulong)at))
            throw new InvalidDataException("Banxia retirement clock must be strictly after all prior commits and role observations.");
        if (TemporaryVipService.HasDue(data, now) || DressService.HasTimedDue(data, now))
            throw new InvalidDataException("Settle due VIP and dress layers before pinning the retirement save.");
        if (data.OperatorMail?.Values.Any(job => job.DeliveredAtMs is null && job.Draft.Items.Any(item => item.ItemId == BoxId)) == true ||
            data.OperatorMailCycles?.Values.Any(cycle => OperatorMailService.HasRemainingDeliveries(cycle, at) &&
                cycle.Schedule.Draft.Items.Any(item => item.ItemId == BoxId)) == true ||
            data.Accounts.Where(role => role.World is not null).Any(role => EnterWorldResponse.Parser.ParseFrom(role.World)
                .Mailbox.Baseline.Mails.Any(mail => !mail.Claimed && mail.ExpiresAtMs >= (ulong)at &&
                    mail.Attachments.Any(item => item.RewardType == 4 && item.DefinitionId == BoxId))))
            throw new InvalidDataException("An unclaimed or pending signed operator-mail attachment still contains 100027. No retirement changes were made.");
    }

    private static void BindCutoverClock(LocalStore store, TimeProvider frozen)
    {
        store.BindTemporaryVipClock(frozen);
        store.BindTimedDressClock(frozen, static (d, t) =>
        {
            if (DressService.HasTimedDue(d,t)) throw new InvalidDataException("A timed dress became due during the retirement commit.");
        });
    }

    private static (int Roles, ulong Boxes) RetireDraft(SaveData draft, string beforeSha, long at)
    {
        var audit = draft.FormationReceiptAudit!;
        var changedRoles = 0;
        ulong removed = 0;
        foreach (var role in draft.Accounts.Where(row => row.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(role.World);
            var stack = world.Inventory.Baseline.Items.SingleOrDefault(item => item.ItemId == BoxId);
            if (stack is null) continue;
            world.Inventory.Baseline.Items.Remove(stack);
            changedRoles++;
            removed = checked(removed + stack.Quantity);
            role.World = world.ToByteArray();
        }
        FormationReceiptPolicy.RecordBanxiaRetirement(draft, new(Version, FestivalActivityCatalog.SourceSha256, at, beforeSha,
            audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts)));
        return (changedRoles, removed);
    }

    private static void RequireExpected(string path, string expected)
    {
        if (Sha(path) != expected)
            throw new InvalidDataException("Banxia retirement requires the exact current save SHA256: " + path);
    }

    private static string Sha(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    internal static bool RetiredOffer(DependencyOffer offer) => !offer.Daily && offer.Costs.Any(row => row.RewardType == 4 && row.DefinitionId is 64080 or 64081);

    internal static bool ClosedWeek(SaveData data, long at) =>
        data.FormationReceiptAudit?.BanxiaRetirement is { } retirement && at >= retirement.AtMs &&
        FestivalActivityCatalog.Shared.ActiveWindow(DateTimeOffset.FromUnixTimeMilliseconds(at)).Cycle.SourceActivityId == SourceActivityId;

    internal static bool ClosedWeek(SaveData data, long at, FestivalWindow window) =>
        data.FormationReceiptAudit?.BanxiaRetirement is { } retirement && at >= retirement.AtMs && window.Cycle.SourceActivityId == SourceActivityId;

    internal static void RequireCurrentClock(SaveData data, long at)
    {
        if (data.FormationReceiptAudit?.BanxiaRetirement is { } retirement && at < retirement.AtMs)
            throw new InvalidDataException("Live operation clock predates signed Banxia retirement.");
    }

    internal static void Validate(SaveData data, FormationReceiptAudit audit, FestivalExchangeActivation activation)
    {
        if (audit.BanxiaRetirement is not { } stamp) return;
        if (stamp.Version != Version || stamp.SourceSha256 != FestivalActivityCatalog.SourceSha256 || stamp.AtMs < activation.AtMs ||
            stamp.BeforeSha256 is not { Length: 64 } || !stamp.BeforeSha256.All(char.IsAsciiHexDigit) ||
            stamp.BeforeAuditCount < activation.BeforeAuditCount || stamp.BeforeAuditCount > audit.CurrentReceipts.Length ||
            stamp.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..stamp.BeforeAuditCount]))
            throw new InvalidDataException("Banxia retirement differs from its signed date or prior receipt prefix.");
        if (audit.CurrentReceipts.Take(stamp.BeforeAuditCount).Any(x => data.Operations[x.OperationKey].CommittedAtMs >= stamp.AtMs))
            throw new InvalidDataException("An original registered receipt is not strictly before the retirement cutoff.");
    }

    private sealed class RetirementClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
