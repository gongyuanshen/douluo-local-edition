using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildDungeonResetService
{
    private static bool Hex(string? value)=>value is {Length:64} && value.All(char.IsAsciiHexDigit);
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if(IsReceipt(operation) && (command!=234 || operation.ReceiptFormat!=Version || operation.GuildDungeonResetReceipt?.Command!=234))throw new InvalidDataException("Reset234 requires its complete protected source receipt.");
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildDungeonResetReceipt??throw new InvalidDataException("Missing protected reset receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildDungeonCatalog.SourceSha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 || r.Style>1 || r.PlayerLevel is <38 or >180 || r.GuildLevel is <2 or >10 ||
            r.Expected is null || r.Expected.GuildId==0 || r.Expected.MembershipGeneration==0 || r.HighestChapter is <1 or >90 || r.ResetHighestChapter is <1 or >90 ||
            !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) || r.BeforeGrant is null ||
            r.Request is null || r.Response is null || operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) ||
            r.SettingDay!=GuildDungeonService.Day(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs)) || r.EffectiveDay!=Tomorrow(r.SettingDay) ||
            data.Guilds is null || data.GuildDungeon is null || data.GuildEconomy is null || data.GuildResearch is null ||
            r.GuildNextSequence is 0 || r.GuildNextSequence>data.Guilds.NextSequence || r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence || r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence)
            throw new InvalidDataException("Reset receipt lost exact source, prefix, date, identity, request/response or state facts.");
        var request=GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
        try{Request(request,r.Expected);}catch(CommandRejectedException error){throw new InvalidDataException("Committed reset request is not canonical.",error);}
        var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=response.Grant is null?null:GuildResearchPublication.Read(response.Grant);
        var authorization=GuildService.AuthorizationAt(data,r.AccountId,r.GuildNextSequence);
        var input=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);
        if(request.Style!=r.Style || key!=$"{r.AccountId}/234/{Convert.ToHexString(request.OpId.Span)}" || response.Replayed || response.JsonPayload.IsEmpty || GuildProtocol.Read(response)!=r.Expected ||
            publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected || publication.Entry.Guild.GuildId!=r.Expected.GuildId ||
            publication.Entry.Membership.GuildId!=r.Expected.GuildId || publication.Entry.Membership.Role!=GuildRole.Leader || publication.Entry.Guild.LeaderPlayerId!=r.AccountId ||
            authorization.Membership!=r.Expected || authorization.Role!=GuildRole.Leader ||
            input.Profile?.Baseline?.Role?.PlayerId!=r.AccountId || input.Profile.Baseline.Role.Level!=r.PlayerLevel || input.Ready is null || input.Ready.ServerTimeMs>checked((ulong)r.AtMs) ||
            response.Grant!.Rewards.Count!=0 || response.Grant.GrantedHeroes.Count!=0 || response.Grant.GrantedEquipment.Count!=0 || response.Grant.HeroUpserts.Count!=0 || response.Grant.EquipmentUpserts.Count!=0 || response.Grant.SoulBoneUpserts.Count!=0)
            throw new InvalidDataException("Reset receipt differs from its canonical request, historical current leader/generation, real zero grant or captured player.");
        using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);var body=mutation.RootElement;
        if(body.GetProperty("version").GetUInt64()!=r.Sequence || body.GetProperty("idempotency_replayed").GetBoolean() || body.GetProperty("rewards").GetArrayLength()!=0 ||
            body.GetProperty("reset").GetProperty("rule_version").GetString()!=Version || body.GetProperty("reset").GetProperty("next_target_style").GetUInt32()!=r.Style)
            throw new InvalidDataException("Reset mutation no longer names its actual accepted policy and journal transition.");
    }
    private static void PrefixClock(SaveData data,GuildDungeonResetReceipt r)
    {
        var dungeon=data.Operations.Values.Select(row=>row.GuildDungeonReceipt).OfType<GuildDungeonReceipt>().ToArray();
        if(dungeon.Where(row=>row.Sequence<r.DungeonNextSequence).Any(row=>row.AtMs>r.AtMs) || dungeon.Where(row=>row.Sequence>=r.DungeonNextSequence).Any(row=>row.AtMs<r.AtMs) ||
            GuildService.HasLaterOrganizationObservation(data,r.GuildNextSequence,r.AtMs) ||
            data.Operations.Values.Select(row=>row.GuildEconomyReceipt).OfType<GuildEconomyReceipt>().Any(row=>row.Sequence<r.EconomyNextSequence && row.AtMs>r.AtMs) ||
            data.Operations.Values.Select(row=>row.GuildResearchReceipt).OfType<GuildResearchReceipt>().Any(row=>row.Sequence<r.ResearchNextSequence && row.AtMs>r.AtMs))
            throw new InvalidDataException("Reset captured prefix or adjacent dungeon time crosses an actual committed observation.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(account=>account.World is not null).ToArray();
        if(data.GuildDungeonReset is not { } state)
        {
            if(records.Length!=0 || data.Accounts.Any(account=>account.GuildDungeonResetRuleVersion is not null))throw new InvalidDataException("Reset history or marker has no activated domain.");return;
        }
        if(state.Version!=Version || state.SourceSha256!=GuildDungeonCatalog.SourceSha256 || state.ActivatedAtMs<=0 || state.ObservedAtMs<state.ActivatedAtMs || !Hex(state.ActivationBeforeSha256) || !Hex(state.ActivationSignature) ||
            data.Guilds is null || data.GuildDungeon is null || data.GuildEconomy is null || data.GuildResearch is null || state.DungeonSequenceFloor is 0 || state.DungeonSequenceFloor>data.GuildDungeon.NextSequence ||
            state.NextSequence!=checked((ulong)records.Length+1) || roles.Any(account=>account.GuildDungeonResetRuleVersion!=Version) || data.Accounts.Any(account=>account.World is null && account.GuildDungeonResetRuleVersion is not null))
            throw new InvalidDataException("Reset activation, source, floor, marker or independent sequence is invalid.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(Signature(data,state))))throw new InvalidDataException("Reset activation or dungeon floor differs from independent authority signature.");
        var dungeon=data.Operations.Values.Select(row=>row.GuildDungeonReceipt).OfType<GuildDungeonReceipt>();
        if(dungeon.Any(row=>row.Sequence<state.DungeonSequenceFloor && row.AtMs>state.ActivatedAtMs) || dungeon.Any(row=>row.Sequence>=state.DungeonSequenceFloor && row.AtMs<state.ActivatedAtMs))throw new InvalidDataException("Reset activation floor crosses historical dungeon time.");
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,state.DungeonSequenceFloor);replay.ActivationSignature=state.ActivationSignature;
        var oldGuild=1UL;var oldEconomy=1UL;var oldResearch=1UL;var oldDungeon=state.DungeonSequenceFloor;
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var (key,operation) in records.OrderBy(pair=>pair.Value.GuildDungeonResetReceipt?.Sequence))
        {
            ValidateCommitted(data,key,operation);var r=operation.GuildDungeonResetReceipt!;
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.ObservedAtMs || r.BeforeStateSha256!=Hash(replay) || r.GuildNextSequence<oldGuild || r.EconomyNextSequence<oldEconomy || r.ResearchNextSequence<oldResearch || r.DungeonNextSequence<oldDungeon)
                throw new InvalidDataException("Reset journal order, clock, prefix or before-state chain is discontinuous.");
            PrefixClock(data,r);oldGuild=r.GuildNextSequence;oldEconomy=r.EconomyNextSequence;oldResearch=r.ResearchNextSequence;oldDungeon=r.DungeonNextSequence;
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            var publication=GuildResearchPublication.Read(GuildFeatureActionResponse.Parser.ParseFrom(r.Response).Grant)!;
            if(progress.Rule.Level!=r.GuildLevel || publication.Entry.Guild.Level!=r.GuildLevel || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience ||
                r.HighestChapter!=HighestAt(data,r.Expected.GuildId,r.EconomyNextSequence,r.ResearchNextSequence,r.DungeonNextSequence))throw new InvalidDataException("Reset historical guild qualification, H or publication differs from its exact three income prefixes.");
            replay.NextSequence=checked(r.Sequence+1);replay.ObservedAtMs=r.AtMs;
            if(r.AfterStateSha256!=Hash(replay))throw new InvalidDataException("Reset after-state differs from its protected transition.");
        }
        if(Hash(replay)!=Hash(state))throw new InvalidDataException("Reset state cannot be rebuilt from its exact protected journal.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildDungeonReset is null)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var r in Receipts(data))
        {
            if(r.ResetHighestChapter!=EligibleHighest(catalog.Value,r.HighestChapter,r.GuildLevel))throw new InvalidDataException("Reset R differs from the captured level-filtered source chapter.");
            var input=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(input.World);
            var account=new AccountRecord {AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=input.World,PartnerState=input.Partners,
                NextHeroInstanceId=input.NextHero,NextEquipmentInstanceId=input.NextEquipment,HeartMethods=input.Heart,SoulCore=input.Core,Titles=input.Titles};
            var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=GuildResearchPublication.Read(response.Grant)!;
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),[]);grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            if(!grant.Equals(response.Grant) || !world.ToByteArray().AsSpan().SequenceEqual(input.World) || !account.PartnerState!.AsSpan().SequenceEqual(input.Partners) ||
                FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=input.NextHero || account.NextEquipmentInstanceId!=input.NextEquipment || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)
                throw new InvalidDataException("Reset zero-cost real Grant, exact absolute assets or frozen BeforeGrant/cursors cannot be rebuilt.");
        }
    }
}
