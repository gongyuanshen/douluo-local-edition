using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ChatDelivery(ChatMessageBatchPush Batch, ulong Cursor);

public sealed class ChatService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "personal-world-private-chat-v1";
    public const string GuildVersion = "personal-guild-chat-v1";
    public const string TeamVersion = "personal-dragon-team-chat-v1";
    public const uint MinimumLevel = 20;
    private readonly ForbiddenFriendService friends = new(store, clock, catalogRoot);

    public bool IsActivated => store.ReadActivityProjection(data => data.Chat is not null);

    public SendChatMessageResponse Send(ulong accountId, SendChatMessageRequest request)
    {
        GateGuildActivation(request.Channel);
        var team = ValidateRequest(request);
        var raw = request.ToByteArray(); var hash = Hash(raw); var keySuffix = KeySuffix(request.MessageId); var key = Key(accountId, keySuffix);
        return store.Commit(data =>
        {
            var state = Require(data); var actor = Account(data, accountId); var world = World(actor);
            var now = clock.GetUtcNow(); var at = now.ToUnixTimeMilliseconds(); CheckClock(state, world, at);
            var membership = request.Channel == ChatChannel.Guild ? RequireMembership(data, accountId, GuildProtocol.Read(request)) : null;
            if (team is not null) RequireTeamMembership(data, accountId, team);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateCommitted(data, key, old);
                if (old.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Chat message_id is already committed with different exact parameters.");
                return SendChatMessageResponse.Parser.ParseFrom(old.Response);
            }
            Gate(world);
            // Validated chat receipts keep every historic sender as a real role and bind the original ID in the key.
            if (data.Accounts.Any(other => other.AccountId != accountId && other.World is not null && data.Operations.ContainsKey(Key(other.AccountId, keySuffix))))
                throw Reject(ResultCode.RequestConflict, "Chat message_id was already accepted from another sender; the native consumer deduplicates globally by this ID.");
            var previous = state.Messages.LastOrDefault(row => row.AccountId == accountId);
            var previousAt = previous is null ? 0 : checked((long)ChatMessage.Parser.ParseFrom(previous.Message).SentAtMs);
            if (previousAt != 0 && at - previousAt < 5000) throw Reject((ResultCode)208, "All chat channels share a five-second successful-send interval.");
            var target = request.Channel == ChatChannel.Private ? ResolveTarget(data, request) : null;
            if (target?.AccountId == accountId) throw Reject((ResultCode)206, "Private chat requires another actual role.");
            if (target is not null && data.FriendEnergy!.Blocks.Any(row => row.AccountId == accountId && row.TargetId == target.AccountId || row.AccountId == target.AccountId && row.TargetId == accountId))
                throw Reject((ResultCode)206, "Private chat is blocked by an actual directed blacklist relation.");
            var speaker = friends.Summary(data, accountId);
            speaker.TitleId = actor.Titles is { } title ? TitleService.Project(title, now).ActiveTitleId : world.Title.Baseline.ActiveTitleId;
            var targetSummary = target is null ? null : friends.Summary(data, target.AccountId);
            var message = CreateMessage(request, speaker, targetSummary, state.NextSequence, at, team?.TeamId);
            var response = CreateAcceptance(request, at, team);
            var receipt = new ChatReceipt(team is not null ? TeamVersion : membership is null ? Version : GuildVersion,
                accountId, target?.AccountId ?? 0, message.Sequence, at, previousAt, raw, response.ToByteArray(), message.ToByteArray(),
                speaker.ToByteArray(), targetSummary?.ToByteArray(), membership?.GuildId, team?.MembershipGeneration ?? membership?.Generation, team?.TeamId);
            state.Messages.Add(new(accountId, receipt.TargetAccountId, message.Sequence, receipt.Message, receipt.GuildId, receipt.MembershipGeneration, receipt.TeamId));
            state.NextSequence = checked(state.NextSequence + 1); state.ObservedAtMs = at;
            var record = new OperationRecord { RequestSha256 = hash, Response = receipt.Response, CommittedAtMs = at, ReceiptFormat = receipt.Version, ChatReceipt = receipt };
            data.Operations.Add(key, record); store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    public GetChatHistoryResponse History(ulong accountId, GetChatHistoryRequest request)
    {
        GateGuildActivation(request.Channel);
        var team = ValidateHistoryRequest(request);
        return store.ReadActivityProjection(data =>
        {
            var state = Require(data); var world = World(Account(data, accountId)); Gate(world);
            CheckClock(state, world, clock.GetUtcNow().ToUnixTimeMilliseconds());
            var membership = request.Channel == ChatChannel.Guild ? RequireMembership(data, accountId, GuildProtocol.Read(request)) : null;
            var teamMembership = team is null ? null : RequireTeamMembership(data, accountId, team);
            if (request.Channel == ChatChannel.Private)
            {
                _ = Account(data, request.PrivatePeerPlayerId);
                if (request.PrivatePeerPlayerId == accountId) throw Reject((ResultCode)206, "Private history requires another actual role.");
            }
            var startIndex = checked((int)Math.Min(request.AfterSequence, state.NextSequence - 1));
            var visible = VisibleMessages(data, state.Messages.Skip(startIndex), accountId, request.Channel, request.PrivatePeerPlayerId, membership, teamMembership);
            var limit = checked((int)request.Limit);
            var messages = (request.AfterSequence == 0 ? visible.TakeLast(limit) : visible.Take(limit)).ToArray();
            var response = new GetChatHistoryResponse { Messages = { messages }, NextSequence = messages.Length == 0 ? request.AfterSequence : messages[^1].Sequence };
            if (team is not null) return DragonTeamChatProtocol.Bind(response, team);
            return membership is null ? response : GuildProtocol.Bind(response, new(membership.GuildId, membership.Generation));
        });
    }

    public ulong CurrentSequence(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var state = Require(data); _ = Account(data, accountId); return state.NextSequence - 1;
    });

    public ChatDelivery Poll(ulong accountId, ulong afterSequence)
    {
        var (batch, cursor) = PollForPush(accountId, afterSequence);
        return new(batch ?? new(), cursor);
    }
    internal (ChatMessageBatchPush? Batch, ulong Cursor) PollForPush(ulong accountId, ulong afterSequence) => store.ReadActivityProjection<(ChatMessageBatchPush?, ulong)>(data =>
    {
        var state = Require(data);
        var account = Account(data, accountId);
        // Delivery projects already committed messages by sequence; it does not observe or advance the clock.
        var cursor = state.NextSequence - 1;
        if (afterSequence > cursor) throw new InvalidDataException("Chat session cursor moved beyond the durable global sequence.");
        if (afterSequence == cursor) return (null, cursor);
        var batch = new ChatMessageBatchPush();
        var (profile, _) = WorldService.ReadSavedRoleHeader(account);
        var team = DragonLegendService.TeamChatScope(data, accountId);
        if (profile.Baseline.Role.Level >= MinimumLevel)
        {
            batch.Messages.Add(VisibleMessages(data, state.Messages.Skip(checked((int)afterSequence)), accountId, null, 0, null, team));
            if (batch.Messages.Any(row => row.Channel == ChatChannel.Guild))
            {
                var membership = GuildService.CurrentMembership(data, accountId);
                batch = GuildProtocol.Bind(batch, new(membership.GuildId, membership.Generation));
            }
        }
        if (team is not null && batch.Messages.Any(row => row.Channel == ChatChannel.Team))
            batch = DragonTeamChatProtocol.Bind(batch, new(team.TeamId, team.MembershipGeneration));
        return (batch, cursor);
    });

    public static ChatAccess ProjectAccess(EnterWorldResponse world) => new()
    {
        Allowed = world.Profile.Baseline.Role.Level >= MinimumLevel,
        Reason = world.Profile.Baseline.Role.Level >= MinimumLevel ? ChatAccessReason.Allowed : ChatAccessReason.LevelLocked,
        RequiredLevel = MinimumLevel
    };

    public static bool IsReceipt(OperationRecord operation) => operation.ChatReceipt is not null || IsReceiptVersion(operation.ReceiptFormat);
    private static bool IsReceiptVersion(string? format) => format is Version or GuildVersion or TeamVersion;

    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if ((command == 133) != IsReceipt(operation) || IsReceipt(operation) && (operation.ChatReceipt is null || !IsReceiptVersion(operation.ReceiptFormat) || operation.ReceiptFormat != operation.ChatReceipt.Version))
            throw new InvalidDataException("Chat133 and its complete protected chat receipt must occur together.");
    }

    public static void ValidateCommitted(SaveData data, string key, OperationRecord operation)
    {
        ValidateOperationSource(operation, 133);
        var r = operation.ChatReceipt!;
        if (r.AccountId == 0 || r.Sequence == 0 || r.AtMs <= 0 || r.PreviousSentAtMs < 0 ||
            r.PreviousSentAtMs != 0 && r.AtMs - r.PreviousSentAtMs < 5000 || r.Request is null || r.Response is null || r.Message is null || r.Speaker is null ||
            operation.CommittedAtMs != r.AtMs || operation.RequestSha256 != Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response))
            throw new InvalidDataException("Chat receipt lost its real sender, sequence, time, interval or original request/response.");
        var request = SendChatMessageRequest.Parser.ParseFrom(r.Request);
        DragonTeamChatExpectation? team;
        try { team = ValidateRequest(request); }
        catch (CommandRejectedException error) { throw new InvalidDataException("Committed chat request violates its published contract.", error); }
        if (team is not null)
        {
            if (r.Version != TeamVersion || r.GuildId is not null || r.TeamId != team.TeamId || r.MembershipGeneration != team.MembershipGeneration ||
                !DragonLegendService.HasHistoricalTeamChatScope(data, r.AccountId, team.TeamId, team.MembershipGeneration, r.AtMs, r.Sequence))
                throw new InvalidDataException("Team chat receipt lost its exact dragon team, member generation or historical membership period.");
        }
        else if (request.Channel == ChatChannel.Guild)
        {
            var membership = GuildProtocol.Read(request);
            if (r.Version != GuildVersion || r.TeamId is not null || r.GuildId is not > 0 || r.MembershipGeneration is not > 0 || r.GuildId != membership.GuildId || r.MembershipGeneration != membership.MembershipGeneration ||
                !GuildService.HasHistoricalMembership(data, r.AccountId, r.GuildId.Value, r.MembershipGeneration.Value, r.AtMs, r.Sequence))
                throw new InvalidDataException("Guild chat receipt lost its exact original organization, member generation or actual membership period.");
        }
        else if (r.Version != Version || r.GuildId is not null || r.MembershipGeneration is not null || r.TeamId is not null)
            throw new InvalidDataException("A retained World/Private chat receipt was relabeled with another scope or receipt format.");
        var speaker = PublicPlayerSummary.Parser.ParseFrom(r.Speaker); var target = r.Target is null ? null : PublicPlayerSummary.Parser.ParseFrom(r.Target);
        if (key != Key(r.AccountId, request.MessageId) || speaker.PlayerId != r.AccountId || string.IsNullOrWhiteSpace(speaker.Name) || speaker.Level < MinimumLevel ||
            request.Channel != ChatChannel.Private && (target is not null || r.TargetAccountId != 0) ||
            request.Channel == ChatChannel.Private && (target is null || target.PlayerId != r.TargetAccountId || r.TargetAccountId == r.AccountId ||
                request.TargetPlayerId != 0 && request.TargetPlayerId != r.TargetAccountId || request.TargetName.Length != 0 && request.TargetName != target.Name))
            throw new InvalidDataException("Chat receipt lost its exact target route, qualified bound identity or immutable player names.");
        if (!data.Accounts.Any(row => row.AccountId == r.AccountId && row.World is not null) ||
            target is not null && !data.Accounts.Any(row => row.AccountId == target.PlayerId && row.World is not null))
            throw new InvalidDataException("Chat receipt references a missing actual sender or private target role.");
        var expected = CreateMessage(request, speaker, target, r.Sequence, r.AtMs, r.TeamId);
        if (!expected.ToByteArray().AsSpan().SequenceEqual(r.Message) || !CreateAcceptance(request, r.AtMs, team).ToByteArray().AsSpan().SequenceEqual(r.Response))
            throw new InvalidDataException("Chat message/acceptance differs from its original request and frozen actual role identities.");
    }

    public static void ValidateState(SaveData data)
    {
        var operations = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray();
        if (data.Chat is not { } state)
        {
            if (operations.Length != 0) throw new InvalidDataException("Chat history exists without its original activated message domain.");
            return;
        }
        if (state.Version != Version || state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs ||
            !Hex(state.ActivationBeforeSha256) || state.Messages is null || state.NextSequence != checked((ulong)state.Messages.Count + 1) ||
            state.Messages.Count != operations.Length || data.FriendEnergy is null || data.Forbidden is null)
            throw new InvalidDataException("Chat activation, monotonic sequence, real relation domain or retained receipt count is invalid.");
        var receipts = operations.Select(pair => { ValidateCommitted(data, pair.Key, pair.Value); return pair.Value.ChatReceipt!; }).OrderBy(row => row.Sequence).ToArray();
        var previousAt = state.ActivatedAtMs; var sendTimes = new Dictionary<ulong, long>(); var ids = new HashSet<ByteString>();
        for (var index = 0; index < state.Messages.Count; index++)
        {
            var row = state.Messages[index]; var receipt = receipts[index];
            if (row is null || row.Message is null || row.Sequence != checked((ulong)index + 1) || receipt.Sequence != row.Sequence ||
                receipt.AccountId != row.AccountId || receipt.TargetAccountId != row.TargetAccountId || !receipt.Message.AsSpan().SequenceEqual(row.Message) ||
                receipt.GuildId != row.GuildId || receipt.MembershipGeneration != row.MembershipGeneration || receipt.TeamId != row.TeamId ||
                receipt.AtMs < previousAt || receipt.PreviousSentAtMs != sendTimes.GetValueOrDefault(row.AccountId) || !ids.Add(ChatMessage.Parser.ParseFrom(row.Message).MessageId))
                throw new InvalidDataException("Chat log differs from its complete ordered protected receipts or actual per-sender interval.");
            previousAt = receipt.AtMs; sendTimes[row.AccountId] = receipt.AtMs;
        }
        if (state.ObservedAtMs != previousAt) throw new InvalidDataException("Chat durable observed clock differs from the last actual acceptance.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateState(data);

    private void GateGuildActivation(ChatChannel channel)
    {
        if (channel == ChatChannel.Guild && !store.ReadActivityProjection(data => data.Guilds is not null))
            throw Reject((ResultCode)205, "Guild chat requires the explicitly activated real organization domain.");
    }

    private static GuildMembershipIdentity RequireMembership(SaveData data, ulong accountId, GuildExpectation expected)
    {
        GuildProtocol.Require(data, accountId, expected);
        var membership = GuildService.CurrentMembership(data, accountId);
        if (membership.GuildId == 0) throw Reject((ResultCode)34, "Guild chat requires an actual current guild membership.");
        return membership;
    }

    private static DragonLegendTeamChatScope RequireTeamMembership(SaveData data, ulong accountId, DragonTeamChatExpectation expected)
    {
        if (data.DragonLegend is null)
            throw Reject((ResultCode)205, "Team chat requires the explicitly activated Dragon Legend domain.");
        var membership = DragonLegendService.TeamChatScope(data, accountId);
        if (membership is null || membership.TeamId != expected.TeamId || membership.MembershipGeneration != expected.MembershipGeneration)
            throw Reject(ResultCode.RequestConflict, "Dragon team membership changed. Read the current room before using its chat.");
        return membership;
    }

    private static ChatWorldState Require(SaveData data)
    {
        if (data.Chat is not { Version: Version } state) throw Reject((ResultCode)215, "Chat requires explicit backed-up --activate-chat before native133/252.");
        if (data.FriendEnergy is null || data.Forbidden is null) throw new InvalidDataException("Activated chat requires the actual friendship and directed blacklist domains.");
        return state;
    }
    private static AccountRecord Account(SaveData data, ulong id) => data.Accounts.SingleOrDefault(row => row.AccountId == id && row.World is not null)
        ?? throw Reject((ResultCode)206, "Chat target or viewer is not an actual role in this local server.");
    private static EnterWorldResponse World(AccountRecord account) => EnterWorldResponse.Parser.ParseFrom(account.World);
    private static void Gate(EnterWorldResponse world)
    {
        if (world.Profile.Baseline.Role.Level < MinimumLevel) throw Reject((ResultCode)203, "Chat requires player level20; no payment or VIP gate applies.");
    }
    private static void CheckClock(ChatWorldState state, EnterWorldResponse world, long at)
    {
        var durableAt = Math.Max(state.ObservedAtMs, checked((long)world.Ready.ServerTimeMs));
        DurableClockBehindException.ThrowIfBehind("Chat", at, durableAt);
    }
    private static AccountRecord ResolveTarget(SaveData data, SendChatMessageRequest request)
    {
        if (request.TargetPlayerId != 0) return Account(data, request.TargetPlayerId);
        var matches = data.Accounts.Where(row => row.World is not null && ReadRoleName(row) == request.TargetName).Take(2).ToArray();
        if (matches.Length != 1) throw Reject((ResultCode)206, "Exact private role name is absent or ambiguous; choose its real player ID.");
        return matches[0];
    }

    private static string ReadRoleName(AccountRecord account)
    {
        ProfileDomainBlock? profile = null;
        using var input = new CodedInputStream(account.World);
        var profileTag = WireFormat.MakeTag(EnterWorldResponse.ProfileFieldNumber, WireFormat.WireType.LengthDelimited);
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (tag == profileTag) input.ReadMessage(profile ??= new ProfileDomainBlock());
            else input.SkipLastField();
        }
        return profile?.Baseline?.Role?.Name ?? throw new InvalidDataException($"Saved role {account.AccountId} lacks its profile name.");
    }

    private static IEnumerable<ChatMessage> VisibleMessages(SaveData data, IEnumerable<ChatMessageRecord> rows, ulong viewer,
        ChatChannel? channel, ulong peer, GuildMembershipIdentity? membership, DragonLegendTeamChatScope? team)
    {
        HashSet<ulong>? blocked = null;
        foreach (var row in rows)
        {
            var message = ChatMessage.Parser.ParseFrom(row.Message);
            if (channel is not null && channel != message.Channel) continue;
            switch (message.Channel)
            {
                case ChatChannel.Private:
                    if (VisiblePrivate(row, viewer, peer)) yield return message;
                    continue;
                case ChatChannel.Guild:
                    membership ??= GuildService.CurrentMembership(data, viewer);
                    if (membership.GuildId == 0 || row.GuildId != membership.GuildId || row.Sequence <= membership.JoinedChatSequence) continue;
                    break;
                case ChatChannel.Team:
                    if (team is null || row.TeamId != team.TeamId || row.Sequence <= team.JoinedAfterChatSequence) continue;
                    break;
                case ChatChannel.World:
                    break;
                default:
                    continue;
            }
            blocked ??= data.FriendEnergy!.Blocks.Where(block => block.AccountId == viewer).Select(block => block.TargetId).ToHashSet();
            if (!blocked.Contains(row.AccountId)) yield return message;
        }
    }
    private static bool VisiblePrivate(ChatMessageRecord row, ulong viewer, ulong peer) => row.TargetAccountId != 0 &&
        (row.AccountId == viewer && (peer == 0 || row.TargetAccountId == peer) || row.TargetAccountId == viewer && (peer == 0 || row.AccountId == peer));
    private static ChatMessage CreateMessage(SendChatMessageRequest request, PublicPlayerSummary speaker, PublicPlayerSummary? target, ulong sequence, long at, uint? teamId) => new()
    {
        MessageId = request.MessageId, Channel = request.Channel, Text = request.Text, Sequence = sequence, SentAtMs = checked((ulong)at),
        PrivateTargetPlayerId = target?.PlayerId ?? 0, PrivateTargetName = target?.Name ?? "",
        TeamId = teamId?.ToString(CultureInfo.InvariantCulture) ?? "",
        Speaker = new ChatIdentity { PlayerId = speaker.PlayerId, Name = speaker.Name, AvatarId = speaker.AvatarId, AvatarFrameId = speaker.AvatarFrameId,
            Quality = speaker.Quality, VipLevel = speaker.VipLevel, TitleId = speaker.TitleId }
    };
    private static SendChatMessageResponse CreateAcceptance(SendChatMessageRequest request, long at, DragonTeamChatExpectation? team)
    {
        var response = new SendChatMessageResponse { MessageId = request.MessageId, AcceptedAtMs = checked((ulong)at) };
        return team is null ? response : DragonTeamChatProtocol.Bind(response, team);
    }

    private static bool Supported(ChatChannel channel) => channel is ChatChannel.World or ChatChannel.Private or ChatChannel.Guild or ChatChannel.Team;

    private static DragonTeamChatExpectation? ValidateRequest(SendChatMessageRequest request)
    {
        if (!Supported(request.Channel)) throw Reject((ResultCode)205, "This chat channel requires its real upstream system and is not implemented.");
        var known = new SendChatMessageRequest { MessageId = request.MessageId, Channel = request.Channel, Text = request.Text };
        if (request.TargetPlayerId != 0) known.TargetPlayerId = request.TargetPlayerId;
        if (request.TargetName.Length != 0) known.TargetName = request.TargetName;
        if (request.Channel == ChatChannel.Guild) known = GuildProtocol.Bind(known, GuildProtocol.Read(request));
        var team = request.Channel == ChatChannel.Team ? DragonTeamChatProtocol.Read(request) : null;
        if (team is not null) known = DragonTeamChatProtocol.Bind(known, team);
        if (request.MessageId.Length != 16 ||
            request.Channel != ChatChannel.Private && (request.TargetPlayerId != 0 || request.TargetName.Length != 0) ||
            request.Channel == ChatChannel.Private && ((request.TargetPlayerId != 0) == (request.TargetName.Length != 0)) ||
            !request.Equals(known))
            throw Reject(ResultCode.BadPayload,
                "Chat requires an exact16-byte message_id, exact scoped membership for Guild or Team and exactly one target selector for Private only.");
        ValidateText(request.Text);
        return team;
    }
    private static DragonTeamChatExpectation? ValidateHistoryRequest(GetChatHistoryRequest request)
    {
        if (!Supported(request.Channel)) throw Reject((ResultCode)205, "This chat channel requires its real upstream system and is not implemented.");
        var known = new GetChatHistoryRequest { Channel = request.Channel, PrivatePeerPlayerId = request.PrivatePeerPlayerId, AfterSequence = request.AfterSequence, Limit = request.Limit };
        if (request.Channel == ChatChannel.Guild) known = GuildProtocol.Bind(known, GuildProtocol.Read(request));
        var team = request.Channel == ChatChannel.Team ? DragonTeamChatProtocol.Read(request) : null;
        if (team is not null) known = DragonTeamChatProtocol.Bind(known, team);
        if (request.Limit is < 1 or > 50 || request.Channel != ChatChannel.Private && request.PrivatePeerPlayerId != 0 || request.Channel == ChatChannel.Private && request.PrivatePeerPlayerId == 0 ||
            !request.Equals(known))
            throw Reject(ResultCode.BadPayload, "Chat history requires limit1–50, exact channel fields and a real private peer ID only for private history.");
        return team;
    }
    internal static void ValidateText(string text)
    {
        if (text.Length is < 1 or > 100 || string.IsNullOrWhiteSpace(text)) throw Reject((ResultCode)207, "Chat text must contain1–100 UTF16 code units and non-whitespace content.");
        for (var index = 0; index < text.Length; index++)
        {
            var value = text[index];
            if (char.IsHighSurrogate(value))
            {
                if (index + 1 == text.Length || !char.IsLowSurrogate(text[++index])) throw Reject((ResultCode)207, "Chat text contains an unpaired UTF16 surrogate.");
                continue;
            }
            if (char.IsLowSurrogate(value) || char.IsControl(value)) throw Reject((ResultCode)207, "Chat text contains an unpaired surrogate or control character.");
            if (value == ']') throw Reject((ResultCode)207, "Chat has an unmatched original expression delimiter.");
            if (value != '[') continue;
            var end = text.IndexOf(']', index + 1);
            if (end < 0 || !uint.TryParse(text.AsSpan(index + 1, end - index - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var expression) ||
                expression is < 1 or > 34 || text.AsSpan(index + 1, end - index - 1).SequenceEqual(expression.ToString(CultureInfo.InvariantCulture).AsSpan()) == false)
                throw Reject((ResultCode)207, "Only the shared original expression markers[1]–[34] are supported; unknown markup would be lost by the native renderer.");
            index = end;
        }
    }
    private static string KeySuffix(ByteString id) => $"/133/{Convert.ToHexString(id.Span)}";
    private static string Key(ulong account, string suffix) => account.ToString(CultureInfo.InvariantCulture) + suffix;
    private static string Key(ulong account, ByteString id) => Key(account, KeySuffix(id));
    private static string Hash(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw));
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
