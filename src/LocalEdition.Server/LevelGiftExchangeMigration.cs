using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.SoulBone.V1;

namespace LocalEdition.Server;

public sealed record LevelGiftExchangeOpening(ulong AccountId, uint BeforeLevel, uint AfterLevel, long AtMs, uint[] Tiers,
    string? SourceKey, string? SourceRecordSha256);

public sealed record LevelGiftExchangeState(string Version, string ContractSha256, string SourceSha256, string BeforeSaveSha256,
    long ActivatedAtMs, int BeforeAuditCount, string BeforeAuditSha256, LevelGiftExchangeOpening[] Openings, string Signature);

public static class LevelGiftExchangeMigration
{
    public const string Version = "LG-exchange-72h-v1";
    private const string ContractSha256 = "DB892665ADDF81F93429FB855C14CE3AD7833BCB213D8A5B4C37B6904CF3B2CA";

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var original = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(original) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Level-gift exchange activation requires the exact save SHA256 and a positive clock.");
        var store = MigrationStoreLoader.OpenForMigration(path, now);
        var before = store.Read();
        _ = WorldPublicationPolicy.RequireActive(before);
        if (before.LevelGiftExchange is not null) return new(false, null);
        if (before.ResourceRulesVersion != BanxiaResourceCatalog.Version || before.Operations.Values.Any(operation => operation.CommittedAtMs > at) ||
            before.Accounts.Any(account => account.ObservedWorldInteractionAtMs > (ulong)at))
            throw new InvalidDataException("Level-gift exchange activation requires current resource rules and the latest actual role/operation clock.");
        var openings = new List<LevelGiftExchangeOpening>();
        foreach (var role in before.Accounts.Where(account => account.World is not null).OrderBy(account => account.AccountId))
        {
            var level = WorldService.ReadSavedWorld(role).Profile.Baseline.Role.Level;
            var tiers = Reached(0, level, []);
            if (tiers.Length != 0) openings.Add(new(role.AccountId, 0, level, at, tiers, null, null));
        }
        var audit = before.FormationReceiptAudit!;
        var backup = SaveManagement.WriteExactBackup(original, Path.Combine(Path.GetDirectoryName(path)!, "backups", "level-gift-exchange"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var state = new LevelGiftExchangeState(Version, ContractSha256, LevelGiftExchangeCatalog.SourceSha256, expectedSha256, at,
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), openings.ToArray(), "");
            data.LevelGiftExchange = Seal(data, state);
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-level-gift-exchange", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-level-gift-exchange", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-level-gift-exchange <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static void ObserveProgress(SaveData prior, SaveData pending)
    {
        if (prior.LevelGiftExchange is null || pending.LevelGiftExchange is not { } state || pending.Operations.Count <= prior.Operations.Count) return;
        var sources = pending.Operations.Where(pair => !prior.Operations.ContainsKey(pair.Key))
            .Select(pair => (pair.Key, pair.Value, Parts: pair.Key.Split('/')))
            .Where(row => row.Parts.Length == 3 && IsProgressionCommand(row.Parts[1]))
            .GroupBy(row => ulong.Parse(row.Parts[0], NumberStyles.None, CultureInfo.InvariantCulture));
        var appended = new List<LevelGiftExchangeOpening>();
        foreach (var group in sources)
        {
            var oldAccount = WorldService.RequireAccount(prior, group.Key);
            var newAccount = WorldService.RequireAccount(pending, group.Key);
            var before = WorldService.ReadSavedWorld(oldAccount).Profile.Baseline.Role.Level;
            var after = WorldService.ReadSavedWorld(newAccount).Profile.Baseline.Role.Level;
            if (before >= after) continue;
            var history = state.Openings.Where(opening => opening.AccountId == group.Key).ToArray();
            var tiers = Reached(before, after, history.SelectMany(opening => opening.Tiers).ToHashSet());
            if (tiers.Length == 0) continue;
            var source = group.Single();
            var at = source.Value.CommittedAtMs;
            if (at < state.ActivatedAtMs || history.Any(opening => opening.AtMs > at) || ResponseLevel(source.Parts[1], source.Value) != after)
                throw new InvalidDataException("Level-gift exchange opening does not match the actual progression commit clock or resulting level.");
            appended.Add(new(group.Key, before, after, at, tiers, source.Key, FormationReceiptPolicy.RecordHash(source.Value)));
        }
        if (appended.Count > 0) pending.LevelGiftExchange = Seal(pending, state with { Openings = [.. state.Openings, .. appended] });
    }

    internal static LevelGiftExchangeOpening? Window(LevelGiftExchangeState state, ulong owner, uint tier) =>
        state.Openings.SingleOrDefault(opening => opening.AccountId == owner && opening.Tiers.Contains(tier));

    internal static void ValidateState(SaveData data)
    {
        if (data.LevelGiftExchange is not { } state)
        {
            if (data.Operations.Values.Any(LevelGiftService.IsExchangeReceipt))
                throw new InvalidDataException("Level-gift exchange receipts require their independent signed activation.");
            return;
        }
        if (data.FormationReceiptAudit is not { } audit || state.Version != Version || state.ContractSha256 != ContractSha256 ||
            state.SourceSha256 != LevelGiftExchangeCatalog.SourceSha256 || !Hex(state.BeforeSaveSha256) || state.ActivatedAtMs <= 0 ||
            state.BeforeAuditCount < 0 || state.BeforeAuditCount > audit.CurrentReceipts.Length ||
            state.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..state.BeforeAuditCount]) || state.Openings is null ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("Level-gift exchange state does not match its signed before-save and opening history.");

        var roles = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet();
        var seen = new Dictionary<ulong, (HashSet<uint> Tiers, long At)>();
        var initialOwners = new HashSet<ulong>();
        var sourceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var opening in state.Openings)
        {
            if (!seen.TryGetValue(opening.AccountId, out var previous)) previous = ([], state.ActivatedAtMs);
            if (!roles.Contains(opening.AccountId) || opening.AfterLevel is < 1 or > 180 || opening.BeforeLevel >= opening.AfterLevel ||
                opening.AtMs < previous.At || opening.Tiers is not { Length: > 0 } ||
                !opening.Tiers.SequenceEqual(Reached(opening.BeforeLevel, opening.AfterLevel, previous.Tiers)))
                throw new InvalidDataException("Level-gift exchange opening has a repeated tier, wrong role/level or retrograde clock.");
            if (opening.SourceKey is null)
            {
                if (opening.SourceRecordSha256 is not null || opening.AtMs != state.ActivatedAtMs || opening.BeforeLevel != 0 ||
                    !initialOwners.Add(opening.AccountId) || previous.Tiers.Count != 0)
                    throw new InvalidDataException("Existing level-gift opening is detached from the exact explicit activation.");
            }
            else
            {
                var parts = opening.SourceKey.Split('/');
                if (opening.BeforeLevel == 0 || parts.Length != 3 || parts[0] != opening.AccountId.ToString(CultureInfo.InvariantCulture) ||
                    !IsProgressionCommand(parts[1]) || !sourceKeys.Add(opening.SourceKey) ||
                    !data.Operations.TryGetValue(opening.SourceKey, out var operation) || operation.CommittedAtMs != opening.AtMs ||
                    FormationReceiptPolicy.RecordHash(operation) != opening.SourceRecordSha256 || ResponseLevel(parts[1], operation) != opening.AfterLevel)
                    throw new InvalidDataException("Level-gift exchange opening lacks its immutable actual progression receipt.");
            }
            previous.Tiers.UnionWith(opening.Tiers);
            seen[opening.AccountId] = (previous.Tiers, opening.AtMs);
        }

        HashSet<(ulong Owner, uint Tier, uint Choice)> purchases = [];
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var receipt = audit.CurrentReceipts[index];
            var operation = data.Operations[receipt.OperationKey];
            if (!LevelGiftService.IsExchangeReceipt(operation)) continue;
            if (index < state.BeforeAuditCount || operation.LevelGiftExchangePurchase is not { } fact ||
                Window(state, receipt.AccountId, fact.TierId) is not { } opening ||
                opening.AtMs != fact.OpenedAtMs || fact.EndsAtMs != checked(opening.AtMs + LevelGiftExchangeCatalog.WindowMs) ||
                operation.CommittedAtMs < fact.OpenedAtMs || operation.CommittedAtMs >= fact.EndsAtMs ||
                !purchases.Add((receipt.AccountId, fact.TierId, fact.Choice)))
                throw new InvalidDataException("Level-gift exchange receipt violates its signed window or permanent per-row limit.");
        }
    }

    private static bool IsProgressionCommand(string command) => command is "33" or "48" or "61" or "62" or "117";

    private static uint ResponseLevel(string command, OperationRecord operation) => command switch
    {
        "33" => DungeonService.ProgressionReceiptLevel(operation, 33),
        "48" => RobSoulBoneResponse.Parser.ParseFrom(operation.Response).LootMutation.PlayerLevel,
        "61" or "62" => ArenaCommit.Parser.ParseFrom(BattleResult.Parser.ParseFrom(operation.Response).StateOps).PlayerLevel,
        "117" => DungeonService.ProgressionReceiptLevel(operation, 117),
        _ => throw new InvalidDataException("Level-gift exchange opening references a command that does not grant source experience.")
    };

    private static uint[] Reached(uint before, uint after, HashSet<uint> existing) => LevelGiftExchangeCatalog.Shared.Tiers
        .Where(tier => tier.Level > before && tier.Level <= after && !existing.Contains(tier.TierId)).Select(tier => tier.TierId).ToArray();

    private static LevelGiftExchangeState Seal(SaveData data, LevelGiftExchangeState state) => state with { Signature = Convert.ToHexString(Sign(data, state)) };
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, LevelGiftExchangeState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Level-gift exchange activation requires its independent paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
}
