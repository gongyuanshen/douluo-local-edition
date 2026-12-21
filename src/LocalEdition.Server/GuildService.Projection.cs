using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    public GuildEntrySnapshot Entry(SaveData data,ulong accountId) => Entry(data,accountId,null);

    internal GuildEntrySnapshot Entry(SaveData data,ulong accountId,(GuildLevelRule Rule,ulong Experience)? knownProgress)
    {
        _ = catalogRoot; var actor = Account(data, accountId); var membership = CurrentMembership(data, accountId);
        var entry = new GuildEntrySnapshot { Membership = new GuildMembershipSnapshot(), BaseRules = catalog.BaseRules.Clone() };
        if (data.Guilds is { } state)
        {
            if(membership.GuildId==0)
            {
                var directory=Ordered(state).Take(20).ToArray();
                var history=directory.Length>1&&data.GuildResearch is not null?new ResearchHistory(data):null;
                entry.Directory.Add(directory.Select(guild=>DirectoryEntry(data,guild,accountId,history)));
            }
            else
            {
                var guild = Active(state, membership.GuildId); var member = guild.Members[accountId];
                entry.Membership = new() { GuildId = guild.GuildId, Role = (GuildRole)member.Role, JoinedAtMs = checked((ulong)member.JoinedAtMs) };
                entry.Guild = Summary(data,guild,accountId,knownProgress:knownProgress); entry.FlipRules = catalog.FlipRules(1);
                entry.Flip = new GuildFlipSnapshot { BusinessDay = BusinessDay(clock.GetUtcNow()) };
            }
        }
        ApplyEconomyEntry(data, accountId, entry);
        return GuildResearchEffects.BindEntry(GuildProtocol.Bind(entry, new(membership.GuildId, membership.Generation)), GuildResearchEffects.Capture(data, accountId));
    }

    public ListGuildDirectoryResponse Directory(ulong accountId, ListGuildDirectoryRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId); var known = new ListGuildDirectoryRequest();
        if (request.After is not null) known.After = new() { Level = request.After.Level, Experience = request.After.Experience, GuildId = request.After.GuildId };
        if (!known.Equals(request)) throw Reject(ResultCode.BadPayload, "Directory cursor contains unknown guild fields.");
        var ordered=Ordered(state).ToArray();var start=0;
        var history=ordered.Length>1&&data.GuildResearch is not null?new ResearchHistory(data):null;
        if(request.After is {} after)
        {
            start=Array.FindIndex(ordered,guild=>guild.GuildId==after.GuildId);
            if(start<0)throw Reject((ResultCode)44,"The directory cursor no longer identifies an actual guild row.");
            var progress=EconomyProgress(data,after.GuildId,history);
            if(after.Level!=progress.Rule.Level||after.Experience!=progress.Experience)
                throw Reject((ResultCode)44,"The directory cursor no longer identifies an actual guild row.");
            start++;
        }
        var selected=ordered.Skip(start).Take(20).ToArray();var result=new ListGuildDirectoryResponse();
        result.Entries.Add(selected.Select(guild=>DirectoryEntry(data,guild,accountId,history)));
        if(ordered.Length>start+selected.Length)
        {
            var last=result.Entries[^1].Summary;
            result.Next=new(){Level=last.Level,Experience=last.Experience,GuildId=last.GuildId};
        }
        return result;
    });
    }

    public SearchGuildResponse Search(ulong accountId, SearchGuildRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId); Text(request.Name, 6, allowEmpty: false, (ResultCode)30);
        if (!request.Equals(new SearchGuildRequest { Name = request.Name })) throw Reject(ResultCode.BadPayload, "Guild search contains unknown fields.");
        var guild = Ordered(state).SingleOrDefault(guild => guild.Name == request.Name);
        return guild is null ? new SearchGuildResponse() : new() { Entry = DirectoryEntry(data, guild, accountId) };
    });
    }

    public ListGuildMembersResponse Members(ulong accountId, ListGuildMembersRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId);
        if (!request.Equals(new ListGuildMembersRequest { ExpectedGuildId = request.ExpectedGuildId })) throw Reject(ResultCode.BadPayload, "Member query contains unknown fields.");
        var guild = Own(state, accountId, request.ExpectedGuildId);
        var chapterIncome=GuildDungeonChapterRewardService.EarnedIndex(data);
        return new ListGuildMembersResponse { GuildId = guild.GuildId, Members = { guild.Members.OrderBy(pair => pair.Value.Role).ThenBy(pair => pair.Key).Select(pair => Member(data, pair.Key, pair.Value,chapterIncome)) } };
    });
    }

    public ListGuildApplicationsResponse Applications(ulong accountId, ListGuildApplicationsRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId); var known = new ListGuildApplicationsRequest { ExpectedGuildId = request.ExpectedGuildId };
        if (request.After is not null) known.After = new() { AppliedAtMs = request.After.AppliedAtMs, PlayerId = request.After.PlayerId };
        if (!known.Equals(request)) throw Reject(ResultCode.BadPayload, "Application cursor contains unknown fields.");
        var guild = Own(state, accountId, request.ExpectedGuildId); Manage((GuildRole)guild.Members[accountId].Role);
        var rows = guild.Applications.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key).ToArray(); var start = 0;
        if (request.After is { } after)
        {
            start = Array.FindIndex(rows, row => row.Key == after.PlayerId && checked((ulong)row.Value) == after.AppliedAtMs);
            if (start < 0) throw Reject((ResultCode)44, "The application cursor no longer identifies an actual pending row."); start++;
        }
        var selected = rows.Skip(start).Take(20).ToArray(); var result = new ListGuildApplicationsResponse { GuildId = guild.GuildId };
        var chapterIncome=GuildDungeonChapterRewardService.EarnedIndex(data);
        result.Applications.Add(selected.Select(row => new GuildApplicationSnapshot { Applicant = Member(data, row.Key, null,chapterIncome), AppliedAtMs = checked((ulong)row.Value) }));
        if (rows.Length > start + selected.Length) result.Next = new() { PlayerId = selected[^1].Key, AppliedAtMs = checked((ulong)selected[^1].Value) };
        return result;
    });
    }

    public ListGuildActivityResponse Activity(ulong accountId, ListGuildActivityRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId);
        if (!request.Equals(new ListGuildActivityRequest { ExpectedGuildId = request.ExpectedGuildId, BeforeActivitySeq = request.BeforeActivitySeq })) throw Reject(ResultCode.BadPayload, "Guild activity contains unknown fields.");
        var guild = Own(state, accountId, request.ExpectedGuildId);
        var rows = guild.Activity.Select(GuildActivityEntry.Parser.ParseFrom).OrderByDescending(row => row.ActivitySeq)
            .Where(row => request.BeforeActivitySeq == 0 || row.ActivitySeq < request.BeforeActivitySeq).ToArray();
        var selected = rows.Take(20).ToArray(); var result = new ListGuildActivityResponse { GuildId = guild.GuildId, Entries = { selected } };
        if (rows.Length > selected.Length) result.NextBeforeActivitySeq = selected[^1].ActivitySeq;
        return result;
    });
    }

    public GuildFeatureJsonResponse FeatureView(ulong accountId, GuildFeatureViewRequest request)
    {
        SettleNow();
        return store.ReadActivityProjection(data =>
    {
        var state = Read(data, accountId); var expected = GuildProtocol.Read(request);
        if (!request.Equals(GuildProtocol.Bind(new GuildFeatureViewRequest { Kind = request.Kind, TargetId = request.TargetId }, expected)))
            throw Reject(ResultCode.BadPayload, "Guild feature view contains unknown or non-current fields.");
        GuildProtocol.Require(data, accountId, expected); var guild = Own(state, accountId, expected.GuildId);
        if(request.Kind==GuildFeatureViewKind.DungeonRewards)return new GuildDungeonChapterRewardService(store,clock,catalogRoot).View(data,accountId,expected,request);
        if(request.Kind is GuildFeatureViewKind.Dungeon or GuildFeatureViewKind.DungeonCheckpoint)
            return new GuildDungeonService(store,clock,catalogRoot).View(data,accountId,expected,request);
        if(request.Kind==GuildFeatureViewKind.TimedShop && request.TargetId==0)return new GuildTimedShopService(store,clock,catalogRoot).View(data,accountId,expected);
        if(request.TargetId!=0) throw Reject(ResultCode.BadPayload,"Only a dungeon checkpoint view accepts a target ID.");
        if (request.Kind is GuildFeatureViewKind.LevelRanking or GuildFeatureViewKind.DungeonRanking)
            return Rankings(data, state, expected, request.Kind);
        if (request.Kind != GuildFeatureViewKind.CurrentExtension) throw Reject(ResultCode.UnsupportedCommand, "Guild economics, dungeon and combat feature views are not implemented in organization N11a.");
        if (data.GuildEconomy is not null) return EconomyFeatureView(data, accountId, expected);
        var body = new { has_guild = true, server_time = clock.GetUtcNow().ToUnixTimeSeconds(),
            guild = new { guild_id = guild.GuildId.ToString(CultureInfo.InvariantCulture), funds = 0, research_levels = Array.Empty<object>() },
            membership = new { guild_id = guild.GuildId.ToString(CultureInfo.InvariantCulture), player_id = accountId.ToString(CultureInfo.InvariantCulture),
                learned_research_levels = Array.Empty<object>(), shop_purchase_counts = Array.Empty<object>(), dungeon_attempts = 0, dungeon_purchase_count = 0, dungeon_damage = 0 },
            rules = new { research = catalog.Research(), shop = Array.Empty<object>(), timed_shop = false }, shop_reward_available = false };
        return GuildProtocol.Bind(new GuildFeatureJsonResponse { JsonPayload = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)) }, expected);
    });
    }

    private GuildWorldState Read(SaveData data, ulong accountId)
    {
        var state = Require(data); var world = World(Account(data, accountId)); Gate(world);
        CheckClock(state, world, clock.GetUtcNow().ToUnixTimeMilliseconds()); return state;
    }
    private static IEnumerable<GuildRecord> Ordered(GuildWorldState state) => state.Guilds.Values.Where(guild => guild.DisbandedAtMs is null).OrderBy(guild => guild.GuildId);
    private GuildDirectoryEntry DirectoryEntry(SaveData data,GuildRecord guild,ulong viewer,ResearchHistory? history=null) =>
        new() { Summary = Summary(data,guild,0,history), Applied = guild.Applications.ContainsKey(viewer) };
    private GuildSummary Summary(SaveData data,GuildRecord guild,ulong viewer,ResearchHistory? history=null,
        (GuildLevelRule Rule,ulong Experience)? knownProgress=null)
    {
        var leader = guild.Members.Single(pair => pair.Value.Role == (uint)GuildRole.Leader).Key;
        var isMember = guild.Members.ContainsKey(viewer); var canManage = isMember && guild.Members[viewer].Role is 1 or 2;
        var progress=knownProgress??EconomyProgress(data,guild.GuildId,history);
        return new() { GuildId = guild.GuildId, ZoneId = 1, Name = guild.Name, Icon = new() { EmblemId = guild.EmblemId, BorderId = guild.BorderId }, Level = progress.Rule.Level,
            Experience = progress.Experience, MaximumExperience = progress.Rule.MaximumExperience, MemberCount = checked((uint)guild.Members.Count), MemberCapacity = EffectiveCapacity(data, guild.GuildId),
            LeaderPlayerId = leader, LeaderName = WorldService.ReadSavedRoleHeader(Account(data, leader)).Profile.Baseline.Role.Name,
            InternalNotice = isMember ? guild.InternalNotice : "", Declaration = guild.Declaration,
            PendingApplicationCount = canManage ? checked((uint)guild.Applications.Count) : 0,
            RedDotBits = canManage && guild.Applications.Count != 0 ? 1u : 0u,
            CreatedAtMs = checked((ulong)guild.CreatedAtMs), LastRenamedAtMs = checked((ulong)guild.LastRenamedAtMs) };
    }
    private GuildMemberSnapshot Member(SaveData data,ulong id,GuildMemberRecord? membership,
        ILookup<(ulong,GuildExpectation),GuildDungeonChapterRewardReceipt> chapterIncome)
    {
        var account = Account(data, id); var world = World(account); var role = world.Profile.Baseline.Role;
        var identity = CurrentMembership(data, id);
        var expected=new GuildExpectation(identity.GuildId,identity.Generation);
        var memberKey = EconomyMembershipKey(expected);
        var now = clock.GetUtcNow();
        var chapter=GuildDungeonChapterRewardService.EarnedTotals(chapterIncome[(id,expected)],GuildDungeonService.Day(now));
        var economy = membership is null ? null : data.GuildEconomy?.Accounts.GetValueOrDefault(id);
        var snapshot = new GuildMemberSnapshot { PlayerId = id, Name = role.Name, AvatarId = role.AvatarId, Level = role.Level, Role = membership is null ? GuildRole.Unspecified : (GuildRole)membership.Role,
            TotalContribution = checked((economy?.MembershipContribution.GetValueOrDefault(memberKey) ?? 0)+GuildDungeonService.Earned(data,id,new(identity.GuildId,identity.Generation))+chapter.Total+GuildDungeonTreasureService.Earned(data,id,new(identity.GuildId,identity.Generation))+GuildBossService.Earned(data,id,new(identity.GuildId,identity.Generation))+GuildBossRewardService.Earned(data,id,new(identity.GuildId,identity.Generation))+GuildWarService.Earned(data,id,new(identity.GuildId,identity.Generation))),
            DailyContribution = checked((economy?.Days.GetValueOrDefault(BusinessDay(now))?.MembershipContribution.GetValueOrDefault(memberKey) ?? 0)+GuildDungeonService.Earned(data,id,new(identity.GuildId,identity.Generation),GuildDungeonService.Day(now))+chapter.Daily+GuildDungeonTreasureService.Earned(data,id,new(identity.GuildId,identity.Generation),GuildDungeonService.Day(now))+GuildBossService.Earned(data,id,new(identity.GuildId,identity.Generation),GuildDungeonService.Day(now))+GuildBossRewardService.Earned(data,id,new(identity.GuildId,identity.Generation),GuildDungeonService.Day(now))+GuildWarService.Earned(data,id,new(identity.GuildId,identity.Generation),GuildDungeonService.Day(now))),
            CombatPower = world.Formation.Baseline.CombatPower, JoinedAtMs = membership is null ? 0 : checked((ulong)membership.JoinedAtMs),
            LastActiveAtMs = account.ObservedWorldInteractionAtMs ?? 0, Online = IsOnline(id) };
        RankingTitleProtocol.Bind(snapshot, TitleService.RankingTitleId(data, account, now));
        return snapshot;
    }
    private static GuildRecord Own(GuildWorldState state, ulong accountId, ulong expectedId)
    {
        if (!state.Accounts.TryGetValue(accountId, out var account) || account.GuildId == 0) throw Reject((ResultCode)34, "A current guild membership is required for internal organization data.");
        if (expectedId == 0 || expectedId != account.GuildId) throw Reject((ResultCode)44, "Expected guild differs from the actual caller membership.");
        return Active(state, account.GuildId);
    }
    private static uint BusinessDay(DateTimeOffset at) => uint.Parse(at.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
