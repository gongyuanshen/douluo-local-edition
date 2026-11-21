using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    public static bool IsGatheringReceipt(OperationRecord record) => record.ReceiptFormat == GatheringVersion || record.WonderlandCheckpointTransaction?.Gathering is not null;

    private static void ValidateGatheringOperation(OperationRecord record, string key, ushort command)
    {
        var fact = record.WonderlandCheckpointTransaction ?? throw new InvalidDataException("Gathering receipt lost its full source transaction.");
        var evidence = fact.Gathering ?? throw new InvalidDataException("Gathering receipt lost its shared-state evidence.");
        if (record.ReceiptFormat != GatheringVersion || fact.SourceSha256 != WonderlandGatheringCatalog.SourceSha256 ||
            fact.Exploration is not null || fact.Battle is not null || command != 259 || fact.AccountId == 0 ||
            fact.Request is not { Length: > 0 } || fact.BeforeAccount is not { Length: > 0 } || fact.BeforeProgress is null ||
            fact.BeforeProgress.AccountId != fact.AccountId || fact.BeforeReceiptCount < 0 || !Hex(fact.BeforeReceiptSha256) ||
            !Hex(fact.AfterAccountSha256) || !Hex(evidence.AfterStateSha256) || record.CommittedAtMs <= 0 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Gathering exact version/source/owner/command/resource envelope differs.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request); var action = ParseGatheringRequest(request);
        if (!fact.Request.AsSpan().SequenceEqual(request.ToByteArray()) || key != Key(fact.AccountId, request.OperationId) ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request)) throw new InvalidDataException("Gathering canonical request and exact receipt identity disagree.");
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Gathering before-account is null.");
        if (account.AccountId != fact.AccountId || account.CreationRequestHash != fact.BeforeProgress.CreationRequestHash)
            throw new InvalidDataException("Gathering source account belongs to another created role.");
        CheckExplorationProgress(fact.BeforeProgress.Exploration, fact.AccountId);
        CheckGatheringState(evidence.BeforeState);
        var world = WorldService.ReadSavedWorld(account);
        if (world.Ready.ServerTimeMs != (ulong)record.CommittedAtMs || account.ObservedWorldInteractionAtMs > (ulong)record.CommittedAtMs)
            throw new InvalidDataException("Gathering owner source lost its accepted resource-recovery clock.");
        var otherId = GatheringOther(evidence.BeforeState, action, fact.AccountId);
        var other = GatheringOtherAccount(evidence, otherId, record.CommittedAtMs);
        if ((action.Action == "challenge") != (evidence.Battle is not null))
            throw new InvalidDataException("Gathering challenge and actual battle evidence disagree.");
        if (evidence.Battle is { } battle) ValidateGatheringBattle(battle, fact.AccountId, otherId, action.ConfigurationId, request.OperationId);
        var transition = ComputeGathering(fact.BeforeProgress, world, evidence.BeforeState,
            other is null ? null : WorldService.ReadSavedWorld(other), action, request.OperationId, record.CommittedAtMs, evidence.Battle);
        if (GatheringHash(transition.State) != evidence.AfterStateSha256)
            throw new InvalidDataException("Gathering shared-node/token transition differs from its exact frozen source.");
        var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
        if (reply.Grant is null || !reply.Equals(new ExecuteFeatureActionResponse { Grant = reply.Grant, ResultJson = reply.ResultJson }) ||
            !reply.Grant.Rewards.SequenceEqual(transition.Rewards) || reply.Grant.HeroUpserts.Count != 0 || reply.Grant.EquipmentUpserts.Count != 0 ||
            reply.Grant.SoulBoneUpserts.Count != 0 || reply.Grant.GrantedHeroes.Count != 0 || reply.Grant.GrantedEquipment.Count != 0 ||
            !reply.ResultJson.Equals(GatheringResult(action.Action, false, fact.BeforeProgress, world, transition.State,
                record.CommittedAtMs, transition.TokenId, transition.ExpiresAtMs, evidence.Battle)))
            throw new InvalidDataException("Gathering source payment/refund/full-unit output/token/projection differs from actual response.");
        if (other is not null && !transition.SettleOther && AccountHash(other) != evidence.AfterOtherAccountSha256)
            throw new InvalidDataException("Gathering challenge changed the defender before confirmed occupation.");
    }

    private static AccountRecord? GatheringOtherAccount(WonderlandGatheringFact evidence, ulong expectedOwner, long at)
    {
        if (expectedOwner == 0)
        {
            if (evidence.BeforeOtherAccount is not null || evidence.BeforeOtherProgress is not null || evidence.AfterOtherAccountSha256 is not null)
                throw new InvalidDataException("Single-owner gathering action fabricated a second-account mutation.");
            return null;
        }
        if (evidence.BeforeOtherAccount is not { Length: > 0 } || evidence.BeforeOtherProgress is not { } progress ||
            progress.AccountId != expectedOwner || !Hex(evidence.AfterOtherAccountSha256))
            throw new InvalidDataException("Gathering atomic transfer lost the real previous owner's full source account/progress/hash.");
        var account = JsonSerializer.Deserialize<AccountRecord>(evidence.BeforeOtherAccount) ?? throw new InvalidDataException("Gathering previous owner is null.");
        var world = WorldService.ReadSavedWorld(account);
        if (account.AccountId != expectedOwner || account.CreationRequestHash != progress.CreationRequestHash ||
            account.ObservedWorldInteractionAtMs > (ulong)at || world.Ready.ServerTimeMs > (ulong)at)
            throw new InvalidDataException("Gathering previous owner identity/actual source clock differs.");
        CheckExplorationProgress(progress.Exploration, expectedOwner);
        return account;
    }

    private static WonderlandGatheringState ReplayGatheringState(WonderlandCheckpointTransaction fact, ExecuteFeatureActionRequest request, long at)
    {
        var evidence = fact.Gathering!; var action = ParseGatheringRequest(request);
        var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var other = GatheringOtherAccount(evidence, GatheringOther(evidence.BeforeState, action, fact.AccountId), at);
        return ComputeGathering(fact.BeforeProgress, WorldService.ReadSavedWorld(before), evidence.BeforeState,
            other is null ? null : WorldService.ReadSavedWorld(other), action, request.OperationId, at, evidence.Battle).State;
    }

    private void ValidateGatheringSource(SaveData data, string key, OperationRecord record)
    {
        var fact = record.WonderlandCheckpointTransaction!; var evidence = fact.Gathering!;
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var world = WorldService.ReadSavedWorld(account); var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        var action = ParseGatheringRequest(request);
        var other = GatheringOtherAccount(evidence, GatheringOther(evidence.BeforeState, action, fact.AccountId), record.CommittedAtMs);
        var (reply, transition, _) = ApplyGatheringStep(data, account, world, fact.BeforeProgress, evidence.BeforeState, other,
            action, request.OperationId, DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs), evidence.Battle);
        account.World = world.ToByteArray();
        var replyEqual = reply.ToByteArray().AsSpan().SequenceEqual(record.Response);
        var ownerEqual = AccountHash(account) == fact.AfterAccountSha256;
        var otherEqual = other is null || AccountHash(other) == evidence.AfterOtherAccountSha256;
        var sharedEqual = GatheringHash(transition.State) == evidence.AfterStateSha256;
        if (!replyEqual || !ownerEqual || !otherEqual || !sharedEqual)
            throw new InvalidDataException($"Gathering full source replay differs: operation={key}, action={action.Action}, replyEqual={replyEqual}, ownerEqual={ownerEqual}, otherEqual={otherEqual}, sharedEqual={sharedEqual}.");
    }

    private static void CheckGatheringState(WonderlandGatheringState? state)
    {
        if (state is null) return;
        if (state.Version != GatheringVersion || state.SourceSha256 != WonderlandGatheringCatalog.SourceSha256 || state.LastAtMs <= 0 || state.Nodes is null || state.Tokens is null ||
            state.Nodes.Any(row => row is null) || state.Tokens.Any(row => row is null) ||
            !state.Nodes.Select(row => (row.RegionId, row.Slot)).SequenceEqual(state.Nodes.Select(row => (row.RegionId, row.Slot)).Distinct().OrderBy(row => row.RegionId).ThenBy(row => row.Slot)) ||
            !state.Tokens.Select(row => row.TokenId).SequenceEqual(state.Tokens.Select(row => row.TokenId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            state.Tokens.Select(row => row.ChallengerId).Distinct().Count() != state.Tokens.Length)
            throw new InvalidDataException("Gathering exact signed shared-state version/order/unique node/token shape differs.");
        foreach (var node in state.Nodes)
        {
            _ = GatheringPoint(node.RegionId, node.Slot + "-" + node.ConfigurationId);
            if (node.Version == 0) throw new InvalidDataException("Persisted gathering node requires a real transition version.");
            if (node.OwnerId == 0)
            {
                if (node.OwnerName != "" || node.JobId != "" || node.StartedAtMs != 0 || node.EndsAtMs != 0 || node.PlannedUnits != 0 || node.ProtectUntilMs != 0)
                    throw new InvalidDataException("Settled gathering node retained an owner/job/reward/protection.");
            }
            else
            {
                RequireGatheringUnits(node.ConfigurationId, node.PlannedUnits);
                if (node.OwnerName.Length == 0 || !GatheringOperationKey(node.JobId, node.OwnerId) || node.StartedAtMs <= 0 || node.StartedAtMs > state.LastAtMs ||
                    node.EndsAtMs != checked(node.StartedAtMs + node.PlannedUnits * WonderlandGatheringCatalog.UnitMs) ||
                    node.ProtectUntilMs < 0 || node.ProtectUntilMs > node.EndsAtMs)
                    throw new InvalidDataException("Gathering node lost the exact owner/source duration/prepayment/protection boundary.");
            }
        }
        foreach (var token in state.Tokens)
        {
            var node = state.Nodes.SingleOrDefault(row => row.RegionId == token.RegionId && row.Slot == token.Slot);
            if (node is null || token.ChallengerId == 0 || token.DefenderId == 0 || token.ChallengerId == token.DefenderId ||
                !GatheringOperationKey(token.TokenId, token.ChallengerId) || token.NodeVersion == 0 || token.NodeVersion > node.Version ||
                token.BattleId == 0 || token.CreatedAtMs <= 0 || token.CreatedAtMs > state.LastAtMs || token.ExpiresAtMs != checked(token.CreatedAtMs + WonderlandGatheringCatalog.ConfirmationMs))
                throw new InvalidDataException("Gathering confirmation token lost its actual battle/owners/node version/60-second bound.");
        }
    }

    private static WonderlandGatheringState ReplayGatheringRegistry(WonderlandCheckpointTransaction fact, ExecuteFeatureActionRequest request,
        long at, WonderlandGatheringState? expected, IReadOnlyDictionary<ulong, WonderlandCheckpointRole> roles)
    {
        var evidence = fact.Gathering!;
        if (!GatheringEqual(evidence.BeforeState, expected))
            throw new InvalidDataException("Gathering shared before-state is not the exact authenticated registry prefix.");
        if (evidence.BeforeOtherProgress is { } other && (!roles.TryGetValue(other.AccountId, out var previous) || !ProgressEqual(previous, other)))
            throw new InvalidDataException("Gathering previous owner's progress is not the exact authenticated role prefix.");
        return ReplayGatheringState(fact, request, at);
    }

    private static void ValidateGatheringCoverage(WonderlandGatheringState? state, IReadOnlyDictionary<ulong, WonderlandCheckpointRole> roles)
    {
        CheckGatheringState(state);
        if (state is null) return;
        foreach (var node in state.Nodes.Where(row => row.OwnerId != 0))
            if (!roles.TryGetValue(node.OwnerId, out var owner) || owner.Exploration is null ||
                !owner.Exploration.Regions.Single(row => row.RegionId == node.RegionId).DiscoveredSlots.Contains(node.Slot))
                throw new InvalidDataException("Gathering public owner has no real created role/personal discovery.");
        foreach (var token in state.Tokens)
            if (!roles.TryGetValue(token.ChallengerId, out var challenger) || !roles.ContainsKey(token.DefenderId) ||
                challenger.Exploration is null || !challenger.Exploration.Regions.Single(row => row.RegionId == token.RegionId).DiscoveredSlots.Contains(token.Slot))
                throw new InvalidDataException("Gathering token fabricated a role or guessed an undiscovered point.");
    }

    private static bool GatheringOperationKey(string key, ulong owner)
    {
        var prefix = owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/259/";
        return key.StartsWith(prefix, StringComparison.Ordinal) && key.Length == prefix.Length + 32 &&
            key[prefix.Length..].All(c => char.IsAsciiHexDigit(c) && !char.IsLower(c));
    }

    private static void ValidateGatheringBattle(WonderlandGatheringBattle battle, ulong attacker, ulong defender, uint configuration, ByteString operation)
    {
        if (defender == 0 || battle.BattleId != BattleId(attacker, operation) || battle.AttackerSource is null || battle.DefenderSource is null ||
            battle.Actors is not { Length: > 0 } || battle.Draws is null || battle.Script is not { Length: > 0 } ||
            battle.ScriptGzip is not { Length: > 0 } || battle.Result is not { Length: > 0 })
            throw new InvalidDataException("Gathering battle lost its actual both-role source actors/tape/payload.");
        if (battle.AttackerResearch is { } ar) { GuildResearchEffects.Validate(ar); if (ar.AccountId != attacker) throw new InvalidDataException("Gathering attacker research belongs to another owner."); }
        if (battle.DefenderResearch is { } dr) { GuildResearchEffects.Validate(dr); if (dr.AccountId != defender) throw new InvalidDataException("Gathering defender research belongs to another owner."); }
        var script = BattleFrozenScript.Parser.ParseFrom(battle.Script); var result = BattleResult.Parser.ParseFrom(battle.Result);
        using var zipped = new GZipStream(new MemoryStream(battle.ScriptGzip), CompressionMode.Decompress); using var raw = new MemoryStream(); zipped.CopyTo(raw);
        if (!raw.ToArray().AsSpan().SequenceEqual(battle.Script) || script.BattleId != battle.BattleId ||
            script.Events.Count == 0 || script.Events[0].Started is not { BattleType: 8 } started || started.StageId != configuration ||
            result.BattleId != battle.BattleId || result.Compression != BattleScriptCompression.Gzip ||
            !result.FrozenScript.Span.SequenceEqual(battle.ScriptGzip) || result.FrozenScriptUncompressedSize != battle.Script.Length ||
            !result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(battle.Script)) || result.Settlement is null ||
            result.Settlement.Completion != script.Completion || result.Settlement.Rounds != script.Rounds ||
            result.Settlement.Rewards.Count != 0 || !result.StateOps.IsEmpty)
            throw new InvalidDataException("Gathering real Type8 frozen script and original BattleResult disagree.");
    }
}
