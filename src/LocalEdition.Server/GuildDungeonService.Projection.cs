using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonService
{
    public GuildFeatureJsonResponse View(SaveData data,ulong id,GuildExpectation expected,GuildFeatureViewRequest request)
    {
        if(request.Kind is not (GuildFeatureViewKind.Dungeon or GuildFeatureViewKind.DungeonCheckpoint) ||
            request.Kind==GuildFeatureViewKind.Dungeon && request.TargetId!=0 ||
            request.Kind==GuildFeatureViewKind.DungeonCheckpoint && request.TargetId is <1 or >90 || GuildProtocol.Read(request)!=expected ||
            !request.Equals(GuildProtocol.Bind(new GuildFeatureViewRequest { Kind=request.Kind,TargetId=request.TargetId },expected)))
            throw Reject(DLHH.Protocol.Boot.V1.ResultCode.BadPayload,"Guild dungeon233 requires a canonical source view and captured membership.");
        var account=WorldService.RequireAccount(data,id);var now=clock.GetUtcNow();
        var world=WorldService.ReadSavedWorld(account);
        var guildProgress=Gate(data,account,world,expected,now.ToUnixTimeMilliseconds());
        var state=Require(data);var dayKey=Day(now);var guild=state.Guilds.GetValueOrDefault(expected.GuildId);
        var highest=guild?.HighestChapter ?? 1;var day=guild?.Days.GetValueOrDefault(dayKey);
        var level=guildProgress.Rule.Level;
        var styles=GuildDungeonResetService.ViewStyles(data,expected.GuildId,dayKey);
        var start=day?.StartingChapter??(GuildDungeonResetService.Applies(data,state.NextSequence)
            ? GuildDungeonResetService.Target(GuildDungeonResetService.EligibleHighest(catalog.Value,highest,level),styles.Effective)
            : highest);
        var active=day?.ActiveChapter ?? start;
        var finished=GuildDungeonChapterRewardService.CompletedChapters(data,expected.GuildId,state.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence).DefaultIfEmpty(0u).Max();
        var player=state.Accounts.GetValueOrDefault(id)?.GetValueOrDefault(dayKey);var purchased=player?.Purchased ?? 0;var attempts=player?.Attempts ?? 0;
        var vip=world.Profile.Baseline.VipLevel;var limit=catalog.Value.MaximumPurchases(vip);var remainingPurchases=purchased<limit?limit-purchased:0u;
        var local=now.ToOffset(TimeSpan.FromHours(8));var reset=new DateTimeOffset(local.Year,local.Month,local.Day,0,0,0,local.Offset).AddDays(1);
        var next=local.Hour<10 ? reset.AddDays(-1).AddHours(10) : local.Hour<20 ? reset.AddDays(-1).AddHours(12+(local.Hour-10)/2*2) : reset.AddHours(10);
        var rows=catalog.Value.Chapters.Values.OrderBy(rule=>rule.Id).Select(rule=>Checkpoint(data,id,expected.GuildId,dayKey,day,rule)).ToArray();
        object progress=data.GuildDungeonReset is null ? new { unlocked_order=highest,active_order=active,finished_order=finished,next_target_style=0u,daily_key=dayKey } : new
        {
            unlocked_order=highest,active_order=active,finished_order=finished,next_target_style=styles.Selected,daily_key=dayKey,
            reset_rule_version=GuildDungeonResetService.Version,reset_highest_order=GuildDungeonResetService.EligibleHighest(catalog.Value,highest,level),
            next_reset_order=GuildDungeonResetService.Target(GuildDungeonResetService.EligibleHighest(catalog.Value,highest,level),styles.Selected),
            day_start_order=start,day_start_frozen=day is not null
        };
        object body=request.Kind==GuildFeatureViewKind.DungeonCheckpoint ? rows.Single(row=>row.Id==request.TargetId).Value : new
        {
            guild_id=expected.GuildId.ToString(CultureInfo.InvariantCulture),
            progress,
            checkpoints=rows.Select(row=>row.Value).ToArray(),membership=ViewMembership(data,id,expected,world,guildProgress,player),member_statistics=MemberStatistics(data,expected.GuildId,dayKey,now),
            attempts_used=attempts,remaining_attempts=checked(BaseAttempts(now)+purchased-attempts),purchased_attempts=purchased,
            purchase_limit=limit,remaining_purchases=remainingPurchases,
            purchase_costs=Enumerable.Range(checked((int)purchased),checked((int)remainingPurchases)).Select(index=>catalog.Value.PurchasePrice((uint)index)).ToArray(),
            daily_key=dayKey,activated=true,attack_open=local.Hour is >=10 and <22,collect_open=data.GuildDungeonTreasure is not null && local.Hour>=10,
            next_attempt_at=next.ToUnixTimeSeconds(),reset_at=reset.ToUnixTimeSeconds()
        };
        return GuildProtocol.Bind(new GuildFeatureJsonResponse { JsonPayload=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(body)) },expected);
    }

    private static object[] MemberStatistics(SaveData data,ulong guildId,string dayKey,DateTimeOffset now)
    {
        var attacks=data.Operations.Values.Where(IsReceipt).Select(operation=>operation.GuildDungeonReceipt!)
            .Where(receipt=>receipt.Command==235 && receipt.Expected.GuildId==guildId && receipt.BusinessDay==dayKey).ToLookup(receipt=>receipt.AccountId);
        return data.Guilds!.Guilds[guildId].Members.OrderBy(member=>member.Value.JoinedAtMs).ThenBy(member=>member.Key).Select(member=>
        {
            var identity=GuildService.CurrentMembership(data,member.Key);
            var receipts=attacks[member.Key].Where(receipt=>receipt.Expected.MembershipGeneration==identity.Generation).ToArray();
            var account=WorldService.RequireAccount(data,member.Key);
            var profile=WorldService.ReadSavedWorld(account).Profile.Baseline;var role=profile.Role;
            var damage=receipts.Aggregate(0UL,(sum,receipt)=>checked(sum+(
                receipt.BeforeHp.Aggregate(0UL,(total,hp)=>checked(total+hp))-receipt.AfterHp.Aggregate(0UL,(total,hp)=>checked(total+hp)))));
            return new { player_id=member.Key.ToString(CultureInfo.InvariantCulture),player_name=role.Name,player_level=checked((int)role.Level),
                avatar_id=checked((int)role.AvatarId),avatar_frame_id=0,vip_level=checked((int)profile.VipLevel),joined_at=member.Value.JoinedAtMs/1000,
                dungeon_attempts=receipts.Length,dungeon_damage=checked((long)damage),
                title_id=checked((int)TitleService.RankingTitleId(data,account,now)) };
        }).OrderByDescending(member=>member.dungeon_damage).Cast<object>().ToArray();
    }

    internal (uint Id,object Value) Checkpoint(SaveData data,ulong id,ulong guildId,string dayKey,GuildDungeonDay? day,GuildDungeonChapterRule rule,IReadOnlySet<uint>? completed=null)
    {
        var groups=Enumerable.Range(1,4).Select(index=>
        {
            var group=(uint)index;var maximum=catalog.Value.MaximumHp(rule.Id,group).Aggregate(0uL,(sum,hp)=>checked(sum+hp));
            var encounter=day?.Encounters.GetValueOrDefault(EncounterKey(rule.Id,group));
            var best=data.Operations.Values.Select(operation=>operation.GuildDungeonReceipt).Where(receipt=>receipt is not null && receipt.Command==235 && receipt.Expected.GuildId==guildId && receipt.BusinessDay==dayKey && receipt.Chapter==rule.Id && receipt.Group==group).Select(receipt=>receipt!.Damage).DefaultIfEmpty(0uL).Max();
            return new { group,formation_id=catalog.Value.FormationId(rule.Id,group),enemy_power=catalog.Value.EnemyPower(rule.Id,group),
                maximum_hp=maximum,remaining_hp=encounter?.Hp.Aggregate(0uL,(sum,hp)=>checked(sum+hp)) ?? maximum,best_damage=best,
                defeated=encounter?.KilledAtSequence>0,last_attacker=encounter is { LastAttacker: not 0 } ? WorldService.ReadSavedWorld(WorldService.RequireAccount(data,encounter.LastAttacker)).Profile.Baseline.Role.Name : string.Empty };
        }).ToArray();
        return (rule.Id,new
        {
            checkpoint_id=rule.Id,name=rule.Name,city_icon=catalog.Value.CityIcon(rule.Id),order=rule.Id,minimum_level=rule.MinimumGuildLevel,
            daily_attempts=3,stamina_cost=0,enemy_power=groups.Aggregate(0uL,(sum,row)=>checked(sum+row.enemy_power)),enemy_max_hp=groups.Aggregate(0uL,(sum,row)=>checked(sum+row.maximum_hp)),
            group_rules=groups.Select(row=>new { row.group,row.formation_id,row.enemy_power,enemy_max_hp=row.maximum_hp }).ToArray(),group_progress=groups,
            battle_background=rule.BattleBackground,completion_rewards=data.GuildDungeonChapterRewards is null ? Array.Empty<object>() : catalog.Value.CompletionRewards(rule.Id).Select(row=>(object)new { reward_type=row.RewardType,definition_id=row.DefinitionId,quantity=row.Quantity }).ToArray(),egg_reward_pools=data.GuildDungeonTreasure is null ? Array.Empty<object>() : GuildDungeonTreasureService.Pools(catalog.Value,rule.Id),
            member_contribution=rule.LastHitContribution,attack_contribution_min=rule.ContributionMin,attack_contribution_max=rule.ContributionMax,guild_experience=rule.Experience,
            win_count=(completed?.Contains(rule.Id) ?? (day is not null && Cleared(day,rule.Id))) ? 1 : 0,best_damage=groups.Max(row=>row.best_damage),reward_claimed=GuildDungeonChapterRewardService.Claimed(data,id,rule.Id),egg_openings=GuildDungeonTreasureService.Openings(data,guildId,dayKey,rule.Id),egg_treasure_enabled=data.GuildDungeonTreasure is not null,egg_claimed_groups=Enumerable.Range(1,4).Select(group=>(uint)group).Where(group=>GuildDungeonTreasureService.Claimed(data,id,dayKey,rule.Id,group)).ToArray()
        });
    }

    private JsonObject ViewMembership(SaveData data,ulong id,GuildExpectation expected,EnterWorldResponse world,
        (GuildLevelRule Rule,ulong Experience) progress,GuildDungeonAccountDay? day)
    {
        var guilds=new GuildService(store,clock,catalogRoot);
        using var document=JsonDocument.Parse(guilds.EconomyFeatureViewCore(data,id,expected,world,guilds.Entry(data,id,progress)).JsonPayload.Memory);
        return Membership(document.RootElement,day);
    }

    private static JsonObject Membership(JsonElement economy,GuildDungeonAccountDay? day)
    {
        var membership=JsonNode.Parse(economy.GetProperty("membership").GetRawText())!.AsObject();
        membership["dungeon_attempts"]=day?.Attempts ?? 0;membership["dungeon_purchase_count"]=day?.Purchased ?? 0;membership["dungeon_damage"]=day?.Damage ?? 0;
        return membership;
    }

    private ByteString Mutation(SaveData data,ulong id,GuildExpectation expected,bool replayed,
        EnterWorldResponse world,GuildEntrySnapshot entry,GuildDungeonReceipt? battleReceipt=null)
    {
        using var document=JsonDocument.Parse(new GuildService(store,clock,catalogRoot).EconomyFeatureViewCore(data,id,expected,world,entry).JsonPayload.Memory);
        var state=Require(data);var player=state.Accounts.GetValueOrDefault(id)?.GetValueOrDefault(Day(clock.GetUtcNow()));
        return ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new { version=state.NextSequence-1,idempotency_replayed=replayed,
            guild=document.RootElement.GetProperty("guild").Clone(),membership=Membership(document.RootElement,player),rewards=Array.Empty<object>(),
            battle=battleReceipt is null ? null : new
            {
                session_id=battleReceipt.Sequence.ToString(CultureInfo.InvariantCulture),protocol="dlhh.battle.v1",settled_at_start=true,battle_type=10,
                guild_id=battleReceipt.Expected.GuildId.ToString(CultureInfo.InvariantCulture),player_id=battleReceipt.AccountId.ToString(CultureInfo.InvariantCulture),
                target_id=battleReceipt.Chapter,battle_background=catalog.Value.Chapter(battleReceipt.Chapter).BattleBackground,
                damage=battleReceipt.Damage,member_contribution=checked(battleReceipt.Contribution+battleReceipt.KillContribution),kill_contribution=battleReceipt.KillContribution,
                guild_experience=battleReceipt.Experience,is_last_attack=battleReceipt.AfterHp.All(hp=>hp==0),won=battleReceipt.AfterHp.All(hp=>hp==0),started_at=battleReceipt.AtMs/1000
            } }));
    }
}
