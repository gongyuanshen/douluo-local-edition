using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    private static void ValidateExplorationOperation(OperationRecord record,string key,ushort command)
    {
        if(record.ReceiptFormat==ExpandedExplorationVersion || record.WonderlandCheckpointTransaction?.SourceSha256==WonderlandCheckpointCatalog.RegionsSourceSha256)
            ValidateExpandedExplorationOperation(record,key,command);
        else ValidateLegacyExplorationOperation(record,key,command);
    }

    private static ExplorationStep ReplayExplorationForVersion(OperationRecord record,ExplorationAction action,EnterWorldResponse world,
        WonderlandCheckpointRole progress,ByteString operationId,DateTimeOffset now,WonderlandExplorationFact evidence)=>record.ReceiptFormat switch
    {
        ExplorationVersion=>ReplayExploration(action,world,progress,operationId,now,evidence),
        ExpandedExplorationVersion=>ReplayExpandedExploration(action,world,progress,operationId,now,evidence),
        _=>throw new InvalidDataException("Unknown exact exploration receipt version.")
    };

    private static ExplorationStep ReplayExpandedExploration(ExplorationAction action, EnterWorldResponse world, WonderlandCheckpointRole progress,
        ByteString operationId, DateTimeOffset now, WonderlandExplorationFact original)
    {
        if (original.Action != action.Action || original.Draws is null) throw new InvalidDataException("Exploration source action/RNG evidence is missing.");
        var cursor = 0;
        int ReplayDraw(int upper)
        {
            if (cursor >= original.Draws.Length || original.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("Exploration replay lost the exact recorded RNG bound/order.");
            return original.Draws[cursor++].Value;
        }
        var step = ComputeExpandedExploration(action, world, progress, operationId, now, ReplayDraw, original.GatheringBefore);
        if (cursor != original.Draws.Length || !step.Draws.SequenceEqual(original.Draws))
            throw new InvalidDataException("Exploration replay did not consume its complete frozen RNG tape.");
        return step;
    }

    private static void ValidateExpandedExplorationOperation(OperationRecord record, string key, ushort command)
    {
        var fact = record.WonderlandCheckpointTransaction ?? throw new InvalidDataException("Exploration receipt lost its complete before-source transaction.");
        if (record.ReceiptFormat != ExpandedExplorationVersion || fact.SourceSha256 != WonderlandCheckpointCatalog.RegionsSourceSha256 || fact.Exploration is null || fact.Battle is not null ||
            command != 259 || fact.AccountId == 0 || fact.Request is not { Length: > 0 } || fact.BeforeAccount is not { Length: > 0 } ||
            fact.BeforeProgress is null || fact.BeforeProgress.AccountId != fact.AccountId || fact.BeforeReceiptCount < 0 ||
            !Hex(fact.BeforeReceiptSha256) || !Hex(fact.AfterAccountSha256) || record.CommittedAtMs <= 0 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version || record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Exploration receipt command/format/exact source/owner/battle/resource envelope is invalid.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request); var action = ParseExplorationRequest(request);
        if (!fact.Request.AsSpan().SequenceEqual(request.ToByteArray()) || key != Key(fact.AccountId, request.OperationId) ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request)) throw new InvalidDataException("Exploration request and exact operation identity disagree.");
        var before = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount) ?? throw new InvalidDataException("Exploration before-account is null.");
        if (before.AccountId != fact.AccountId || before.CreationRequestHash != fact.BeforeProgress.CreationRequestHash ||
            fact.BeforeProgress.Completed > 10 || fact.BeforeProgress.Box2Claimed && fact.BeforeProgress.Completed < 2 ||
            fact.BeforeProgress.Box4Claimed && fact.BeforeProgress.Completed < 4 || fact.BeforeProgress.Box8Claimed && fact.BeforeProgress.Completed < 8 ||
            fact.BeforeProgress.Box10Claimed && fact.BeforeProgress.Completed < 10)
            throw new InvalidDataException("Exploration before-account or exact checkpoint progress is invalid.");
        CheckExplorationProgress(fact.BeforeProgress.Exploration, fact.AccountId);
        var world = WorldService.ReadSavedWorld(before);
        if (world.Ready.ServerTimeMs != (ulong)record.CommittedAtMs || before.ObservedWorldInteractionAtMs > (ulong)record.CommittedAtMs)
            throw new InvalidDataException("Exploration before-account lost its actual accepted resource-recovery clock.");
        var now = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
        var step = ReplayExpandedExploration(action, world, fact.BeforeProgress, request.OperationId, now, fact.Exploration);
        var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(record.Response);
        if (reply.Grant is null || !reply.Equals(new ExecuteFeatureActionResponse { Grant = reply.Grant, ResultJson = reply.ResultJson }) ||
            !reply.Grant.Rewards.SequenceEqual(step.Rewards) || reply.Grant.HeroUpserts.Count != 0 || reply.Grant.EquipmentUpserts.Count != 0 ||
            reply.Grant.SoulBoneUpserts.Count != 0 || reply.Grant.GrantedHeroes.Count != 0 || reply.Grant.GrantedEquipment.Count != 0 ||
            !reply.ResultJson.Equals(ExpandedExplorationResult(action.Action, false, step.After, world, now, step.ExpeditionId, fact.Exploration.GatheringBefore)))
            throw new InvalidDataException("Exploration frozen source costs/RNG/rewards/projection disagree with its actual feature response.");
    }

    private static void CheckExplorationProgress(WonderlandExplorationProgress? progress, ulong owner)
    {
        if (progress is null) return;
        if(progress.Version==ExplorationVersion && progress.SourceSha256==ExplorationSourceSha256){CheckLegacyExplorationProgress(progress,owner);return;}
        if (progress.Version != ExpandedExplorationVersion || progress.SourceSha256 != WonderlandCheckpointCatalog.RegionsSourceSha256 || progress.InitializedAtMs <= 0 ||
            progress.CampLevel is < 1 or > 6 || progress.Regions is not { Length: 4 } || progress.Regions.Any(row => row is null) ||
            !progress.Regions.Select(row => row.RegionId).SequenceEqual(new uint[] { 1, 2, 3, 4 }))
            throw new InvalidDataException("Exploration initialized role/source/camp/four-region shape is invalid.");
        var rules = ExplorationRules.Value;
        foreach (var region in progress.Regions)
        {
            var cap = rules.GatherSlots(region.RegionId).Length;
            if (region.Process > 500 || region.DiscoveredSlots is null ||
                !region.DiscoveredSlots.SequenceEqual(region.DiscoveredSlots.Distinct().Order()) || region.DiscoveredSlots.Any(slot => slot < 1 || slot > cap))
                throw new InvalidDataException("Exploration progress/discovery shape fabricated an unsupported region or candidate slot.");
            if (region.Job is not { } job) continue;
            var source = rules.Explore[region.RegionId]; var prefix = owner.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/259/";
            if (!job.ExpeditionId.StartsWith(prefix, StringComparison.Ordinal) || job.ExpeditionId.Length != prefix.Length + 32 ||
                !job.ExpeditionId[prefix.Length..].All(c => char.IsAsciiHexDigit(c) && !char.IsLower(c)) ||
                job.StartedAtMs < progress.InitializedAtMs || job.EndsAtMs != checked(job.StartedAtMs + WonderlandExplorationCatalog.DurationMs) ||
                job.Experts != WonderlandExplorationCatalog.U(source, "Explorer") || job.ProgressDelta < WonderlandExplorationCatalog.U(source, "Scheduleadd_min") ||
                job.ProgressDelta > WonderlandExplorationCatalog.U(source, "Scheduleadd_max") || job.RewardIndices is null ||
                job.RewardIndices.Length != WonderlandExplorationCatalog.U(source, "RewardNum") || job.RewardIndices.Distinct().Count() != job.RewardIndices.Length ||
                job.RewardIndices.Any(id => id is < 1 or > 4) || job.DiscoverySlots is null || job.DiscoverySlots.Distinct().Count() != job.DiscoverySlots.Length ||
                job.DiscoverySlots.Length > WonderlandExplorationCatalog.U(source, "Gathernum_max") ||
                job.DiscoverySlots.Any(slot => slot < 1 || slot > cap || region.DiscoveredSlots.Contains(slot)))
                throw new InvalidDataException("Exploration pending job lost its source identity/clock/experts/frozen outputs.");
        }
        if (progress.Altar is { } altar && (altar.StartedAtMs < progress.InitializedAtMs || altar.Level != HighestUnlocked(progress) ||
            altar.UnitLevels is null || altar.UnitLevels.Length > 4 || altar.UnitLevels.Any(level => level < 1 || level > altar.Level) ||
            !altar.UnitLevels.SequenceEqual(altar.UnitLevels.Order()) ||
            altar.NextUnitAtMs != checked(altar.StartedAtMs + (altar.UnitLevels.Length + 1) * WonderlandExplorationCatalog.AltarUnitMs)))
            throw new InvalidDataException("Exploration altar clock/source-tier ledger is invalid.");
    }
}
