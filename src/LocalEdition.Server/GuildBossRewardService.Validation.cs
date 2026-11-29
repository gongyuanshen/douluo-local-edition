using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildBossRewardService
{
    private static bool Hex(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if((IsReceipt(operation) || command==168) && (command!=168 || operation.ReceiptFormat!=Version || operation.GuildBossRewardReceipt?.Command!=168))throw new InvalidDataException("Boss168 requires its complete independent protected rank claim receipt.");
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildBossRewardReceipt??throw new InvalidDataException("Missing protected Boss168 receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildBossCatalog.SourceSha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 || r.Expected is null || r.Expected.MembershipGeneration==0 || r.AwardMembership is null || r.AwardMembership.GuildId==0 || r.AwardMembership.MembershipGeneration==0 ||
            r.BeforeGrant is null || r.BeforeGrant.World is null || r.BeforeGrant.Partners is null || r.Request is null || r.Response is null || !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.SnapshotSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) ||
            operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) || data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null || data.GuildBossRewards is null ||
            r.GuildNextSequence is 0 || r.GuildNextSequence>data.Guilds.NextSequence || r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence || r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence || r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence).Membership!=r.Expected || r.AwardBusinessDay!=BusinessDay(r.EventId) || !data.GuildBossRewards.Snapshots.TryGetValue(r.EventId,out var snapshot) || r.SnapshotSha256!=Hash(snapshot) || r.AtMs<snapshot.ObservedAtMs)
            throw new InvalidDataException("Boss168 lost exact current identity,original award/source snapshot,prefixes,assets or canonical request/response.");
        if(GuildService.HasLaterOrganizationObservation(data,r.GuildNextSequence,r.AtMs) || data.Operations.Values.Select(row=>row.GuildEconomyReceipt).OfType<GuildEconomyReceipt>().Any(row=>row.Sequence<r.EconomyNextSequence && row.AtMs>r.AtMs) || data.Operations.Values.Select(row=>row.GuildResearchReceipt).OfType<GuildResearchReceipt>().Any(row=>row.Sequence<r.ResearchNextSequence && row.AtMs>r.AtMs) || data.Operations.Values.Select(row=>row.GuildDungeonReceipt).OfType<GuildDungeonReceipt>().Any(row=>row.Sequence<r.DungeonNextSequence && row.AtMs>r.AtMs))throw new InvalidDataException("Boss168 frozen organization/three-income prefix includes a later actual observation.");
        var request=GuildBossTargetRequest.Parser.ParseFrom(r.Request);try{if(Request(request)!=r.Expected)throw new InvalidDataException("Boss168 canonical membership differs.");}catch(CommandRejectedException e){throw new InvalidDataException("Committed Boss168 request is not canonical.",e);}
        var response=GuildBossMutationResponse.Parser.ParseFrom(r.Response);var publication=response.Grant is null?null:GuildResearchPublication.Read(response.Grant);var world=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);var award=snapshot.Rows.SingleOrDefault(row=>row.AccountId==r.AccountId);
        if(key!=Key(r.AccountId,request.Context.OpId) || request.EventId!=r.EventId || award is null || award.Rewards.Count==0 || award.Membership!=r.AwardMembership || r.Contribution!=award.Rewards.Where(row=>row.RewardType==57).Aggregate(0UL,(sum,row)=>checked(sum+row.Quantity)) || response.Replayed || response.State is null || !response.State.RewardClaimed || response.State.Window?.EventId!=r.EventId || response.State.ServerTimeMs!=(ulong)r.AtMs || response.State.GuildId!=r.Expected.GuildId || GuildProtocol.Read(response)!=r.Expected || GuildProtocol.Read(response.State)!=r.Expected ||
            publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected || publication.FormationPower!=world.Formation.Baseline.CombatPower || publication.Entry.Membership.Role!=GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence).Role ||
            world.Profile?.Baseline?.Role?.PlayerId!=r.AccountId || world.Ready is null || world.Ready.ServerTimeMs>(ulong)r.AtMs || !response.Grant!.Rewards.SequenceEqual(award.Rewards))throw new InvalidDataException("Boss168 real original rewards,current publication,claim state or BeforeGrant owner differs.");
        var pending=GuildBossRewardEventsProtocol.Read(response.State);if(pending.OwnerId!=r.AccountId || !pending.Enabled || pending.Pending.Any(row=>row.EventId==r.EventId))throw new InvalidDataException("Boss168 response still advertises its claimed event or lacks registered source/owner.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(a=>a.World is not null).ToArray();
        if(data.GuildBossRewards is not {} state){if(records.Length!=0 || data.Accounts.Any(a=>a.GuildBossRewardRuleVersion is not null))throw new InvalidDataException("Boss reward history/marker lacks independent activated domain.");return;}
        if(state.Version!=Version || state.SourceSha256!=GuildBossCatalog.SourceSha256 || state.ActivatedAtMs<=0 || state.LastClaimAtMs<state.ActivatedAtMs || !Hex(state.ActivationBeforeSha256) || !Hex(state.ActivationSignature) || state.BossSequenceFloor==0 || data.GuildBoss is null || state.BossSequenceFloor>data.GuildBoss.NextSequence || state.Snapshots is null || state.Claims is null || state.NextSequence!=checked((ulong)records.Length+1) ||
            roles.Any(a=>a.GuildBossRewardRuleVersion!=Version) || data.Accounts.Any(a=>a.World is null && a.GuildBossRewardRuleVersion is not null) || data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null)throw new InvalidDataException("Boss reward activation,source,frozen attack floor,markers or sequence differs.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(Signature(data,state))))throw new InvalidDataException("Boss reward activation differs from its paired authority signature.");
        foreach(var r in data.Operations.Values.Select(row=>row.GuildBossReceipt).OfType<GuildBossReceipt>())if(r.Sequence<state.BossSequenceFloor?r.AtMs>state.ActivatedAtMs:r.AtMs<state.ActivatedAtMs)throw new InvalidDataException("Boss reward activation attack floor crosses actual time/order.");
        foreach(var (eventId,snapshot) in state.Snapshots)
        {
            if(snapshot is null || eventId!=snapshot.EventId || snapshot.SettlesAtMs!=SettlesAt(eventId) || snapshot.SettlesAtMs<state.ActivatedAtMs || snapshot.ObservedAtMs<snapshot.SettlesAtMs || snapshot.GuildNextSequence==0 || snapshot.GuildNextSequence>data.Guilds.NextSequence || snapshot.BossNextSequence==0 || snapshot.BossNextSequence>data.GuildBoss.NextSequence || snapshot.Rows is null || !Hex(snapshot.Signature) ||
                snapshot.Rows.Select(row=>row.AccountId).Distinct().Count()!=snapshot.Rows.Count || snapshot.Rows.Any(row=>row.AccountId==0 || row.Membership is null || row.Membership.GuildId==0 || row.Membership.MembershipGeneration==0 || row.JoinedAtMs<=0 || row.Attempts==0 || row.Rank==0 || row.Rewards is null || row.Rewards.Any(reward=>reward.Quantity==0)) ||
                !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(snapshot.Signature),Convert.FromHexString(SnapshotSignature(data,snapshot))))throw new InvalidDataException("Boss22:30 source snapshot,strict prefixes,member/zero-damage participation or signature differs.");
        }
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,state.BossSequenceFloor);var ops=new HashSet<string>(StringComparer.Ordinal);
        foreach(var (key,record) in records.OrderBy(pair=>pair.Value.GuildBossRewardReceipt?.Sequence))
        {
            ValidateCommitted(data,key,record);var r=record.GuildBossRewardReceipt!;var request=GuildBossTargetRequest.Parser.ParseFrom(r.Request);var op=Convert.ToHexString(request.Context.OpId.Span);
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.LastClaimAtMs || r.BeforeStateSha256!=LedgerHash(replay) || replay.Claims.ContainsKey(ClaimKey(r.AccountId,r.EventId)) || !ops.Add($"{r.AccountId}/{op}") || new[]{166,167}.Any(command=>data.Operations.ContainsKey($"{r.AccountId}/{command}/{op}")))throw new InvalidDataException("Boss permanent claim chain,clock or three-command op identity differs.");
            replay.Claims.Add(ClaimKey(r.AccountId,r.EventId),r.Sequence);replay.NextSequence=checked(r.Sequence+1);replay.LastClaimAtMs=r.AtMs;if(r.AfterStateSha256!=LedgerHash(replay))throw new InvalidDataException("Boss168 protected permanent-flag transition differs.");
        }
        if(LedgerHash(replay)!=LedgerHash(state))throw new InvalidDataException("Boss permanent claims cannot be rebuilt from exact protected168 receipts.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildBossRewards is not {} state)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var snapshot in state.Snapshots.Values)
        {
            var rebuilt=BuildSnapshot(data,catalog.Value,snapshot.EventId,snapshot.ObservedAtMs);rebuilt=rebuilt with {Signature=SnapshotSignature(data,rebuilt)};
            if(Hash(rebuilt)!=Hash(snapshot))throw new InvalidDataException("Boss original22:30 membership/strict prefix/stable damage rank/eight source reward snapshot cannot be rebuilt.");
        }
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var r in Receipts(data))
        {
            var input=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(input.World);var account=new AccountRecord {AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=input.World,PartnerState=input.Partners,NextHeroInstanceId=input.NextHero,NextEquipmentInstanceId=input.NextEquipment,HeartMethods=input.Heart,SoulCore=input.Core,Titles=input.Titles};
            var award=state.Snapshots[r.EventId].Rows.Single(row=>row.AccountId==r.AccountId);var response=GuildBossMutationResponse.Parser.ParseFrom(r.Response);var publication=GuildResearchPublication.Read(response.Grant)!;
            var boss=catalog.Value.Boss(GuildBossCatalog.SelectBoss(r.AwardBusinessDay,Convert.FromHexString(data.GuildBoss!.SeedHex)));
            if(response.State.BossDefinitionId!=boss.Id || response.State.BossVisualId!=boss.DisplayId || response.State.BossColor!=boss.Color || response.State.BossName!=boss.Name || response.State.MaximumHp!=boss.MaximumHp || response.State.RemainingHp!=boss.MaximumHp || response.State.Window.SettlesAtMs!=(ulong)SettlesAt(r.EventId))throw new InvalidDataException("Boss168 historical state lost its exact signed daily source identity/full encounter HP.");
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),award.Rewards);grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            if(!grant.Equals(response.Grant) || FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)throw new InvalidDataException("Boss168 real zero-cost acquisition Grant,absolute assets or cursors cannot be rebuilt from exact BeforeGrant.");
            if(r.Expected.GuildId==0)continue;
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            if(publication.Entry.Guild.Level!=progress.Rule.Level || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience)throw new InvalidDataException("Boss168 publication changed current guild XP/research prefix.");
        }
    }
}
