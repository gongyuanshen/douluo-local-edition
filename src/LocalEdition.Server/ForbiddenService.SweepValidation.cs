using System.Text.Json;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private static void ValidateSweepOperation(OperationRecord operation, ushort command)
    {
        var r = operation.ForbiddenReceipt;
        if (r is null || r.Command != command || command is not (0 or 138) || r.AccountId == 0 || r.Sequence == 0 || r.AtMs != operation.CommittedAtMs ||
            r.BeforeAccount.AccountId != r.AccountId || r.AfterAccount.AccountId != r.AccountId || r.BeforeAccount.Forbidden?.NextOperationSequence != r.Sequence ||
            r.AfterAccount.Forbidden?.NextOperationSequence != checked(r.Sequence + 1) || r.RandomDraws is null || r.Battle is not null || r.AffectedAccounts is { Length: > 0 } ||
            operation.ForbiddenRuleVersion != ForbiddenCatalog.Version || operation.ForbiddenSourceSha256 != ForbiddenCatalog.ManifestSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response) ||
            (command == 138 ? operation.ReceiptFormat != SweepRequestFormat || operation.ForbiddenSweepPlan is null || operation.ForbiddenSweepStep is not null :
                operation.ReceiptFormat != SweepStepFormat || operation.ForbiddenSweepPlan is not null || operation.ForbiddenSweepStep is null))
            throw new InvalidDataException("Forbidden sweep lost its exact real request/child format, full source/resource provenance or canonical before/after sequence.");
        var request = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(r.Request); var response = ExecuteForbiddenLandActionResponse.Parser.ParseFrom(r.Response);
        if (request.OpId.Length != 16 || request.ActionCase != ExecuteForbiddenLandActionRequest.ActionOneofCase.Sweep || response.OpId != request.OpId || response.Replayed ||
            response.State is null || response.Grant is null || !response.State.Equals(EnterWorldResponse.Parser.ParseFrom(r.AfterAccount.World).ForbiddenLand.Baseline))
            throw new InvalidDataException("Sweep source request/response echo or authoritative after-state is invalid.");
        if (operation.ForbiddenSweepPlan is { } plan && (plan.RunId == 0 || plan.LayerId is < 1 or > 10 || plan.Floors is not { Length: > 0 } ||
            plan.FirstFloor != plan.Floors[0] || plan.TargetFloor != plan.Floors[^1] || plan.TargetFloor != request.Sweep.TargetFloor || plan.AutomaticBoxOpenCount != request.Sweep.AutomaticBoxOpenCount ||
            plan.AutomaticBoxOpenCount > 5 || plan.AutomaticBoxPolicy is not (null or RetainedFifoBoxPolicy) || !plan.Floors.SequenceEqual(plan.Floors.Distinct().Order())))
            throw new InvalidDataException("Accepted forbidden sweep plan is absent, unordered, duplicated or differs from its real request.");
        if (operation.ForbiddenSweepStep is { } step && (step.Index == 0 || step.RunId == 0 || step.ParentRequestSha256 != operation.RequestSha256 ||
            step.RankSequenceBefore == 0 || step.RankSequenceAfter == 0 || step.Kind is not ("room" or "box" or "finish" or "box-stop")))
            throw new InvalidDataException("Forbidden sweep child lost its parent request, unique sequence, exact rank boundary or source action.");
        ValidateBoxRewardIdentity(r, operation.ForbiddenSweepStep?.Kind == "box");
        ValidateWallet(response, r);
    }

    private void ValidateSweepSourceReceipts(SaveData data, FrozenSourceScope? frozen)
    {
        var childrenByParent = data.Operations.Where(pair => pair.Value.ForbiddenSweepStep is not null)
            .ToLookup(pair => pair.Value.ForbiddenSweepStep!.ParentKey, StringComparer.Ordinal);
        foreach (var (key, parent) in data.Operations.Where(pair => pair.Value.ForbiddenSweepPlan is not null))
        {
            var parentProof = frozen?.Key(key);
            var r = parent.ForbiddenReceipt!;
            if (frozen?.Verified(parentProof) != true)
            {
                ValidateSweepOperation(parent, 138);
                var request = ExecuteForbiddenLandActionRequest.Parser.ParseFrom(r.Request);
                if (key != $"{r.AccountId}/138/{Convert.ToHexString(request.OpId.Span)}") throw new InvalidDataException("Sweep parent was relabeled or moved to another account/request key.");
                var account = Copy(r.BeforeAccount); var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                var replay = new ForbiddenService(this, new ReceiptTime(r.AtMs), _ => throw new InvalidDataException("Sweep acceptance must never draw rewards."));
                var actual = replay.AcceptSweep(account, world, request, ForbiddenProtocol.ExpectedBinding(request), parent.ForbiddenSweepPlan!.AutomaticBoxPolicy);
                if (!SameSweep(actual.Receipt, r) || !SameSweep(actual.Plan, parent.ForbiddenSweepPlan))
                    throw new InvalidDataException("Accepted sweep differs from the full actual run, contiguous historical three-star eligibility or exact source gate.");
                frozen?.Record(parentProof);
            }
            var children = childrenByParent[key].OrderBy(pair => pair.Value.ForbiddenSweepStep!.Index);
            var plan = parent.ForbiddenSweepPlan!; uint index = 0; var rooms = new List<uint>(); string? boxStop = null; var finished = false;
            foreach (var (childKey, child) in children)
            {
                var childProof = parentProof is { } verifiedParent
                    ? frozen!.Key(childKey, new(Context: verifiedParent.ReceiptHash)) : null;
                var verifiedChild = frozen?.Verified(childProof) == true;
                if (!verifiedChild) ValidateSweepOperation(child, 0);
                var step = child.ForbiddenSweepStep!;
                if (finished || step.Index != ++index || step.ParentRequestSha256 != parent.RequestSha256 || step.RunId != plan.RunId ||
                    child.ForbiddenReceipt!.AccountId != r.AccountId || childKey != SweepStepKey(r.AccountId, step) || !child.ForbiddenReceipt.Request.AsSpan().SequenceEqual(r.Request))
                    throw new InvalidDataException("Sweep children are missing, duplicated, continued after finish or belong to another original parent/run/source.");
                var requiredKind = rooms.Count == plan.Floors.Length ? "finish" : "room";
                if (rooms.Count != 0 && boxStop is null && plan.AutomaticBoxOpenCount != 0)
                {
                    var pending = child.ForbiddenReceipt.BeforeAccount.Forbidden!.PendingBoxes.FirstOrDefault();
                    if (pending is not null)
                    {
                        var beforeWorld = EnterWorldResponse.Parser.ParseFrom(child.ForbiddenReceipt.BeforeAccount.World);
                        requiredKind = !CanAutomaticallyOpen(plan, pending) ||
                            beforeWorld.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance < BoxPrices[pending.OpenCount] ? "box-stop" : "box";
                    }
                }
                if (step.Kind != requiredKind) throw new InvalidDataException("Sweep history skipped or reordered an actually required source room, paid FIFO open, explicit stop or finish.");
                switch (step.Kind)
                {
                    case "room": rooms.Add(step.FloorId); if (!rooms.SequenceEqual(plan.Floors.Take(rooms.Count))) throw new InvalidDataException("Actual sweep rooms are not an exact accepted contiguous prefix."); break;
                    case "box": if (boxStop is not null || plan.AutomaticBoxPolicy is null && !rooms.Contains(step.BoxId)) throw new InvalidDataException("Automatic open bypassed a saved stop or its actually swept box room."); break;
                    case "box-stop": if (boxStop is not null) throw new InvalidDataException("Automatic boxes stopped more than once."); boxStop = step.StopReason; break;
                    case "finish":
                        if (!rooms.SequenceEqual(plan.Floors) || step.StopReason != (boxStop ?? "completed")) throw new InvalidDataException("Sweep finish fabricated unexecuted rooms or another actual box stop.");
                        finished = true; break;
                }
                if (verifiedChild) continue;
                var cr = child.ForbiddenReceipt; var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId,
                    TicketSigningKey = data.TicketSigningKey, Accounts = [Copy(cr.BeforeAccount)], Operations = [], Forbidden = NewWorld(), FormationReceiptAuthority = data.FormationReceiptAuthority };
                detached.Forbidden.NextRankSequence = step.RankSequenceBefore; var draws = new Queue<ForbiddenRandomDraw>(cr.RandomDraws);
                var reducer = new ForbiddenService(this, new ReceiptTime(cr.AtMs), maximum =>
                { if (!draws.TryDequeue(out var draw) || draw.UpperBound != maximum) throw new InvalidDataException("Sweep source RNG bounds/sequence differ."); return draw.Value; });
                var owner = detached.Accounts.Single(); var state = EnterWorldResponse.Parser.ParseFrom(owner.World);
                var produced = reducer.ReduceSweepStep(detached, owner, state, parent, step, cr.BoxRewardIdentity);
                if (draws.Count != 0 || !SameSweep(produced.Receipt, cr) || !SameSweep(produced.Step, step))
                    throw new InvalidDataException("Sweep source replay differs in exact paid tier/complete reward pool, real stars/box/shelf source state, instances, wallet/time or frozen full after-account.");
                frozen?.Record(childProof);
            }
        }
        foreach (var group in childrenByParent)
            if (!data.Operations.TryGetValue(group.Key, out var parent) || parent.ForbiddenSweepPlan is null)
                throw new InvalidDataException("Forbidden sweep child has no actual immutable accepted parent.");
    }
    private static bool SameSweep<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
}
