using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public sealed partial class GroupDupService
{
    private ZoneRegistry? _zoneRegistry;
    private uint _zoneId = 1u;

    internal void BindZoneRegistry(ZoneRegistry registry, uint zoneId)
    {
        _zoneRegistry = registry;
        _zoneId = zoneId;
    }

    internal bool IsLocallyOnline(ulong id)
    {
        lock (online) return online.ContainsKey(id);
    }

    internal CrossGroupDupService? TryCrossService() =>
        _zoneRegistry is { } reg && reg.CrossGroupDup.IsActivated ? reg.CrossGroupDup : null;

    internal static ulong WeeklyScoreStatic(GroupDupPlayerRecord? player, DateTimeOffset now) => WeeklyScore(player, now);
    internal static void ValidateRequestStatic(ExecuteGroupDupActionRequest request) => ValidateRequest(request);
    internal static GroupDupWorldState RequireStateStatic(SaveData data) => RequireState(data);
    internal static EnterWorldResponse EligibleRoleStatic(SaveData data, ulong id) => EligibleRole(data, id);
    internal static uint[] DefaultChosenStatic(EnterWorldResponse leader, EnterWorldResponse? member) => DefaultChosen(leader, member);
    internal static bool IsBlockedStatic(FriendEnergyState? social, ulong from, ulong to) => IsBlocked(social, from, to);
    internal static bool CanInviteStatic(SaveData data, ulong from, ulong to) => CanInvite(data, from, to);
    internal static void CheckChosenStatic(EnterWorldResponse leader, EnterWorldResponse? member, uint[] chosen) => CheckChosen(leader, member, chosen);
    internal static string DayStatic(DateTimeOffset now) => Day(now);
    internal static uint WeekdayStatic(DateTimeOffset now) => Weekday(now);
    internal static uint TimesStatic(GroupDupPlayerRecord? player, string day) => Times(player, day);
    internal static ulong CurrencyStatic(EnterWorldResponse world) => Currency(world);
    internal static ulong BoxStatic(EnterWorldResponse world, uint item) => Box(world, item);
    internal static GroupDupReward[] BaseRewardsStatic(GroupDupStageRule row) => BaseRewards(row);
    internal static void ProjectPurchasesStatic(SaveData data, GroupDupPlayerRecord? player, EnterWorldResponse world, string day, GroupDupState projection) =>
        ProjectPurchases(data, player, world, day, projection);

    internal static void ProjectRankingsStatic(SaveData data, GroupDupState projection, GroupDupRankEntry[] ranked, ArenaCatalog portraits, HeroGrowth growth, DateTimeOffset now)
    {
        var accounts = data.Accounts.ToDictionary(a => a.AccountId);
        foreach (var row in ranked.Take(50))
        {
            var account = accounts[row.AccountId];
            var world = WorldService.ReadSavedWorld(account);
            var role = world.Profile.Baseline.Role;
            var hero = world.Heroes.SelectMany(r => r.BaselineChunk.Heroes).Single(r => r.HeroInstanceId == 1);
            var app = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
            var entry = new GroupDupRank
            {
                PlayerId = row.AccountId,
                PlayerName = role.Name,
                AvatarId = role.AvatarId,
                Level = role.Level,
                Quality = app.DisplayQuality,
                Score = row.Score
            };
            RankingTitleProtocol.Bind(entry, TitleService.RankingTitleId(data, account, now));
            projection.Rankings.Add(entry);
        }
    }

    internal static IEnumerable<GroupDupFighter> FightersStatic(EnterWorldResponse world, uint offset, ArenaCatalog portraits, HeroGrowth growth)
    {
        var heroes = world.Heroes.SelectMany(r => r.BaselineChunk.Heroes).ToDictionary(r => r.HeroInstanceId);
        var slots = MainSlots(world);
        for (var index = 0; index < slots.Count; index++)
        {
            if (slots[index] == 0) continue;
            var hero = heroes[slots[index]];
            var starter = hero.HeroInstanceId == 1;
            var app = growth.PartnerBattle.Appearance(hero.HeroDefinitionId, hero.BreakthroughLevel, hero.AscensionLevel, hero.GoldAdvanced);
            var portrait = portraits.HeroAppearance(hero);
            yield return new GroupDupFighter
            {
                SourceIndex = (uint)index + 1 + offset,
                DefinitionId = hero.HeroDefinitionId,
                IconId = portrait.Icon,
                Name = starter ? world.Profile.Baseline.Role.Name : portrait.Name,
                Quality = app.DisplayQuality,
                Starter = starter
            };
        }
        var weapon = BattleWeapon(world);
        if (weapon != 0)
            yield return new GroupDupFighter { SourceIndex = offset + 7, DefinitionId = weapon, IconId = weapon, HiddenWeapon = true };
    }
}

public sealed partial class DragonLegendService
{
    private ZoneRegistry? _zoneRegistry;
    private uint _zoneId = 1u;

    internal void BindZoneRegistry(ZoneRegistry registry, uint zoneId)
    {
        _zoneRegistry = registry;
        _zoneId = zoneId;
    }

    internal bool IsLocallyOnline(ulong id)
    {
        lock (mutations) return online.ContainsKey(id);
    }

    internal CrossDragonLegendService? TryCrossService() =>
        _zoneRegistry is { } reg && reg.CrossDragonLegend.IsActivated ? reg.CrossDragonLegend : null;

    internal static DragonLegendExpectation ValidateRequestStatic(ExecuteDragonLegendRequest request) => ValidateRequest(request);
    internal static EnterWorldResponse EligibleRoleStatic(SaveData data, ulong id) => EligibleRole(data, id);
    internal static bool CanInviteStatic(SaveData data, ulong from, ulong to) => CanInvite(data, from, to);
    internal static bool IsBlockedStatic(IReadOnlyList<FriendEnergyBlock>? blocks, ulong first, ulong second) => IsBlocked(blocks, first, second);
    internal static DateOnly BusinessDayStatic(DateTimeOffset now) => BusinessDay(now);
    internal static ulong ActiveGuildIdLiveStatic(SaveData data, ulong accountId, long at) => ActiveGuildIdLive(data, accountId, at);
    internal static AccountRecord BattleAccountStatic(AccountRecord source) => BattleAccount(source);
    internal static (HashSet<ulong> MvpAccountIds, string[] MvpNames) ComputeMatchMvpsStatic(
        DragonLegendBattleRole[] first, DragonLegendBattleRole[] second, DragonLegendFight fight) =>
        ComputeMatchMvps(first, second, fight);

    internal static DragonTeamChatExpectation ValidateTeamChatSendStatic(SendChatMessageRequest request)
    {
        if (request.Channel != ChatChannel.Team)
            throw new CommandRejectedException((ResultCode)205, "Cross team chat expects ChatChannel.Team.");
        var team = DragonTeamChatProtocol.Read(request);
        var known = DragonTeamChatProtocol.Bind(new SendChatMessageRequest
        {
            MessageId = request.MessageId,
            Channel = ChatChannel.Team,
            Text = request.Text
        }, team);
        if (request.MessageId.Length != 16 || request.TargetPlayerId != 0 || request.TargetName.Length != 0 || !request.Equals(known))
            throw new CommandRejectedException(ResultCode.BadPayload, "Team chat requires a canonical 16-byte message_id and team context.");
        ChatService.ValidateText(request.Text);
        return team;
    }

    internal static DragonTeamChatExpectation ValidateTeamChatHistoryStatic(GetChatHistoryRequest request)
    {
        if (request.Channel != ChatChannel.Team)
            throw new CommandRejectedException((ResultCode)205, "Cross team chat history expects ChatChannel.Team.");
        var team = DragonTeamChatProtocol.Read(request);
        var known = DragonTeamChatProtocol.Bind(new GetChatHistoryRequest
        {
            Channel = ChatChannel.Team,
            AfterSequence = request.AfterSequence,
            Limit = request.Limit
        }, team);
        if (request.Limit is < 1 or > 50 || request.PrivatePeerPlayerId != 0 || !request.Equals(known))
            throw new CommandRejectedException(ResultCode.BadPayload, "Team chat history requires limit 1-50 and canonical team context.");
        return team;
    }
}

public sealed partial class FieldFightService
{
    private ZoneRegistry? _zoneRegistry;
    private uint _zoneId = 1u;

    internal void BindZoneRegistry(ZoneRegistry registry, uint zoneId)
    {
        _zoneRegistry = registry;
        _zoneId = zoneId;
    }

    internal CrossFieldFightService? TryCrossService() =>
        _zoneRegistry is { } reg && reg.CrossFieldFight.IsActivated ? reg.CrossFieldFight : null;
}
