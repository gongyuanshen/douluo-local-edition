using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed record UserBarrageMigrationResult(bool Applied, string? BackupPath);

public static class UserBarrageMigration
{
    public static UserBarrageMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path); var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("User-barrage activation requires the exact current save SHA256 and positive clock.");
        var store = LocalStore.Open(path); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before);
        if (before.UserBarrages is not null) { UserBarrageService.ValidateState(before); return new(false, null); }
        if (before.Operations.Any(pair => UserBarrageService.IsReceipt(pair.Value) || pair.Key.Split('/') is [_, "135", _]))
            throw new InvalidDataException("User-barrage activation requires a wholly empty unactivated135 history.");
        if (before.Accounts.Where(account => account.World is not null).Any(account =>
            EnterWorldResponse.Parser.ParseFrom(account.World).Ready.ServerTimeMs > checked((ulong)at) || account.ObservedWorldInteractionAtMs > checked((ulong)at)))
            throw new InvalidDataException("User-barrage activation time precedes an actual saved world observation.");
        if (TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Settle due temporary-VIP layers through the normal service before capturing the user-barrage activation SHA256.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "user-barrage"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        // An existing temporary-VIP domain must settle against this explicit activation timestamp.
        store.BindTemporaryVipClock(new MigrationClock(now));
        store.Commit(data =>
        {
            data.UserBarrages = new() { Version = UserBarrageService.Version, ActivatedAtMs = at, ObservedAtMs = at,
                ActivationBeforeSha256 = expectedSha256 };
            UserBarrageService.ValidateState(data); return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--activate-user-barrage", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-user-barrage", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --activate-user-barrage <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }

    private sealed class MigrationClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
