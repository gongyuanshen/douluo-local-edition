using System.Diagnostics.Tracing;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record UserBarrageDelivery(UserBarrageBatchPush Batch, ulong Cursor);

public sealed class UserBarrageService
{
    public const string Version = "personal-user-barrage-v1";
    public const uint MinimumLevel = 15;
    public const uint MinimumVipLevel = 3;
    private readonly LocalStore store;
    private readonly TimeProvider clock;

    public UserBarrageService(LocalStore store, TimeProvider clock)
    {
        this.store = store;
        this.clock = clock;
        store.BindTemporaryVipClock(clock);
    }

    public bool IsActivated => store.ReadActivityProjection(data => data.UserBarrages is not null);

    public SendChatMessageResponse Send(ulong accountId, SendUserBarrageRequest request)
    {
        ValidateRequest(request);
        var raw = request.ToByteArray(); var hash = FormationReceiptPolicy.Hash(raw); var key = Key(accountId, request.MessageId);
        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            var state = Require(data); var actor = Account(data, accountId); var world = World(actor);
            CheckClock(state, actor, world, clock.GetUtcNow().ToUnixTimeMilliseconds());
            ValidateCommitted(data, key, saved);
            if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Barrage message_id has different exact parameters.");
            return SendChatMessageResponse.Parser.ParseFrom(saved.Response);
        }, data =>
        {
            var state = Require(data); var actor = Account(data, accountId); var world = World(actor);
            // Share the store-owned VIP settlement timestamp, so expiry and eligibility cannot straddle two samples.
            var at = (data.TemporaryVipActivation is null ? clock.GetUtcNow() : store.TemporaryVipMutationTime()).ToUnixTimeMilliseconds();
            CheckClock(state, actor, world, at);
            var profile = world.Profile.Baseline;
            if (profile.Role.Level < MinimumLevel) throw Reject((ResultCode)203, "User barrage requires player level15.");
            if (profile.VipLevel < MinimumVipLevel) throw Reject((ResultCode)209, "User barrage requires current effective VIP3.");
            if (state.Messages.Any(row => UserBarrageMessage.Parser.ParseFrom(row.Message).MessageId.Equals(request.MessageId)))
                throw Reject(ResultCode.RequestConflict, "Barrage message_id is already committed by another actual sender.");
            var previous = state.Messages.LastOrDefault(row => row.AccountId == accountId);
            var previousAt = previous is null ? 0 : checked((long)UserBarrageMessage.Parser.ParseFrom(previous.Message).SentAtMs);
            if (previousAt != 0 && at - previousAt < 5000) throw Reject((ResultCode)208, "User barrage has an independent five-second successful-send interval.");
            var message = CreateMessage(request, accountId, at);
            var response = CreateAcceptance(request, at);
            var receipt = new UserBarrageReceipt(Version, accountId, state.NextSequence, at, previousAt,
                profile.Role.Level, profile.VipLevel, raw, response.ToByteArray(), message.ToByteArray());
            state.Messages.Add(new(accountId, state.NextSequence, receipt.Message));
            state.NextSequence = checked(state.NextSequence + 1); state.ObservedAtMs = at;
            var operation = new OperationRecord { RequestSha256 = hash, Response = receipt.Response, CommittedAtMs = at,
                ReceiptFormat = Version, UserBarrageReceipt = receipt };
            data.Operations.Add(key, operation); store.RegisterFinalReceipt(data, key, operation);
            return response;
        });
    }

    public ulong CurrentSequence(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var state = Require(data); var account = Account(data, accountId);
        CheckClock(state, account, World(account), clock.GetUtcNow().ToUnixTimeMilliseconds());
        return state.NextSequence - 1;
    });

    public UserBarrageDelivery Poll(ulong accountId, ulong afterSequence)
    {
        var (batch, cursor, _) = PollForPush(accountId, afterSequence, null);
        return new(batch ?? new(), cursor);
    }

    internal readonly record struct PollRole(ulong Owner, object Version, uint Level, ulong ReadyAt);

    internal (UserBarrageBatchPush? Batch, ulong Cursor, PollRole Role) PollForPush(
        ulong accountId, ulong afterSequence, PollRole? previous) =>
        store.ReadActivityProjectionWithVersion<(UserBarrageBatchPush?, ulong, PollRole)>((data, version) =>
        {
            var state = Require(data);
            var account = Account(data, accountId);
            if (account.World is null) throw Reject(ResultCode.RoleRequired, "User barrage requires an actual created role.");
            // The store has already checked authority and settled due work for this version.
            PollRole current;
            bool parsed;
            if (previous is { } cached && cached.Owner == accountId && ReferenceEquals(cached.Version, version))
            {
                current = cached;
                parsed = false;
            }
            else
            {
                var (profile, ready) = WorldService.ReadSavedRoleHeader(account);
                current = new(accountId, version, profile.Baseline.Role.Level, ready.ServerTimeMs);
                parsed = true;
            }
            CheckClock(state, account, current.ReadyAt, clock.GetUtcNow().ToUnixTimeMilliseconds());
            var cursor = state.NextSequence - 1;
            if (afterSequence > cursor) throw new InvalidDataException("Barrage connection cursor exceeds its durable accepted sequence.");
            TracePoll(accountId, afterSequence, cursor, parsed);
            if (afterSequence == cursor || current.Level < MinimumLevel) return (null, cursor, current);

            var batch = new UserBarrageBatchPush();
            batch.Messages.Add(state.Messages.Skip(checked((int)afterSequence)).Select(row => UserBarrageMessage.Parser.ParseFrom(row.Message)));
            return (batch, cursor, current);
        });

    private static void TracePoll(ulong owner, ulong after, ulong cursor, bool parsedHeader)
    {
        var events = StoreCommitEvents.Log;
        if (events.IsEnabled(EventLevel.Verbose, EventKeywords.None))
            events.Write("UserBarragePollChecked", new EventSourceOptions { Level = EventLevel.Verbose },
                new { Owner = owner, After = after, Cursor = cursor, ParsedHeader = parsedHeader });
    }

    public static bool IsReceipt(OperationRecord operation) => operation.UserBarrageReceipt is not null || operation.ReceiptFormat == Version;

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if ((command == 135) != IsReceipt(operation) || IsReceipt(operation) &&
            (operation.UserBarrageReceipt is null || operation.ReceiptFormat != Version || operation.UserBarrageReceipt.Version != Version))
            throw new InvalidDataException("Barrage135 and its complete protected user-barrage receipt must occur together.");
    }

    public static void ValidateCommitted(SaveData data, string key, OperationRecord operation)
    {
        ValidateOperationSource(operation, 135);
        var receipt = operation.UserBarrageReceipt!;
        if (receipt.AccountId == 0 || receipt.Sequence == 0 || receipt.AtMs <= 0 || receipt.PreviousSentAtMs < 0 ||
            receipt.PreviousSentAtMs != 0 && receipt.AtMs - receipt.PreviousSentAtMs < 5000 ||
            receipt.Level < MinimumLevel || receipt.VipLevel < MinimumVipLevel || receipt.Request is null || receipt.Response is null || receipt.Message is null ||
            operation.CommittedAtMs != receipt.AtMs || operation.RequestSha256 != FormationReceiptPolicy.Hash(receipt.Request) ||
            !operation.Response.AsSpan().SequenceEqual(receipt.Response))
            throw new InvalidDataException("User-barrage receipt lost its real sender, qualified level/VIP, interval or original wire.");
        var request = SendUserBarrageRequest.Parser.ParseFrom(receipt.Request);
        try { ValidateRequest(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException("Committed user-barrage request violates its approved contract.", error); }
        if (key != Key(receipt.AccountId, request.MessageId) || !receipt.Request.AsSpan().SequenceEqual(request.ToByteArray()) ||
            !data.Accounts.Any(account => account.AccountId == receipt.AccountId && account.World is not null))
            throw new InvalidDataException("User-barrage receipt differs from its canonical request or actual bound role.");
        if (!CreateMessage(request, receipt.AccountId, receipt.AtMs).ToByteArray().AsSpan().SequenceEqual(receipt.Message) ||
            !CreateAcceptance(request, receipt.AtMs).ToByteArray().AsSpan().SequenceEqual(receipt.Response))
            throw new InvalidDataException("User-barrage push/acceptance differs from its exact committed request and identity.");
    }

    public static void ValidateState(SaveData data)
    {
        var operations = data.Operations.Where(pair => IsReceipt(pair.Value) || pair.Key.Split('/') is [_, "135", _]).ToArray();
        if (data.UserBarrages is not { } state)
        {
            if (operations.Length != 0) throw new InvalidDataException("User-barrage history exists without its explicitly activated domain.");
            return;
        }
        if (state.Version != Version || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            state.ActivationBeforeSha256 is not { Length: 64 } || !state.ActivationBeforeSha256.All(char.IsAsciiHexDigit) ||
            state.Messages is null || state.NextSequence != checked((ulong)state.Messages.Count + 1) || state.Messages.Count != operations.Length)
            throw new InvalidDataException("User-barrage activation, durable sequence or protected receipt count is invalid.");
        var receipts = operations.Select(pair => { ValidateCommitted(data, pair.Key, pair.Value); return pair.Value.UserBarrageReceipt!; })
            .OrderBy(receipt => receipt.Sequence).ToArray();
        var previousAt = state.ActivatedAtMs; var sendTimes = new Dictionary<ulong, long>(); var ids = new HashSet<ByteString>();
        // Reconcile retained messages with the protected receipts rather than introducing a second ledger.
        for (var index = 0; index < state.Messages.Count; index++)
        {
            var message = state.Messages[index]; var receipt = receipts[index];
            if (message is null || message.Message is null || message.Sequence != checked((ulong)index + 1) || receipt.Sequence != message.Sequence ||
                receipt.AccountId != message.AccountId || !receipt.Message.AsSpan().SequenceEqual(message.Message) ||
                receipt.AtMs < previousAt || receipt.PreviousSentAtMs != sendTimes.GetValueOrDefault(message.AccountId) ||
                !ids.Add(UserBarrageMessage.Parser.ParseFrom(message.Message).MessageId))
                throw new InvalidDataException("User-barrage log differs from its ordered receipts, unique IDs or actual independent sender intervals.");
            previousAt = receipt.AtMs; sendTimes[message.AccountId] = receipt.AtMs;
        }
        if (state.ObservedAtMs != previousAt) throw new InvalidDataException("User-barrage observed clock differs from its last durable acceptance.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateState(data);

    private static UserBarrageWorldState Require(SaveData data)
    {
        var state = data.UserBarrages ?? throw Reject((ResultCode)212, "User barrage requires explicit backed-up --activate-user-barrage.");
        if (state.Version != Version) throw new InvalidDataException("User-barrage domain version differs from the approved rule.");
        return state;
    }
    private static AccountRecord Account(SaveData data, ulong id) => WorldService.RequireAccount(data, id);
    private static EnterWorldResponse World(AccountRecord account) => account.World is null
        ? throw Reject(ResultCode.RoleRequired, "User barrage requires an actual created role.")
        : EnterWorldResponse.Parser.ParseFrom(account.World);
    private static void CheckClock(UserBarrageWorldState state, AccountRecord account, EnterWorldResponse world, long at) =>
        CheckClock(state, account, world.Ready.ServerTimeMs, at);

    private static void CheckClock(UserBarrageWorldState state, AccountRecord account, ulong readyAt, long at)
    {
        if (at <= 0 || at < state.ObservedAtMs || checked((ulong)at) < readyAt || account.ObservedWorldInteractionAtMs > checked((ulong)at))
            throw new InvalidDataException("User-barrage clock precedes its durable state or actual saved role observation.");
    }
    private static UserBarrageMessage CreateMessage(SendUserBarrageRequest request, ulong accountId, long at) => new()
    {
        MessageId = request.MessageId, SpeakerPlayerId = accountId, IconId = request.IconId,
        Text = request.Text, DisplayClass = 0, SentAtMs = checked((ulong)at)
    };
    private static SendChatMessageResponse CreateAcceptance(SendUserBarrageRequest request, long at) => new()
    {
        MessageId = request.MessageId, AcceptedAtMs = checked((ulong)at)
    };
    private static void ValidateRequest(SendUserBarrageRequest request)
    {
        if (request.MessageId.Length != 16 || request.IconId is < 1 or > 34 ||
            !request.Equals(new SendUserBarrageRequest { MessageId = request.MessageId, IconId = request.IconId, Text = request.Text }))
            throw Reject(ResultCode.BadPayload, "User barrage requires exact16-byte message_id, icon1..34 and no unknown fields.");
        ChatService.ValidateText(request.Text);
        if (request.Text.Length > 28) throw Reject((ResultCode)207, "User-barrage text exceeds28 UTF16 code units.");
    }
    private static string Key(ulong accountId, ByteString id) => FormattableString.Invariant($"{accountId}/135/{Convert.ToHexString(id.Span)}");
    private static CommandRejectedException Reject(ResultCode code, string text) => new(code, text);
}
