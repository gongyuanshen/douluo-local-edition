using System.Text.Json;
using DLHH.Protocol.PartnerDevelopment.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public static class GuildResearchMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path); using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Research activation requires the exact current save SHA256 and positive actual clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before);
        GuildService.ValidateState(before); GuildService.ValidateEconomyState(before);
        if (before.GuildResearch is not null) { GuildResearchService.ValidateState(before); return new(false,null); }
        if (before.Guilds is null || before.GuildEconomy is null)
            throw new InvalidDataException("Explicit original guild organization and economy are required before research activation.");
        if (before.Operations.Values.Any(GuildResearchService.IsReceipt))
            throw new InvalidDataException("Research activation cannot infer or relabel previous research actions.");
        var at = now.ToUnixTimeMilliseconds();
        if (at < before.Guilds.ObservedAtMs || at < before.GuildEconomy.ObservedAtMs || before.Accounts.Where(account => account.World is not null)
                .Any(account => WorldService.ReadSavedWorld(account).Ready.ServerTimeMs > checked((ulong)at)))
            throw new InvalidDataException("Research activation precedes an actual organization, economy or role observation.");
        var backup = SaveManagement.WriteExactBackup(original,Path.Combine(Path.GetDirectoryName(path)!,"backups","guild-research"),now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.GuildResearch = GuildResearchService.NewState(at,expectedSha256,data.GuildEconomy!.NextSequence);
            foreach (var account in data.Accounts.Where(account => account.World is not null))
            {
                account.GuildResearchRuleVersion = GuildResearchService.Version;
                var world = GuildResearchEffects.Bind(WorldService.ReadSavedWorld(account),GuildResearchEffects.Capture(data,account.AccountId));
                account.World = world.ToByteArray();
            }
            GuildResearchService.ValidateState(data); return true;
        });
        return new(true,backup);
    }
    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-guild-research",StringComparer.Ordinal)) return false;
        if (args is not ["--activate-guild-research",var path,var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-guild-research <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path,sha,DateTimeOffset.UtcNow))); return true;
    }
}
