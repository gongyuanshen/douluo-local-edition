using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record FunAnswerState(string Version, string SourceSha256, string BeforeSaveSha256, long ActivatedAtMs,
    int PriorCount, string PriorSha256, FunAnswerSettlement[] Settlements, string Signature);
public sealed record FunAnswerSettlement(uint RoundId, long CommittedAtMs, FunAnswerPlacement[] Placements);
public sealed record FunAnswerPlacement(ulong AccountId, string Name, uint AvatarId, uint Level, uint Score,
    long FinalScoreAtMs, uint Rank, ulong MailId, byte[] Mail);
public sealed record FunAnswerReceipt(uint RoundId, uint Slot, uint QuestionId, uint Choice, long AtMs, string Name,
    uint AvatarId, uint Level, uint Points, uint Score, uint? AwardIndex, byte[] Request, byte[] BeforeWorld, byte[] BeforePartners, string AfterWorldSha256);

public static class FunAnswerMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Quiz activation requires the exact current pair and timestamp.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.FunAnswer is not null) return new(false, null);
        if (before.ResourceRulesVersion != BanxiaResourceCatalog.Version || before.FriendEnergy is null ||
            before.Operations.Values.Any(row => row.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Quiz activation requires current resources and clock.");
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "fun-answer"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var rows = data.FormationReceiptAudit!.CurrentReceipts;
            data.FunAnswer = Seal(data, new(FunAnswerRules.Version, FunAnswerRules.SourceSha256, expectedSha256, at,
                rows.Length, FormationReceiptPolicy.RegistryHash(rows), [], ""));
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-fun-answer", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-fun-answer", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-fun-answer <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static FunAnswerState Seal(SaveData data, FunAnswerState state) => state with { Signature = Convert.ToHexString(Sign(data, state)) };

    internal static void Validate(SaveData data)
    {
        if (data.FunAnswer is not { } state)
        {
            if (data.Operations.Values.Any(FunAnswerService.IsReceipt))
                throw new InvalidDataException("Quiz receipt lacks explicit paired activation.");
            return;
        }
        if (data.FriendEnergy is null || data.FormationReceiptAudit is not { } audit || state.Version != FunAnswerRules.Version || state.SourceSha256 != FunAnswerRules.SourceSha256 ||
            !Hex(state.BeforeSaveSha256) || state.ActivatedAtMs <= 0 || state.PriorCount < 0 || state.PriorCount > audit.CurrentReceipts.Length ||
            state.PriorSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.PriorCount]) || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Quiz activation and settlement require the exact signed source and receipt prefix.");
    }

    internal static byte[] Authority(SaveData data) => (data.FormationReceiptAuthority ??
        throw new InvalidDataException("Quiz requires the paired receipt authority.")).SigningKey;
    private static byte[] Sign(SaveData data, FunAnswerState state) =>
        HMACSHA256.HashData(Authority(data), JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
