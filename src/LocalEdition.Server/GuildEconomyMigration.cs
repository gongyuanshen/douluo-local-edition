using System.Text.Json;
using DLHH.Protocol.World.V1;
using DLHH.Protocol.Wallet.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class GuildEconomyMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Guild economy activation requires the exact current save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before);
        GuildService.ValidateState(before);
        if (before.Guilds is null) throw new InvalidDataException("Activate the actual guild organization before its economy.");
        if (before.FriendEnergy is null || before.Accounts.Where(row => row.World is not null).Any(row => row.FriendEnergyRuleVersion != FriendEnergyMigration.Version))
            throw new InvalidDataException("Guild economy requires the explicitly activated friend-energy wallet/daily-counter prerequisite.");
        if (before.GuildEconomy is not null) { GuildService.ValidateEconomyState(before); return new(false, null); }
        if (before.Operations.Any(pair => GuildService.IsEconomyReceipt(pair.Value) ||
                pair.Key.Split('/') is [_, var command, _] && ushort.TryParse(command, out var number) && GuildService.IsEconomyMutation(number)))
            throw new InvalidDataException("Guild economy activation cannot infer or relabel previous146/234 operations.");
        var at = now.ToUnixTimeMilliseconds();
        if (at < before.Guilds.ObservedAtMs || before.Accounts.Where(row => row.World is not null)
                .Any(row => EnterWorldResponse.Parser.ParseFrom(row.World).Ready.ServerTimeMs > checked((ulong)at)))
            throw new InvalidDataException("Guild economy activation precedes an actual organization or role observation.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "guild-economy"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.GuildEconomy = GuildService.NewEconomyState(at, expectedSha256);
            foreach (var account in data.Accounts.Where(row => row.World is not null))
            {
                account.GuildEconomyRuleVersion = GuildService.EconomyVersion;
                if (account.DailyTasks is not null) DailyTaskService.MigrateGuildCounterState(account.DailyTasks);
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                if (!world.Wallet.Baseline.Currencies.Any(row => row.CurrencyId == 57)) world.Wallet.Baseline.Currencies.Add(new CurrencyBalance { CurrencyId = 57 });
                account.World = world.ToByteArray();
            }
            GuildService.ValidateEconomyState(data); return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-guild-economy", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-guild-economy", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-guild-economy <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }
}
