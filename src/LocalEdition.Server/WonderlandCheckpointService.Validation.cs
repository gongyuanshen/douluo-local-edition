using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public static bool IsReceipt(OperationRecord record) => record.ReceiptFormat is Version or ExpansionVersion or ContinuationVersion or RegionCompletionVersion or ExplorationVersion or RegionsVersion or ExpandedExplorationVersion or GatheringVersion || record.WonderlandCheckpointTransaction is not null;

    public static void ValidateOperation(OperationRecord record, string key, ushort command) =>
        _ = ValidateOperationCore(record, key, command);

    private static WonderlandCheckpointRole? ValidateOperationCore(OperationRecord record, string key, ushort command)
    {
        try
        {
            if (IsGatheringReceipt(record)) { ValidateGatheringOperation(record, key, command); return null; }
            if (IsRegionalReceipt(record)) { ValidateRegionalOperation(record, key, command); return null; }
            if (IsExplorationReceipt(record)) return ValidateExplorationOperation(record, key, command);
            var fact = record.WonderlandCheckpointTransaction ?? throw new InvalidDataException("Wonderland receipt lost its complete source transaction.");
            var version = VersionForSource(fact.SourceSha256);
            var legacy = version == Version;
            if (record.ReceiptFormat != version || command != 259 || fact.AccountId == 0 || fact.Request is not { Length: > 0 } ||
                fact.BeforeAccount is not { Length: > 0 } || fact.BeforeProgress is null || fact.BeforeProgress.AccountId != fact.AccountId ||
                fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) || record.CommittedAtMs <= 0 ||
                record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
                throw new InvalidDataException("Wonderland receipt command, version, owner, source or frozen prefix is invalid.");
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            var action = ParseRequest(request, version);
            if (!fact.Request.AsSpan().SequenceEqual(request.ToByteArray()))
                throw new InvalidDataException("Wonderland frozen request is not canonical protobuf.");
            if (key != Key(fact.AccountId, request.OperationId) || record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
                throw new InvalidDataException("Wonderland source request and exact operation identity disagree.");
            var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)
                ?? throw new InvalidDataException("Wonderland before-account is null.");
            if (before.AccountId != fact.AccountId || before.CreationRequestHash != fact.BeforeProgress.CreationRequestHash)
                throw new InvalidDataException("Wonderland frozen before-account belongs to a different created role.");
            var world = WorldService.ReadSavedWorld(before);
            if (fact.BeforeProgress.Completed > MaximumCheckpoint(version) ||
                fact.BeforeProgress.Box2Claimed && (legacy ? fact.BeforeProgress.Completed != 2 : fact.BeforeProgress.Completed < 2) ||
                fact.BeforeProgress.Box4Claimed && (legacy || fact.BeforeProgress.Completed < 4) ||
                fact.BeforeProgress.Box8Claimed && (version != RegionCompletionVersion || fact.BeforeProgress.Completed < 8) ||
                fact.BeforeProgress.Box10Claimed && (version != RegionCompletionVersion || fact.BeforeProgress.Completed < 10))
                throw new InvalidDataException("Wonderland frozen progress exceeds its exact receipt version.");
            RequireAction(fact.BeforeProgress, world, action, version);
            if (world.Ready.ServerTimeMs != (ulong)record.CommittedAtMs || before.ObservedWorldInteractionAtMs > (ulong)record.CommittedAtMs)
                throw new InvalidDataException("Wonderland before-account does not carry its actual accepted recovery clock.");
            var response = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
            if (response.Grant is null || response.ResultJson.IsEmpty ||
                !response.Equals(new ExecuteFeatureActionResponse { Grant = response.Grant, ResultJson = response.ResultJson }) ||
                response.Grant.Rewards.Count != (action.Action == "challenge" ? 0 : version == RegionCompletionVersion && action.BoxId == 8 ? 3 : 2))
                throw new InvalidDataException("Wonderland response lost its actual Grant or exact feature response shape.");
            if (action.Action == "claim-box")
            {
                if (fact.Battle is not null) throw new InvalidDataException("Wonderland box receipt acquired a battle.");
            }
            else
            {
                var battle = fact.Battle ?? throw new InvalidDataException("Wonderland challenge lacks its actual battle.");
                if (battle.CheckpointId != action.CheckpointId || battle.AtMs != record.CommittedAtMs ||
                    battle.BattleId != BattleId(fact.AccountId, request.OperationId) || battle.Actors is not { Length: > 0 } ||
                    battle.Draws is null || battle.Script is not { Length: > 0 } || battle.ScriptGzip is not { Length: > 0 } || battle.Result is not { Length: > 0 })
                    throw new InvalidDataException("Wonderland battle lost its real identity, actors, tape or payload.");
                var script = BattleFrozenScript.Parser.ParseFrom(battle.Script);
                var result = BattleResult.Parser.ParseFrom(battle.Result);
                using var zipped = new GZipStream(new MemoryStream(battle.ScriptGzip), CompressionMode.Decompress);
                using var raw = new MemoryStream();
                zipped.CopyTo(raw);
                if (!raw.ToArray().AsSpan().SequenceEqual(battle.Script) || script.BattleId != battle.BattleId ||
                    script.Events.Count == 0 || script.Events[0].Started is not { BattleType: 28 } started || started.StageId != battle.CheckpointId ||
                    result.BattleId != battle.BattleId || result.Compression != BattleScriptCompression.Gzip ||
                    !result.FrozenScript.Span.SequenceEqual(battle.ScriptGzip) || result.FrozenScriptUncompressedSize != battle.Script.Length ||
                    !result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(battle.Script)) || result.Settlement is null ||
                    result.Settlement.Completion != script.Completion || result.Settlement.Rounds != script.Rounds ||
                    result.Settlement.Rewards.Count != 0 || !result.StateOps.IsEmpty)
                    throw new InvalidDataException("Wonderland frozen Type28 script and original BattleResult disagree.");
            }
            return null;
        }
        catch (Exception error) when (error is InvalidProtocolBufferException or JsonException or CommandRejectedException)
        {
            throw new InvalidDataException($"Wonderland protected source payload at {key} is malformed.", error);
        }
    }

    internal static void ValidateState(SaveData data)
    {
        if (data.WonderlandCheckpoints is not { } state)
        {
            if (data.FormationReceiptAudit?.WonderlandCheckpointActivationSha256 is not null || data.Operations.Values.Any(IsReceipt))
                throw new InvalidDataException("Wonderland state or receipts lost their independently signed activation.");
            return;
        }
        if (state.Version != Version || state.SourceSha256 != WonderlandCheckpointCatalog.SourceSha256 || !Hex(state.BeforeSaveSha256) ||
            state.ActivatedAtMs <= 0 || state.BaselineOperationKeys is null || state.Roles is null || state.Roles.Any(row => row is null) ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)) ||
            state.BaselineOperationKeys.Any(key => key is null || !data.Operations.ContainsKey(key) || IsReceipt(data.Operations[key])) ||
            !state.BaselineOperationKeys.SequenceEqual(state.BaselineOperationKeys.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            data.FormationReceiptAudit?.WonderlandCheckpointActivationSha256 != ActivationHash(state))
            throw new InvalidDataException("Wonderland activation, source, historical floor or independent HMAC is invalid.");
        var roles = state.Roles.Select(row => row.AccountId).ToArray();
        if (roles.Distinct().Count() != roles.Length || !roles.ToHashSet().SetEquals(data.Accounts.Where(row => row.World is not null).Select(row => row.AccountId)))
            throw new InvalidDataException("Wonderland role coverage omitted or fabricated a real created role.");
        foreach (var role in state.Roles)
        {
            var account = WorldService.RequireAccount(data, role.AccountId);
            if (role.CreationRequestHash != account.CreationRequestHash || !Hex(role.CreationRequestHash) ||
                role.Completed > 10 || role.Box2Claimed && role.Completed < 2 || role.Box4Claimed && role.Completed < 4 ||
                role.Box8Claimed && role.Completed < 8 || role.Box10Claimed && role.Completed < 10)
                throw new InvalidDataException("Wonderland role identity or finite progress shape is invalid.");
            CheckRegionalProgress(role);
            CheckExplorationProgress(role.Exploration, role.AccountId);
            if (role.Exploration is not null && role.Exploration.InitializedAtMs < state.ActivatedAtMs)
                throw new InvalidDataException("Exploration initialization predates the real WCP activation.");
        }
        var expected = state.Roles.ToDictionary(row => row.AccountId, row => row with { Completed = 0, Box2Claimed = false, Box4Claimed = false, Box8Claimed = false, Box10Claimed = false, Exploration = null, Regions = null });
        WonderlandGatheringState? expectedGathering = null;
        var audit = data.FormationReceiptAudit!;
        var currentKeys = new HashSet<string>(audit.CurrentReceipts.Length, StringComparer.Ordinal);
        using var prefixBuffer = new MemoryStream();
        prefixBuffer.WriteByte((byte)'[');
        string PrefixHash()
        {
            var length = checked((int)prefixBuffer.Length);
            prefixBuffer.WriteByte((byte)']');
            var hex = Convert.ToHexString(SHA256.HashData(prefixBuffer.GetBuffer().AsSpan(0, length + 1)));
            prefixBuffer.SetLength(length);
            return hex;
        }
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var entry = audit.CurrentReceipts[index];
            currentKeys.Add(entry.OperationKey);
            if (!data.Operations.TryGetValue(entry.OperationKey, out var record))
                throw new InvalidDataException($"Wonderland authenticated receipt {entry.OperationKey} was deleted.");
            if (IsReceipt(record))
            {
                var explorationAfter = ValidateOperationCore(record, entry.OperationKey, entry.Command);
                var fact = record.WonderlandCheckpointTransaction!;
                if (record.CommittedAtMs < state.ActivatedAtMs || fact.BeforeReceiptCount != index ||
                    fact.BeforeReceiptSha256 != PrefixHash() ||
                    !expected.TryGetValue(fact.AccountId, out var previous) || !ProgressEqual(previous, fact.BeforeProgress))
                    throw new InvalidDataException("Wonderland progress differs from its exact authenticated append prefix.");
                var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
                if (IsGatheringReceipt(record))
                {
                    expectedGathering = ReplayGatheringRegistry(fact, request, record.CommittedAtMs, expectedGathering, expected);
                }
                else if (IsRegionalReceipt(record))
                {
                    var regionalAction = ParseRegionalRequest(request);
                    expected[fact.AccountId] = RegionalAfter(previous, regionalAction, fact.Battle is not null && BattleWon(fact.Battle));
                }
                else if (IsExplorationReceipt(record))
                {
                    if (!GatheringEqual(fact.Exploration!.GatheringBefore, expectedGathering))
                        throw new InvalidDataException("Exploration expert reservations use a different authenticated gathering prefix.");
                    expected[fact.AccountId] = explorationAfter!;
                }
                else
                {
                    var action = ParseRequest(request, VersionForSource(fact.SourceSha256));
                    expected[fact.AccountId] = action.Action == "claim-box"
                        ? ClaimBoxProgress(previous, action.BoxId) :
                        BattleWon(fact.Battle!) ? previous with { Completed = action.CheckpointId } : previous;
                }
            }
            if (index > 0) prefixBuffer.WriteByte((byte)',');
            JsonSerializer.Serialize(prefixBuffer, entry);
        }
        ValidateGatheringCoverage(state.Gathering, expected);
        if (!GatheringEqual(state.Gathering, expectedGathering))
            throw new InvalidDataException("Gathering shared state differs from the complete authenticated operation history.");
        if (state.Roles.Any(row => !ProgressEqual(row, expected[row.AccountId])))
            throw new InvalidDataException("Wonderland persisted progress or box flags have no exact committed history.");
        if (data.Operations.Where(row => IsReceipt(row.Value)).Any(row => !currentKeys.Contains(row.Key)))
            throw new InvalidDataException("Wonderland operation is outside the protected receipt registry.");
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        if (data.WonderlandCheckpoints is null) return;
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            if (!data.Operations.TryGetValue(entry.OperationKey, out var record))
                throw new InvalidDataException($"Wonderland authenticated receipt {entry.OperationKey} was deleted.");
            if (!IsReceipt(record)) continue;
            if (IsGatheringReceipt(record)) { ValidateGatheringSource(data, entry.OperationKey, record); continue; }
            var fact = record.WonderlandCheckpointTransaction!;
            var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
            var world = WorldService.ReadSavedWorld(account);
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
            ExecuteFeatureActionResponse reply;
            if (IsRegionalReceipt(record))
                (reply, _, _) = ApplyRegionalStep(data, account, world, fact.BeforeProgress, ParseRegionalRequest(request), request.OperationId, now, fact);
            else if (record.ReceiptFormat == ExpandedExplorationVersion)
                (reply, _, _) = ApplyExpandedExplorationStep(account, world, fact.BeforeProgress, ParseExplorationRequest(request), request.OperationId, now, fact.Exploration);
            else if (IsExplorationReceipt(record))
                (reply, _, _) = ApplyExplorationStep(account, world, fact.BeforeProgress, ParseExplorationRequest(request), request.OperationId, now, fact.Exploration);
            else
                (reply, _, _) = ApplyStep(data, account, world, fact.BeforeProgress, ParseRequest(request, VersionForSource(fact.SourceSha256)), request.OperationId, now, fact);
            account.World = world.ToByteArray();
            var actualReply = reply.ToByteArray();
            var replyEqual = actualReply.AsSpan().SequenceEqual(record.Response);
            var actualAccountHash = AccountHash(account);
            var accountEqual = actualAccountHash == fact.AfterAccountSha256;
            if (!replyEqual || !accountEqual)
                throw new InvalidDataException($"Wonderland source replay differs: operation={entry.OperationKey}, version={record.ReceiptFormat}, source={fact.SourceSha256}, action={request.Action}, replyEqual={replyEqual}, accountEqual={accountEqual}, expectedReplySha={FormationReceiptPolicy.Hash(record.Response)}, actualReplySha={FormationReceiptPolicy.Hash(actualReply)}, expectedAccountSha={fact.AfterAccountSha256}, actualAccountSha={actualAccountHash}.");
        }
    }

    internal static WonderlandCheckpointState Seal(SaveData data, WonderlandCheckpointState state) =>
        state with { Signature = Convert.ToHexString(Sign(data, state)) };
    internal static string ActivationHash(WonderlandCheckpointState state) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new
    {
        state.Version, state.SourceSha256, state.BeforeSaveSha256, state.ActivatedAtMs, state.BaselineOperationKeys,
        ExistingRoles = state.Roles.Where(row => row.ExistingRole).OrderBy(row => row.AccountId)
            .Select(row => new { row.AccountId, row.CreationRequestHash })
    }));
    private static byte[] Sign(SaveData data, WonderlandCheckpointState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("Wonderland requires its independently loaded paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}
