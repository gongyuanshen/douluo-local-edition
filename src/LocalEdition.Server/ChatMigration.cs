using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record ChatMigrationResult(bool Applied, string? BackupPath);
public static class ChatMigration
{
    public static ChatMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Chat activation requires the exact current save SHA256 and positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before);
        if (before.Chat is not null) { ChatService.ValidateState(before); return new(false, null); }
        if (before.FriendEnergy is null || before.Forbidden is null || before.Operations.Any(pair => ChatService.IsReceipt(pair.Value) || pair.Key.Split('/') is [_, "133", _]))
            throw new InvalidDataException("Chat activation requires real existing friendship/blacklists and a wholly empty unactivated chat domain.");
        var at = now.ToUnixTimeMilliseconds();
        if (before.Accounts.Where(row => row.World is not null).Any(row => EnterWorldResponse.Parser.ParseFrom(row.World).Ready.ServerTimeMs > checked((ulong)at)))
            throw new InvalidDataException("Chat activation time precedes an actual saved world observation.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "chat"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.Chat = new() { Version = ChatService.Version, ActivatedAtMs = at, ObservedAtMs = at, ActivationBeforeSha256 = expectedSha256 };
            ChatService.ValidateState(data); return true;
        });
        return new(true, backup);
    }
    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-chat", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-chat", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-chat <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }
}
