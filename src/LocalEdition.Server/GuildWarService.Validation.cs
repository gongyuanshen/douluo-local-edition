using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildWarService
{
    private static bool Hex(string s)=>s is {Length:64}&&s.All(char.IsAsciiHexDigit);
    private static bool Same<T>(T a,T b)=>JsonSerializer.SerializeToUtf8Bytes(a).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(b));
    public static void ValidateOperationSource(OperationRecord op,ushort cmd)
    {if((IsReceipt(op)||cmd is >=171 and <=177)&&(cmd is <171 or >177||op.ReceiptFormat!=Version||op.GuildWarReceipt?.Command!=cmd))throw new InvalidDataException("War171–177 requires complete protected source receipt.");}
    private static (GuildWarState State,GuildWarCityState City,ResourceGrantCommit Grant,bool Replayed) Response(GuildWarReceipt r)
    {
        if(r.Command!=176){var response=GuildWarMutationResponse.Parser.ParseFrom(r.Response);GuildWarProtocol.Require(response,r.AccountId,r.Expected,r.EventId);return(response.State,response.City,response.Grant,response.Replayed);}
        var result=BattleResult.Parser.ParseFrom(r.Response);var c=GuildWarBattleCommit.Parser.ParseFrom(result.StateOps);GuildWarProtocol.Require(c,r.AccountId,r.Expected,r.EventId);
        if(r.Battle is not {} b||c.Damage!=b.Damage||c.Won!=b.Won||c.Score!=b.AttackerScore||c.MemberContribution!=b.Contribution||c.GuildExperience!=b.Experience||result.BattleId!=r.Sequence)throw new InvalidDataException("War176 commit differs from actual frozen combat facts.");
        GuildWarProtocol.RequireBattle(c,b);
        return(c.State,c.City,c.Grant,c.Replayed);
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord op) =>
        ValidateWithAuthorization(data,key,op,null);
    private static void ValidateWithAuthorization(SaveData data,string key,OperationRecord op,GuildService.AuthorizationHistory? authorization)
    {
        var r=op.GuildWarReceipt??throw new InvalidDataException("War source receipt missing.");ValidateOperationSource(op,r.Command);
        if(r.Version!=Version||r.SourceSha256!=GuildWarCatalog.SourceSha256||r.PolicySha256!=GuildWarCatalog.PolicySha256||r.AccountId==0||r.Sequence==0||r.AtMs<=0||r.Request is null||r.Response is null||r.BeforeState is null||r.AfterState is null||r.BeforeGrant is null||r.Expected.GuildId==0||r.Expected.MembershipGeneration==0||op.RequestSha256!=FormationReceiptPolicy.Hash(r.Request)||op.CommittedAtMs!=r.AtMs||!op.Response.AsSpan().SequenceEqual(r.Response)||!Hex(r.AfterWorldSha256)||!Hex(r.AfterPartnersSha256)||data.Guilds is null||data.GuildEconomy is null||data.GuildResearch is null||data.GuildDungeon is null||r.GuildNextSequence==0||r.GuildNextSequence>data.Guilds.NextSequence||r.EconomyNextSequence==0||r.EconomyNextSequence>data.GuildEconomy.NextSequence||r.ResearchNextSequence==0||r.ResearchNextSequence>data.GuildResearch.NextSequence||r.DungeonNextSequence==0||r.DungeonNextSequence>data.GuildDungeon.NextSequence||(authorization?.At(r.AccountId,r.GuildNextSequence)??GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence)).Membership!=r.Expected)throw new InvalidDataException("War receipt source,clock,identity,organization/income prefixes or assets are invalid.");
        var q=GuildWarTargetRequest.Parser.ParseFrom(r.Request);try{if(Request(q,r.Command)!=r.Expected)throw new InvalidDataException("War captured membership differs.");}catch(CommandRejectedException error){throw new InvalidDataException("Committed War request is not canonical.",error);}
        var now=DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);var before=Parse(r.BeforeState);var after=Parse(r.AfterState);var world=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);var response=Response(r);
        if(key!=Key(r.AccountId,r.Command,q.Context.OpId)||q.EventId!=r.EventId||r.EventId!=GuildWarCatalog.Event(now)||r.BusinessDay!=GuildDungeonService.Day(now)||before.SystemReceipts.Count!=0||after.SystemReceipts.Count!=0||before.NextSequence!=r.Sequence||after.NextSequence!=r.Sequence+1||after.ObservedAtMs!=r.AtMs||world.Profile.Baseline.Role.PlayerId!=r.AccountId||world.Profile.Baseline.Role.Level<60||world.Ready.ServerTimeMs>(ulong)r.AtMs||response.State is null||response.City is null||response.Grant is null||response.Replayed)throw new InvalidDataException("War canonical event,state chain,source role or real response is invalid.");
        GuildWarProtocol.Require(response.State,r.AccountId,r.Expected,r.EventId);GuildWarProtocol.Require(response.City,r.AccountId,r.Expected,r.EventId);
        var publication=GuildResearchPublication.Read(response.Grant);if(publication is null||publication.OwnerId!=r.AccountId||publication.Expected!=r.Expected||publication.FormationPower!=world.Formation.Baseline.CombatPower)throw new InvalidDataException("War Grant lacks its actual research publication.");
        if(r.Command==171?r.SignupRoster is null||r.Deployment is not null||r.Battle is not null:r.Command==173?r.SignupRoster is not null||r.Deployment is null||r.Battle is not null:r.Command==176?r.SignupRoster is not null||r.Deployment is not null||r.Battle is null:r.SignupRoster is not null||r.Deployment is not null||r.Battle is not null)throw new InvalidDataException("War receipt fabricated or omitted command-specific frozen inputs.");
    }
    public static void ValidateSystemReceipts(SaveData data)
    {
        if(data.GuildWar is not {} s)return;
        foreach(var r in s.SystemReceipts)
        {
            if(r.Sequence==0||r.Sequence>=s.NextSequence||r.AtMs<s.ActivatedAtMs||r.AtMs>s.ObservedAtMs||!Hex(r.BeforeStateSha256)||!Hex(r.Signature)||r.AfterState is null||Parse(r.AfterState).SystemReceipts.Count!=0||Sign(data,JsonSerializer.SerializeToUtf8Bytes(r with{Signature=""}))!=r.Signature)throw new InvalidDataException("War system auto-dispatch/settlement receipt lost its independent signed source facts.");
        }
    }
    public static void ValidateState(SaveData data) => _=ValidateWithAuthorization(data);
    private static GuildService.AuthorizationHistory? ValidateWithAuthorization(SaveData data)
    {
        var records=data.Operations.Where(x=>IsReceipt(x.Value)).OrderBy(x=>x.Value.GuildWarReceipt?.Sequence).ToArray();
        if(data.GuildWar is not {} s){if(records.Length!=0||data.Accounts.Any(x=>x.GuildWarRuleVersion is not null))throw new InvalidDataException("War history/role marker lacks activated domain.");return null;}
        if(s.Version!=Version||s.SourceSha256!=GuildWarCatalog.SourceSha256||s.PolicySha256!=GuildWarCatalog.PolicySha256||s.ActivatedAtMs<=0||s.ObservedAtMs<s.ActivatedAtMs||!Hex(s.ActivationBeforeSha256)||!Hex(s.ActivationSignature)||s.ActivationReceiptFloor<0||s.ActivationReceiptFloor>(data.FormationReceiptAudit?.CurrentReceipts.Length??0)||s.ActivationSignature!=Activation(data,s)||s.NextSequence!=(ulong)(records.Length+s.SystemReceipts.Count)+1||s.Events is null||s.Accounts is null||s.Claims is null||data.Accounts.Any(x=>x.World is not null?x.GuildWarRuleVersion!=Version:x.GuildWarRuleVersion is not null))throw new InvalidDataException("War activation,signature,receipt floor,independent sequence or role marker is invalid.");
        ValidateSystemReceipts(data);var current=NewState(s.ActivatedAtMs,s.ActivationBeforeSha256,s.ActivationReceiptFloor);current.ActivationSignature=s.ActivationSignature;var ops=new HashSet<string>();
        var authorization=records.Length!=0 && data.Guilds is {} guilds?new GuildService.AuthorizationHistory(data,guilds.NextSequence):null;
        var ordered=records.Select(x=>(Sequence:x.Value.GuildWarReceipt!.Sequence,Operation:x,System:(GuildWarSystemReceipt?)null)).Concat(s.SystemReceipts.Select(x=>(x.Sequence,Operation:default(KeyValuePair<string,OperationRecord>),System:(GuildWarSystemReceipt?)x))).OrderBy(x=>x.Sequence);
        foreach(var item in ordered)
        {
            if(item.Sequence!=current.NextSequence)throw new InvalidDataException("War global user/system sequence has a gap or duplicate.");
            if(item.System is {} system){if(system.BeforeStateSha256!=FormationReceiptPolicy.Hash(Bytes(current)))throw new InvalidDataException("War system before-state chain differs.");current=Parse(system.AfterState);if(current.NextSequence!=item.Sequence+1||current.ObservedAtMs!=system.AtMs)throw new InvalidDataException("War system after-state sequence/clock differs.");}
            else
            {
                var pair=item.Operation;ValidateWithAuthorization(data,pair.Key,pair.Value,authorization);var r=pair.Value.GuildWarReceipt!;var q=GuildWarTargetRequest.Parser.ParseFrom(r.Request);
                if(!ops.Add($"{r.AccountId}/{Convert.ToHexString(q.Context.OpId.Span)}")||!Bytes(current).AsSpan().SequenceEqual(r.BeforeState)||r.AtMs<current.ObservedAtMs)throw new InvalidDataException("War cross-command identity,clock or exact before-state differs.");current=Parse(r.AfterState);
            }
        }
        if(!Bytes(current).AsSpan().SequenceEqual(Bytes(s)))throw new InvalidDataException("War current state cannot be rebuilt from protected user/system transitions.");
        return authorization;
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        var authorization=ValidateWithAuthorization(data);if(data.GuildWar is null)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        ValidateSystemSources(data);
        AttackHistory? attacks=null;
        GuildService.ResearchHistory? research=null;
        foreach(var op in data.Operations.Values.Where(IsReceipt))
        {
            research??=new(data);
            var r=op.GuildWarReceipt!;var q=GuildWarTargetRequest.Parser.ParseFrom(r.Request);var now=DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);var s=Parse(r.BeforeState);var after=Parse(r.AfterState);var w=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);
            var a=new AccountRecord{AccountId=r.AccountId,Username="war-source",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=r.BeforeGrant.World,PartnerState=r.BeforeGrant.Partners,NextHeroInstanceId=r.BeforeGrant.NextHero,NextEquipmentInstanceId=r.BeforeGrant.NextEquipment,HeartMethods=r.BeforeGrant.Heart,SoulCore=r.BeforeGrant.Core,Titles=r.BeforeGrant.Titles};
            var phase=GuildWarCatalog.Phase(now);var ev=s.Events.GetValueOrDefault(r.EventId);var role=authorization!.At(r.AccountId,r.GuildNextSequence).Role;
            if(GuildService.HasLaterOrganizationObservation(data,r.GuildNextSequence,r.AtMs)||data.Operations.Values.Select(x=>x.GuildEconomyReceipt).OfType<GuildEconomyReceipt>().Any(x=>x.Sequence<r.EconomyNextSequence&&x.AtMs>r.AtMs)||data.Operations.Values.Select(x=>x.GuildResearchReceipt).OfType<GuildResearchReceipt>().Any(x=>x.Sequence<r.ResearchNextSequence&&x.AtMs>r.AtMs)||data.Operations.Values.Select(x=>x.GuildDungeonReceipt).OfType<GuildDungeonReceipt>().Any(x=>x.Sequence<r.DungeonNextSequence&&x.AtMs>r.AtMs))throw new InvalidDataException("War source prefix includes a later observation.");
            var spent=research.Debits[r.Expected.GuildId].Where(x=>x.Sequence<r.ResearchNextSequence).Aggregate(0UL,(sum,x)=>checked(sum+x.FundsBefore-x.FundsAfter));
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,r.Sequence,research);
            if(phase=="settled")throw new InvalidDataException("War source mutation was committed after settlement.");
            if(r.Command is 171 or 173 or 175&&role is not (GuildRole.Leader or GuildRole.Deputy))throw new InvalidDataException("War management source lacks current authorized role.");
            if(r.Command==171)
            {
                if(phase!="registration"||ev?.Signups.ContainsKey(r.Expected.GuildId)==true||r.SignupRoster!.Count(x=>x.Level>=60)<16||r.SignupRoster!.Select(x=>x.AccountId).Distinct().Count()!=r.SignupRoster!.Length)throw new InvalidDataException("War signup window,source roster or16-member gate differs.");
                foreach(var m in r.SignupRoster){var auth=authorization!.At(m.AccountId,r.GuildNextSequence);var joined=data.Guilds!.MembershipHistory.Single(x=>x.AccountId==m.AccountId&&x.GuildId==m.GuildId&&x.Generation==m.Generation).JoinedAtMs;if(auth.Membership!=new GuildExpectation(m.GuildId,m.Generation)||m.GuildId!=r.Expected.GuildId||m.AccountId==0||m.Role!=(uint)auth.Role||m.JoinedAtMs!=joined||m.Level>=60&&m.Actors.Count==0||m.Level<60&&m.Actors.Count!=0)throw new InvalidDataException("War signup member is not a real frozen organization identity.");ValidateRosterActors(data,m,r.AtMs,Key(r.AccountId,r.Command,q.Context.OpId));}
                var historical=authorization!.RoleIds.Where(id=>authorization.At(id,r.GuildNextSequence).Membership.GuildId==r.Expected.GuildId).Order();
                if(!historical.SequenceEqual(r.SignupRoster.Select(x=>x.AccountId).Order()))throw new InvalidDataException("War signup omitted or fabricated a member of the complete organization prefix.");
                var metadata=SignupMetadata(data,r.Expected.GuildId,r.GuildNextSequence);var frozen=after.Events[r.EventId].Signups[r.Expected.GuildId];
                if(progress.Rule.Level<4||frozen.Level!=progress.Rule.Level||frozen.Name!=metadata.Name||frozen.Icon!=metadata.Icon.EmblemId)throw new InvalidDataException("War signup guild level/name/icon differs from actual income and organization prefixes.");
            }
            else if(ev is null||!ev.Signups.ContainsKey(r.Expected.GuildId))throw new InvalidDataException("War source action lacks actual signup.");
            if(r.Command==173)
            {if(phase is not ("registration" or "reset")||!q.PlayerIds.SequenceEqual(r.Deployment!.Select(x=>x.AccountId))||r.Deployment!.Any(x=>!ev!.Signups[r.Expected.GuildId].Eligible.Any(m=>m.AccountId==x.AccountId&&m.Generation==x.Generation))||ev!.Signups[r.Expected.GuildId].Deployments.Where(x=>x.Key!=q.TowerId).SelectMany(x=>x.Value).Any(x=>q.PlayerIds.Contains(x.AccountId)))throw new InvalidDataException("War source deployment window or distinct frozen participants differ.");}
            if(r.Command==173&&r.Deployment!.Any(x=>authorization!.At(x.AccountId,r.GuildNextSequence).Membership!=new GuildExpectation(r.Expected.GuildId,x.Generation)))throw new InvalidDataException("War explicit defense snapshot belongs to another actual membership.");
            if(r.Command==173)foreach(var member in r.Deployment!)ValidateRosterActors(data,member,r.AtMs,Key(r.AccountId,r.Command,q.Context.OpId));
            if(r.Command==175&&!ev!.Comments.Any(x=>x.Id==q.CommentId&&x.GuildId==r.Expected.GuildId))throw new InvalidDataException("War source pin references a missing or foreign guild comment.");
            IReadOnlyList<ResourceRewardSummary> grantRows=[];
            if(r.Command is 172 or 176 or 177)
            {
                var gd=ev!.Days.GetValueOrDefault(r.BusinessDay)?.GetValueOrDefault(r.Expected.GuildId);if(phase!="active"||gd is null||!gd.EligibleIds.Contains(r.AccountId))throw new InvalidDataException("War active source action lacks today's real eligible matched roster.");
                var p=PlayerDay(s,r.AccountId,r.BusinessDay);
                if(r.Command==172)
                {var max=catalog.MaximumPurchases(w.Profile.Baseline.VipLevel);if(p.Purchased>max||q.Quantity>max-p.Purchased)throw new InvalidDataException("War source purchase exceeds actual VIP limit.");var cost=Enumerable.Range((int)p.Purchased,(int)q.Quantity).Aggregate(0UL,(sum,i)=>checked(sum+catalog.PurchasePrice((uint)i)));var wallet=w.Wallet.Baseline.Currencies.Single(x=>x.CurrencyId==3);if(wallet.Balance<cost)throw new InvalidDataException("War source purchase lacks actual diamonds.");wallet.Balance-=cost;}
                if(r.Command==176)
                {
                    if(p.Used>=5+p.Purchased||!ev.Groups.Any(g=>g.Contains(r.Expected.GuildId)&&g.Contains(q.TargetGuildId)))throw new InvalidDataException("War source attack quota or real opponent group differs.");
                    var td=ev.Days[r.BusinessDay][q.TargetGuildId];var tower=td.Towers[q.TowerId];var defender=tower.Defenders.FirstOrDefault(m=>tower.Losses[m.AccountId]<5)??throw new InvalidDataException("War source target has no real defender.");
                    if(tower.Hp==0||q.TowerId==4&&!td.Towers.Where(x=>x.Key<=3).Any(x=>x.Value.Hp==0))throw new InvalidDataException("War source target is already destroyed or inner gate is closed.");
                    var b=r.Battle!;var index=0;int Sample(int upper){if(index>=b.Draws.Count||b.Draws[index].UpperBound!=upper)throw new InvalidDataException("War actual RNG replay diverged.");return b.Draws[index++].Value;}
                    var boundary=Key(r.AccountId,r.Command,q.Context.OpId);
                    var expectedBuffs=NightMarketBuffEffects.AtSignedPrefix(data,defender.AccountId,boundary,now);
                    if(!Same(expectedBuffs,b.DefenderBuffState))throw new InvalidDataException("War defender Buff input differs from its exact signed179-before176 prefix.");
                    NightMarketBuffEffects.ValidateFrozenPrefix(data,boundary,r.AccountId,now,b.Actors.Where(x=>x.Position<=6||x.Position==13));
                    var attackers=b.Actors.Where(x=>x.Position<=6||x.Position==13).Select(WorldBossService.RestoreActor);var defenders=DefenseActors(data,defender,now,expectedBuffs);
                    NightMarketBuffEffects.Evaluate(w,now);
                    foreach(var actor in b.Actors){HiddenWeaponBattleCatalog.ValidateFrozen(actor);DivineWingBattleProfile.ValidateFrozen(actor);SoulWeaponBattleProfile.ValidateFrozen(actor);DressBattleProfile.ValidateFrozen(actor);}
                    var run=DungeonBattleSimulation.Simulate(r.Sequence,new BattleScenario(GuildWarCatalog.StageId,GuildWarCatalog.Version){BattleType=19},attackers.Concat(defenders).ToArray(),Sample);
                    if(index!=b.Draws.Count||!Same(Facts(r.Sequence,q,defender,tower.Hp,run) with{DefenderBuffState=expectedBuffs},b))throw new InvalidDataException("War actual defender,actors,RNG,20-round script,damage or source score/defense/Grant facts differ.");
                    var result=BattleResult.Parser.ParseFrom(r.Response);using var input=new MemoryStream(result.FrozenScript.ToByteArray());using var gzip=new GZipStream(input,CompressionMode.Decompress);using var output=new MemoryStream();gzip.CopyTo(output);
                    if(result.Compression!=BattleScriptCompression.Gzip||!output.ToArray().AsSpan().SequenceEqual(b.Script)||result.FrozenScriptUncompressedSize!=b.Script.Length||!result.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(b.Script))||result.Settlement.Completion!=run.Script.Completion||result.Settlement.Rounds!=run.Script.Rounds||result.Settlement.Damage!=b.Damage)throw new InvalidDataException("War frozen battle payload differs from its actual source script.");grantRows=[new(){RewardType=57,Quantity=b.Contribution}];
                }
                if(r.Command==177)
                {var rule=catalog.AttackRewards.Single(x=>x.Id==q.RewardId);var hits=(attacks??=new(data)).Destructions(r.Expected.GuildId,r.BusinessDay,rule.TowerId,r.Sequence);if(s.Claims.Contains($"{r.AccountId}/{r.BusinessDay}/{q.RewardId}")||hits<rule.RequiredDestructions)throw new InvalidDataException("War source reward lacks unique real destruction eligibility.");grantRows=rule.Rewards;}
            }
            Apply(s,r.AccountId,r.Command,q,r.Expected,now,r.Sequence,r.SignupRoster,r.Deployment,r.Battle,a,w);
            if(r.Command==171)s.Events[r.EventId].Signups[r.Expected.GuildId]=s.Events[r.EventId].Signups[r.Expected.GuildId] with{Name=after.Events[r.EventId].Signups[r.Expected.GuildId].Name,Icon=after.Events[r.EventId].Signups[r.Expected.GuildId].Icon,Level=after.Events[r.EventId].Signups[r.Expected.GuildId].Level};
            if(!Bytes(s).AsSpan().SequenceEqual(r.AfterState))throw new InvalidDataException("War exact source business-state transition differs.");
            var response=Response(r);var publication=GuildResearchPublication.Read(response.Grant)!;var grant=rewards.Grant(a,w,now,grantRows);grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,w.Formation.Baseline.CombatPower);
            var published=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,r.Sequence+1,research);
            if(publication.Entry.Guild.Level!=published.Rule.Level||publication.Entry.Guild.Experience!=published.Experience||publication.Entry.Guild.MaximumExperience!=published.Rule.MaximumExperience)throw new InvalidDataException("War Grant publication differs from the exact four-income prefix including its own committed XP.");
            if(!grant.Equals(response.Grant)||FormationReceiptPolicy.Hash(w.ToByteArray())!=r.AfterWorldSha256||FormationReceiptPolicy.Hash(a.PartnerState!)!=r.AfterPartnersSha256||a.NextHeroInstanceId!=r.AfterNextHero||a.NextEquipmentInstanceId!=r.AfterNextEquipment)throw new InvalidDataException("War real zero/cost/reward Grant or exact assets/cursors cannot be rebuilt.");
        }
        GuildWarFinalRewards.Validate(data,catalogRoot);
    }
    private static GuildSummary SignupMetadata(SaveData data,ulong guild,ulong prefix)=>data.Operations.Values.Select(x=>x.GuildReceipt).OfType<GuildReceipt>().Where(x=>x.Sequence<prefix).OrderBy(x=>x.Sequence).Select(x=>GuildMutationResponse.Parser.ParseFrom(x.Response).Entry).Where(x=>x.Membership.GuildId==guild).Select(x=>x.Guild).Last().Clone();
    private void ValidateRosterActors(SaveData data,GuildWarMemberSnapshot member,long atMs,string boundary)
    {
        var activation=data.FormationReceiptAudit?.NightMarketBuffs;
        var index=Array.FindIndex(data.FormationReceiptAudit!.CurrentReceipts,row=>row.OperationKey==boundary);
        if(activation is not null&&index>=activation.BeforeAuditCount&&member.Actors.Count!=0&&member.BaseAccount is null)
            throw new InvalidDataException("New War defense omitted its source base after Buff activation.");
        if(member.BaseAccount is not null)
        {
            if(member.BaseOperationKey!=boundary)throw new InvalidDataException("War member base changed its actual signup/deployment operation.");
            var (account,world,selection,baseAt)=DefenseBase(data,member);
            var title=member.Actors.Where(actor=>actor.HiddenWeapon is null).Select(actor=>actor.Title?.Title).FirstOrDefault();
            var actors=(dungeon??throw new InvalidOperationException("War base source audit requires the real shared formation engine."))
                .PrepareFrozenBaseBattlePlayers(data,account,world,baseAt,DateTimeOffset.FromUnixTimeMilliseconds(atMs),selection,title);
            if(!Same(DungeonBattleSimulation.CaptureActors(actors),member.Actors))throw new InvalidDataException("War original defense actors differ from their complete frozen source base.");
            NightMarketBuffEffects.ValidateFrozenPrefix(data,boundary,member.AccountId,DateTimeOffset.FromUnixTimeMilliseconds(atMs),member.Actors);
        }
        else if(member.BaseInputs is not null||member.BaseOperationKey is not null)throw new InvalidDataException("Legacy War actor acquired incomplete replacement base fields.");
        foreach(var actor in member.Actors){HiddenWeaponBattleCatalog.ValidateFrozen(actor);DivineWingBattleProfile.ValidateFrozen(actor);SoulWeaponBattleProfile.ValidateFrozen(actor);DressBattleProfile.ValidateFrozen(actor);}
        if(member.Actors.Count!=0&&!Same(DungeonBattleSimulation.CaptureActors(member.Actors.Select(WorldBossService.RestoreActor).ToArray()),member.Actors))throw new InvalidDataException("War frozen participant actor source profiles cannot be reconstructed.");
    }
    private void ValidateSystemSources(SaveData data)
    {
        var original=data.GuildWar!;var current=NewState(original.ActivatedAtMs,original.ActivationBeforeSha256,original.ActivationReceiptFloor);current.ActivationSignature=original.ActivationSignature;
        var operations=Receipts(data).ToDictionary(x=>x.Sequence);var systems=original.SystemReceipts.ToDictionary(x=>x.Sequence);
        try
        {
            for(ulong sequence=1;sequence<original.NextSequence;sequence++)
            {
                if(operations.TryGetValue(sequence,out var operation)){current=Parse(operation.AfterState);continue;}
                var system=systems[sequence];var expected=Parse(system.AfterState);data.GuildWar=current;
                var changed=PrepareSystem(data,DateTimeOffset.FromUnixTimeMilliseconds(system.AtMs),false);
                var finalDue=current.Events.Values.Where(x=>x.SettlesAtMs<=system.AtMs&&!current.FinalSettlements.Contains(x.EventId)).Select(x=>x.EventId).Order().ToArray();
                if(!changed&&finalDue.Length==0)throw new InvalidDataException("War system receipt has no actual matching,day or final settlement work.");
                if(!expected.FinalSettlements.Except(current.FinalSettlements).Order().SequenceEqual(finalDue))throw new InvalidDataException("War final system event settled an unrelated or future event.");
                current.FinalSettlements=expected.FinalSettlements;current.FinalMailAwards=expected.FinalMailAwards;current.NextSequence=sequence+1;current.ObservedAtMs=system.AtMs;
                if(!Bytes(current).AsSpan().SequenceEqual(system.AfterState))throw new InvalidDataException("War matching/groups/auto-defense source snapshots cannot be independently reconstructed.");
            }
        }
        finally{data.GuildWar=original;}
    }
}
