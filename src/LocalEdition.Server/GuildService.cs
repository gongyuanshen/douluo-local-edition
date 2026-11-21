using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string Version = "local-guild-organization-v1";
    private const long Day = 86400000;
    private readonly GuildCatalog catalog = new();
    public bool IsActivated => store.ReadActivityProjection(data => data.Guilds is not null);
    public static bool IsMutation(ushort command) => command is >= 18 and <= 20 or >= 23 and <= 30 or 159 or 160;
    public static GuildWorldState NewState(long at, string hash) => new() { Version = Version, ActivatedAtMs = at, ObservedAtMs = at, ActivationBeforeSha256 = hash };
    public GuildEntrySnapshot Entry(ulong accountId)
    {
        SettleNow();
        return store.ReadActivityProjection(data => Entry(data, accountId));
    }
    public static GuildMembershipIdentity CurrentMembership(SaveData data, ulong accountId)
    {
        _ = Account(data, accountId);
        return data.Guilds?.Accounts.GetValueOrDefault(accountId) is { } value
            ? new(value.GuildId, value.MembershipGeneration, value.JoinedAtMs, value.JoinedChatSequence) : new(0, 1, 0, 0);
    }
    public static string CurrentGuildName(SaveData data, ulong accountId)
    {
        var membership = CurrentMembership(data, accountId);
        return membership.GuildId == 0 ? "" : data.Guilds!.Guilds[membership.GuildId].Name;
    }
    public static string Name(SaveData data, ulong accountId) => CurrentGuildName(data, accountId);
    public static void InitializeNewRole(SaveData data, AccountRecord account)
    {
        if (account.World is null || CurrentMembership(data, account.AccountId) != new GuildMembershipIdentity(0, 1, 0, 0))
            throw new InvalidDataException("A new role cannot inherit an existing guild membership.");
    }
    public static bool HasHistoricalMembership(SaveData data, ulong accountId, ulong guildId, ulong generation, long at, ulong sequence) =>
        data.Guilds is { } state && state.MembershipHistory.Any(row => row.AccountId == accountId && row.GuildId == guildId && row.Generation == generation &&
            row.JoinedAtMs <= at && sequence > row.JoinedChatSequence && (row.LeftAtMs is null || at <= row.LeftAtMs));

    public GuildMutationResponse Mutate(ulong accountId, ushort command, IMessage request, GuildExpectation expected)
    {
        var context = ValidateRequest(command, request);
        if (GuildProtocol.Read(context) != expected) throw Reject(ResultCode.BadPayload, "Guild request context differs from the captured envelope.");
        var raw = request.ToByteArray(); var hash = Hash(raw); var key = Key(accountId, command, context.OpId);
        SettleNow();
        return store.Commit(data =>
        {
            var state = Require(data); var account = Account(data, accountId); var world = World(account);
            var at = clock.GetUtcNow().ToUnixTimeMilliseconds(); CheckClock(state, world, at);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateCommitted(data, key, old);
                if (old.RequestSha256 != hash || old.GuildReceipt!.Expected != expected) throw Reject(ResultCode.RequestConflict, "Guild op_id is already committed with different exact parameters.");
                var current = CurrentMembership(data, accountId); var receipt = old.GuildReceipt!;
                if (current != receipt.BeforeMembership && current != receipt.AfterMembership) throw Reject((ResultCode)44, "This guild receipt belongs to an earlier membership generation.");
                return new GuildMutationResponse { Entry = Entry(data, accountId), DiamondBalance = Money(world) };
            }
            Gate(world); GuildProtocol.Require(data, accountId, expected);
            var before = StateHash(state); var identity = CurrentMembership(data, accountId); var diamonds = Money(world);
            var researchMemberships = data.GuildResearch is null ? null : data.Accounts.Where(row => row.World is not null).ToDictionary(row => row.AccountId, row => CurrentMembership(data, row.AccountId));
            Execute(data, state, account, world, command, request, at);
            if (researchMemberships is not null)
            {
                world = RefreshResearchWorld(data, account, world, at);
                foreach (var other in data.Accounts.Where(row => row.World is not null && row.AccountId != accountId && researchMemberships[row.AccountId] != CurrentMembership(data, row.AccountId)))
                    other.World = RefreshResearchWorld(data, other, World(other), at).ToByteArray();
            }
            state.ObservedAtMs = at; var sequence = state.NextSequence; state.NextSequence = checked(sequence + 1);
            account.ObservedWorldInteractionAtMs = checked((ulong)at); account.World = world.ToByteArray();
            var response = new GuildMutationResponse { Entry = Entry(data, accountId), DiamondBalance = Money(world) };
            var receiptNew = new GuildReceipt(Version, accountId, command, sequence, at, expected, identity, CurrentMembership(data, accountId),
                diamonds, Money(world), before, StateHash(state), raw, response.ToByteArray());
            var record = new OperationRecord { RequestSha256 = hash, Response = receiptNew.Response, CommittedAtMs = at, ReceiptFormat = Version, GuildReceipt = receiptNew };
            data.Operations.Add(key, record); FormationReceiptPolicy.AddCurrent(data, key, record);
            return response;
        });
    }

    private void Execute(SaveData data, GuildWorldState state, AccountRecord account, EnterWorldResponse world, ushort command, IMessage request, long at)
    {
        var id = account.AccountId; var membership = CurrentMembership(data, id);
        if (command == 18)
        {
            Unaffiliated(state, id, at); var create = (CreateGuildRequest)request; UniqueName(state, create.Name); Spend(world, 500);
            var guild = new GuildRecord { GuildId = state.NextGuildId, Name = create.Name, EmblemId = create.EmblemId, BorderId = 1, CreatedAtMs = at };
            state.NextGuildId = checked(state.NextGuildId + 1); state.Guilds.Add(guild.GuildId, guild);
            Join(data, state, guild, id, GuildRole.Leader, at); Event(data, state, guild, GuildActivityType.MemberJoined, id, id, at); return;
        }
        if (command is 19 or 20)
        {
            if (membership.GuildId != 0) throw Reject((ResultCode)33, "An actual guild member cannot hold another guild application.");
            var target = Active(state, ((GuildTargetRequest)request).GuildId);
            if (command == 20)
            {
                if (!target.Applications.Remove(id)) throw Reject((ResultCode)38, "The selected guild has no application by this role."); return;
            }
            Unaffiliated(state, id, at);
            if (target.Applications.ContainsKey(id)) throw Reject((ResultCode)37, "This guild application already exists.");
            if (state.Guilds.Values.Count(guild => guild.DisbandedAtMs is null && guild.Applications.ContainsKey(id)) >= 5) throw Reject((ResultCode)36, "At most five actual guild applications may remain pending.");
            if (target.Members.Count >= EffectiveCapacity(data, target.GuildId)) throw Reject((ResultCode)39, "This guild has reached its actual member capacity.");
            target.Applications.Add(id, at); return;
        }
        if (membership.GuildId == 0) throw Reject((ResultCode)34, "The role is not an actual guild member.");
        var current = Active(state, membership.GuildId); var actorRole = (GuildRole)current.Members[id].Role;
        if(command is 27 or 28 or 30)GuildWarService.RequireUnlocked(data,membership.GuildId,at);
        switch (command)
        {
            case 23:
                Manage(actorRole); var review = (ReviewGuildApplicationRequest)request;
                if (!current.Applications.ContainsKey(review.ApplicantPlayerId)) throw Reject((ResultCode)38, "The selected application no longer exists.");
                if (review.Decision == GuildReviewDecision.Reject) { current.Applications.Remove(review.ApplicantPlayerId); break; }
                var applicant = Account(data, review.ApplicantPlayerId); Gate(World(applicant)); Unaffiliated(state, applicant.AccountId, at);
                if (current.Members.Count >= EffectiveCapacity(data, current.GuildId)) throw Reject((ResultCode)39, "This guild has reached its actual member capacity.");
                Join(data, state, current, applicant.AccountId, GuildRole.Member, at); Event(data, state, current, GuildActivityType.MemberJoined, id, applicant.AccountId, at); break;
            case 24:
                Leader(actorRole); var role = (ChangeGuildRoleRequest)request; var member = Target(current, role.TargetPlayerId);
                if (role.TargetPlayerId == id || member.Role == (uint)GuildRole.Leader) throw Reject((ResultCode)40, "Use the explicit leader transfer operation for the actual leader.");
                if (member.Role == (uint)role.TargetRole) throw Reject((ResultCode)44, "The member already has this role.");
                if (role.TargetRole == GuildRole.Deputy && current.Members.Values.Count(value => value.Role == (uint)GuildRole.Deputy) >= 2) throw Reject((ResultCode)41, "At most two real deputies may be appointed.");
                current.Members[role.TargetPlayerId] = member with { Role = (uint)role.TargetRole };
                Event(data, state, current, role.TargetRole == GuildRole.Deputy ? GuildActivityType.DeputyAppointed : GuildActivityType.DeputyRemoved, id, role.TargetPlayerId, at); break;
            case 25:
                Manage(actorRole); var notice = (ChangeGuildNoticeRequest)request;
                if (notice.NoticeType == GuildNoticeType.Internal) current.InternalNotice = notice.Text; else current.Declaration = notice.Text; break;
            case 26:
                Manage(actorRole); var icon = ((ChangeGuildIconRequest)request).Icon;
                var borderLevel = icon.BorderId switch { 1 => 1u, 2 => 3u, 3 => 5u, _ => throw Reject(ResultCode.BadPayload, "Unknown guild border.") };
                if (EconomyLevel(data, current.GuildId).Level < borderLevel) throw Reject((ResultCode)29, "The source guild border requires actual guild level3/5.");
                current.EmblemId = icon.EmblemId; current.BorderId = icon.BorderId; break;
            case 27:
                MatchTarget(current, (GuildTargetRequest)request);
                if (actorRole == GuildRole.Leader) throw Reject((ResultCode)40, "A leader must transfer leadership or explicitly disband before leaving.");
                Depart(state, current, id, at, voluntary: true); Event(data, state, current, GuildActivityType.MemberLeft, id, id, at); break;
            case 28:
                Manage(actorRole); var kicked = ((GuildMemberCommandRequest)request).TargetPlayerId; var victim = Target(current, kicked);
                if (kicked == id || victim.Role == (uint)GuildRole.Leader || actorRole == GuildRole.Deputy && victim.Role != (uint)GuildRole.Member) throw Reject((ResultCode)40, "This role cannot kick the selected member.");
                if (at - victim.JoinedAtMs < Day) throw Reject((ResultCode)42, "A member cannot be kicked during the first actual24 hours after joining.");
                Depart(state, current, kicked, at, voluntary: false); Event(data, state, current, GuildActivityType.MemberLeft, id, kicked, at); break;
            case 29:
                Leader(actorRole); var successor = ((GuildMemberCommandRequest)request).TargetPlayerId; _ = Target(current, successor);
                if (successor == id) throw Reject((ResultCode)40, "Leadership requires another actual guild member.");
                Transfer(current, id, successor); Event(data, state, current, GuildActivityType.LeaderTransferred, id, successor, at); break;
            case 30:
                Leader(actorRole); MatchTarget(current, (GuildTargetRequest)request);
                if (current.Members.Count > 10) throw Reject((ResultCode)43, "The source forbids disbanding a guild with more than ten members.");
                foreach (var departed in current.Members.Keys.ToArray()) Depart(state, current, departed, at, voluntary: false);
                current.Applications.Clear(); current.DisbandedAtMs = at; break;
            case 159:
                Leader(actorRole); var renamed = ((ChangeGuildNameRequest)request).Name; UniqueName(state, renamed);
                if (current.LastRenamedAtMs != 0 && at - current.LastRenamedAtMs < 30 * Day) throw Reject((ResultCode)44, "Guild renaming has a real30-day cooldown.");
                Spend(world, 200); current.Name = renamed; current.LastRenamedAtMs = at; Event(data, state, current, GuildActivityType.Renamed, id, id, at); break;
            case 160:
                var leader = current.Members.Single(pair => pair.Value.Role == (uint)GuildRole.Leader).Key;
                if (actorRole == GuildRole.Leader || ((GuildMemberCommandRequest)request).TargetPlayerId != leader) throw Reject((ResultCode)40, "Impeachment must target this guild's actual other leader.");
                var observed = Account(data, leader).ObservedWorldInteractionAtMs;
                var threshold = actorRole == GuildRole.Deputy ? 5 * Day : 7 * Day;
                if (observed is null || observed == 0 || observed > checked((ulong)at) || at - checked((long)observed.Value) < threshold)
                    throw Reject((ResultCode)40, "The leader has no actual qualifying5/7-day inactivity observation.");
                Spend(world, 200); Transfer(current, leader, id); Event(data, state, current, GuildActivityType.LeaderImpeached, id, leader, at); break;
            default: throw Reject(ResultCode.UnsupportedCommand, "This guild command has no organization implementation.");
        }
    }

    private static void Join(SaveData data, GuildWorldState state, GuildRecord guild, ulong id, GuildRole role, long at)
    {
        if (!state.Accounts.TryGetValue(id, out var account)) { account = new(); state.Accounts.Add(id, account); }
        account.GuildId = guild.GuildId; account.MembershipGeneration = checked(account.MembershipGeneration + 1); account.JoinedAtMs = at;
        account.JoinedChatSequence = data.Chat is null ? 0 : data.Chat.NextSequence - 1; account.RejoinAllowedAtMs = 0;
        guild.Members.Add(id, new((uint)role, at));
        state.MembershipHistory.Add(new(id, guild.GuildId, account.MembershipGeneration, at, account.JoinedChatSequence, null));
        foreach (var other in state.Guilds.Values) other.Applications.Remove(id);
    }
    private static void Depart(GuildWorldState state, GuildRecord guild, ulong id, long at, bool voluntary)
    {
        var account = state.Accounts[id]; guild.Members.Remove(id);
        var index = state.MembershipHistory.FindIndex(row => row.AccountId == id && row.Generation == account.MembershipGeneration && row.LeftAtMs is null);
        state.MembershipHistory[index] = state.MembershipHistory[index] with { LeftAtMs = at };
        account.GuildId = 0; account.MembershipGeneration = checked(account.MembershipGeneration + 1); account.JoinedAtMs = 0; account.JoinedChatSequence = 0;
        account.RejoinAllowedAtMs = voluntary ? checked(at + Day) : 0;
    }
    private static void Transfer(GuildRecord guild, ulong old, ulong next)
    {
        guild.Members[old] = guild.Members[old] with { Role = (uint)GuildRole.Member };
        guild.Members[next] = guild.Members[next] with { Role = (uint)GuildRole.Leader };
    }
    private static void Event(SaveData data, GuildWorldState state, GuildRecord guild, GuildActivityType type, ulong actor, ulong target, long at) => guild.Activity.Add(new GuildActivityEntry
    { ActivitySeq = state.NextSequence, ActivityType = type, ActorPlayerId = actor, ActorName = World(Account(data, actor)).Profile.Baseline.Role.Name,
        TargetPlayerId = target, TargetName = World(Account(data, target)).Profile.Baseline.Role.Name, OccurredAtMs = checked((ulong)at) }.ToByteArray());
    private static void Unaffiliated(GuildWorldState state, ulong id, long at)
    {
        if (!state.Accounts.TryGetValue(id, out var account)) return;
        if (account.GuildId != 0) throw Reject((ResultCode)33, "This role is already an actual guild member.");
        if (at < account.RejoinAllowedAtMs) throw Reject((ResultCode)42, "Voluntary departure requires24 actual hours before applying, creating or joining.");
    }
    private static GuildRecord Active(GuildWorldState state, ulong id) => state.Guilds.GetValueOrDefault(id) is { DisbandedAtMs: null } guild ? guild : throw Reject((ResultCode)35, "The actual local guild does not exist or was disbanded.");
    private static GuildMemberRecord Target(GuildRecord guild, ulong id) => guild.Members.GetValueOrDefault(id) ?? throw Reject((ResultCode)34, "The selected role is not a current member of this guild.");
    private static void MatchTarget(GuildRecord guild, GuildTargetRequest request) { if (request.GuildId != guild.GuildId) throw Reject((ResultCode)44, "The explicit target differs from the caller's actual current guild."); }
    private static void Manage(GuildRole role) { if (role is not (GuildRole.Leader or GuildRole.Deputy)) throw Reject((ResultCode)40, "This operation requires the actual leader or deputy."); }
    private static void Leader(GuildRole role) { if (role != GuildRole.Leader) throw Reject((ResultCode)40, "This operation requires the actual leader."); }
    private static void UniqueName(GuildWorldState state, string name) { if (state.Guilds.Values.Any(guild => guild.DisbandedAtMs is null && string.Equals(guild.Name, name, StringComparison.Ordinal))) throw Reject((ResultCode)31, "The exact guild name is already in use."); }
    private static AccountRecord Account(SaveData data, ulong id) => data.Accounts.SingleOrDefault(account => account.AccountId == id && account.World is not null) ?? throw Reject(ResultCode.RoleRequired, "Guild operations require an actual local role.");
    private static EnterWorldResponse World(AccountRecord account) => EnterWorldResponse.Parser.ParseFrom(account.World);
    private static ulong Money(EnterWorldResponse world) => world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == 3).Balance;
    private static void Spend(EnterWorldResponse world, ulong amount) { var balance = world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == 3); if (balance.Balance < amount) throw Reject((ResultCode)32, "Actual diamond balance is insufficient for this guild operation."); balance.Balance -= amount; }
    private static void Gate(EnterWorldResponse world) { if (world.Profile.Baseline.Role.Level < 38) throw Reject((ResultCode)29, "Guild organization requires player level38 and no VIP purchase."); }
    private static GuildWorldState Require(SaveData data) => data.Guilds is { Version: Version } state ? state : throw Reject(ResultCode.UnsupportedCommand, "Guild organization requires explicit backed-up --activate-guild.");
    private static void CheckClock(GuildWorldState state, EnterWorldResponse world, long at) { if (at < state.ObservedAtMs || checked((ulong)at) < world.Ready.ServerTimeMs) throw new InvalidDataException("Guild clock moved behind durable actual organization/world observations."); }
    private static string Key(ulong id, ushort command, ByteString op) => $"{id}/{command}/{Convert.ToHexString(op.Span)}";
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
