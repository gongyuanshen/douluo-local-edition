using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.HorseRacing.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class HorseRacingService
{
    private const int IntervalMs = 5000;
    private const int FatigueMs = 60000;
    private const int Channel = 13;
    private const int MessageCount = 11;
    private const int ItemLimit = 5;

    private ExecuteHorseRacingActionResponse ExecuteExtra(ulong accountId, ExecuteHorseRacingActionRequest request, byte[] bytes, string expectedRoundId)
    {
        var key = Key(accountId, request.OpId);
        var hash = FormationReceiptPolicy.Hash(bytes);
        var committed = false;
        uint committedWindow = 0;
        var committedPayload = "";
        var result = store.ResolveOrCommit(data =>
        {
            if (data.HorseRacingPhase2 is null)
                throw Reject(ResultCode.UnsupportedCommand, "赛马操作类型不受支持。");
            ValidateExtraRequest(request);
            if (!data.Operations.TryGetValue(key, out var previous)) return null;
            if (!IsPhase2Receipt(previous) || previous.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "该操作号已用于不同赛马操作。");
            var now = clock.GetUtcNow();
            if (now.ToUnixTimeMilliseconds() < previous.CommittedAtMs)
                throw new InvalidDataException("Race action replay precedes its actual commit.");
            var state = RequireActive(data, now);
            var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var reply = ExecuteHorseRacingActionResponse.Parser.ParseFrom(previous.Response);
            reply.Replayed = true;
            reply.StateJson = Project(data, state, accountId, HorseRacingRules.ViewWindow(now), now);
            rewards.Value.Reconcile(reply.Grant, world);
            return reply;
        }, data =>
        {
            var now = clock.GetUtcNow();
            var state = RequireActive(data, now);
            var window = HorseRacingRules.ViewWindow(now);
            if (request.WindowId != window.Id ||
                (!string.IsNullOrEmpty(expectedRoundId) && !string.Equals(expectedRoundId, WindowText(window), StringComparison.Ordinal)))
                throw Reject(ResultCode.RequestConflict, "赛马期次已更新，请重新选择。");
            if (!HorseRacingPhase2Migration.Enabled(data, window))
                throw Reject(ResultCode.ActivityUnavailable, "本赛期尚未启用赛马道具和频道。");
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var at = now.ToUnixTimeMilliseconds();
            var sequence = checked(data.FormationReceiptAudit!.CurrentReceipts.Length + 1);
            var previous = Extras(data).ToArray();
            if (previous.Length != 0 && at < previous[^1].AtMs || checked((ulong)at) < world.Ready.ServerTimeMs)
                throw new InvalidDataException("Horse racing action clock moved behind a signed observation.");

            var extra = new HorseRacingExtra(window.Id, sequence, bytes, world.ToByteArray(), "", 0, 0, 0, 0);
            object payload;
            string format;
            if (request.ActionKind == HorseRacingActionKind.Cheer)
            {
                var item = Item(request.ItemId);
                var current = previous.Where(row => row.Fact.WindowId == window.Id).ToArray();
                CheckItem(data, window, now, current, accountId);
                ResourceRecovery.Settle(world, now);
                var money = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == item.Wallet);
                if (money.Balance < item.Price) throw Reject(ResultCode.ActivityUnavailable, "赛马道具所需余额不足。");
                extra = extra with { BeforeWorld = world.ToByteArray() };
                var (bound, sample, outcome) = Outcome(data, current, request, accountId, at, sequence, item);
                extra = extra with { DrawBound = bound, Sample = sample, EventKey = outcome.Key, Squares = outcome.Squares };
                var track = Track(data, window, now, current.Append(new(accountId, at, request, extra)));
                payload = ItemPayload(request, item, outcome, track);
                money.Balance -= item.Price;
                account.World = world.ToByteArray();
                format = HorseRacingPhase2Migration.ItemsVersion;
            }
            else
            {
                CheckMessage(window, now, previous, accountId, request);
                payload = new { message = Message(accountId, at, request, world) };
                format = HorseRacingPhase2Migration.ChatVersion;
            }
            extra = extra with { AfterWorldSha256 = FormationReceiptPolicy.Hash(world.ToByteArray()) };
            var grant = new ResourceGrantCommit();
            rewards.Value.Reconcile(grant, world);
            var reply = new ExecuteHorseRacingActionResponse { OpId = request.OpId, ActivityId = ActivityId, WindowId = window.Id,
                ActionKind = request.ActionKind, Grant = grant, PayloadJson = JsonSerializer.Serialize(payload),
                StateJson = Project(data, state, accountId, window, now, pendingExtra: new(accountId, at, request, extra)) };
            var operation = new OperationRecord { RequestSha256 = hash, Response = reply.ToByteArray(), CommittedAtMs = at, ReceiptFormat = format,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256, HorseRacingExtra = extra };
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            committed = true;
            committedWindow = window.Id;
            committedPayload = reply.PayloadJson;
            return reply;
        });
        if (committed) RecordChange(committedWindow, request.ActionKind, accountId, committedPayload);
        return result;
    }

    internal static bool IsPhase2Receipt(OperationRecord record) => record.HorseRacingExtra is not null ||
        record.ReceiptFormat is HorseRacingPhase2Migration.ItemsVersion or HorseRacingPhase2Migration.ChatVersion;

    internal static void ValidateExtraOperation(OperationRecord operation, string key, ulong account, ushort command)
    {
        if (!IsPhase2Receipt(operation)) return;
        if (command != BetCommand || operation.HorseRacingExtra is not { } fact || operation.HorseRacingBet is not null)
            throw new InvalidDataException($"Race phase2 receipt {key} is missing its typed original action.");
        var request = ExecuteHorseRacingActionRequest.Parser.ParseFrom(fact.Request);
        try { ValidateExtraRequest(request, requireMatchingExpectedRound: true); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"Race phase2 receipt {key} has an invalid request.", error); }
        var response = ExecuteHorseRacingActionResponse.Parser.ParseFrom(operation.Response);
        var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        var item = request.ActionKind == HorseRacingActionKind.Cheer ? Item(request.ItemId) : null;
        var expectedFormat = item is null ? HorseRacingPhase2Migration.ChatVersion : HorseRacingPhase2Migration.ItemsVersion;
        if (operation.ReceiptFormat != expectedFormat || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 || operation.CommittedAtMs <= 0 ||
            request.WindowId != fact.WindowId || !request.ToByteArray().AsSpan().SequenceEqual(fact.Request) ||
            Key(account, request.OpId) != key || fact.Sequence <= 0 || operation.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request) ||
            world.Profile.Baseline.Role.PlayerId != account || response.OpId != request.OpId || response.ActivityId != ActivityId ||
            response.WindowId != fact.WindowId || response.ActionKind != request.ActionKind || response.Replayed ||
            response.Grant is null || response.Grant.Rewards.Count != 0)
            throw new InvalidDataException($"Race phase2 receipt {key} has inconsistent original identity or result.");
        if (item is not null)
        {
            var balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == item.Wallet);
            if (balance.Balance < item.Price) throw new InvalidDataException($"Race phase2 receipt {key} has no actual quoted funds.");
            balance.Balance -= item.Price;
        }
        if (FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256 ||
            !response.Grant.CurrencyBalances.Select(row => (row.CurrencyId, row.Balance)).SequenceEqual(
                world.Wallet.Baseline.Currencies.Select(row => (row.CurrencyId, row.Balance))))
            throw new InvalidDataException($"Race phase2 receipt {key} changed its actual owned wallet or saved state.");
    }

    private static void ValidatePhase2Receipts(SaveData data)
    {
        HorseRacingPhase2Migration.Validate(data);
        if (data.HorseRacingPhase2 is null) return;
        _ = HorseRacingPhase2Catalog.Items.Value;
        var prefix = new List<ExtraAction>();
        foreach (var row in Extras(data))
        {
            var window = HorseRacingRules.ParseWindow(row.Fact.WindowId);
            var time = DateTimeOffset.FromUnixTimeMilliseconds(row.AtMs);
            var key = Key(row.AccountId, row.Request.OpId);
            var receipt = data.Operations[key];
            ValidateExtraOperation(receipt, key, row.AccountId, BetCommand);
            if (!HorseRacingPhase2Migration.Enabled(data, window) || prefix.Count != 0 && row.AtMs < prefix[^1].AtMs)
                throw new InvalidDataException($"Race phase2 receipt {key} crosses the signed activation or clock.");
            var current = prefix.Where(previous => previous.Fact.WindowId == window.Id).ToArray();
            var world = EnterWorldResponse.Parser.ParseFrom(row.Fact.BeforeWorld);
            object expected;
            try
            {
                if (row.Request.ActionKind == HorseRacingActionKind.Cheer)
                {
                    CheckItem(data, window, time, current, row.AccountId);
                    var item = Item(row.Request.ItemId);
                    var (bound, sample, result) = Outcome(data, current, row.Request, row.AccountId, row.AtMs, row.Fact.Sequence, item);
                    if ((row.Fact.DrawBound, row.Fact.Sample, row.Fact.EventKey, row.Fact.Squares) != (bound, sample, result.Key, result.Squares))
                        throw new InvalidDataException($"Race phase2 receipt {key} changed its actual fatigue or signed draw.");
                    expected = ItemPayload(row.Request, item, result, Track(data, window, time, current.Append(row)));
                }
                else
                {
                    CheckMessage(window, time, prefix, row.AccountId, row.Request);
                    if ((row.Fact.DrawBound, row.Fact.Sample, row.Fact.EventKey, row.Fact.Squares) != (0, 0, 0, 0))
                        throw new InvalidDataException($"Race chat receipt {key} incorrectly contains an item action.");
                    expected = new { message = Message(row.AccountId, row.AtMs, row.Request, world) };
                }
            }
            catch (CommandRejectedException error)
            { throw new InvalidDataException($"Race phase2 receipt {key} did not qualify at its actual commit.", error); }
            if (JsonSerializer.Serialize(expected) != ExecuteHorseRacingActionResponse.Parser.ParseFrom(receipt.Response).PayloadJson)
                throw new InvalidDataException($"Race phase2 receipt {key} changed its exact source result.");
            prefix.Add(row);
        }
        if (prefix.Count != data.Operations.Values.Count(IsPhase2Receipt))
            throw new InvalidDataException("Horse racing phase2 operations are outside the signed activation prefix.");
    }

    private static IEnumerable<ExtraAction> Extras(SaveData data)
    {
        if (data.HorseRacingPhase2 is not { } activation) yield break;
        var audit = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = activation.PriorCount; index < audit.Length; index++)
        {
            var row = audit[index];
            var record = data.Operations[row.OperationKey];
            if (!IsPhase2Receipt(record)) continue;
            if (row.Command != BetCommand || record.HorseRacingExtra is not { } fact || fact.Sequence != index + 1)
                throw new InvalidDataException($"Horse racing phase2 receipt {row.OperationKey} is outside its signed sequence.");
            yield return new(row.AccountId, record.CommittedAtMs, ExecuteHorseRacingActionRequest.Parser.ParseFrom(fact.Request), fact);
        }
    }

    private static void ValidateExtraRequest(ExecuteHorseRacingActionRequest request, bool requireMatchingExpectedRound = false)
    {
        if (request.ActionKind is not (HorseRacingActionKind.Cheer or HorseRacingActionKind.SendMessage))
            throw Reject(ResultCode.UnsupportedCommand, "赛马操作类型不受支持。");
        var wire = request.ToByteArray();
        var validWire = HorseRacingWire.TryReadExpectedRoundId(wire, out var expectedRoundId);
        CheckView(request.ActivityId, request.WindowId, validWire);
        if (!string.IsNullOrEmpty(expectedRoundId))
        {
            if (!HorseRacingRules.TryParseWindowId(expectedRoundId, out var expectedWindow))
                throw Reject(ResultCode.BadPayload, "赛马预期期次格式无效。");
            if (requireMatchingExpectedRound && expectedWindow != request.WindowId)
                throw Reject(ResultCode.RequestConflict, "赛马期次已更新，请重新选择。");
        }
        if (request.OpId.Length != 16 || request.Amount != 0)
            throw Reject(ResultCode.BadPayload, "赛马道具和聊天需要原操作号且不携带助威金额。");
        if (request.ActionKind == HorseRacingActionKind.Cheer)
        {
            if (request.HorseId is < 101 or > 104 || request.ItemId is < 1 or > 5 || request.Content.Length != 0)
                throw Reject(ResultCode.BadPayload, "赛马道具需要一匹原赛马和一个原道具。");
            return;
        }
        if (request.HorseId != 0 || request.ItemId != 0)
            throw Reject(ResultCode.BadPayload, "赛马频道发言仅接收原文本。");
        ChatService.ValidateText(request.Content);
    }

    private static void CheckItem(SaveData data, HorseRacingWindow window, DateTimeOffset now, ExtraAction[] previous, ulong owner)
    {
        if (window.Phase(now) != "running" || Track(data, window, now, previous).Any(row => row.Distance >= HorseRacingRules.SprintDistance))
            throw Reject(ResultCode.ActivityUnavailable, "赛马道具只在开跑后且全场尚未冲刺时可用。");
        var owned = previous.Where(row => row.AccountId == owner && row.Request.ActionKind == HorseRacingActionKind.Cheer).ToArray();
        if (owned.Length >= ItemLimit)
            throw Reject(ResultCode.ActivityUnavailable, "本期已使用五次赛马道具。");
        if (owned.Length != 0 && now.ToUnixTimeMilliseconds() - owned[^1].AtMs < IntervalMs)
            throw Reject((ResultCode)208, "两次使用赛马道具至少间隔五秒。");
    }

    private static void CheckMessage(HorseRacingWindow window, DateTimeOffset now, IEnumerable<ExtraAction> previous, ulong owner,
        ExecuteHorseRacingActionRequest request)
    {
        if (now < window.PrepareAt || now >= window.CloseAt)
            throw Reject(ResultCode.ActivityUnavailable, "赛马频道只开放到本期领奖结束。");
        var messages = previous.Where(row => row.Request.ActionKind == HorseRacingActionKind.SendMessage).ToArray();
        if (messages.Any(row => row.Request.OpId == request.OpId))
            throw Reject(ResultCode.RequestConflict, "该原消息编号已被使用。");
        var last = messages.LastOrDefault(row => row.AccountId == owner);
        if (last is not null && now.ToUnixTimeMilliseconds() - last.AtMs < IntervalMs)
            throw Reject((ResultCode)208, "赛马频道两次发言至少间隔五秒。");
    }

    private static (int Bound, int Sample, HorseItemOutcome Outcome) Outcome(SaveData data, ExtraAction[] previous,
        ExecuteHorseRacingActionRequest request, ulong owner, long at, int sequence, HorseItem item)
    {
        if (previous.Count(row => row.AccountId == owner && row.Request.ActionKind == HorseRacingActionKind.Cheer &&
            row.Request.HorseId == request.HorseId && row.AtMs > at - FatigueMs) >= 2)
            return (0, 0, item.Dizzy);
        if (item.Outcomes.Length == 1) return (0, 0, item.Outcomes[0]);
        var bound = item.Outcomes.Sum(row => row.Weight);
        var input = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{HorseRacingPhase2Migration.ItemsVersion}/{request.WindowId}/{owner}/{sequence}/{Convert.ToHexString(request.OpId.Span)}"));
        var seed = HMACSHA256.HashData(HorseRacingMigration.Authority(data), input);
        var sample = checked((int)(BinaryPrimitives.ReadUInt64BigEndian(seed) % (ulong)bound));
        var cursor = 0;
        return (bound, sample, item.Outcomes.First(row => (cursor += row.Weight) > sample));
    }

    private static HorseRacingTrack[] Track(SaveData data, HorseRacingWindow window, DateTimeOffset now, IEnumerable<ExtraAction> actions)
    {
        var baseline = HorseRacingRules.Track(window, now, HorseRacingMigration.Authority(data));
        var effective = actions.Where(row => row.Request.ActionKind == HorseRacingActionKind.Cheer && row.Fact.Squares > 0 &&
            row.AtMs <= now.ToUnixTimeMilliseconds()).ToLookup(row => row.Request.HorseId);
        var elapsed = Math.Max(0L, now.ToUnixTimeMilliseconds() - window.StartAt.ToUnixTimeMilliseconds());
        return baseline.Select(horse =>
        {
            var finish = (long)horse.FinishMilliseconds;
            var squares = 0;
            foreach (var move in effective[horse.HorseId])
            {
                var at = move.AtMs - window.StartAt.ToUnixTimeMilliseconds();
                if (finish <= at) break;
                squares += move.Fact.Squares;
                var needed = Math.Max(0, HorseRacingRules.FinishDistance - squares * HorseRacingRules.FinishDistance / 93);
                var theoretical = (needed * (long)horse.FinishMilliseconds + HorseRacingRules.FinishDistance - 1) / HorseRacingRules.FinishDistance;
                finish = Math.Max(at, theoretical);
            }
            var distance = elapsed * HorseRacingRules.FinishDistance / horse.FinishMilliseconds +
                squares * HorseRacingRules.FinishDistance / 93;
            return new HorseRacingTrack(horse.HorseId, checked((int)Math.Min(HorseRacingRules.FinishDistance, distance)), checked((int)finish));
        }).ToArray();
    }

    private static uint[] RaceRanking(SaveData data, HorseRacingWindow window, DateTimeOffset now)
    {
        if (now < window.FinishAt) throw new InvalidDataException("Horse race rankings require an actual finished window.");
        return Ordered(Track(data, window, now, Extras(data).Where(row => row.Fact.WindowId == window.Id)));
    }

    private static uint[] Ordered(HorseRacingTrack[] rows) =>
        rows.OrderBy(row => row.FinishMilliseconds).ThenBy(row => row.HorseId).Select(row => row.HorseId).ToArray();

    private static object ItemPayload(ExecuteHorseRacingActionRequest request, HorseItem item, HorseItemOutcome outcome, HorseRacingTrack[] track) => new
    {
        horse_id = request.HorseId, item_id = request.ItemId, current_distance = NativeDistance(track.Single(row => row.HorseId == request.HorseId).Distance),
        horse_animation = outcome.Animation, result_effect = outcome.Effect, projectile_effect = item.Projectile,
        projectile_scale_milli = item.Scale, event_key = outcome.Key
    };

    private static object Message(ulong owner, long at, ExecuteHorseRacingActionRequest request, EnterWorldResponse world) => new
    {
        message_id = Convert.ToHexString(request.OpId.Span), player_id = owner.ToString(CultureInfo.InvariantCulture),
        player_name = world.Profile.Baseline.Role.Name, avatar_id = world.Profile.Baseline.Role.AvatarId,
        avatar_frame_id = 0, vip_level = world.Profile.Baseline.VipLevel, content = request.Content, created_at = at / 1000, channel = Channel
    };

    private static object[] Messages(SaveData data, ulong viewer, IEnumerable<ExtraAction> actions) =>
        actions.Where(row => row.Request.ActionKind == HorseRacingActionKind.SendMessage &&
            !data.FriendEnergy!.Blocks.Any(block => block.AccountId == viewer && block.TargetId == row.AccountId))
            .TakeLast(MessageCount).Select(row => Message(row.AccountId, row.AtMs, row.Request,
                EnterWorldResponse.Parser.ParseFrom(row.Fact.BeforeWorld))).ToArray();

    private static HorseItem Item(uint id) => HorseRacingPhase2Catalog.Items.Value.Single(item => item.Id == id);
    private sealed record ExtraAction(ulong AccountId, long AtMs, ExecuteHorseRacingActionRequest Request, HorseRacingExtra Fact);
}
