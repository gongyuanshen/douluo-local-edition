using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record FriendEnergyMigrationResult(bool Applied, string? BackupPath, ulong[] AccountIds);
public static class FriendEnergyMigration
{
    public const string Version = "personal-friend-energy-v1";
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--migrate-friend-energy", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-friend-energy", var supplied] || string.IsNullOrWhiteSpace(supplied))
            throw new ArgumentException("Friend energy requires exactly --migrate-friend-energy <explicit-save-path>.");
        var path = Path.GetFullPath(supplied);
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, catalogRoot, Path.Combine(Path.GetDirectoryName(path)!, "backups"), TimeProvider.System)));
        return true;
    }
    public static FriendEnergyMigrationResult Apply(string savePath, string catalogRoot, string backupRoot, TimeProvider clock)
    {
        var path = Path.GetFullPath(savePath);
        using var lease = LocalStore.AcquireWriterLease(path);
        var store = LocalStore.Open(path); var data = store.Read();
        if (data.FriendEnergy is not null) { Validate(data); return new(false, null, []); }
        var now = clock.GetUtcNow(); var tasks = new TaskCatalog(catalogRoot);
        ValidateBefore(data, tasks, now);
        if (TemporaryVipService.HasDue(data, now))
            throw new InvalidDataException("Settle due temporary-VIP layers normally before capturing the friend-energy activation SHA256.");
        var hasTimedDress = data.Accounts.Any(account => account.DressState?.Timed is not null);
        if (hasTimedDress && DressService.HasTimedDue(data, now))
            throw new InvalidDataException("Settle due timed dresses normally before capturing the friend-energy activation SHA256.");
        var raw = File.ReadAllBytes(path); var authority = File.ReadAllBytes(path + FormationReceiptPolicy.AuthoritySuffix);
        var backup = SaveManagement.WriteExactBackup(raw, Path.GetFullPath(backupRoot), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(raw) || !File.ReadAllBytes(backup + FormationReceiptPolicy.AuthoritySuffix).AsSpan().SequenceEqual(authority))
            throw new InvalidDataException("Friend energy backup pair differs from the complete original input.");
        var ids = data.Accounts.Where(row => row.World is not null).Select(row => row.AccountId).Order().ToArray();
        // This offline entry has no WorldService to bind the store's real expiry handlers.
        var businessClock = new MigrationClock(now);
        _ = new TemporaryVipService(store, businessClock);
        if (hasTimedDress)
        {
            var growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
            _ = new DressService(store, businessClock, new HeroDevelopmentService(store, businessClock, growth), growth);
        }
        store.Commit(pending =>
        {
            ValidateBefore(pending, tasks, now);
            pending.FriendEnergy = new() { Version = Version, Blocks = [], Gifts = [],
                Activation = new(now.ToUnixTimeMilliseconds(), FormationReceiptPolicy.Hash(raw), FormationReceiptPolicy.Hash(authority), backup, pending.Forbidden!.Friends.NextSequence, ids) };
            foreach (var account in pending.Accounts.Where(row => row.World is not null))
            {
                account.FriendEnergyRuleVersion = Version;
                if (account.DailyTasks is { } state)
                { state.Counters.Add(DailyTaskService.FriendGiftCounter, 0); state.CounterRuleVersion = DailyTaskService.FriendCounterVersion; }
            }
            Validate(pending); return true;
        });
        return new(true, backup, ids);
    }

    private sealed class MigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private static void ValidateBefore(SaveData data, TaskCatalog tasks, DateTimeOffset now)
    {
        FormationReceiptPolicy.RequireCurrent(data); _ = WorldPublicationPolicy.RequireActive(data); ForbiddenService.RequireCurrent(data); ForbiddenFriendService.ValidateShape(data);
        if (data.FriendEnergy is not null || now.ToUnixTimeMilliseconds() <= 0 || data.Accounts.Any(row => row.FriendEnergyRuleVersion is not null) ||
            data.Operations.Values.Any(row => row.FriendEnergyReceipt is not null))
            throw new InvalidDataException("Friend-energy activation requires wholly unactivated new fields; unknown facts cannot be cleared.");
        var conflicts = new List<string>();
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var incoming = data.Forbidden!.Friends.Pending.Where(row => row.RecipientAccountId == account.AccountId).ToArray();
            if (incoming.Length > 70) conflicts.Add($"account={account.AccountId}: incoming={incoming.Length}; preserved requesters=" + string.Join(',', incoming.Select(row => $"{row.RequesterAccountId}@{row.Sequence}")));
            if (world.Social.Blacklist.Count != 0 || world.Social.Friends.Any(row => row.EnergySentToday || row.EnergyClaimable) || world.Social.EnergyClaimTotal != world.Social.EnergyClaimRemaining)
                conflicts.Add($"account={account.AccountId}: unproven legacy gift/blacklist/claim state={JsonFormatter.Default.Format(world.Social)}");
            if ((ulong)now.ToUnixTimeMilliseconds() < world.Ready.ServerTimeMs) conflicts.Add($"account={account.AccountId}: activation precedes saved resource observation");
            if (account.DailyTasks is { } daily)
            {
                tasks.ValidateState(daily);
                if (daily.CounterRuleVersion != DailyTaskService.CounterVersion) conflicts.Add($"account={account.AccountId}: requires exact v9 daily counters, found {daily.CounterRuleVersion}");
            }
        }
        if (conflicts.Count != 0) throw new InvalidDataException("FRIEND_ENERGY_MIGRATION_CONFLICT: " + string.Join("; ", conflicts));
    }
    public static void Validate(SaveData data)
    {
        if (data.FriendEnergy is not { } state)
        {
            if (data.Accounts.Any(row => row.FriendEnergyRuleVersion is not null || row.DailyTasks?.CounterRuleVersion == DailyTaskService.FriendCounterVersion) || data.Operations.Values.Any(row => row.FriendEnergyReceipt is not null))
                throw new InvalidDataException("Friend-energy activation is missing while account/history fields exist.");
            return;
        }
        var audit = state.Activation;
        if (state.Version != Version || audit is null || audit.AtMs <= 0 || audit.InitialGraphSequence == 0 ||
            !Hex(audit.SaveSha256) || !Hex(audit.AuthoritySha256) || !Path.IsPathFullyQualified(audit.BackupPath) ||
            audit.AccountIds is null || audit.AccountIds.Distinct().Count() != audit.AccountIds.Length || state.Blocks is null || state.Gifts is null ||
            data.Accounts.Any(row => row.World is not null && row.FriendEnergyRuleVersion != Version || row.World is null && row.FriendEnergyRuleVersion is not null) ||
            audit.AccountIds.Any(id => !data.Accounts.Any(row => row.AccountId == id && row.World is not null)))
            throw new InvalidDataException("Friend-energy activation lost its version, original paired backup, exact graph boundary or real accounts.");
        foreach (var row in data.Accounts.Where(row => row.World is not null))
        {
            if (data.Forbidden!.Friends.Pending.Count(request => request.RecipientAccountId == row.AccountId) > 70)
                throw new InvalidDataException("Activated friend-energy account exceeds70 incoming real requests.");
            if (row.DailyTasks is { } task && task.CounterRuleVersion != DailyTaskService.CurrentCounterVersion(row))
                throw new InvalidDataException("Activated friend-energy role lacks the explicit D_FriendGift counter version.");
            if(row.DailyTasks is { } daily)
            {
                DailyTaskService.ValidateState(daily);
                var day=uint.Parse(daily.BusinessDay.Replace("-","",StringComparison.Ordinal),CultureInfo.InvariantCulture);
                if(daily.Counters[DailyTaskService.FriendGiftCounter]!=(ulong)state.Gifts.Count(gift=>gift.SenderId==row.AccountId&&gift.BusinessDay==day))
                    throw new InvalidDataException("D_FriendGift differs from the exact committed distinct-recipient gifts for its frozen business day.");
            }
            else if(state.Gifts.Any(gift=>gift.SenderId==row.AccountId))
                throw new InvalidDataException("An actual gift sender lost its daily counter state.");
        }
    }
    private static bool Hex(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
