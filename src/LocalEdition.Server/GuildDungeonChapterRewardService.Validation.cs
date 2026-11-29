using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonChapterRewardService
{
    private static bool Hex(string? value)=>value is { Length:64 } && value.All(char.IsAsciiHexDigit);
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if(IsReceipt(operation) && (command!=234 || operation.ReceiptFormat!=Version || operation.GuildDungeonChapterRewardReceipt?.Command!=234))
            throw new InvalidDataException("Chapter234 requires its complete independent protected source receipt.");
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildDungeonChapterRewardReceipt??throw new InvalidDataException("Missing protected chapter receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildDungeonCatalog.SourceSha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 || r.Chapter is <1 or >90 ||
            r.PlayerLevel is <38 or >180 || r.GuildLevel is <2 or >10 || r.Expected is null || r.Expected.GuildId==0 || r.Expected.MembershipGeneration==0 ||
            r.Request is null || r.Response is null || !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) ||
            r.BeforeGrant is null || r.BeforeGrant.World is null || r.BeforeGrant.Partners is null ||
            operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) ||
            data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence ||
            r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence ||
            r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            !data.Accounts.Any(account=>account.AccountId==r.AccountId && account.World is not null) || data.Guilds is null ||
            !data.Guilds.MembershipHistory.Any(period=>period.AccountId==r.AccountId && period.GuildId==r.Expected.GuildId && period.Generation==r.Expected.MembershipGeneration && period.JoinedAtMs<=r.AtMs && (period.LeftAtMs is null || period.LeftAtMs>=r.AtMs)))
            throw new InvalidDataException("Chapter receipt lost exact source,role,membership,three income prefixes,clock or state inputs.");
        var request=GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
        try { Request(request,r.Expected); }catch(CommandRejectedException error) { throw new InvalidDataException("Committed chapter request is not canonical.",error); }
        var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);
        var publication=response.Grant is null?null:GuildResearchPublication.Read(response.Grant);
        var before=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);
        if(key!=Key(r.AccountId,request.OpId) || request.TargetId!=r.Chapter || response.Replayed || response.JsonPayload.IsEmpty || response.Grant is null || GuildProtocol.Read(response)!=r.Expected ||
            response.Grant.Rewards.Count!=3 || publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected ||
            before.Profile.Baseline.Role.PlayerId!=r.AccountId || before.Profile.Baseline.Role.Level!=r.PlayerLevel || before.Ready.ServerTimeMs>(ulong)r.AtMs)
            throw new InvalidDataException("Chapter exact source,grant or original response differs.");
        using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);
        if(mutation.RootElement.GetProperty("version").GetUInt64()!=r.Sequence || mutation.RootElement.GetProperty("idempotency_replayed").GetBoolean() ||
            mutation.RootElement.GetProperty("checkpoint_id").GetUInt32()!=r.Chapter || !mutation.RootElement.GetProperty("reward_claimed").GetBoolean())
            throw new InvalidDataException("Chapter mutation does not identify its actual permanent claim.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(account=>account.World is not null).ToArray();
        if(data.GuildDungeonChapterRewards is not { } state)
        {
            if(records.Length!=0 || data.Accounts.Any(account=>account.GuildDungeonChapterRewardRuleVersion is not null))throw new InvalidDataException("Chapter history or activation marker has no independent domain.");
            return;
        }
        if(state.Version!=Version || state.SourceSha256!=GuildDungeonCatalog.SourceSha256 || state.ActivatedAtMs<=0 || !Hex(state.ActivationBeforeSha256) || !Hex(state.ActivationSignature) ||
            state.Claims is null || state.ObservedAtMs<state.ActivatedAtMs || state.NextSequence!=checked((ulong)records.Length+1) ||
            data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            roles.Any(account=>account.GuildDungeonChapterRewardRuleVersion!=Version) || data.Accounts.Any(account=>account.World is null && account.GuildDungeonChapterRewardRuleVersion is not null))
            throw new InvalidDataException("Chapter activation,source,role or sequence is invalid.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(ActivationSignature(data,state))))
            throw new InvalidDataException("Chapter activation differs from its independent authority signature.");
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256);replay.ActivationSignature=state.ActivationSignature;
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var (key,record) in records.OrderBy(pair=>pair.Value.GuildDungeonChapterRewardReceipt?.Sequence))
        {
            ValidateCommitted(data,key,record);var r=record.GuildDungeonChapterRewardReceipt!;
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.ObservedAtMs || r.BeforeStateSha256!=Hash(replay) || replay.Claims.ContainsKey(ClaimKey(r.AccountId,r.Chapter)))
                throw new InvalidDataException("Chapter permanent account claim,clock or before-state chain differs.");
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            var publication=GuildResearchPublication.Read(GuildFeatureActionResponse.Parser.ParseFrom(r.Response).Grant)!;
            if(r.GuildLevel!=progress.Rule.Level || r.GuildLevel<2 || !CompletedChapters(data,r.Expected.GuildId,r.DungeonNextSequence,r.EconomyNextSequence,r.ResearchNextSequence).Contains(r.Chapter) ||
                publication.Entry.Guild.Level!=r.GuildLevel || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience)
                throw new InvalidDataException("Chapter source completion/qualification/publication differs from frozen three-domain prefixes.");
            replay.Claims.Add(ClaimKey(r.AccountId,r.Chapter),r.Sequence);replay.NextSequence=checked(r.Sequence+1);replay.ObservedAtMs=r.AtMs;
            if(r.AfterStateSha256!=Hash(replay))throw new InvalidDataException("Chapter source transition differs from protected after-state.");
        }
        if(Hash(replay)!=Hash(state))throw new InvalidDataException("Chapter permanent flags cannot be rebuilt from all exact protected claims.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildDungeonChapterRewards is null)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var record in data.Operations.Values.Where(IsReceipt))
        {
            var r=record.GuildDungeonChapterRewardReceipt!;var input=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(input.World);
            var account=new AccountRecord { AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",
                World=input.World,PartnerState=input.Partners,NextHeroInstanceId=input.NextHero,NextEquipmentInstanceId=input.NextEquipment,
                HeartMethods=input.Heart,SoulCore=input.Core,Titles=input.Titles };
            var rows=catalog.Value.CompletionRewards(r.Chapter);rewards.Value.Validate(rows);
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),rows);
            var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=GuildResearchPublication.Read(response.Grant)!;
            grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);
            if(!grant.Equals(response.Grant) || !JsonSerializer.SerializeToUtf8Bytes(rows.Select(RewardJson)).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(mutation.RootElement.GetProperty("rewards"))) ||
                FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)
                throw new InvalidDataException("Chapter real acquisition rewards,absolute assets,cursors or after-world cannot be rebuilt from exact BeforeGrant.");
        }
    }
}
