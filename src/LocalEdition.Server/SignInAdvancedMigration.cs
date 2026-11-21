using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Task.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SignInAdvancedActivation(string Version, string ContractSha256, string BeforeSaveSha256, long AtMs,
    int BeforeAuditCount, string BeforeAuditSha256, string Signature);

public sealed record SignInAdvancedClaim(string QualifierKey, string QualifierSha256, uint BusinessDay, uint RewardSet, uint Day,
    ulong[] BeforeBalances);

public static class SignInAdvancedMigration
{
    public const string Version = "SI-advanced-v1";
    public const string QualifierFormat = "SI-advanced-qualifier-v1";
    public const string ClaimFormat = "SI-advanced-claim-v1";
    private const string ContractSha256 = "0DBC878A7D56974997968F099EE4A3970568A7A7A9063B8F089580FAB7BD6EE3";
    internal const uint QualificationBox = 1001;

    public static GuildMigrationResult Apply(string path, string expectedSha256, DateTimeOffset now)
    {
        path = Path.GetFullPath(path);
        using var lease = LocalStore.AcquireWriterLease(path);
        var bytes = File.ReadAllBytes(path);
        var at = now.ToUnixTimeMilliseconds();
        if (FormationReceiptPolicy.Hash(bytes) != expectedSha256 || at <= 0)
            throw new InvalidDataException("Advanced sign-in activation requires the exact current save SHA256 and a positive clock.");
        var store = LocalStore.Open(path);
        var before = store.Read();
        FormationReceiptPolicy.RequireCurrent(before);
        if (before.SignInAdvancedActivation is not null) return new(false, null);
        var audit = before.FormationReceiptAudit!;
        if (before.Operations.Values.Any(operation => operation.CommittedAtMs > at) || before.Accounts.Any(account =>
            account.ObservedWorldInteractionAtMs > (ulong)at || account.DailyTasks is { } tasks &&
            string.CompareOrdinal(tasks.BusinessDay, SignInAdvancedProtocol.TaskDay(at)) > 0))
            throw new InvalidDataException("Advanced sign-in activation must follow the saved activity and task observations.");

        var backup = SaveManagement.WriteExactBackup(bytes, Path.Combine(Path.GetDirectoryName(path)!, "backups", "sign-in-advanced"), now);
        store.CopyFormationAuthorityTo(backup);
        _ = LocalStore.Open(backup);
        store.Commit(data =>
        {
            var activation = new SignInAdvancedActivation(Version, ContractSha256, expectedSha256, at,
                audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts), "");
            data.SignInAdvancedActivation = activation with { Signature = Convert.ToHexString(Sign(data, activation)) };
            return true;
        });
        return new(true, backup);
    }

    public static bool TryRun(string[] args)
    {
        if (!args.Contains("--migrate-signin-advanced", StringComparer.Ordinal)) return false;
        if (args is not ["--migrate-signin-advanced", var path, var sha] || string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(sha))
            throw new ArgumentException("Expected --migrate-signin-advanced <explicit-save> <current-sha256>.");
        Console.WriteLine(JsonSerializer.Serialize(Apply(path, sha, DateTimeOffset.UtcNow)));
        return true;
    }

    internal static bool ShouldProtectQualifier(SaveData data, uint definitionId, long committedAtMs)
    {
        if (definitionId != QualificationBox || data.SignInAdvancedActivation is not { } activation) return false;
        if (committedAtMs < activation.AtMs)
            throw new InvalidDataException("Advanced sign-in qualification clock predates activation.");
        return true;
    }

    internal static bool IsReceipt(OperationRecord operation) =>
        operation.ReceiptFormat is QualifierFormat or ClaimFormat || operation.SignInAdvancedClaim is not null;

    internal static void ValidateState(SaveData data)
    {
        if (data.SignInAdvancedActivation is not { } activation)
        {
            if (data.Accounts.Any(account => account.AdvancedSignInState is not null) || data.Operations.Values.Any(IsReceipt))
                throw new InvalidDataException("Advanced sign-in history requires its explicit activation.");
            return;
        }

        if (data.FormationReceiptAudit is not { } audit || activation.Version != Version || activation.ContractSha256 != ContractSha256 ||
            !Hex(activation.BeforeSaveSha256) || activation.AtMs <= 0 || activation.BeforeAuditCount < 0 ||
            activation.BeforeAuditCount > audit.CurrentReceipts.Length ||
            activation.BeforeAuditSha256 != FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts[..activation.BeforeAuditCount]) ||
            !Hex(activation.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, activation), Convert.FromHexString(activation.Signature)))
            throw new InvalidDataException("Advanced sign-in activation does not match its signed prior receipt prefix.");

        Dictionary<(ulong Account, uint Day), string> qualifications = [];
        Dictionary<ulong, (uint Claims, uint Day)> progress = [];
        for (var i = 0; i < audit.CurrentReceipts.Length; i++)
        {
            var entry = audit.CurrentReceipts[i];
            var operation = data.Operations[entry.OperationKey];
            if (!IsReceipt(operation)) continue;
            if (i < activation.BeforeAuditCount || operation.CommittedAtMs < activation.AtMs)
                throw new InvalidDataException("Advanced sign-in receipt predates explicit activation.");
            var day = SignInAdvancedProtocol.BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs));
            if (operation.ReceiptFormat == QualifierFormat)
            {
                if (!qualifications.TryAdd((entry.AccountId, day), entry.OperationKey))
                    throw new InvalidDataException("Advanced sign-in has repeated qualifications for one role and business day.");
                continue;
            }
            var previous = progress.GetValueOrDefault(entry.AccountId);
            var (rewardSet, row) = SignInService.AdvancedPosition(previous.Claims);
            if (operation.SignInAdvancedClaim is not { } fact || fact.BusinessDay != day || previous.Day >= day ||
                fact.RewardSet != rewardSet || fact.Day != row ||
                !qualifications.TryGetValue((entry.AccountId, day), out var qualifier) || fact.QualifierKey != qualifier ||
                fact.QualifierSha256 != FormationReceiptPolicy.RecordHash(data.Operations[qualifier]))
                throw new InvalidDataException("Advanced sign-in claim lacks its ordered same-day signed qualification or next source row.");
            progress[entry.AccountId] = (checked(previous.Claims + 1), day);
        }

        foreach (var account in data.Accounts)
        {
            var previous = progress.GetValueOrDefault(account.AccountId);
            if (previous.Claims == 0 ? account.AdvancedSignInState is not null :
                account.World is null || account.AdvancedSignInState is not { } state ||
                state.TotalClaims != previous.Claims || state.LastClaimBusinessDay != previous.Day)
                throw new InvalidDataException("Advanced sign-in progress differs from the role's signed claim history.");
        }
    }

    internal static void ValidateOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsReceipt(operation)) return;
        if (operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Advanced sign-in receipt has no exact acquisition resource source.");
        if (operation.ReceiptFormat == QualifierFormat && command == (ushort)CommandId.ClaimTaskReward && operation.SignInAdvancedClaim is null)
        {
            var box = ClaimTaskRewardResponse.Parser.ParseFrom(operation.Response);
            if (operation.TaskRuleVersion != TaskCatalog.Version || operation.TaskSourceSha256 != TaskCatalog.ManifestSha256 ||
                box.DefinitionId != QualificationBox || !MatchesKey(box.OperationId, key) || box.Replayed || box.Grant is null ||
                box.View is not { DailyScore: >= 30 } view || view.DailyBusinessDay != SignInAdvancedProtocol.TaskDay(operation.CommittedAtMs))
                throw new InvalidDataException("Advanced sign-in qualification requires the exact successful task1001 result and commit day.");
            var rows = view.ScoreBoxes.Where(row => row.Definition?.DefinitionId == QualificationBox).ToArray();
            if (rows.Length != 1 || rows[0] is not { State: 3, Definition: { GroupType: 2, Target: 30 } } ||
                !rows[0].Rewards.Select(row => (row.RewardType, row.DefinitionId, row.Quantity)).SequenceEqual(
                    box.Grant.Rewards.Select(row => (row.RewardType, row.DefinitionId, row.Quantity))))
                throw new InvalidDataException("Advanced sign-in qualification is missing the real claimed 30-point box and reward.");
            return;
        }

        if (operation.ReceiptFormat != ClaimFormat || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.SignInAdvancedClaim is not { RewardSet: >= 1 and <= 2, Day: >= 1 and <= 30, BeforeBalances.Length: > 0 } fact ||
            operation.SignInRuleVersion != SignInCatalog.Version || operation.SignInSourceSha256 != SignInCatalog.ManifestSha256)
            throw new InvalidDataException("Advanced sign-in receipt format, command or source is invalid.");
        var result = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var committedAt = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        var request = new ExecuteActivityActionRequest
        {
            OpId = result.OpId, ActivityId = SignInService.ActivityId, WindowId = SignInService.WindowId,
            ActionKind = ActivityActionKind.SignInAdvanced, ActionId = 1, TargetType = fact.Day,
            RuleId = SignInAdvancedProtocol.Quote(committedAt), Quantity = 1
        };
        if (!MatchesKey(result.OpId, key) || result.ActivityId != request.ActivityId || result.WindowId != request.WindowId ||
            result.ActionKind != request.ActionKind || result.ActionId != 1 || result.ActionCount != 1 || result.TargetType != fact.Day ||
            result.RuleId != request.RuleId || result.Replayed || result.Grant is null ||
            result.SignIn is not { AdvancedDays.Count: 30, RouletteDrawn: false, RouletteRechargeReached: false } signIn ||
            signIn.AdvancedRewardSet != fact.RewardSet || signIn.AdvancedCurrentDay != fact.Day ||
            signIn.AdvancedDays[(int)fact.Day - 1] is not { State: 2 } claimed || claimed.Day != fact.Day ||
            SignInAdvancedProtocol.ReadVersion(signIn) != Version || operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()))
            throw new InvalidDataException("Advanced sign-in receipt does not match its original claim request, grant and postclaim projection.");
    }

    private static bool MatchesKey(ByteString operationId, string key) => operationId.Length == 16 &&
        key.EndsWith("/" + Convert.ToHexString(operationId.Span), StringComparison.Ordinal);

    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static byte[] Sign(SaveData data, SignInAdvancedActivation activation) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Advanced sign-in activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(activation with { Signature = "" }));
}
