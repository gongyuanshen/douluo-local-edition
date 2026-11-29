using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildDungeonTreasureService
{
    private static readonly Lazy<Dictionary<uint,uint>> MinimumLevels=new(()=>
    {
        using var stream=typeof(GuildDungeonCatalog).Assembly.GetManifestResourceStream("Guild.dungeon.json")??throw new InvalidDataException("Missing exact treasure source.");
        using var buffer=new MemoryStream();stream.CopyTo(buffer);var bytes=buffer.ToArray();
        if(FormationReceiptPolicy.Hash(bytes)!=GuildDungeonCatalog.SourceSha256)throw new InvalidDataException("Treasure source SHA differs.");
        using var document=JsonDocument.Parse(bytes);
        return document.RootElement.GetProperty("chapters").EnumerateArray().ToDictionary(row=>row.GetProperty("chapterId").GetUInt32(),row=>row.GetProperty("requiredGuildLevel").GetUInt32());
    });
    private static bool Hex(string? value)=>value is { Length:64 } && value.All(char.IsAsciiHexDigit);
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if(IsReceipt(operation) && (command!=234 || operation.ReceiptFormat!=Version || operation.GuildDungeonTreasureReceipt?.Command!=234))throw new InvalidDataException("Treasure234 requires its complete independent protected source receipt.");
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildDungeonTreasureReceipt??throw new InvalidDataException("Missing protected treasure receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildDungeonCatalog.SourceSha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 || r.Chapter is <1 or >90 || r.Group is <1 or >4 || r.Position is <1 or >48 || r.Draw is null || r.Draw.Tier is <1 or >5 ||
            r.PlayerLevel is <38 or >180 || r.GuildLevel is <2 or >10 || r.Expected is null || r.Expected.GuildId==0 || r.Expected.MembershipGeneration==0 ||
            r.Request is null || r.Response is null || !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) ||
            r.BeforeGrant is null || r.BeforeGrant.World is null || r.BeforeGrant.Partners is null ||
            operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) ||
            data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence || r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence || r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            GuildDungeonService.Day(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs))!=r.BusinessDay || DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs).ToOffset(TimeSpan.FromHours(8)).Hour<10 ||
            !data.Accounts.Any(account=>account.AccountId==r.AccountId && account.World is not null) || data.Guilds is null ||
            !data.Guilds.MembershipHistory.Any(period=>period.AccountId==r.AccountId && period.GuildId==r.Expected.GuildId && period.Generation==r.Expected.MembershipGeneration && period.JoinedAtMs<=r.AtMs && (period.LeftAtMs is null || period.LeftAtMs>=r.AtMs)))
            throw new InvalidDataException("Treasure receipt lost exact source,role,membership,day,three prefixes,clock or state inputs.");
        var request=GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
        try { Request(request,r.Expected); }catch(CommandRejectedException error) { throw new InvalidDataException("Committed treasure request is not canonical.",error); }
        var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=response.Grant is null?null:GuildResearchPublication.Read(response.Grant);
        var before=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);
        if(key!=Key(r.AccountId,request.OpId) || request.TargetId!=r.Chapter || request.Group!=r.Group || request.Position!=r.Position || response.Replayed || response.JsonPayload.IsEmpty || response.Grant is null || GuildProtocol.Read(response)!=r.Expected ||
            response.Grant.Rewards.Count!=1 || publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected || before.Profile.Baseline.Role.PlayerId!=r.AccountId || before.Profile.Baseline.Role.Level!=r.PlayerLevel || before.Ready.ServerTimeMs>(ulong)r.AtMs)
            throw new InvalidDataException("Treasure exact source,grant or original response differs.");
        using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);var body=mutation.RootElement;
        if(body.GetProperty("version").GetUInt64()!=r.Sequence || body.GetProperty("idempotency_replayed").GetBoolean() || body.GetProperty("checkpoint_id").GetUInt32()!=r.Chapter || body.GetProperty("group").GetUInt32()!=r.Group || body.GetProperty("position").GetUInt32()!=r.Position)
            throw new InvalidDataException("Treasure mutation does not identify its actual committed opening.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(account=>account.World is not null).ToArray();
        if(data.GuildDungeonTreasure is not { } state)
        {
            if(records.Length!=0 || data.Accounts.Any(account=>account.GuildDungeonTreasureRuleVersion is not null))throw new InvalidDataException("Treasure history or activation marker has no independent domain.");return;
        }
        if(state.Version!=Version || state.SourceSha256!=GuildDungeonCatalog.SourceSha256 || state.ActivatedAtMs<=0 || !Hex(state.ActivationBeforeSha256) || !Hex(state.ActivationSignature) ||
            !Hex(state.SeedHex) || state.SeedHex!=state.SeedHex.ToUpperInvariant() || state.Claims is null || state.Pools is null || state.ObservedAtMs<state.ActivatedAtMs || state.NextSequence!=checked((ulong)records.Length+1) ||
            data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null || roles.Any(account=>account.GuildDungeonTreasureRuleVersion!=Version) || data.Accounts.Any(account=>account.World is null && account.GuildDungeonTreasureRuleVersion is not null))throw new InvalidDataException("Treasure activation,seed,source,role or sequence is invalid.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(ActivationSignature(data,state))))throw new InvalidDataException("Treasure activation identity/seed differs from its independent authority signature.");
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,Convert.FromHexString(state.SeedHex));replay.ActivationSignature=state.ActivationSignature;
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var (key,record) in records.OrderBy(pair=>pair.Value.GuildDungeonTreasureReceipt?.Sequence))
        {
            ValidateCommitted(data,key,record);var r=record.GuildDungeonTreasureReceipt!;var poolKey=PoolKey(r.Expected.GuildId,r.BusinessDay,r.Chapter,r.Group);var pool=replay.Pools.GetValueOrDefault(poolKey);
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.ObservedAtMs || r.BeforeStateSha256!=Hash(replay) || replay.Claims.ContainsKey(ClaimKey(r.AccountId,r.BusinessDay,r.Chapter,r.Group)) || pool?.Positions.ContainsKey(r.Position)==true || Select(state,poolKey,r.Sequence,pool?.Used??new uint[5])!=r.Draw)throw new InvalidDataException("Treasure claim,position,RNG,clock or before-state chain differs.");
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            var publication=GuildResearchPublication.Read(GuildFeatureActionResponse.Parser.ParseFrom(r.Response).Grant)!;
            if(r.GuildLevel!=progress.Rule.Level || r.GuildLevel<Math.Max(2u,MinimumLevels.Value[r.Chapter]) ||
                !Killed(data,r.Expected.GuildId,r.BusinessDay,r.Chapter,r.Group,r.DungeonNextSequence,r.EconomyNextSequence,r.ResearchNextSequence) || publication.Entry.Guild.Level!=r.GuildLevel || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience)
                throw new InvalidDataException("Treasure source kill,qualification/publication differs from frozen three-domain prefixes.");
            Apply(replay,r);if(r.AfterStateSha256!=Hash(replay))throw new InvalidDataException("Treasure source transition differs from protected after-state.");
        }
        if(Hash(replay)!=Hash(state))throw new InvalidDataException("Treasure shared positions,inventory,personal claims and seed cannot be rebuilt from exact protected openings.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildDungeonTreasure is null)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var record in data.Operations.Values.Where(IsReceipt))
        {
            var r=record.GuildDungeonTreasureReceipt!;var input=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(input.World);
            var account=new AccountRecord { AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=input.World,PartnerState=input.Partners,NextHeroInstanceId=input.NextHero,NextEquipmentInstanceId=input.NextEquipment,HeartMethods=input.Heart,SoulCore=input.Core,Titles=input.Titles };
            var row=catalog.Value.TreasurePool(r.Chapter,r.Group)[checked((int)r.Draw.Tier-1)].Reward;rewards.Value.Validate([row]);
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),[row]);var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=GuildResearchPublication.Read(response.Grant)!;
            grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);
            if(r.GuildLevel<catalog.Value.Chapter(r.Chapter).MinimumGuildLevel || !grant.Equals(response.Grant) || !JsonSerializer.SerializeToUtf8Bytes(new[]{RewardJson(row)}).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(mutation.RootElement.GetProperty("rewards"))) || FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)throw new InvalidDataException("Treasure exact source reward,absolute assets,cursors or after-world cannot be rebuilt from BeforeGrant.");
        }
    }
}
