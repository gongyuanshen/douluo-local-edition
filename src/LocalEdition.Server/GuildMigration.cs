using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record GuildMigrationResult(bool Applied, string? BackupPath);
public static class GuildMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Guild activation requires the exact current save SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before);
        if (before.Guilds is not null) { GuildService.ValidateState(before); return new(false, null); }
        if (before.Operations.Any(pair => GuildService.IsReceipt(pair.Value) || pair.Key.Split('/') is [_, var command, _] && ushort.TryParse(command, out var number) && GuildService.IsMutation(number)) ||
            before.Accounts.Where(row => row.World is not null).Any(row => EnterWorldResponse.Parser.ParseFrom(row.World).Guild.Snapshot.Membership.GuildId != 0))
            throw new InvalidDataException("Guild activation cannot infer historical guilds or relabel existing organization operations.");
        var at = now.ToUnixTimeMilliseconds();
        if (before.Accounts.Where(row => row.World is not null).Any(row => EnterWorldResponse.Parser.ParseFrom(row.World).Ready.ServerTimeMs > checked((ulong)at)))
            throw new InvalidDataException("Guild activation time precedes an actual role observation.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "guild"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data => { data.Guilds = GuildService.NewState(at, expectedSha256); GuildService.ValidateState(data); return true; });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-guild", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-guild", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-guild <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }
}
