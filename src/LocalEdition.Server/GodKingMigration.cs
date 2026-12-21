using System.Text.Json;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GodKingMigrationResult(bool Applied, string? BackupPath);
public static class GodKingMigration
{
    public static GodKingMigrationResult Apply(string path, string expectedSha256, string catalogRoot, DateTimeOffset now)
    {
        _ = new GodKingCatalog(catalogRoot); path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path); var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0) throw new InvalidDataException("GodKing activation requires the exact stopped-save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now); var before = store.Read(); FormationReceiptPolicy.RequireCurrent(before); ArenaService.RequireCurrent(before);
        if (before.GodKing is not null)
        {
            new ArenaService(store, TimeProvider.System, catalogRoot, _ => throw new InvalidDataException("GodKing validation cannot draw rewards."), _ => throw new InvalidDataException("GodKing validation cannot draw battle entropy.")).ValidateGodKingSourceReceipts(before);
            return new(false, null);
        }
        if (before.Operations.Values.Any(x => ArenaService.IsGodKingReceipt(x) || x.GodKingReceipt is not null)) throw new InvalidDataException("GodKing receipts without their original domain cannot be reconstructed by migration.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "god-king"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            data.GodKing = ArenaService.NewGodKingWorld(now.ToUnixTimeMilliseconds(), expectedSha256);
            foreach (var account in data.Accounts.Where(x => x.World is not null))
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                var balances = world.Wallet.Baseline.Currencies.Where(x => x.CurrencyId == 93).ToArray();
                if (balances.Length > 1 || balances.Length == 1 && balances[0].Balance != 0) throw new InvalidDataException("Unactivated GodKing has a duplicate or unexplained nonzero currency93 balance.");
                if (balances.Length == 0) world.Wallet.Baseline.Currencies.Add(new CurrencyBalance { CurrencyId = 93, Balance = 0 });
                account.World = world.ToByteArray();
            }
            return true;
        });
        return new(true, backup);
    }
    public static bool TryRun(string[] args, string catalogRoot)
    {
        if (!args.Contains("--activate-god-king", StringComparer.Ordinal)) return false;
        if (args is not ["--activate-god-king", var path, var hash] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(hash)) throw new ArgumentException("Expected --activate-god-king <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, hash, catalogRoot, DateTimeOffset.UtcNow))); return true;
    }
}
