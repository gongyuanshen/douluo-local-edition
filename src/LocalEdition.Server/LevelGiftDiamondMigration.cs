using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public static class LevelGiftDiamondMigration
{
    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path); using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path); var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Level gift diamond activation requires the exact current save digest and positive clock.");
        var store = LocalStore.Open(path); var before = store.Read(); _ = WorldPublicationPolicy.RequireActive(before);
        if (before.LevelGiftDiamondActivation is not null) return new(false, null);
        if (before.Operations.Values.Any(r => r.CommittedAtMs > at) || before.Accounts.Where(a => a.World is not null).Any(a =>
            a.ObservedWorldInteractionAtMs > (ulong)at || EnterWorldResponse.Parser.ParseFrom(a.World).Ready.ServerTimeMs > (ulong)at) || TemporaryVipService.HasDue(before, now))
            throw new InvalidDataException("Level gift diamond activation predates a saved observation or requires normal due VIP settlement first.");
        _ = LevelGiftDiamondCatalog.Shared; var audit = before.FormationReceiptAudit!;
        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "level-gift-diamond"), now);
        store.CopyFormationAuthorityTo(backup); _ = LocalStore.Open(backup); store.BindTemporaryVipClock(new ActivationClock(now));
        store.Commit(data =>
        {
            var state = new PremiumRouletteActivation(LevelGiftDiamondProtocol.Version, LevelGiftDiamondCatalog.SourceSha256, expectedSha256, at,
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.LevelGiftDiamondActivation = state with { Signature = Convert.ToHexString(Sign(data, state)) }; return true;
        });
        return new(true, backup);
    }
    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-level-gift-diamond", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-level-gift-diamond", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-level-gift-diamond <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow))); return true;
    }
    internal static void ValidateState(SaveData data)
    {
        if (data.LevelGiftDiamondActivation is not { } state)
        {
            if (data.Operations.Values.Any(LevelGiftService.IsDiamondReceipt)) throw new InvalidDataException("Level gift diamond receipt lacks independent activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || state.Version != LevelGiftDiamondProtocol.Version || state.SourceSha256 != LevelGiftDiamondCatalog.SourceSha256 ||
            !Hex(state.BeforeSaveSha256) || state.AtMs <= 0 || state.BeforeAuditCount < 0 || state.BeforeAuditCount > audit.CurrentReceipts.Length ||
            state.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.BeforeAuditCount]) || !Hex(state.Signature) ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Level gift diamond activation differs from its exact signed contract or prior receipt prefix.");
        HashSet<(ulong Owner, uint Tier)> bought = []; var last = new Dictionary<ulong, long>();
        for (var i = 0; i < audit.CurrentReceipts.Length; i++)
        {
            var row = audit.CurrentReceipts[i]; var operation = data.Operations[row.OperationKey];
            if (!LevelGiftService.IsDiamondReceipt(operation)) continue;
            LevelGiftService.ValidateDiamondOperation(operation, row.OperationKey, row.Command);
            if (i < state.BeforeAuditCount || operation.CommittedAtMs < state.AtMs || operation.CommittedAtMs < last.GetValueOrDefault(row.AccountId) ||
                !bought.Add((row.AccountId, operation.LevelGiftDiamondPurchase!.TierId)))
                throw new InvalidDataException("Level gift diamond receipt crosses activation or repeats a lifetime tier.");
            last[row.AccountId] = operation.CommittedAtMs;
        }
    }
    private static bool Hex(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, PremiumRouletteActivation state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Level gift diamond activation requires independent paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
    private sealed class ActivationClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
}
