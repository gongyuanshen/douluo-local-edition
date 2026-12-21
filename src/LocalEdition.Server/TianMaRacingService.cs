using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed class TianMaRacingService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Feature = TianMaRacingWire.Feature;
    public const ushort ActionCommand = 259;
    private const uint SoulCoinWallet = 2;
    private const uint DiamondWallet = 3;
    private const int NativeTrack = 78;
    private const int NativeSprint = TianMaRacingRules.SprintDistance * NativeTrack / TianMaRacingRules.FinishDistance;
    private const int IntervalMs = 5000;
    private const int FatigueMs = 60000;
    private const int MessageCount = 11;
    private const int ItemLimit = 5;
    private const int Channel = 13;

    private static readonly JsonSerializerOptions StrictPayloadJson = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly Lazy<AcquisitionRewards> rewards = new(() => new(catalogRoot));
    private readonly object pushGate = new();
    private long changeSequence;
    private ChangeEvent? lastChange;
    private readonly Dictionary<ulong, long> lastActorChangeSequence = [];

    public sealed record TianMaPushCursor(long ChangeSequence, uint WindowId, string Phase, long Revision);
    private sealed record ChangeEvent(long Sequence, uint WindowId, string Action, ulong ActorAccountId, string PayloadJson);

    public GetFeatureViewResponse GetView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = request.Feature, View = request.View };
        if (request.Feature != Feature || request.View is not ("state" or "history") ||
            !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "天马赛场视图仅支持 canonical state 或 history 请求。");

        _ = TianMaRacingCatalog.Shared;
        SettleNow();
        return store.ReadActivityProjection(data =>
        {
            var now = clock.GetUtcNow();
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            if (data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null)
            {
                if (request.View == "history")
                {
                    return new GetFeatureViewResponse
                    {
                        ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            rule_version = TianMaRacingRules.StateVersion,
                            voucher_balance = account.VoucherBalance,
                            diamond_balance = Diamonds(world).Balance,
                            rounds = Array.Empty<object>()
                        }))
                    };
                }
                return new GetFeatureViewResponse
                {
                    ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        rule_version = TianMaRacingRules.StateVersion,
                        open = false,
                        reason = "天马赛场需要启用正式存档签账。",
                        voucher_balance = account.VoucherBalance
                    }))
                };
            }

            CheckClock(data, now, currentSettlement: false);
            if (request.View == "history")
            {
                var settlements = data.TianMaRacing?.Settlements ?? [];
                var catalog = TianMaRacingCatalog.Shared;
                var rounds = settlements.OrderByDescending(row => row.WindowId).Take(20).Select(row =>
                {
                    var window = TianMaRacingRules.ParseWindow(row.WindowId);
                    var mine = row.Awards.SingleOrDefault(a => a.AccountId == accountId);
                    return new
                    {
                        round_id = WindowText(window),
                        starts_at = window.StartAt.ToUnixTimeSeconds(),
                        settled_at = row.AtMs / 1000,
                        ranking = row.Ranking,
                        my_record = mine is null ? null : new
                        {
                            horse_id = mine.HorseId,
                            horse_name = catalog.Horses.Single(h => h.Id == mine.HorseId).Name,
                            bet_amount = mine.BetAmount,
                            rank = mine.Rank,
                            returned_vouchers = mine.ReturnedVouchers,
                            returned_diamonds = mine.ReturnedDiamonds,
                            payout_mode = "direct-idempotent-permanent"
                        }
                    };
                }).ToArray();
                return new GetFeatureViewResponse
                {
                    ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        rule_version = TianMaRacingRules.StateVersion,
                        source_sha256 = catalog.SourceSha256,
                        voucher_balance = account.VoucherBalance,
                        diamond_balance = Diamonds(world).Balance,
                        rounds
                    }))
                };
            }

            var stateJson = ProjectState(data, account, world, TianMaRacingRules.ViewWindow(now), now);
            return new GetFeatureViewResponse { ProjectionJson = ByteString.CopyFromUtf8(stateJson) };
        });
    }

    public ExecuteFeatureActionResponse Execute(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire) =>
        ExecuteDetailed(accountId, request, wire).Response;

    internal (ExecuteFeatureActionResponse Response, bool Replayed) ExecuteDetailed(ulong accountId, ExecuteFeatureActionRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = request.Feature,
            Action = request.Action,
            PayloadJson = request.PayloadJson
        };
        if (request.Feature != Feature || request.OperationId.Length != 16 ||
            request.Action is not ("bet" or "cheer" or "chat") || !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "天马赛场操作请求格式或 op_id 无效。");

        _ = TianMaRacingCatalog.Shared;
        return request.Action switch
        {
            "bet" => ExecuteBet(accountId, request, wire.ToArray()),
            "cheer" => ExecuteCheer(accountId, request, wire.ToArray()),
            "chat" => ExecuteChat(accountId, request, wire.ToArray()),
            _ => throw Reject(ResultCode.UnsupportedCommand, "天马赛场操作类型不受支持。")
        };
    }

    private (ExecuteFeatureActionResponse Response, bool Replayed) ExecuteBet(ulong accountId, ExecuteFeatureActionRequest request, byte[] wireBytes)
    {
        var payload = ParseBetPayload(request.PayloadJson.Span);
        var key = Key(accountId, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wireBytes);
        var committed = false;
        uint committedWindow = 0;
        var committedPayload = "";

        var result = store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsBetReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "该操作号已用于不同天马助威参数。");
            ValidateBetOperation(prior, key, accountId, ActionCommand);
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            CheckClock(data, now, currentSettlement: false);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var fact = prior.TianMaRacingBet!;
            var stateJson = ProjectState(data, account, world, TianMaRacingRules.ViewWindow(now), now);
            return BuildActionResponse(world, account.VoucherBalance, "bet", replayed: true, stateJson, new
            {
                horse_id = fact.HorseId,
                amount = fact.Amount,
                voucher_balance = account.VoucherBalance
            });
        }, data =>
        {
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            SettleDueCore(data, now, currentSettlement: false);
            CheckClock(data, now, currentSettlement: false);
            var window = TianMaRacingRules.ViewWindow(now);
            if (!string.Equals(payload.expected_round_id, WindowText(window), StringComparison.Ordinal))
                throw Reject(ResultCode.RequestConflict, "天马赛场期次已更新，请重新选择。");
            if (window.Phase(now) != "ready")
                throw Reject(ResultCode.ActivityUnavailable, "本期不在天马赛场助威准备时间。");

            var bets = Bets(data).Where(row => row.Fact.WindowId == window.Id).ToArray();
            var at = now.ToUnixTimeMilliseconds();
            if (bets.Any(row => row.AtMs > at) || at < LatestVoucherTimestamp(data, accountId))
                throw new InvalidDataException("TianMa race clock precedes a signed bet or voucher receipt.");
            if (bets.Any(row => row.AccountId == accountId))
                throw Reject(ResultCode.ActivityUnavailable, "本期已助威一次，每期仅可助威一匹天马。");

            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.SettleCurrent(world, now);
            if (account.VoucherBalance > VoucherRedemptionService.BalanceLimit)
                throw new InvalidDataException("Account voucher balance exceeds native wallet limit.");
            if (account.VoucherBalance < payload.amount)
                throw Reject(ResultCode.VoucherBalanceNotEnough, $"代金券不足，当前余额 {account.VoucherBalance}，需要 {payload.amount}。");

            var beforeWorld = world.ToByteArray();
            var voucherBefore = account.VoucherBalance;
            account.VoucherBalance = checked(voucherBefore - payload.amount);
            account.World = beforeWorld;
            account.ObservedWorldInteractionAtMs = Math.Max(account.ObservedWorldInteractionAtMs ?? 0uL, checked((ulong)at));
            data.TianMaRacing ??= TianMaRacingStatePolicy.CreateEmpty(data);

            var fact = new TianMaRacingBetFact(
                TianMaRacingCatalog.Shared.SourceSha256,
                window.Id,
                payload.horse_id,
                payload.amount,
                voucherBefore,
                account.VoucherBalance,
                wireBytes,
                beforeWorld,
                FormationReceiptPolicy.Hash(account.World));

            var supporters = bets.Count(row => row.Fact.HorseId == payload.horse_id) + 1;
            var eventPayload = new { horse_id = payload.horse_id, amount = payload.amount, supporters, voucher_balance = account.VoucherBalance };
            var stateJson = ProjectState(data, account, world, window, now, pendingBet: (accountId, fact));
            var reply = BuildActionResponse(world, account.VoucherBalance, "bet", replayed: false, stateJson, eventPayload);

            var operation = new OperationRecord
            {
                ReceiptFormat = TianMaRacingRules.BetVersion,
                CommittedAtMs = at,
                Response = reply.ToByteArray(),
                RequestSha256 = hash,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                TianMaRacingBet = fact
            };
            ValidateBetOperation(operation, key, accountId, ActionCommand);
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            committed = true;
            committedWindow = window.Id;
            committedPayload = JsonSerializer.Serialize(new { supporters, horse_id = payload.horse_id });
            return reply;
        });

        if (committed) RecordChange(committedWindow, "bet", accountId, committedPayload);
        return (result, !committed);
    }

    private (ExecuteFeatureActionResponse Response, bool Replayed) ExecuteCheer(ulong accountId, ExecuteFeatureActionRequest request, byte[] wireBytes)
    {
        var payload = ParseCheerPayload(request.PayloadJson.Span);
        var key = Key(accountId, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wireBytes);
        var committed = false;
        uint committedWindow = 0;
        var committedPayload = "";

        var result = store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsItemsReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "该操作号已用于不同天马道具参数。");
            ValidateExtraOperation(prior, key, accountId, ActionCommand);
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            CheckClock(data, now, currentSettlement: false);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var savedReply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            using var savedDoc = JsonDocument.Parse(savedReply.ResultJson.ToByteArray());
            var savedCheer = savedDoc.RootElement.GetProperty("payload").Clone();
            var stateJson = ProjectState(data, account, world, TianMaRacingRules.ViewWindow(now), now);
            return BuildActionResponse(world, account.VoucherBalance, "cheer", replayed: true, stateJson, savedCheer);
        }, data =>
        {
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            SettleDueCore(data, now, currentSettlement: false);
            CheckClock(data, now, currentSettlement: false);
            var window = TianMaRacingRules.ViewWindow(now);
            if (!string.Equals(payload.expected_round_id, WindowText(window), StringComparison.Ordinal))
                throw Reject(ResultCode.RequestConflict, "天马赛场期次已更新，请重新选择。");

            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var at = now.ToUnixTimeMilliseconds();
            var previous = Extras(data).ToArray();
            if (previous.Length != 0 && at < previous[^1].AtMs || checked((ulong)at) < world.Ready.ServerTimeMs)
                throw new InvalidDataException("TianMa cheer clock moved behind a signed observation.");

            var current = previous.Where(row => row.Fact.WindowId == window.Id).ToArray();
            CheckItem(data, window, now, current, accountId);
            var item = Item(payload.item_id);
            ResourceRecovery.SettleCurrent(world, now);
            var money = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == item.Wallet);
            if (money.Balance < item.Price)
                throw Reject(ResultCode.ActivityUnavailable, "天马助威道具所需余额不足。");

            var beforeWorld = world.ToByteArray();
            var sequence = checked(data.FormationReceiptAudit!.CurrentReceipts.Length + 1);
            var (bound, sample, outcome) = Outcome(data, current, window.Id, payload.horse_id, request.OperationId, accountId, at, sequence, item);
            money.Balance = checked(money.Balance - item.Price);
            account.World = world.ToByteArray();
            account.ObservedWorldInteractionAtMs = Math.Max(account.ObservedWorldInteractionAtMs ?? 0uL, checked((ulong)at));
            data.TianMaRacing ??= TianMaRacingStatePolicy.CreateEmpty(data);

            var fact = new TianMaRacingExtraFact(
                TianMaRacingCatalog.Shared.SourceSha256,
                window.Id,
                "cheer",
                sequence,
                payload.horse_id,
                payload.item_id,
                "",
                wireBytes,
                beforeWorld,
                FormationReceiptPolicy.Hash(account.World),
                bound,
                sample,
                outcome.Key,
                outcome.Squares);

            var extraAction = new ExtraAction(accountId, at, request.OperationId, fact);
            var track = Track(data, window, now, current.Append(extraAction));
            var cheerPayload = ItemPayload(payload.horse_id, payload.item_id, item, outcome, track);
            var stateJson = ProjectState(data, account, world, window, now, pendingExtra: extraAction);
            var reply = BuildActionResponse(world, account.VoucherBalance, "cheer", replayed: false, stateJson, cheerPayload);

            var operation = new OperationRecord
            {
                ReceiptFormat = TianMaRacingRules.ItemsVersion,
                CommittedAtMs = at,
                Response = reply.ToByteArray(),
                RequestSha256 = hash,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                TianMaRacingExtra = fact
            };
            ValidateExtraOperation(operation, key, accountId, ActionCommand);
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            committed = true;
            committedWindow = window.Id;
            committedPayload = JsonSerializer.Serialize(cheerPayload);
            return reply;
        });

        if (committed) RecordChange(committedWindow, "cheer", accountId, committedPayload);
        return (result, !committed);
    }

    private (ExecuteFeatureActionResponse Response, bool Replayed) ExecuteChat(ulong accountId, ExecuteFeatureActionRequest request, byte[] wireBytes)
    {
        var payload = ParseChatPayload(request.PayloadJson.Span);
        var key = Key(accountId, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wireBytes);
        var committed = false;
        uint committedWindow = 0;
        var committedPayload = "";

        var result = store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior)) return null;
            if (!IsChatReceipt(prior) || prior.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "该操作号已用于不同天马聊天参数。");
            ValidateExtraOperation(prior, key, accountId, ActionCommand);
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            CheckClock(data, now, currentSettlement: false);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var savedReply = ExecuteFeatureActionResponse.Parser.ParseFrom(prior.Response);
            using var savedDoc = JsonDocument.Parse(savedReply.ResultJson.ToByteArray());
            var savedMsg = savedDoc.RootElement.GetProperty("payload").Clone();
            var stateJson = ProjectState(data, account, world, TianMaRacingRules.ViewWindow(now), now);
            return BuildActionResponse(world, account.VoucherBalance, "chat", replayed: true, stateJson, savedMsg);
        }, data =>
        {
            var now = clock.GetUtcNow();
            RequireAuthority(data);
            SettleDueCore(data, now, currentSettlement: false);
            CheckClock(data, now, currentSettlement: false);
            var window = TianMaRacingRules.ViewWindow(now);
            if (!string.Equals(payload.expected_round_id, WindowText(window), StringComparison.Ordinal))
                throw Reject(ResultCode.RequestConflict, "天马赛场期次已更新，请重新选择。");

            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var at = now.ToUnixTimeMilliseconds();
            var previous = Extras(data).ToArray();
            if (previous.Length != 0 && at < previous[^1].AtMs || checked((ulong)at) < world.Ready.ServerTimeMs)
                throw new InvalidDataException("TianMa chat clock moved behind a signed observation.");
            CheckMessage(window, now, previous, accountId, request.OperationId);

            var beforeWorld = world.ToByteArray();
            var sequence = checked(data.FormationReceiptAudit!.CurrentReceipts.Length + 1);
            account.ObservedWorldInteractionAtMs = Math.Max(account.ObservedWorldInteractionAtMs ?? 0uL, checked((ulong)at));
            data.TianMaRacing ??= TianMaRacingStatePolicy.CreateEmpty(data);

            var fact = new TianMaRacingExtraFact(
                TianMaRacingCatalog.Shared.SourceSha256,
                window.Id,
                "chat",
                sequence,
                0,
                0,
                payload.content,
                wireBytes,
                beforeWorld,
                FormationReceiptPolicy.Hash(beforeWorld),
                0,
                0,
                0,
                0);

            var extraAction = new ExtraAction(accountId, at, request.OperationId, fact);
            var msgPayload = new { message = Message(accountId, at, request.OperationId, payload.content, world) };
            var stateJson = ProjectState(data, account, world, window, now, pendingExtra: extraAction);
            var reply = BuildActionResponse(world, account.VoucherBalance, "chat", replayed: false, stateJson, msgPayload);

            var operation = new OperationRecord
            {
                ReceiptFormat = TianMaRacingRules.ChatVersion,
                CommittedAtMs = at,
                Response = reply.ToByteArray(),
                RequestSha256 = hash,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                TianMaRacingExtra = fact
            };
            ValidateExtraOperation(operation, key, accountId, ActionCommand);
            data.Operations.Add(key, operation);
            store.RegisterFinalReceipt(data, key, operation);
            committed = true;
            committedWindow = window.Id;
            committedPayload = JsonSerializer.Serialize(msgPayload);
            return reply;
        });

        if (committed) RecordChange(committedWindow, "chat", accountId, committedPayload);
        return (result, !committed);
    }

    public void SettleNow()
    {
        uint settledWindow = 0;
        store.ResolveOrCommit(
            data => data.TianMaRacing is null || data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null ||
                !Due(data, clock.GetUtcNow(), currentSettlement: true).Any() ? new object() : null,
            data =>
            {
                settledWindow = SettleDueCore(data, clock.GetUtcNow(), currentSettlement: true);
                return new object();
            });
        if (settledWindow != 0)
            RecordChange(settledWindow, "settled", 0, JsonSerializer.Serialize(new { window_id = settledWindow }));
    }

    internal static void SettleDue(SaveData data, DateTimeOffset now) =>
        _ = SettleDueCore(data, now, currentSettlement: true);

    private static uint SettleDueCore(SaveData data, DateTimeOffset now, bool currentSettlement)
    {
        if (data.TianMaRacing is null || data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null)
            return 0;
        var due = Due(data, now, currentSettlement).ToArray();
        if (due.Length == 0) return 0;

        var at = now.ToUnixTimeMilliseconds();
        var state = data.TianMaRacing;
        var newSettlements = new List<TianMaRacingSettlement>(due.Length);
        uint lastWindow = 0;

        foreach (var (window, windowBets) in due)
        {
            var ranking = RaceRanking(data, window, now);
            var awards = new List<TianMaRacingAward>();
            foreach (var bet in windowBets.OrderBy(b => b.AccountId))
            {
                var place = Array.IndexOf(ranking, bet.Fact.HorseId) + 1;
                var payout = TianMaRacingRules.Payout(bet.Fact.Amount, place);
                var account = WorldService.RequireAccount(data, bet.AccountId);
                var world = WorldService.ReadSavedWorld(account);

                // Ensure settlement timestamp never precedes this account's previous voucher receipt.
                var lastVoucherAt = LatestVoucherTimestamp(data, bet.AccountId);
                if (at < lastVoucherAt)
                {
                    if (currentSettlement)
                        throw new DurableClockBehindException($"TianMa settlement for account {bet.AccountId}", at, lastVoucherAt);
                    throw new InvalidDataException($"TianMa settlement clock {at} precedes voucher history {lastVoucherAt} for account {bet.AccountId}.");
                }
                if (account.VoucherBalance > VoucherRedemptionService.BalanceLimit - payout.Vouchers)
                    throw new InvalidDataException($"TianMa settlement voucher payout exceeds balance limit for account {bet.AccountId}.");

                var beforeWorld = world.ToByteArray();
                var voucherBefore = account.VoucherBalance;
                var voucherAfter = checked(voucherBefore + payout.Vouchers);
                var diamonds = Diamonds(world);
                diamonds.Balance = checked(diamonds.Balance + payout.Diamonds);
                var afterWorld = world.ToByteArray();

                account.VoucherBalance = voucherAfter;
                account.World = afterWorld;

                var eventKey = SettleEventKey(bet.AccountId, window.Id);
                if (data.Operations.ContainsKey(eventKey))
                    throw new InvalidDataException($"TianMa settlement event key collision: {eventKey}.");

                var award = new TianMaRacingAward(
                    bet.AccountId,
                    bet.Key,
                    bet.Fact.HorseId,
                    bet.Fact.Amount,
                    place,
                    payout.Vouchers,
                    payout.Diamonds,
                    eventKey);
                var fact = new TianMaRacingSettleEventFact(
                    TianMaRacingCatalog.Shared.SourceSha256,
                    window.Id,
                    bet.AccountId,
                    bet.Key,
                    bet.Fact.HorseId,
                    bet.Fact.Amount,
                    place,
                    payout.Vouchers,
                    payout.Diamonds,
                    voucherBefore,
                    voucherAfter,
                    beforeWorld,
                    FormationReceiptPolicy.Hash(afterWorld));
                var op = new OperationRecord
                {
                    ReceiptFormat = TianMaRacingRules.SettleEventVersion,
                    RequestSha256 = FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(eventKey)),
                    CommittedAtMs = at,
                    Response = JsonSerializer.SerializeToUtf8Bytes(award),
                    ResourceRuleVersion = BanxiaResourceCatalog.Version,
                    ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                    TianMaRacingSettleEvent = fact
                };
                ValidateSettleEventOperation(op, eventKey, bet.AccountId, 0);
                data.Operations.Add(eventKey, op);
                FormationReceiptPolicy.RegisterForStoreFinalAudit(data, eventKey, op);
                awards.Add(award);
            }

            newSettlements.Add(new TianMaRacingSettlement(window.Id, at, ranking, awards.ToArray()));
            lastWindow = window.Id;
        }

        data.TianMaRacing = TianMaRacingStatePolicy.Seal(data, state with
        {
            Settlements = [.. state.Settlements, .. newSettlements]
        });
        return lastWindow;
    }

    public TianMaPushCursor? ObserveCursor(ulong accountId, bool useOwnActionSequence = false) =>
        store.ReadActivityProjection<TianMaPushCursor?>(data =>
        {
            if (data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null) return null;
            var now = clock.GetUtcNow();
            CheckClock(data, now, currentSettlement: true);
            _ = WorldService.ReadSavedWorld(WorldService.RequireAccount(data, accountId));
            var window = TianMaRacingRules.ViewWindow(now);
            var (phase, revision) = StateMeta(data, window, now);
            long seq;
            lock (pushGate)
                seq = useOwnActionSequence && lastActorChangeSequence.TryGetValue(accountId, out var ownSeq) ? ownSeq : changeSequence;
            return new TianMaPushCursor(seq, window.Id, phase, revision);
        });

    public (byte[]? Payload, TianMaPushCursor? NextCursor) PollPush(ulong accountId, TianMaPushCursor? last, bool watched)
    {
        if (!watched) return (null, last);
        return store.ReadActivityProjection<(byte[]? Payload, TianMaPushCursor? NextCursor)>(data =>
        {
            if (data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null) return (null, last);
            var now = clock.GetUtcNow();
            CheckClock(data, now, currentSettlement: true);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var window = TianMaRacingRules.ViewWindow(now);
            var (phase, revision) = StateMeta(data, window, now);
            long currentSeq;
            ChangeEvent? change;
            lock (pushGate)
            {
                currentSeq = changeSequence;
                change = lastChange;
            }
            var next = new TianMaPushCursor(currentSeq, window.Id, phase, revision);
            if (last is null) return (null, next);
            var hasAction = change is not null && change.Sequence > last.ChangeSequence;
            var hasStateAdvance = window.Id != last.WindowId || !string.Equals(phase, last.Phase, StringComparison.Ordinal) || revision > last.Revision;
            if (!hasAction && !hasStateAdvance) return (null, last);
            var settledNow = data.TianMaRacing?.Settlements.Any(s => s.WindowId == window.Id) == true;
            var action = hasAction
                ? change!.Action
                : (phase == "settled" && settledNow && revision > last.Revision ? "settled" : "");
            var payloadJson = hasAction && change!.WindowId == window.Id ? change.PayloadJson : "";
            var stateJson = ProjectState(data, account, world, window, now);
            var body = TianMaRacingWire.EncodeChangedPush(new TianMaRacingChangedPushData
            {
                WindowId = window.Id,
                RoundId = WindowText(window),
                Action = action,
                StateJson = stateJson,
                PayloadJson = payloadJson
            });
            return (body, next);
        });
    }

    private void RecordChange(uint windowId, string action, ulong actorAccountId, string payloadJson)
    {
        lock (pushGate)
        {
            var seq = ++changeSequence;
            lastChange = new ChangeEvent(seq, windowId, action, actorAccountId, payloadJson);
            if (actorAccountId != 0)
                lastActorChangeSequence[actorAccountId] = seq;
        }
    }

    internal static bool IsBetReceipt(OperationRecord record) =>
        record.ReceiptFormat == TianMaRacingRules.BetVersion || record.TianMaRacingBet is not null;

    internal static bool IsItemsReceipt(OperationRecord record) =>
        record.ReceiptFormat == TianMaRacingRules.ItemsVersion ||
        (record.TianMaRacingExtra is { Action: "cheer" });

    internal static bool IsChatReceipt(OperationRecord record) =>
        record.ReceiptFormat == TianMaRacingRules.ChatVersion ||
        (record.TianMaRacingExtra is { Action: "chat" });

    internal static bool IsExtraReceipt(OperationRecord record) =>
        record.TianMaRacingExtra is not null ||
        record.ReceiptFormat is TianMaRacingRules.ItemsVersion or TianMaRacingRules.ChatVersion;

    internal static bool IsSettleEventReceipt(OperationRecord record) =>
        record.ReceiptFormat == TianMaRacingRules.SettleEventVersion || record.TianMaRacingSettleEvent is not null;

    public static bool IsReceipt(OperationRecord record) =>
        IsBetReceipt(record) || IsExtraReceipt(record) || IsSettleEventReceipt(record);

    internal static (ulong Before, ulong Amount) VoucherBetMovement(OperationRecord record, string key)
    {
        var parts = key.Split('/');
        var owner = ulong.Parse(parts[0], CultureInfo.InvariantCulture);
        ValidateBetOperation(record, key, owner, ActionCommand);
        var fact = record.TianMaRacingBet!;
        return (fact.VoucherBalanceBefore, fact.Amount);
    }

    internal static (ulong Before, ulong Amount) VoucherSettleMovement(OperationRecord record, string key)
    {
        var parts = key.Split('/');
        var owner = ulong.Parse(parts[0], CultureInfo.InvariantCulture);
        ValidateSettleEventOperation(record, key, owner, 0);
        var fact = record.TianMaRacingSettleEvent!;
        return (fact.VoucherBalanceBefore, fact.ReturnedVouchers);
    }

    internal static void ValidateOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        if (IsBetReceipt(operation)) ValidateBetOperation(operation, key, owner, command);
        else if (IsExtraReceipt(operation)) ValidateExtraOperation(operation, key, owner, command);
        else if (IsSettleEventReceipt(operation)) ValidateSettleEventOperation(operation, key, owner, command);
    }

    private static void ValidateBetOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        var catalog = TianMaRacingCatalog.Shared;
        if (command != ActionCommand || operation.ReceiptFormat != TianMaRacingRules.BetVersion ||
            operation.TianMaRacingBet is not { } fact || operation.TianMaRacingExtra is not null ||
            operation.TianMaRacingSettleEvent is not null)
            throw new InvalidDataException($"TianMa bet receipt {key} lacks its typed 259 bet fact.");
        if (fact.SourceSha256 != catalog.SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.CommittedAtMs <= 0 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
            throw new InvalidDataException($"TianMa bet receipt {key} failed source/request integrity.");

        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        if (request.Feature != Feature || request.Action != "bet" || request.OperationId.Length != 16 ||
            !request.ToByteArray().AsSpan().SequenceEqual(fact.Request) ||
            Key(owner, request.OperationId) != key)
            throw new InvalidDataException($"TianMa bet receipt {key} lost canonical request identity.");

        BetPayload payload;
        try { payload = ParseBetPayload(request.PayloadJson.Span); }
        catch (CommandRejectedException error) { throw new InvalidDataException($"TianMa bet receipt {key} has invalid payload.", error); }

        var window = TianMaRacingRules.ParseWindow(fact.WindowId);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        if (payload.expected_round_id != WindowText(window) || payload.horse_id != fact.HorseId ||
            payload.amount != fact.Amount || window.Phase(at) != "ready")
            throw new InvalidDataException($"TianMa bet receipt {key} window/horse/amount/phase mismatch.");

        TianMaRacingRules.ValidateBetAmount(fact.Amount);
        if (fact.VoucherBalanceBefore < fact.Amount ||
            fact.VoucherBalanceBefore > VoucherRedemptionService.BalanceLimit ||
            fact.VoucherBalanceAfter != checked(fact.VoucherBalanceBefore - fact.Amount))
            throw new InvalidDataException($"TianMa bet receipt {key} voucher balance transition invalid.");

        var beforeWorld = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        if (beforeWorld.Profile.Baseline.Role.PlayerId != owner ||
            FormationReceiptPolicy.Hash(fact.BeforeWorld) != fact.AfterWorldSha256)
            throw new InvalidDataException($"TianMa bet receipt {key} world snapshot mismatch or altered non-voucher world.");
        // Ensure zero Banxia colliding 50042 item mutation and zero VIP XP change on world.
        _ = ExecuteFeatureActionResponse.Parser.ParseFrom(operation.Response);
    }

    private static void ValidateExtraOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        var catalog = TianMaRacingCatalog.Shared;
        if (command != ActionCommand || operation.TianMaRacingExtra is not { } fact ||
            operation.TianMaRacingBet is not null || operation.TianMaRacingSettleEvent is not null)
            throw new InvalidDataException($"TianMa extra receipt {key} lacks its typed 259 extra fact.");

        var expectedFormat = fact.Action switch
        {
            "cheer" => TianMaRacingRules.ItemsVersion,
            "chat" => TianMaRacingRules.ChatVersion,
            _ => throw new InvalidDataException($"TianMa extra receipt {key} has unknown action {fact.Action}.")
        };
        if (operation.ReceiptFormat != expectedFormat || fact.SourceSha256 != catalog.SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.CommittedAtMs <= 0 || fact.Sequence <= 0 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(fact.Request))
            throw new InvalidDataException($"TianMa extra receipt {key} failed source/sequence/request integrity.");

        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
        if (request.Feature != Feature || request.Action != fact.Action || request.OperationId.Length != 16 ||
            !request.ToByteArray().AsSpan().SequenceEqual(fact.Request) ||
            Key(owner, request.OperationId) != key)
            throw new InvalidDataException($"TianMa extra receipt {key} lost canonical request identity.");

        var window = TianMaRacingRules.ParseWindow(fact.WindowId);
        var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        if (world.Profile.Baseline.Role.PlayerId != owner)
            throw new InvalidDataException($"TianMa extra receipt {key} owner differs from world snapshot.");

        if (fact.Action == "cheer")
        {
            CheerPayload payload;
            try { payload = ParseCheerPayload(request.PayloadJson.Span); }
            catch (CommandRejectedException error) { throw new InvalidDataException($"TianMa cheer receipt {key} has invalid payload.", error); }
            if (payload.expected_round_id != WindowText(window) || payload.horse_id != fact.HorseId ||
                payload.item_id != fact.ItemId || fact.Content.Length != 0)
                throw new InvalidDataException($"TianMa cheer receipt {key} payload/fact mismatch.");
            var item = Item(fact.ItemId);
            var balance = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == item.Wallet);
            if (balance.Balance < item.Price)
                throw new InvalidDataException($"TianMa cheer receipt {key} lacked quoted wallet balance.");
            balance.Balance -= item.Price;
        }
        else
        {
            ChatPayload payload;
            try { payload = ParseChatPayload(request.PayloadJson.Span); }
            catch (CommandRejectedException error) { throw new InvalidDataException($"TianMa chat receipt {key} has invalid payload.", error); }
            if (payload.expected_round_id != WindowText(window) || payload.content != fact.Content ||
                fact.HorseId != 0 || fact.ItemId != 0 ||
                (fact.DrawBound, fact.Sample, fact.EventKey, fact.Squares) != (0, 0, 0, 0))
                throw new InvalidDataException($"TianMa chat receipt {key} payload/fact mismatch.");
        }

        if (FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256)
            throw new InvalidDataException($"TianMa extra receipt {key} world hash disagrees with exact wallet transition.");
        _ = ExecuteFeatureActionResponse.Parser.ParseFrom(operation.Response);
    }

    private static void ValidateSettleEventOperation(OperationRecord operation, string key, ulong owner, ushort command)
    {
        var catalog = TianMaRacingCatalog.Shared;
        if (command != 0 || operation.ReceiptFormat != TianMaRacingRules.SettleEventVersion ||
            operation.TianMaRacingSettleEvent is not { } fact ||
            operation.TianMaRacingBet is not null || operation.TianMaRacingExtra is not null)
            throw new InvalidDataException($"TianMa settle event {key} lacks its typed system settlement fact.");

        var expectedKey = SettleEventKey(owner, fact.WindowId);
        if (key != expectedKey || fact.AccountId != owner || fact.SourceSha256 != catalog.SourceSha256 ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.CommittedAtMs <= 0 ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(expectedKey)))
            throw new InvalidDataException($"TianMa settle event {key} failed identity/source integrity.");

        var window = TianMaRacingRules.ParseWindow(fact.WindowId);
        if (DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs) < window.FinishAt)
            throw new InvalidDataException($"TianMa settle event {key} settled before window finish.");

        var expectedPayout = TianMaRacingRules.Payout(fact.BetAmount, fact.Rank);
        if (fact.HorseId is < 101 or > 104 || fact.ReturnedVouchers != expectedPayout.Vouchers ||
            fact.ReturnedDiamonds != expectedPayout.Diamonds ||
            fact.VoucherBalanceBefore > VoucherRedemptionService.BalanceLimit - fact.ReturnedVouchers ||
            fact.VoucherBalanceAfter != checked(fact.VoucherBalanceBefore + fact.ReturnedVouchers))
            throw new InvalidDataException($"TianMa settle event {key} payout arithmetic violates negative-EV contract.");

        var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeWorld);
        if (world.Profile.Baseline.Role.PlayerId != owner)
            throw new InvalidDataException($"TianMa settle event {key} world owner mismatch.");
        var diamonds = Diamonds(world);
        diamonds.Balance = checked(diamonds.Balance + fact.ReturnedDiamonds);
        if (FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256)
            throw new InvalidDataException($"TianMa settle event {key} diamond credit disagrees with world hash.");

        var expectedAward = new TianMaRacingAward(
            fact.AccountId, fact.BetKey, fact.HorseId, fact.BetAmount, fact.Rank,
            fact.ReturnedVouchers, fact.ReturnedDiamonds, expectedKey);
        if (!operation.Response.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(expectedAward)))
            throw new InvalidDataException($"TianMa settle event {key} response bytes differ from canonical award.");
    }

    public static void ValidateSourceReceipts(SaveData data)
    {
        TianMaRacingStatePolicy.Validate(data);
        if (data.TianMaRacing is not { } state) return;
        _ = TianMaRacingCatalog.Shared;
        _ = HorseRacingPhase2Catalog.Items.Value;

        var bets = Bets(data).ToArray();
        foreach (var bet in bets)
            ValidateBetOperation(data.Operations[bet.Key], bet.Key, bet.AccountId, ActionCommand);
        var betsByWindow = bets.ToLookup(b => b.Fact.WindowId);
        if (betsByWindow.Any(group => group.Select(b => b.AccountId).Distinct().Count() != group.Count()))
            throw new InvalidDataException("TianMa racing contains more than one bet per account in a single round.");

        var prefixExtras = new List<ExtraAction>();
        foreach (var extra in Extras(data))
        {
            var key = Key(extra.AccountId, extra.OpId);
            var op = data.Operations[key];
            ValidateExtraOperation(op, key, extra.AccountId, ActionCommand);
            var window = TianMaRacingRules.ParseWindow(extra.Fact.WindowId);
            var time = DateTimeOffset.FromUnixTimeMilliseconds(extra.AtMs);
            if (prefixExtras.Count != 0 && extra.AtMs < prefixExtras[^1].AtMs)
                throw new InvalidDataException($"TianMa extra receipt {key} clock moved backward.");
            var current = prefixExtras.Where(p => p.Fact.WindowId == window.Id).ToArray();
            try
            {
                if (extra.Fact.Action == "cheer")
                {
                    CheckItem(data, window, time, current, extra.AccountId);
                    var item = Item(extra.Fact.ItemId);
                    var (bound, sample, outcome) = Outcome(data, current, window.Id, extra.Fact.HorseId,
                        extra.OpId, extra.AccountId, extra.AtMs, extra.Fact.Sequence, item);
                    if ((extra.Fact.DrawBound, extra.Fact.Sample, extra.Fact.EventKey, extra.Fact.Squares) !=
                        (bound, sample, outcome.Key, outcome.Squares))
                        throw new InvalidDataException($"TianMa cheer receipt {key} altered its fatigue or signed draw.");
                }
                else
                {
                    CheckMessage(window, time, prefixExtras, extra.AccountId, extra.OpId);
                }
            }
            catch (CommandRejectedException error)
            {
                throw new InvalidDataException($"TianMa extra receipt {key} did not qualify at commit.", error);
            }
            prefixExtras.Add(extra);
        }

        if (bets.Length != data.Operations.Values.Count(IsBetReceipt) ||
            prefixExtras.Count != data.Operations.Values.Count(IsExtraReceipt))
            throw new InvalidDataException("TianMa operations exist outside the signed audit sequence.");

        var orderedWindows = state.Settlements.Select(s => s.WindowId).ToArray();
        if (!orderedWindows.SequenceEqual(orderedWindows.Distinct().Order()) ||
            !state.Settlements.Select(s => s.AtMs).SequenceEqual(state.Settlements.Select(s => s.AtMs).Order()))
            throw new InvalidDataException("TianMa settlement windows or timestamps moved backward.");

        var itemWindows = prefixExtras.Where(e => e.Fact.Action == "cheer").Select(e => e.Fact.WindowId).ToHashSet();
        var seenSettleKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var settlement in state.Settlements)
        {
            var window = TianMaRacingRules.ParseWindow(settlement.WindowId);
            var settleTime = DateTimeOffset.FromUnixTimeMilliseconds(settlement.AtMs);
            if (settleTime < window.FinishAt)
                throw new InvalidDataException($"TianMa settlement {window.Id} precedes FinishAt.");
            var expectedRanking = RaceRanking(data, window, settleTime);
            if (!settlement.Ranking.SequenceEqual(expectedRanking))
                throw new InvalidDataException($"TianMa settlement {window.Id} ranking differs from deterministic replay.");
            var expectedAwards = betsByWindow[window.Id].OrderBy(b => b.AccountId).Select(b =>
            {
                var place = Array.IndexOf(expectedRanking, b.Fact.HorseId) + 1;
                var payout = TianMaRacingRules.Payout(b.Fact.Amount, place);
                return new TianMaRacingAward(
                    b.AccountId, b.Key, b.Fact.HorseId, b.Fact.Amount, place,
                    payout.Vouchers, payout.Diamonds, SettleEventKey(b.AccountId, window.Id));
            }).ToArray();
            if (expectedAwards.Length == 0 && !itemWindows.Contains(window.Id))
                throw new InvalidDataException($"TianMa settlement {window.Id} has neither bets nor cheer items.");
            if (!JsonSerializer.SerializeToUtf8Bytes(expectedAwards).AsSpan()
                .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(settlement.Awards)))
                throw new InvalidDataException($"TianMa settlement {window.Id} awards differ from exact bets or payout contract.");

            foreach (var award in settlement.Awards)
            {
                if (!seenSettleKeys.Add(award.SettleEventKey) ||
                    !data.Operations.TryGetValue(award.SettleEventKey, out var settleOp))
                    throw new InvalidDataException($"TianMa settlement award {award.SettleEventKey} lacks its signed operation record.");
                ValidateSettleEventOperation(settleOp, award.SettleEventKey, award.AccountId, 0);
                if (settleOp.CommittedAtMs != settlement.AtMs)
                    throw new InvalidDataException($"TianMa settlement event {award.SettleEventKey} timestamp disagrees with settlement.");
            }
        }

        if (seenSettleKeys.Count != data.Operations.Values.Count(IsSettleEventReceipt))
            throw new InvalidDataException("Orphan TianMa settlement event found without matching signed settlement.");
    }

    private static string ProjectState(
        SaveData data,
        AccountRecord account,
        EnterWorldResponse world,
        TianMaRacingWindow window,
        DateTimeOffset now,
        (ulong Account, TianMaRacingBetFact Bet)? pendingBet = null,
        ExtraAction? pendingExtra = null)
    {
        var catalog = TianMaRacingCatalog.Shared;
        var bets = Bets(data).Where(row => row.Fact.WindowId == window.Id)
            .Select(row => (row.AccountId, row.Fact)).ToList();
        if (pendingBet is { } bet) bets.Add(bet);

        var phase = now < window.PrepareAt ? "upcoming" : window.Phase(now);
        var cutoff = phase switch
        {
            "upcoming" => window.PrepareAt,
            "ready" => window.StartAt,
            "running" => window.FinishAt,
            _ => window.CloseAt
        };

        var extras = Extras(data).Where(row => row.Fact.WindowId == window.Id).ToList();
        if (pendingExtra is not null) extras.Add(pendingExtra);

        var track = Track(data, window, now, extras);
        var ranking = phase == "settled" ? Ordered(track) : [];
        var finished = track.Where(row => row.Distance == TianMaRacingRules.FinishDistance)
            .OrderBy(row => row.FinishMilliseconds)
            .ThenBy(row => row.HorseId)
            .Select(row => row.HorseId)
            .ToArray();

        var horses = catalog.Horses.Select(horse =>
        {
            var myBet = bets.FirstOrDefault(row => row.AccountId == account.AccountId && row.Fact.HorseId == horse.Id);
            return new
            {
                horse_id = horse.Id,
                name = horse.Name,
                effect = horse.Effect,
                distance = NativeDistance(track.Single(row => row.HorseId == horse.Id).Distance),
                supporters = bets.Count(row => row.Fact.HorseId == horse.Id),
                rank = Array.IndexOf(finished, horse.Id) + 1,
                bet = myBet.Fact is not null,
                bet_amount = myBet.Fact?.Amount ?? 0u
            };
        });

        var rankRewards = Enumerable.Range(1, 4).Select(rank => new
        {
            rank,
            voucher_basis_points = TianMaRacingWire.VoucherReturnBasisPoints[rank - 1],
            diamond_multiplier = TianMaRacingWire.DiamondReturnMultipliers[rank - 1]
        });

        var settledRound = data.TianMaRacing?.Settlements.SingleOrDefault(s => s.WindowId == window.Id);
        var myAward = settledRound?.Awards.SingleOrDefault(a => a.AccountId == account.AccountId);

        var revision = ComputeRevision(bets.Count, extras.Count, phase, settledRound is not null);
        return JsonSerializer.Serialize(new
        {
            rule_version = TianMaRacingRules.StateVersion,
            source_sha256 = catalog.SourceSha256,
            open = true,
            reason = "",
            server_time = now.ToUnixTimeSeconds(),
            window_id = WindowText(window),
            round_id = WindowText(window),
            revision,
            phase,
            countdown = Math.Max(0L, (long)Math.Ceiling((cutoff - now).TotalSeconds)),
            daily_hour_utc8 = TianMaRacingRules.DailyHour,
            minimum_bet = TianMaRacingRules.MinimumBet,
            maximum_bet = TianMaRacingRules.MaximumBet,
            bet_step = TianMaRacingRules.BetStep,
            refresh_seconds = 3,
            voucher_balance = account.VoucherBalance,
            diamond_balance = Diamonds(world).Balance,
            soul_coin_balance = SoulCoins(world).Balance,
            counts_toward_vip = false,
            counts_toward_rebate = false,
            has_shop = false,
            produces_tickets = false,
            settlement_mode = "direct-idempotent-permanent",
            sprint_distance = NativeSprint,
            finish_distance = NativeTrack,
            horses,
            items = HorseRacingPhase2Catalog.Items.Value.Select(item => item.Native()).ToArray(),
            rank_rewards = rankRewards,
            ranking,
            my_settlement = myAward is null ? null : new
            {
                horse_id = myAward.HorseId,
                horse_name = catalog.Horses.Single(h => h.Id == myAward.HorseId).Name,
                bet_amount = myAward.BetAmount,
                rank = myAward.Rank,
                returned_vouchers = myAward.ReturnedVouchers,
                returned_diamonds = myAward.ReturnedDiamonds,
                settled_at = settledRound!.AtMs / 1000
            },
            messages = Messages(data, account.AccountId, extras),
            help_text = catalog.HelpText
        });
    }

    private ExecuteFeatureActionResponse BuildActionResponse(
        EnterWorldResponse world,
        ulong voucherBalance,
        string action,
        bool replayed,
        string stateJson,
        object payload)
    {
        using var stateDoc = JsonDocument.Parse(stateJson);
        var resultBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            rule_version = TianMaRacingRules.StateVersion,
            action,
            replayed,
            voucher_balance = voucherBalance,
            payload,
            state = stateDoc.RootElement
        });
        var grant = new ResourceGrantCommit();
        rewards.Value.Reconcile(grant, world);
        return new ExecuteFeatureActionResponse
        {
            ResultJson = ByteString.CopyFrom(resultBytes),
            Grant = grant
        };
    }

    private static (string Phase, long Revision) StateMeta(SaveData data, TianMaRacingWindow window, DateTimeOffset now)
    {
        var betsCount = Bets(data).Count(row => row.Fact.WindowId == window.Id);
        var extrasCount = Extras(data).Count(row => row.Fact.WindowId == window.Id);
        var phase = now < window.PrepareAt ? "upcoming" : window.Phase(now);
        var settled = data.TianMaRacing?.Settlements.Any(s => s.WindowId == window.Id) == true;
        var revision = ComputeRevision(betsCount, extrasCount, phase, settled);
        return (phase, revision);
    }

    private static long ComputeRevision(int betsCount, int extrasCount, string phase, bool isSettledRecorded)
    {
        long phaseSlot = phase switch
        {
            "upcoming" => 0L,
            "ready" => 1L,
            "running" => 2L,
            "settled" => isSettledRecorded ? 4L : 3L,
            _ => 5L
        };
        return checked((long)(betsCount + extrasCount) * 8L + phaseSlot);
    }

    private static void RequireAuthority(SaveData data)
    {
        if (data.FormationReceiptAudit is null || data.FormationReceiptAuthority is null)
            throw Reject(ResultCode.ActivityUnavailable, "天马赛场需要启用正式存档签账。");
    }

    private static void CheckClock(SaveData data, DateTimeOffset now, bool currentSettlement)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (at <= 0)
            throw new InvalidDataException("TianMa racing clock must be positive.");
        long floor = 0;
        if (data.TianMaRacing is { Settlements.Length: > 0 } state)
            floor = Math.Max(floor, state.Settlements[^1].AtMs);
        foreach (var op in data.Operations.Values)
            if (IsReceipt(op) && op.CommittedAtMs > floor) floor = op.CommittedAtMs;
        if (at < floor)
        {
            if (currentSettlement)
                throw new DurableClockBehindException("TianMa racing settlement", at, floor);
            throw new InvalidDataException("TianMa racing clock precedes its signed observation.");
        }
    }

    private static long LatestVoucherTimestamp(SaveData data, ulong accountId)
    {
        long latest = 0;
        foreach (var entry in data.FormationReceiptAudit!.CurrentReceipts)
        {
            if (entry.AccountId != accountId) continue;
            var op = data.Operations[entry.OperationKey];
            if (entry.Command == VoucherRedemptionService.Command ||
                (entry.Command == 257 && op.ReceiptFormat == ClaimCenterService.VoucherClaimVersion) ||
                (entry.Command == MonthCardService.PurchaseCommand && op.ReceiptFormat == MonthCardService.PurchaseVersion) ||
                (entry.Command == VoucherCommerceService.Command && op.VoucherCommerce is not null) ||
                (entry.Command == ActionCommand && op.ReceiptFormat == TianMaRacingRules.BetVersion) ||
                (entry.Command == 0 && op.ReceiptFormat == TianMaRacingRules.SettleEventVersion))
            {
                if (op.CommittedAtMs > latest) latest = op.CommittedAtMs;
            }
        }
        return latest;
    }

    private static IEnumerable<(TianMaRacingWindow Window, IEnumerable<BetSource> Bets)> Due(
        SaveData data, DateTimeOffset now, bool currentSettlement)
    {
        if (data.TianMaRacing is not { } state) yield break;
        CheckClock(data, now, currentSettlement);
        var settled = state.Settlements.Select(row => row.WindowId).ToHashSet();
        var bets = Bets(data).ToLookup(row => row.Fact.WindowId);
        var windows = bets.Select(g => g.Key)
            .Concat(Extras(data).Where(row => row.Fact.Action == "cheer").Select(row => row.Fact.WindowId))
            .Distinct()
            .Where(id => !settled.Contains(id))
            .Order()
            .Select(TianMaRacingRules.ParseWindow)
            .Where(window => window.FinishAt <= now);
        foreach (var window in windows)
            yield return (window, bets[window.Id]);
    }

    private static IEnumerable<BetSource> Bets(SaveData data)
    {
        if (data.FormationReceiptAudit is not { } audit) yield break;
        foreach (var row in audit.CurrentReceipts)
        {
            var record = data.Operations[row.OperationKey];
            if (!IsBetReceipt(record)) continue;
            if (record.TianMaRacingBet is not { } fact || row.Command != ActionCommand)
                throw new InvalidDataException($"TianMa bet receipt {row.OperationKey} has no valid signed source.");
            yield return new(row.AccountId, row.OperationKey, record.CommittedAtMs, fact);
        }
    }

    private static IEnumerable<ExtraAction> Extras(SaveData data)
    {
        if (data.FormationReceiptAudit is not { } audit) yield break;
        for (var index = 0; index < audit.CurrentReceipts.Length; index++)
        {
            var row = audit.CurrentReceipts[index];
            var record = data.Operations[row.OperationKey];
            if (!IsExtraReceipt(record)) continue;
            if (row.Command != ActionCommand || record.TianMaRacingExtra is not { } fact || fact.Sequence != index + 1)
                throw new InvalidDataException($"TianMa extra receipt {row.OperationKey} is outside its signed sequence.");
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            yield return new(row.AccountId, record.CommittedAtMs, request.OperationId, fact);
        }
    }

    private static void CheckItem(SaveData data, TianMaRacingWindow window, DateTimeOffset now, ExtraAction[] previous, ulong owner)
    {
        if (window.Phase(now) != "running" || Track(data, window, now, previous).Any(row => row.Distance >= TianMaRacingRules.SprintDistance))
            throw Reject(ResultCode.ActivityUnavailable, "天马助威道具只在开跑后且全场尚未冲刺时可用。");
        var owned = previous.Where(row => row.AccountId == owner && row.Fact.Action == "cheer").ToArray();
        if (owned.Length >= ItemLimit)
            throw Reject(ResultCode.ActivityUnavailable, "本期已使用五次天马助威道具。");
        if (owned.Length != 0 && now.ToUnixTimeMilliseconds() - owned[^1].AtMs < IntervalMs)
            throw Reject((ResultCode)208, "两次使用助威道具至少间隔五秒。");
    }

    private static void CheckMessage(TianMaRacingWindow window, DateTimeOffset now, IEnumerable<ExtraAction> previous, ulong owner, ByteString opId)
    {
        if (now < window.PrepareAt || now >= window.CloseAt)
            throw Reject(ResultCode.ActivityUnavailable, "天马赛场频道只开放到本期结算结束。");
        var messages = previous.Where(row => row.Fact.Action == "chat").ToArray();
        if (messages.Any(row => row.OpId == opId))
            throw Reject(ResultCode.RequestConflict, "该消息编号已被使用。");
        var last = messages.LastOrDefault(row => row.AccountId == owner);
        if (last is not null && now.ToUnixTimeMilliseconds() - last.AtMs < IntervalMs)
            throw Reject((ResultCode)208, "天马赛场频道两次发言至少间隔五秒。");
    }

    private static (int Bound, int Sample, HorseItemOutcome Outcome) Outcome(
        SaveData data, ExtraAction[] previous, uint windowId, uint horseId, ByteString opId, ulong owner, long at, int sequence, HorseItem item)
    {
        if (previous.Count(row => row.AccountId == owner && row.Fact.Action == "cheer" &&
            row.Fact.HorseId == horseId && row.AtMs > at - FatigueMs) >= 2)
            return (0, 0, item.Dizzy);
        if (item.Outcomes.Length == 1) return (0, 0, item.Outcomes[0]);
        var bound = item.Outcomes.Sum(row => row.Weight);
        var input = Encoding.ASCII.GetBytes(FormattableString.Invariant(
            $"{TianMaRacingRules.ItemsVersion}/{windowId}/{owner}/{sequence}/{Convert.ToHexString(opId.Span)}"));
        var seed = HMACSHA256.HashData(TianMaRacingStatePolicy.Authority(data), input);
        var sample = checked((int)(BinaryPrimitives.ReadUInt64BigEndian(seed) % (ulong)bound));
        var cursor = 0;
        return (bound, sample, item.Outcomes.First(row => (cursor += row.Weight) > sample));
    }

    private static HorseRacingTrack[] Track(SaveData data, TianMaRacingWindow window, DateTimeOffset now, IEnumerable<ExtraAction> actions)
    {
        var baseline = TianMaRacingRules.Track(window, now, TianMaRacingStatePolicy.Authority(data));
        var effective = actions.Where(row => row.Fact.Action == "cheer" && row.Fact.Squares > 0 &&
            row.AtMs <= now.ToUnixTimeMilliseconds()).ToLookup(row => row.Fact.HorseId);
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
                var needed = Math.Max(0, TianMaRacingRules.FinishDistance - squares * TianMaRacingRules.FinishDistance / 93);
                var theoretical = (needed * (long)horse.FinishMilliseconds + TianMaRacingRules.FinishDistance - 1) / TianMaRacingRules.FinishDistance;
                finish = Math.Max(at, theoretical);
            }
            var distance = elapsed * TianMaRacingRules.FinishDistance / horse.FinishMilliseconds +
                squares * TianMaRacingRules.FinishDistance / 93;
            return new HorseRacingTrack(horse.HorseId, checked((int)Math.Min(TianMaRacingRules.FinishDistance, distance)), checked((int)finish));
        }).ToArray();
    }

    private static uint[] RaceRanking(SaveData data, TianMaRacingWindow window, DateTimeOffset now)
    {
        if (now < window.FinishAt)
            throw new InvalidDataException("TianMa race rankings require an actual finished window.");
        return Ordered(Track(data, window, now, Extras(data).Where(row => row.Fact.WindowId == window.Id)));
    }

    private static uint[] Ordered(HorseRacingTrack[] rows) =>
        rows.OrderBy(row => row.FinishMilliseconds).ThenBy(row => row.HorseId).Select(row => row.HorseId).ToArray();

    private static object ItemPayload(uint horseId, uint itemId, HorseItem item, HorseItemOutcome outcome, HorseRacingTrack[] track) => new
    {
        horse_id = horseId,
        item_id = itemId,
        current_distance = NativeDistance(track.Single(row => row.HorseId == horseId).Distance),
        horse_animation = outcome.Animation,
        result_effect = outcome.Effect,
        projectile_effect = item.Projectile,
        projectile_scale_milli = item.Scale,
        event_key = outcome.Key
    };

    private static object Message(ulong owner, long at, ByteString opId, string content, EnterWorldResponse world) => new
    {
        message_id = Convert.ToHexString(opId.Span),
        player_id = owner.ToString(CultureInfo.InvariantCulture),
        player_name = world.Profile.Baseline.Role.Name,
        avatar_id = world.Profile.Baseline.Role.AvatarId,
        avatar_frame_id = 0,
        vip_level = world.Profile.Baseline.VipLevel,
        content,
        created_at = at / 1000,
        channel = Channel
    };

    private static object[] Messages(SaveData data, ulong viewer, IEnumerable<ExtraAction> actions)
    {
        var blocks = data.FriendEnergy?.Blocks;
        return actions.Where(row => row.Fact.Action == "chat" &&
                (blocks is null || !blocks.Any(block => block.AccountId == viewer && block.TargetId == row.AccountId)))
            .TakeLast(MessageCount)
            .Select(row => Message(row.AccountId, row.AtMs, row.OpId, row.Fact.Content,
                EnterWorldResponse.Parser.ParseFrom(row.Fact.BeforeWorld)))
            .ToArray();
    }

    private static BetPayload ParseBetPayload(ReadOnlySpan<byte> json)
    {
        BetPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<BetPayload>(json, StrictPayloadJson)
                ?? throw new JsonException("Null bet payload.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "天马赛场助威参数格式无效：" + error.Message);
        }
        if (!TianMaRacingRules.TryParseWindowId(payload.expected_round_id, out _) ||
            payload.horse_id is < 101 or > 104 ||
            payload.amount is < TianMaRacingRules.MinimumBet or > TianMaRacingRules.MaximumBet ||
            payload.amount % TianMaRacingRules.BetStep != 0)
            throw Reject(ResultCode.BadPayload, "天马赛场助威需有效预期期次、赛马(101-104)及10~50代金券(10券步进)。");
        return payload;
    }

    private static CheerPayload ParseCheerPayload(ReadOnlySpan<byte> json)
    {
        CheerPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<CheerPayload>(json, StrictPayloadJson)
                ?? throw new JsonException("Null cheer payload.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "天马赛场道具参数格式无效：" + error.Message);
        }
        if (!TianMaRacingRules.TryParseWindowId(payload.expected_round_id, out _) ||
            payload.horse_id is < 101 or > 104 ||
            payload.item_id is < 1 or > 5)
            throw Reject(ResultCode.BadPayload, "天马赛场道具需有效预期期次、赛马(101-104)与道具(1-5)。");
        return payload;
    }

    private static ChatPayload ParseChatPayload(ReadOnlySpan<byte> json)
    {
        ChatPayload payload;
        try
        {
            payload = JsonSerializer.Deserialize<ChatPayload>(json, StrictPayloadJson)
                ?? throw new JsonException("Null chat payload.");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "天马赛场发言参数格式无效：" + error.Message);
        }
        if (!TianMaRacingRules.TryParseWindowId(payload.expected_round_id, out _))
            throw Reject(ResultCode.BadPayload, "天马赛场发言预期期次格式无效。");
        ChatService.ValidateText(payload.content ?? "");
        return payload;
    }

    private static HorseItem Item(uint id) => HorseRacingPhase2Catalog.Items.Value.Single(item => item.Id == id);
    private static CurrencyBalance Diamonds(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == DiamondWallet);
    private static CurrencyBalance SoulCoins(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == SoulCoinWallet);
    private static int NativeDistance(int distance)
    {
        var projected = distance * NativeTrack / TianMaRacingRules.FinishDistance;
        return distance < TianMaRacingRules.SprintDistance ? Math.Min(projected, NativeSprint - 1) : projected;
    }

    private static string Key(ulong owner, ByteString op) =>
        FormattableString.Invariant($"{owner}/{ActionCommand}/{Convert.ToHexString(op.Span)}");

    internal static string SettleEventKey(ulong owner, uint windowId)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{TianMaRacingRules.SettleEventVersion}/{windowId}/{owner}")));
        return FormattableString.Invariant($"{owner}/{TianMaRacingRules.SettleEventNamespace}/{Convert.ToHexString(digest.AsSpan(0, 16))}");
    }

    private static string WindowText(TianMaRacingWindow window) => window.Id.ToString(CultureInfo.InvariantCulture);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    private sealed record BetSource(ulong AccountId, string Key, long AtMs, TianMaRacingBetFact Fact);
    private sealed record ExtraAction(ulong AccountId, long AtMs, ByteString OpId, TianMaRacingExtraFact Fact);
    private sealed record BetPayload(string expected_round_id, uint horse_id, uint amount);
    private sealed record CheerPayload(string expected_round_id, uint horse_id, uint item_id);
    private sealed record ChatPayload(string expected_round_id, string content);
}

public sealed class TianMaRacingWorker(WorldService worlds, ILogger<TianMaRacingWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ZoneSettlement.TickWorlds(logger, nameof(TianMaRacingWorker), worlds, zone => zone.TianMaRacing.SettleNow());
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
            ZoneSettlement.TickWorlds(logger, nameof(TianMaRacingWorker), worlds, zone => zone.TianMaRacing.SettleNow());
    }
}
