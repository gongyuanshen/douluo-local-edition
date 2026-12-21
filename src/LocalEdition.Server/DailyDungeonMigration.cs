using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record DailyDungeonActivation(string Version, string SourceSha256, string ActorSha256, string BeforeSaveSha256,
    long AtMs, int PriorCount, string PriorSha256, string Signature);

public static class DailyDungeonMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Daily Type3 activation requires the exact save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.DailyDungeon is not null) return new(false, null);
        if (before.ResourceRulesVersion != BanxiaResourceCatalog.Version ||
            before.Operations.Values.Any(operation => operation.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Daily Type3 activation requires current recovery rules and the latest role/operation clock.");

        if (before.Accounts.Where(account => account.World is not null).Any(account => WorldService.ReadSavedWorld(account)
            .StageProgress.SelectMany(block => block.BaselineChunk.Chapters).Any(chapter => chapter.ChapterId == DailyDungeonCatalog.ChapterId)))
            throw new InvalidDataException("Existing Type3 progress cannot be imported without an authenticated battle source.");

        var audit = before.FormationReceiptAudit!;
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "daily-dungeon"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var activation = new DailyDungeonActivation(DailyDungeonCatalog.Version, DailyDungeonCatalog.SourceSha256, DailyDungeonCatalog.ActorSha256,
                expectedSha256, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.DailyDungeon = activation with { Signature = Convert.ToHexString(Sign(data, activation)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-daily-dungeon", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-daily-dungeon", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-daily-dungeon <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void Validate(SaveData data)
    {
        if (data.DailyDungeon is not { } state)
        {
            if (data.Operations.Values.Any(DailyDungeonService.IsReceipt))
                throw new InvalidDataException("Daily Type3 receipts require explicit activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || state.Version != DailyDungeonCatalog.Version ||
            state.SourceSha256 != DailyDungeonCatalog.SourceSha256 || state.ActorSha256 != DailyDungeonCatalog.ActorSha256 ||
            !Hex(state.BeforeSaveSha256) || state.AtMs <= 0 || state.PriorCount < 0 || state.PriorCount > audit.CurrentReceipts.Length ||
            state.PriorSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.PriorCount]) || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Daily Type3 activation differs from its independent signed source or before-save prefix.");
    }

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, DailyDungeonActivation state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Daily Type3 activation requires an independent paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
}
