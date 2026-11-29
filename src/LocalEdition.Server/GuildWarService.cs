using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildWarService(LocalStore store,TimeProvider clock,string catalogRoot,DungeonService? dungeon=null,Func<int,int>? draw=null)
{
    public const string Version="GW-local-v1";
    private readonly GuildWarCatalog catalog=new(catalogRoot);
    private readonly AcquisitionRewards rewards=new(catalogRoot);
    public static bool IsReceipt(OperationRecord op)=>op.GuildWarReceipt is not null || op.ReceiptFormat==Version;
    private static IEnumerable<GuildWarReceipt> Receipts(SaveData data)=>data.Operations.Values.Where(IsReceipt).Select(x=>x.GuildWarReceipt!);
    public static ulong Earned(SaveData data,ulong account,GuildExpectation expected,string? day=null)=>Receipts(data).Where(x=>x.AccountId==account&&x.Expected==expected&&(day is null||x.BusinessDay==day)).Aggregate(0UL,(sum,x)=>checked(sum+(x.Battle?.Contribution??0)));
    public static IEnumerable<GuildWarExperienceIncome> IncomeAt(SaveData data,ulong guild,ulong warNextSequence)=>Receipts(data).Where(x=>x.Expected.GuildId==guild&&x.Sequence<warNextSequence&&x.Battle is {Experience:>0}).Select(x=>new GuildWarExperienceIncome(x.Sequence,x.EconomyNextSequence,x.ResearchNextSequence,x.DungeonNextSequence,x.Battle!.Experience));
    private static string Hash<T>(T value)=>FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(value));
    private static byte[] Bytes(GuildWarWorldState state){var copy=JsonSerializer.Deserialize<GuildWarWorldState>(JsonSerializer.SerializeToUtf8Bytes(state))!;copy.SystemReceipts=[];return JsonSerializer.SerializeToUtf8Bytes(copy);}
    private static GuildWarWorldState Parse(byte[] value)=>JsonSerializer.Deserialize<GuildWarWorldState>(value)??throw new InvalidDataException("War state snapshot is null.");
    private static string Key(ulong id,ushort cmd,ByteString op)=>$"{id}/{cmd}/{Convert.ToHexString(op.Span)}";
    private static CommandRejectedException Reject(ResultCode code,string text)=>new(code,text);
    private static GuildWarWorldState Require(SaveData data)=>data.GuildWar??throw Reject(ResultCode.ActivityUnavailable,"Guild War requires explicit backed-up activation.");
    public static GuildWarWorldState NewState(long at,string sha,int floor)=>new(){Version=Version,SourceSha256=GuildWarCatalog.SourceSha256,PolicySha256=GuildWarCatalog.PolicySha256,ActivatedAtMs=at,ObservedAtMs=at,ActivationBeforeSha256=sha,ActivationSignature="",ActivationReceiptFloor=floor};
    private static string Sign(SaveData data,byte[] bytes)=>Convert.ToHexString(HMACSHA256.HashData((data.FormationReceiptAuthority??throw new InvalidDataException("War requires independently loaded signing authority.")).SigningKey,bytes));
    private static string Activation(SaveData data,GuildWarWorldState s)=>Sign(data,JsonSerializer.SerializeToUtf8Bytes(new{s.Version,s.SourceSha256,s.PolicySha256,s.ActivatedAtMs,s.ActivationBeforeSha256,s.ActivationReceiptFloor}));
    internal static void SealActivation(SaveData data)=>Require(data).ActivationSignature=Activation(data,Require(data));
    public static void RequireUnlocked(SaveData data,ulong guild,long at)
    {if(data.GuildWar is {} state&&state.Events.Values.Any(x=>x.Signups.ContainsKey(guild)&&x.SettlesAtMs>at))throw Reject((ResultCode)44,"This registered guild is locked against leave, kick and disband until its War settlement.");}
    private static GuildWarAccountDay PlayerDay(GuildWarWorldState s,ulong id,string day)
    {if(!s.Accounts.TryGetValue(id,out var days)){days=[];s.Accounts.Add(id,days);}if(!days.TryGetValue(day,out var p)){p=new();days.Add(day,p);}return p;}
    private static void Gate(SaveData data,AccountRecord account,EnterWorldResponse world,GuildExpectation expected,long at)
    {
        var s=Require(data);GuildProtocol.Require(data,account.AccountId,expected);
        if(account.GuildWarRuleVersion!=Version||data.Guilds is null||data.GuildEconomy is null||data.GuildResearch is null||data.GuildDungeon is null)throw new InvalidDataException("War role/source domains are not activated.");
        DurableClockBehindException.ThrowIfBehind("GuildWar",at,s.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("GuildWar organization",at,data.Guilds.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("GuildWar economy",at,data.GuildEconomy.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("GuildWar research",at,data.GuildResearch.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("GuildWar dungeon",at,data.GuildDungeon.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("GuildWar saved world",at,checked((long)world.Ready.ServerTimeMs));
        if(account.ObservedWorldInteractionAtMs is {} roleObserved)
            DurableClockBehindException.ThrowIfBehind("GuildWar role",at,checked((long)roleObserved));
        if(expected.GuildId==0||!data.Guilds.Guilds.TryGetValue(expected.GuildId,out var g)||g.DisbandedAtMs is not null||!g.Members.ContainsKey(account.AccountId))throw Reject((ResultCode)34,"War requires current real guild membership.");
        if(world.Profile.Baseline.Role.Level<60)throw Reject((ResultCode)29,"War requires actual role level60.");
    }
    private static GuildExpectation Request(GuildWarTargetRequest q,ushort cmd)
    {
        if(q.Context is null||q.Context.OpId.Length!=16||cmd is <171 or >177)throw Reject(ResultCode.BadPayload,"War171–177 requires canonical context and16-byte op_id.");
        var e=GuildProtocol.Read(q.Context);var canonical=new GuildWarTargetRequest{Context=GuildProtocol.Bind(new GuildCommandContext{OpId=q.Context.OpId},e),EventId=q.EventId};
        switch(cmd)
        {
            case 171: break;
            case 172:if(q.Quantity is <1 or >32)throw Reject(ResultCode.BadPayload,"War purchase quantity must be1..32.");canonical.Quantity=q.Quantity;break;
            case 173:if(q.CityId!=1||q.TowerId is <1 or >4||q.TargetGuildId!=e.GuildId||q.PlayerIds.Count>4||q.PlayerIds.Any(x=>x==0)||q.PlayerIds.Distinct().Count()!=q.PlayerIds.Count)throw Reject(ResultCode.BadPayload,"Defense requires own city1,source tower and0–4 distinct real players.");canonical.CityId=1;canonical.TowerId=q.TowerId;canonical.TargetGuildId=q.TargetGuildId;canonical.PlayerIds.Add(q.PlayerIds);break;
            case 174:ChatService.ValidateText(q.Message);canonical.Message=q.Message;break;
            case 175:if(q.CommentId==0)throw Reject(ResultCode.BadPayload,"Pin requires a real comment ID.");canonical.CommentId=q.CommentId;canonical.Top=q.Top;break;
            case 176:if(q.CityId!=1||q.TowerId is <1 or >4||q.TargetGuildId==0||q.TargetGuildId==e.GuildId||q.Quantity!=1)throw Reject(ResultCode.BadPayload,"Attack requires enemy city1,source tower and quantity1.");canonical.CityId=1;canonical.TowerId=q.TowerId;canonical.TargetGuildId=q.TargetGuildId;canonical.Quantity=1;break;
            case 177:if(q.RewardId is <1 or >4||q.Quantity!=1)throw Reject(ResultCode.BadPayload,"Attack reward requires source ID1–4 and quantity1.");canonical.RewardId=q.RewardId;canonical.Quantity=1;break;
        }
        if(!q.Equals(canonical))throw Reject(ResultCode.BadPayload,"War request has unknown or irrelevant fields.");return e;
    }
    private GuildWarMemberSnapshot Capture(SaveData data,ulong id,DateTimeOffset now,bool combat,string operationKey,
        Func<ulong,IReadOnlyList<string>> equipmentKeys,SoulCoreBattleRoleInputs.BeforeCurrentAction? sourceInputs)
    {
        var a=WorldService.RequireAccount(data,id);var w=WorldService.ReadSavedWorld(a);var m=GuildService.CurrentMembership(data,id);var role=w.Profile.Baseline.Role;
        var actors=combat?DungeonBattleSimulation.CaptureActors((dungeon??throw new InvalidOperationException("War snapshot requires the actual battle engine.")).PrepareCurrentBattlePlayersWithEquipmentKeys(data,a,w,now,equipmentKeys(id),dressPvp:true)):[];
        byte[]? baseAccount=null;SoulCoreBattleRoleInputs? inputs=null;
        if(combat&&sourceInputs is not null)
        {
            var frozen=JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(a))!;frozen.World=w.ToByteArray();
            baseAccount=JsonSerializer.SerializeToUtf8Bytes(frozen);inputs=sourceInputs.Capture(a);
        }
        return new(id,m.GuildId,m.Generation,m.JoinedAtMs,data.Guilds!.Guilds[m.GuildId].Members[id].Role,role.Name,role.Level,role.AvatarId,w.Profile.Baseline.VipLevel,w.Formation.Baseline.CombatPower,actors,
            baseAccount,inputs,baseAccount is null?null:operationKey);
    }
    public static void RequireNightMarketBuffDefenseBases(SaveData data,DateTimeOffset now)
    {
        if(data.GuildWar is not {} state)return;
        var members=state.Events.Values.Where(row=>row.SettlesAtMs>now.ToUnixTimeMilliseconds())
            .SelectMany(row=>row.Signups.Values.SelectMany(signup=>signup.Eligible.Concat(signup.Deployments.Values.SelectMany(value=>value)))
                .Concat(row.Days.Values.SelectMany(day=>day.Values).SelectMany(guild=>guild.Towers.Values).SelectMany(tower=>tower.Defenders)));
        if(members.Any(member=>member.Actors.Count!=0&&(member.BaseAccount is null||member.BaseInputs is null||member.BaseOperationKey is null)))
            throw new InvalidDataException("Buff activation requires complete original base inputs for every still-open War defense; a legacy frozen actor cannot be replaced with its current formation.");
    }
    public GuildWarMutationResponse Mutate(ulong id,ushort cmd,GuildWarTargetRequest q)=>(GuildWarMutationResponse)Execute(id,cmd,q);
    public BattleResult Start(ulong id,GuildWarTargetRequest q)=>(BattleResult)Execute(id,176,q);
    private IMessage Execute(ulong id,ushort cmd,GuildWarTargetRequest q)
    {
        var expected=Request(q,cmd);var raw=q.ToByteArray();var hash=FormationReceiptPolicy.Hash(raw);var key=Key(id,cmd,q.Context.OpId);
        new GuildService(store,clock,catalogRoot).SettleNow();
        return store.CommitWithBattleEquipmentOwners<IMessage>((data,equipmentKeys)=>
        {
            var s=Require(data);var a=WorldService.RequireAccount(data,id);var w=WorldService.ReadSavedWorld(a);var now=clock.GetUtcNow();var at=now.ToUnixTimeMilliseconds();Gate(data,a,w,expected,at);
            foreach(var other in Enumerable.Range(171,7).Where(x=>x!=cmd))if(data.Operations.ContainsKey(Key(id,(ushort)other,q.Context.OpId)))throw Reject(ResultCode.RequestConflict,"War op_id already belongs to another War command.");
            if(data.Operations.TryGetValue(key,out var old))
            {
                ValidateCommitted(data,key,old);if(old.RequestSha256!=hash||old.GuildWarReceipt!.Expected!=expected)throw Reject(ResultCode.RequestConflict,"War op_id has different exact parameters.");
                ResourceGrantCommit Reconcile(ResourceGrantCommit grant){rewards.Reconcile(grant,w);return GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,w.Formation.Baseline.CombatPower);}
                if(cmd==176){var b=BattleResult.Parser.ParseFrom(old.Response);var c=GuildWarBattleCommit.Parser.ParseFrom(b.StateOps);c.Replayed=true;c.State=Project(data,id,expected,now,q.EventId);c.Grant=Reconcile(c.Grant);b.StateOps=c.ToByteString();return b;}
                var r=GuildWarMutationResponse.Parser.ParseFrom(old.Response);r.Replayed=true;r.State=Project(data,id,expected,now,q.EventId);r.Grant=Reconcile(r.Grant);return r;
            }
            if(q.EventId!=GuildWarCatalog.Event(now))throw Reject(ResultCode.ActivityUnavailable,"Only the current War event accepts new mutations.");
            Observe(data,now);a=WorldService.RequireAccount(data,id);w=WorldService.ReadSavedWorld(a);s=Require(data);var before=Bytes(s);var seq=s.NextSequence;var p=GuildWarCatalog.Period(now);var guild=data.Guilds!.Guilds[expected.GuildId];var phase=p.Phase;
            if(phase=="settled")throw Reject(ResultCode.ActivityUnavailable,"This War event is settled and accepts no new mutations.");
            if(!s.Events.TryGetValue(q.EventId,out var ev)){if(cmd!=171)throw Reject(ResultCode.ActivityUnavailable,"This War has no actual signup.");ev=new(){EventId=q.EventId,SettlesAtMs=p.SettlesAt.ToUnixTimeMilliseconds()};s.Events.Add(q.EventId,ev);}
            void Manager(){if(guild.Members[id].Role is not ((uint)GuildRole.Leader) and not ((uint)GuildRole.Deputy))throw Reject((ResultCode)40,"War management requires current leader or deputy.");}
            GuildWarMemberSnapshot[]? roster=null;GuildWarMemberSnapshot[]? deployment=null;GuildWarBattleFact? battle=null;
            var input=new GuildDungeonChapterGrantInput(w.ToByteArray(),a.PartnerState!,a.NextHeroInstanceId,a.NextEquipmentInstanceId,a.HeartMethods,a.SoulCore,a.Titles);
            IReadOnlyList<ResourceRewardSummary> grants=[];
            if(cmd==171)
            {
                Manager();if(phase!="registration"||ev.Signups.ContainsKey(expected.GuildId))throw Reject(ResultCode.ActivityUnavailable,"Signup requires its registration window and an unsigned real guild.");
                if(GuildService.EconomyLevel(data,expected.GuildId).Level<4)throw Reject((ResultCode)29,"War signup requires actual guild level4.");
                var sourceInputs=data.FormationReceiptAudit?.NightMarketBuffs is not null?new SoulCoreBattleRoleInputs.BeforeCurrentAction(data):null;
                roster=guild.Members.Keys.Order().Select(member=>Capture(data,member,now,WorldService.ReadSavedWorld(WorldService.RequireAccount(data,member)).Profile.Baseline.Role.Level>=60,key,equipmentKeys,sourceInputs)).ToArray();
                if(roster.Count(x=>x.Level>=60)<16)throw Reject((ResultCode)29,"War signup requires16 real level60 members.");
            }
            else if(!ev.Signups.TryGetValue(expected.GuildId,out var signup))throw Reject(ResultCode.ActivityUnavailable,"This guild did not register for this War.");
            else if(cmd==173)
            {
                Manager();if(phase is not ("registration" or "reset"))throw Reject(ResultCode.ActivityUnavailable,"Defense changes require registration or preparation.");
                if(q.PlayerIds.Any(member=>!signup.Eligible.Any(x=>x.AccountId==member))||signup.Deployments.Where(x=>x.Key!=q.TowerId).SelectMany(x=>x.Value).Any(x=>q.PlayerIds.Contains(x.AccountId)))throw Reject(ResultCode.BadPayload,"Defense members must be unique frozen eligible members.");
                var sourceInputs=data.FormationReceiptAudit?.NightMarketBuffs is not null?new SoulCoreBattleRoleInputs.BeforeCurrentAction(data):null;
                deployment=q.PlayerIds.Select(member=>Capture(data,member,now,true,key,equipmentKeys,sourceInputs)).ToArray();
            }
            else if(cmd==174){}
            else if(cmd==175){Manager();if(!ev.Comments.Any(x=>x.Id==q.CommentId&&x.GuildId==expected.GuildId))throw Reject(ResultCode.BadPayload,"Pinned comment does not belong to this guild/event.");}
            else
            {
                if(phase!="active"||!ev.Days.TryGetValue(GuildDungeonService.Day(now),out var days)||!days.TryGetValue(expected.GuildId,out var gd)||!gd.EligibleIds.Contains(id))throw Reject(ResultCode.ActivityUnavailable,"War action requires today's matched frozen eligible member and active window.");
                var player=PlayerDay(s,id,GuildDungeonService.Day(now));
                if(cmd==172)
                {var vip=w.Profile.Baseline.VipLevel;var limit=catalog.MaximumPurchases(vip);if(q.Quantity>(player.Purchased<limit?limit-player.Purchased:0u))throw Reject(ResultCode.ItemNotEnough,"War VIP purchase limit exhausted.");var cost=Enumerable.Range((int)player.Purchased,(int)q.Quantity).Aggregate(0UL,(sum,index)=>checked(sum+catalog.PurchasePrice((uint)index)));var wallet=w.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3);if(wallet.Balance<cost)throw Reject((ResultCode)32,"War purchase requires actual source diamond prices.");wallet.Balance-=cost;}
                else if(cmd==176)
                {
                    if(player.Used>=5+player.Purchased)throw Reject(ResultCode.ItemNotEnough,"War daily attempts exhausted.");
                    var group=ev.Groups.SingleOrDefault(x=>x.Contains(expected.GuildId));if(group is null||!group.Contains(q.TargetGuildId)||!days.TryGetValue(q.TargetGuildId,out var target))throw Reject(ResultCode.BadPayload,"Attack target is outside the real matched group.");
                    var tower=target.Towers[q.TowerId];if(tower.Hp==0||q.TowerId==4&&!target.Towers.Where(x=>x.Key<=3).Any(x=>x.Value.Hp==0))throw Reject(ResultCode.ActivityUnavailable,"Tower is destroyed or inner tower requires an actual outer breach.");
                    var defender=tower.Defenders.FirstOrDefault(x=>tower.Losses[x.AccountId]<5)??throw Reject(ResultCode.ActivityUnavailable,"Tower has no real defender with remaining defense opportunities.");
                    battle=Run(data,a,w,now,seq,q,defender,tower.Hp,equipmentKeys(id));grants=[new(){RewardType=57,Quantity=battle.Contribution}];
                }
                else
                {var rule=catalog.AttackRewards.Single(x=>x.Id==q.RewardId);if(s.Claims.Contains($"{id}/{GuildDungeonService.Day(now)}/{q.RewardId}")||Destructions(data,expected.GuildId,GuildDungeonService.Day(now),rule.TowerId)<rule.RequiredDestructions)throw Reject(ResultCode.ActivityUnavailable,"Daily tower reward is already claimed or lacks a real positive-to-zero attack.");grants=rule.Rewards;}
            }
            Apply(s,id,cmd,q,expected,now,seq,roster,deployment,battle,a,w);
            if(cmd==171)s.Events[q.EventId].Signups[expected.GuildId]=s.Events[q.EventId].Signups[expected.GuildId] with{Name=guild.Name,Icon=guild.EmblemId,Level=GuildService.EconomyLevel(data,expected.GuildId).Level};
            var grant=rewards.Grant(a,w,now,grants);a.ObservedWorldInteractionAtMs=(ulong)at;a.World=w.ToByteArray();
            var receipt=new GuildWarReceipt(Version,GuildWarCatalog.SourceSha256,GuildWarCatalog.PolicySha256,id,cmd,seq,at,expected,data.Guilds.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence,data.GuildDungeon!.NextSequence,q.EventId,GuildDungeonService.Day(now),raw,[],before,Bytes(s),input,FormationReceiptPolicy.Hash(a.World),FormationReceiptPolicy.Hash(a.PartnerState!),a.NextHeroInstanceId,a.NextEquipmentInstanceId,roster,deployment,battle);
            var op=new OperationRecord{ReceiptFormat=Version,GuildWarReceipt=receipt,RequestSha256=hash,CommittedAtMs=at,Response=[]};data.Operations.Add(key,op);
            grant=GuildResearchPublication.Stamp(grant,new GuildService(store,clock,catalogRoot).Entry(data,id),id,w.Formation.Baseline.CombatPower);
            var projected=Project(data,id,expected,now,q.EventId);var city=City(data,id,expected,q.EventId,cmd==176?q.TargetGuildId:expected.GuildId,now);
            IMessage response;
            if(cmd==176)
            {
                var commit=GuildWarProtocol.Battle(Bind(new GuildWarBattleCommit{State=projected,City=city,Grant=grant,Damage=battle!.Damage,Won=battle.Won,Score=battle.AttackerScore,MemberContribution=battle.Contribution,GuildExperience=battle.Experience},id,expected,q.EventId),battle);
                using var output=new MemoryStream();using(var zip=new GZipStream(output,CompressionLevel.Optimal,true))zip.Write(battle.Script);
                var script=BattleFrozenScript.Parser.ParseFrom(battle.Script);response=new BattleResult{BattleId=seq,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(output.ToArray()),FrozenScriptUncompressedSize=(uint)battle.Script.Length,FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(battle.Script)),StateOps=commit.ToByteString(),Settlement=new(){Completion=script.Completion,Rounds=script.Rounds,Damage=battle.Damage}};
            }
            else response=Bind(new GuildWarMutationResponse{State=projected,City=city,Grant=grant},id,expected,q.EventId);
            op.Response=response.ToByteArray();op.GuildWarReceipt=receipt with{Response=op.Response};
            if(cmd is 172 or 176)store.RegisterFinalReceipt(data,key,op);
            else FormationReceiptPolicy.AddCurrent(data,key,op);
            return response;
        });
    }
    private static void Apply(GuildWarWorldState s,ulong id,ushort cmd,GuildWarTargetRequest q,GuildExpectation e,DateTimeOffset now,ulong seq,GuildWarMemberSnapshot[]? roster,GuildWarMemberSnapshot[]? deployment,GuildWarBattleFact? battle,AccountRecord account,EnterWorldResponse world)
    {
        if(!s.Events.TryGetValue(q.EventId,out var ev)){ev=new(){EventId=q.EventId,SettlesAtMs=GuildWarCatalog.Period(now).SettlesAt.ToUnixTimeMilliseconds()};s.Events.Add(q.EventId,ev);}
        var day=GuildDungeonService.Day(now);
        switch(cmd)
        {
            case 171:ev.Signups.Add(e.GuildId,new(e.GuildId,"",0,4,seq,now.ToUnixTimeMilliseconds(),roster!,roster!.Where(x=>x.Level>=60).ToArray(),[]));break;
            case 172:PlayerDay(s,id,day).Purchased=checked(PlayerDay(s,id,day).Purchased+q.Quantity);break;
            case 173:ev.Signups[e.GuildId].Deployments[q.TowerId]=deployment!;break;
            case 174:ev.Comments.Add(new(seq,e.GuildId,id,world.Profile.Baseline.Role.Name,q.Message,now.ToUnixTimeMilliseconds()));break;
            case 175:if(q.Top)ev.TopComments[e.GuildId]=q.CommentId;else if(ev.TopComments.GetValueOrDefault(e.GuildId)==q.CommentId)ev.TopComments.Remove(e.GuildId);break;
            case 176:var tower=ev.Days[day][q.TargetGuildId].Towers[q.TowerId];tower.Hp=battle!.HpAfter;if(battle.Won)tower.Losses[battle.DefenderId]++;PlayerDay(s,id,day).Used++;break;
            case 177:s.Claims.Add($"{id}/{day}/{q.RewardId}");break;
        }
        s.NextSequence=checked(seq+1);s.ObservedAtMs=now.ToUnixTimeMilliseconds();
    }
}
