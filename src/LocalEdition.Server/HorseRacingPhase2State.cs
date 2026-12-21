using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record HorseRacingPhase2State(string ItemsVersion, string ChatVersion, string SourceSha256,
    string BeforeSaveSha256, long ActivatedAtMs, int PriorCount, string PriorSha256, string Signature);

public sealed record HorseRacingExtra(uint WindowId, int Sequence, byte[] Request, byte[] BeforeWorld,
    string AfterWorldSha256, int DrawBound, int Sample, int EventKey, int Squares);

public static class HorseRacingPhase2Migration
{
    public const string ItemsVersion = "HR-items-v1";
    public const string ChatVersion = "HR-chat-v1";
    public const string SourceSha256 = "4E6AB11AF60BA4FC539DE022D38CABB13643208B0B1A00026C01E36D2F2A0FC6";

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || now.ToUnixTimeMilliseconds() <= 0)
            throw new InvalidDataException("Horse racing phase2 activation requires the exact paired save and a positive timestamp.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        if (before.HorseRacingPhase2 is not null) return new(false, null);
        _ = WorldPublicationPolicy.RequireActive(before);
        FormationReceiptPolicy.RequireCurrent(before);
        HorseRacingService.ValidateSourceReceipts(before);
        var at = now.ToUnixTimeMilliseconds();
        if (before.HorseRacing is not { } racing || before.FriendEnergy is null || at < racing.ActivatedAtMs ||
            racing.Settlements.Any(row => row.AtMs > at) || before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Horse racing phase2 requires the actual race, directed blacklist and latest signed clock.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "horse-racing-phase2"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var rows = data.FormationReceiptAudit!.CurrentReceipts;
            var state = new HorseRacingPhase2State(ItemsVersion, ChatVersion, SourceSha256, expectedSha256, at,
                rows.Length, FormationReceiptPolicy.RegistryHash(rows), "");
            data.HorseRacingPhase2 = state with { Signature = Convert.ToHexString(Sign(data, state)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-horse-racing-phase2", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-horse-racing-phase2", var path, var sha])
            throw new ArgumentException("Expected --migrate-horse-racing-phase2 <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void Validate(SaveData data)
    {
        if (data.HorseRacingPhase2 is not { } state)
        {
            if (data.Operations.Values.Any(HorseRacingService.IsPhase2Receipt))
                throw new InvalidDataException("Horse racing phase2 receipts require explicit signed activation.");
            return;
        }
        if (data.HorseRacing is not { } race || data.FriendEnergy is null || data.FormationReceiptAudit is not { } audit ||
            state.ItemsVersion != ItemsVersion || state.ChatVersion != ChatVersion || state.SourceSha256 != SourceSha256 ||
            !Hex(state.BeforeSaveSha256) || state.ActivatedAtMs < race.ActivatedAtMs || state.PriorCount < race.PriorCount ||
            state.PriorCount > audit.CurrentReceipts.Length ||
            state.PriorSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.PriorCount]) ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Horse racing phase2 activation does not match the paired signed ledger.");
    }

    internal static bool Enabled(SaveData data, HorseRacingWindow window) =>
        data.HorseRacingPhase2 is { } state && window.PrepareAt.ToUnixTimeMilliseconds() >= state.ActivatedAtMs;

    private static byte[] Sign(SaveData data, HorseRacingPhase2State state) => HMACSHA256.HashData(HorseRacingMigration.Authority(data),
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
