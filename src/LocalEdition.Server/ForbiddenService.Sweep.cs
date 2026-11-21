using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenSweepPlan(ulong RunId, uint LayerId, uint FirstFloor, uint TargetFloor, uint AutomaticBoxOpenCount, uint[] Floors)
{
    // Null identifies the original signed current-sweep-only policy; omission preserves its receipt bytes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutomaticBoxPolicy { get; init; }
}
public sealed record ForbiddenSweepStep(string ParentKey, string ParentRequestSha256, ulong RunId, uint Index, string Kind,
    uint FloorId, ulong BoxRunId, uint BoxId, uint OpenCount, string StopReason, ulong RankSequenceBefore, ulong RankSequenceAfter);

public sealed partial class ForbiddenService
{
    public const string SweepRequestFormat = "personal-forbidden-sweep-request-v1";
    public const string SweepStepFormat = "personal-forbidden-sweep-step-v1";
    public const string SweepStepNamespace = "forbidden-sweep-step";
    public const string RetainedFifoBoxPolicy = "retained-fifo-cumulative-tiers-v1";
    private static bool CanAutomaticallyOpen(ForbiddenSweepPlan plan, ForbiddenQueuedBox box) =>
        box.OpenCount < plan.AutomaticBoxOpenCount && (plan.AutomaticBoxPolicy == RetainedFifoBoxPolicy ||
            box.RunId == plan.RunId && box.BoxId >= plan.FirstFloor && box.BoxId <= plan.TargetFloor);
    public static string SweepStepKey(ulong accountId, ForbiddenSweepStep step) => $"{accountId}/{SweepStepNamespace}/{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{SweepStepFormat}/{ForbiddenCatalog.ManifestSha256}/{accountId}/{step.ParentKey}/{step.ParentRequestSha256}/{step.RunId}/{step.Index}/{step.Kind}/{step.FloorId}/{step.BoxRunId}/{step.BoxId}/{step.OpenCount}")).AsSpan(0, 16))}";

    private ExecuteForbiddenLandActionResponse ExecuteSweep(ulong accountId, ExecuteForbiddenLandActionRequest request)
    {
        if (request.OpId.Length != 16 || request.Sweep.TargetFloor is < 1 or > 202 || request.Sweep.AutomaticBoxOpenCount > 5)
            throw new CommandRejectedException(ResultCode.BadPayload, "Forbidden sweep requires a real source target,0..5 explicit automatic paid opens and16-byte original operation.");
        ForbiddenProtocol.RejectCollectAllCarrier(request); var binding = ForbiddenProtocol.ExpectedBinding(request);
        var key = $"{accountId}/138/{Convert.ToHexString(request.OpId.Span)}"; var hash = Hash(request.ToByteArray());
        var created = store.Commit(data =>
        {
            var (account, world, _) = Read(data, accountId);
            if (data.Operations.TryGetValue(key, out var existing))
            {
                ValidateSweepOperation(existing, 138);
                if (existing.RequestSha256 != hash) throw new CommandRejectedException(ResultCode.RequestConflict, "The actual sweep parent operation already has another full request.");
                return false;
            }
            var at = clock.GetUtcNow(); ResourceRecovery.Settle(world, at);
            var reducer = new ForbiddenService(this, new ReceiptTime(at.ToUnixTimeMilliseconds()), draw);
            var (receipt, plan) = reducer.AcceptSweep(account, world, request, binding, RetainedFifoBoxPolicy);
            var operation = SweepOperation(receipt, SweepRequestFormat); operation.ForbiddenSweepPlan = plan;
            data.Operations.Add(key, operation); FormationReceiptPolicy.AddCurrent(data, key, operation); return true;
        });
        // A repeated/concurrent/restarted original request never resumes any work.
        if (!created) return SweepResponse(accountId, key, true);
        var parent = store.Read().Operations[key]; var plan = parent.ForbiddenSweepPlan!; uint index = 0; var stop = "completed";
        foreach (var floor in plan.Floors)
        {
            CommitSweepStep(accountId, new(key, hash, plan.RunId, ++index, "room", floor, 0, 0, 0, "", 0, 0));
            while (plan.AutomaticBoxOpenCount != 0 && stop == "completed")
            {
                var snapshot = store.Read(); var actual = snapshot.Accounts.Single(row => row.AccountId == accountId);
                var front = actual.Forbidden!.PendingBoxes.FirstOrDefault();
                if (front is null) break;
                if (!CanAutomaticallyOpen(plan, front))
                { stop = "old-box-pending"; CommitSweepStep(accountId, new(key, hash, plan.RunId, ++index, "box-stop", 0, 0, 0, 0, stop, 0, 0)); break; }
                var world = EnterWorldResponse.Parser.ParseFrom(actual.World);
                if (world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance < BoxPrices[front.OpenCount])
                { stop = "box-diamonds-not-enough"; CommitSweepStep(accountId, new(key, hash, plan.RunId, ++index, "box-stop", 0, 0, 0, 0, stop, 0, 0)); break; }
                CommitSweepStep(accountId, new(key, hash, plan.RunId, ++index, "box", front.BoxId, front.RunId, front.BoxId, front.OpenCount, "", 0, 0));
            }
        }
        CommitSweepStep(accountId, new(key, hash, plan.RunId, ++index, "finish", 0, 0, 0, 0, stop, 0, 0));
        return SweepResponse(accountId, key, false);
    }

    private (ForbiddenReceipt Receipt, ForbiddenSweepPlan Plan) AcceptSweep(AccountRecord account, EnterWorldResponse world,
        ExecuteForbiddenLandActionRequest request, ForbiddenBusinessBinding binding, string? automaticBoxPolicy)
    {
        var progress = account.Forbidden!; var state = world.ForbiddenLand.Baseline;
        if (!progress.Opened || world.Profile.Baseline.Role.Level < 50 && world.Profile.Baseline.VipLevel < 4)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Forbidden three-star sweep requires actual level50 OR actualVIP4 and the opened source domain.");
        RequireRun(account, binding); var run = progress.ActiveRun!;
        var floors = catalog.Table("sjzdmonster").Values.Where(row => ForbiddenCatalog.U(row, "layerid") == run.LayerId)
            .Select(row => ForbiddenCatalog.U(row, "defineid")).Where(id => id >= state.CurrentFloor && id <= request.Sweep.TargetFloor).Order().ToArray();
        if (floors.Length == 0 || floors[0] != state.CurrentFloor || floors[^1] != request.Sweep.TargetFloor ||
            floors.Any(id => state.Progress.SingleOrDefault(row => row.FloorId == id)?.MaximumStars != 3))
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Every exact contiguous room of this actual active layer must have real historical three stars before sweep acceptance.");
        SettleDay(progress, world); Bind(account, world); var before = Copy(account); before.World = world.ToByteArray();
        var sequence = progress.NextOperationSequence++; progress.StateVersion = checked(progress.StateVersion + 1); Bind(account, world);
        var grant = rewards.Grant(account, world, clock.GetUtcNow(), []); var response = ForbiddenProtocol.WithWallet(new ExecuteForbiddenLandActionResponse {
            OpId = request.OpId, State = world.ForbiddenLand.Baseline.Clone(), Grant = grant }, account.AccountId, world);
        account.World = world.ToByteArray();
        return (new() { AccountId = account.AccountId, Command = 138, Sequence = sequence, AtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
            Request = request.ToByteArray(), Response = response.ToByteArray(), BeforeAccount = before, AfterAccount = Copy(account), RandomDraws = [] },
            new ForbiddenSweepPlan(run.RunId, run.LayerId, floors[0], floors[^1], request.Sweep.AutomaticBoxOpenCount, floors) { AutomaticBoxPolicy = automaticBoxPolicy });
    }

    private void CommitSweepStep(ulong accountId, ForbiddenSweepStep intended) => store.Commit(data =>
    {
        var (account, world, _) = Read(data, accountId);
        if (!data.Operations.TryGetValue(intended.ParentKey, out var parent) || parent.ForbiddenSweepPlan is not { } plan || parent.RequestSha256 != intended.ParentRequestSha256 ||
            parent.ForbiddenReceipt!.AccountId != accountId || plan.RunId != intended.RunId)
            throw new CommandRejectedException(ResultCode.RequestConflict, "Sweep child no longer has its exact real parent/account/source/run.");
        var prior = data.Operations.Values.Where(row => row.ForbiddenSweepStep?.ParentKey == intended.ParentKey).Select(row => row.ForbiddenSweepStep!).OrderBy(row => row.Index).ToArray();
        if (intended.Index != prior.Length + 1 || prior.Any(row => row.Kind == "finish"))
            throw new CommandRejectedException(ResultCode.RequestConflict, "Sweep child collided with an existing or finished actual step sequence.");
        var at = clock.GetUtcNow(); ResourceRecovery.Settle(world, at);
        var reducer = new ForbiddenService(this, new ReceiptTime(at.ToUnixTimeMilliseconds()), draw);
        var identity = intended.Kind == "box" ? ForbiddenCatalog.BoxRewardIdentity : null;
        var (receipt, step) = reducer.ReduceSweepStep(data, account, world, parent, intended, identity);
        var key = SweepStepKey(accountId, step);
        if (data.Operations.ContainsKey(key)) throw new CommandRejectedException(ResultCode.RequestConflict, "Deterministic sweep child key already exists.");
        var operation = SweepOperation(receipt, SweepStepFormat); operation.ForbiddenSweepStep = step;
        data.Operations.Add(key, operation); FormationReceiptPolicy.AddCurrent(data, key, operation); return true;
    });

    private (ForbiddenReceipt Receipt, ForbiddenSweepStep Step) ReduceSweepStep(SaveData data, AccountRecord account, EnterWorldResponse world,
        OperationRecord parent, ForbiddenSweepStep intended, string? boxRewardIdentity)
    {
        var plan = parent.ForbiddenSweepPlan!; var progress = account.Forbidden!; var state = world.ForbiddenLand.Baseline;
        SettleDay(progress, world); Bind(account, world); var before = Copy(account); before.World = world.ToByteArray();
        var acquired = new List<ResourceRewardSummary>(); var random = new List<ForbiddenRandomDraw>();
        var request = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(parent.ForbiddenReceipt!.Request);
        var result = new ForbiddenLandSweepResult { FloorId = intended.FloorId, LayerId = plan.LayerId, Level = 3 };
        var rankBefore = data.Forbidden!.NextRankSequence;
        switch (intended.Kind)
        {
            case "room":
                if (progress.ActiveRun?.RunId != plan.RunId || state.CurrentFloor != intended.FloorId || !plan.Floors.Contains(intended.FloorId) ||
                    state.Progress.Single(row => row.FloorId == intended.FloorId).MaximumStars != 3 || intended.BoxRunId != 0 || intended.BoxId != 0 || intended.OpenCount != 0 || intended.StopReason != "")
                    throw new CommandRejectedException(ResultCode.RequestConflict, "The sweep room no longer matches its accepted source run, next room or historical three stars.");
                state.AttributeChoices.Clear(); progress.AttributeBundleId = 0; progress.AttributeBundleFloor = 0;
                Qualified(data, account, world, intended.FloorId, 3, acquired, random);
                ForbiddenDailyMigration.RecordChallenge(account, world, clock.GetUtcNow());
                result.Rewards.Add(acquired.Select(row => row.Clone())); break;
            case "box":
                var front = progress.PendingBoxes.FirstOrDefault();
                if (front is null || front.RunId != intended.BoxRunId || front.BoxId != intended.BoxId || front.OpenCount != intended.OpenCount ||
                    !CanAutomaticallyOpen(plan, front) ||
                    intended.FloorId != front.BoxId || intended.StopReason != "")
                    throw new CommandRejectedException(ResultCode.RequestConflict, "The automatic paid open no longer matches its exact accepted FIFO box/tier.");
                ResolveBox(account, world, ResolveForbiddenLandBox.Types.Decision.Open,
                    new(ForbiddenCatalog.ManifestSha256, account.AccountId, front.RunId, 0, 0, 0, front.BoxId, 0, 0, BoxPrices[front.OpenCount], front.OpenCount),
                    acquired, random, boxRewardIdentity);
                result.BoxRewards.Add(acquired.Select(row => row.Clone())); break;
            case "finish":
                if (intended.FloorId != 0 || intended.BoxRunId != 0 || intended.BoxId != 0 || intended.OpenCount != 0 ||
                    intended.StopReason is not ("completed" or "old-box-pending" or "box-diamonds-not-enough"))
                    throw new InvalidDataException("Sweep completion carries an unknown exact stop reason or a fabricated reward step.");
                break;
            case "box-stop":
                var blocked = progress.PendingBoxes.FirstOrDefault();
                if (intended.FloorId != 0 || intended.BoxRunId != 0 || intended.BoxId != 0 || intended.OpenCount != 0 || plan.AutomaticBoxOpenCount == 0 || blocked is null ||
                    intended.StopReason switch {
                        "old-box-pending" => CanAutomaticallyOpen(plan, blocked),
                        "box-diamonds-not-enough" => !CanAutomaticallyOpen(plan, blocked) || world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance >= BoxPrices[blocked.OpenCount],
                        _ => true })
                    throw new InvalidDataException("Sweep automatic-box stop does not follow the actual FIFO quote and exact wallet.");
                break;
            default: throw new InvalidDataException("Unknown forbidden sweep source step kind.");
        }
        var sequence = progress.NextOperationSequence++; progress.StateVersion = checked(progress.StateVersion + 1);
        var grant = rewards.Grant(account, world, clock.GetUtcNow(), acquired); Bind(account, world);
        var response = new ExecuteForbiddenLandActionResponse { OpId = request.OpId, State = world.ForbiddenLand.Baseline.Clone(), Grant = grant };
        if (intended.Kind is "room" or "box") response.SweepResults.Add(result);
        response = ForbiddenProtocol.WithWallet(response, account.AccountId, world); account.World = world.ToByteArray();
        var step = intended with { RankSequenceBefore = rankBefore, RankSequenceAfter = data.Forbidden.NextRankSequence };
        return (new() { AccountId = account.AccountId, Command = 0, Sequence = sequence, AtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(),
            Request = parent.ForbiddenReceipt.Request, Response = response.ToByteArray(), BeforeAccount = before, AfterAccount = Copy(account), RandomDraws = random.ToArray(),
            BoxRewardIdentity = boxRewardIdentity }, step);
    }

    private static OperationRecord SweepOperation(ForbiddenReceipt receipt, string format) => new() {
        RequestSha256 = Hash(receipt.Request), Response = receipt.Response, CommittedAtMs = receipt.AtMs, ReceiptFormat = format,
        ForbiddenRuleVersion = ForbiddenCatalog.Version, ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256, ForbiddenReceipt = receipt,
        ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 };

    private ExecuteForbiddenLandActionResponse SweepResponse(ulong accountId, string key, bool replayed) => store.Commit(data =>
    {
        var (account, world, _) = Read(data, accountId); var parent = data.Operations[key];
        var response = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(parent.Response); var grant = response.Grant;
        var steps = data.Operations.Values.Where(row => row.ForbiddenSweepStep?.ParentKey == key).OrderBy(row => row.ForbiddenSweepStep!.Index).ToArray();
        foreach (var operation in steps)
        {
            var step = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(operation.Response); grant.Rewards.Add(step.Grant.Rewards.Select(row => row.Clone()));
            grant.HeroUpserts.Add(step.Grant.HeroUpserts.Select(row => row.Clone())); grant.GrantedHeroes.Add(step.Grant.GrantedHeroes.Select(row => row.Clone()));
            grant.EquipmentUpserts.Add(step.Grant.EquipmentUpserts.Select(row => row.Clone())); grant.GrantedEquipment.Add(step.Grant.GrantedEquipment.Select(row => row.Clone()));
            grant.SoulBoneUpserts.Add(step.Grant.SoulBoneUpserts.Select(row => row.Clone()));
            foreach (var row in step.SweepResults)
            {
                var actual = response.SweepResults.SingleOrDefault(value => value.FloorId == row.FloorId);
                if (actual is null) response.SweepResults.Add(row.Clone());
                else { actual.Rewards.Add(row.Rewards.Select(value => value.Clone())); actual.EncounterRewards.Add(row.EncounterRewards.Select(value => value.Clone())); actual.BoxRewards.Add(row.BoxRewards.Select(value => value.Clone())); }
            }
        }
        var orderedResults = response.SweepResults.OrderBy(row => row.FloorId).ToArray();
        response.SweepResults.Clear(); response.SweepResults.Add(orderedResults);
        rewards.Reconcile(grant, world); response.Replayed = replayed; response.State = world.ForbiddenLand.Baseline.Clone();
        account.World = world.ToByteArray(); var plan = parent.ForbiddenSweepPlan!;
        var paidBoxes = steps.Where(row => row.ForbiddenSweepStep!.Kind == "box").GroupBy(row => (row.ForbiddenSweepStep!.BoxRunId, row.ForbiddenSweepStep.BoxId))
            .Select(group => new ForbiddenLayerSweepBoxProjection(group.Key.BoxRunId, group.Key.BoxId, group.First().ForbiddenSweepStep!.OpenCount + 1,
                group.Last().ForbiddenSweepStep!.OpenCount + 1, group.Aggregate(0UL, (sum, row) => sum + BoxPrices[row.ForbiddenSweepStep!.OpenCount]),
                group.SelectMany(row => ExecuteForbiddenLandActionResponse.Parser.ParseFrom(row.Response).SweepResults.SelectMany(result => result.BoxRewards)).Select(row => row.Clone()).ToArray())).ToArray();
        return ForbiddenProtocol.WithLayerSweep(ForbiddenProtocol.WithWallet(response, accountId, world), new(accountId, plan.RunId, plan.FirstFloor, plan.TargetFloor,
            plan.AutomaticBoxOpenCount, checked((uint)steps.Count(row => row.ForbiddenSweepStep!.Kind == "room")), checked((uint)steps.Count(row => row.ForbiddenSweepStep!.Kind == "box")),
            steps.LastOrDefault()?.ForbiddenSweepStep is { Kind: "finish" } finish ? finish.StopReason : "interrupted", steps.LastOrDefault()?.ForbiddenSweepStep?.Index ?? 0,
            paidBoxes.Aggregate(0UL, (sum, row) => sum + row.SpentDiamonds), paidBoxes));
    });
}
