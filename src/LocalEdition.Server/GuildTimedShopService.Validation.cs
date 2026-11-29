using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildTimedShopService
{
    private static bool Hex(string? value)=>value is { Length:64 } && value.All(char.IsAsciiHexDigit);
    public static void ValidateOperationSource(OperationRecord operation,ushort command)
    {
        if(IsReceipt(operation) && (command!=234 || operation.ReceiptFormat!=Version || operation.GuildTimedShopReceipt?.Command!=234))
            throw new InvalidDataException("Timed shop234 requires its complete independent protected source receipt.");
    }
    public static void ValidateCommitted(SaveData data,string key,OperationRecord operation)
    {
        var r=operation.GuildTimedShopReceipt??throw new InvalidDataException("Missing protected timed shop receipt.");ValidateOperationSource(operation,r.Command);
        if(r.Version!=Version || r.SourceSha256!=GuildTimedShopCatalog.SourceSha256 || r.AccountId==0 || r.Sequence==0 || r.AtMs<=0 ||
            r.PlayerLevel is <38 or >180 || r.GuildLevel is <1 or >10 || r.Expected is null || r.Expected.GuildId==0 || r.Expected.MembershipGeneration==0 ||
            r.Request is null || r.Response is null || !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) || !Hex(r.AfterWorldSha256) || !Hex(r.AfterPartnersSha256) ||
            r.BeforeGrant is null || r.BeforeGrant.World is null || r.BeforeGrant.Partners is null || r.Draws is not { Length:19 } ||
            operation.CommittedAtMs!=r.AtMs || operation.RequestSha256!=FormationReceiptPolicy.Hash(r.Request) || !operation.Response.AsSpan().SequenceEqual(r.Response) ||
            data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            r.EconomyNextSequence is 0 || r.EconomyNextSequence>data.GuildEconomy.NextSequence ||
            r.ResearchNextSequence is 0 || r.ResearchNextSequence>data.GuildResearch.NextSequence ||
            r.DungeonNextSequence is 0 || r.DungeonNextSequence>data.GuildDungeon.NextSequence ||
            !data.Accounts.Any(account=>account.AccountId==r.AccountId && account.World is not null) || data.Guilds is null ||
            !data.Guilds.MembershipHistory.Any(period=>period.AccountId==r.AccountId && period.GuildId==r.Expected.GuildId && period.Generation==r.Expected.MembershipGeneration && period.JoinedAtMs<=r.AtMs && (period.LeftAtMs is null || period.LeftAtMs>=r.AtMs)))
            throw new InvalidDataException("Timed receipt lost exact source,role,membership,three income prefixes,clock or state inputs.");
        var request=GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
        try { Request(request,r.Expected); }catch(CommandRejectedException error) { throw new InvalidDataException("Committed timed request is not canonical.",error); }
        var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);
        var publication=response.Grant is null?null:GuildResearchPublication.Read(response.Grant);
        var offer=GuildTimedShopCatalog.Shared.Offers.GetValueOrDefault(r.SourceId)??throw new InvalidDataException("Timed receipt source row is absent.");
        var before=EnterWorldResponse.Parser.ParseFrom(r.BeforeGrant.World);
        if(key!=Key(r.AccountId,request.OpId) || request.TargetId!=RuntimeId(r.WindowSequence,r.SourceId) || Window(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs)).Sequence!=r.WindowSequence ||
            response.Replayed || response.JsonPayload.IsEmpty || response.Grant is null || GuildProtocol.Read(response)!=r.Expected ||
            response.Grant.Rewards.Count!=1 || !response.Grant.Rewards[0].Equals(offer.Reward) || publication is null || publication.OwnerId!=r.AccountId || publication.Expected!=r.Expected ||
            before.Profile.Baseline.Role.PlayerId!=r.AccountId || before.Profile.Baseline.Role.Level!=r.PlayerLevel || before.Ready.ServerTimeMs>(ulong)r.AtMs ||
            before.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3).Balance<offer.Cost.Quantity ||
            response.Grant.CurrencyBalances.Single(row=>row.CurrencyId==3).Balance!=before.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3).Balance-offer.Cost.Quantity)
            throw new InvalidDataException("Timed exact quotation,source reward,actual diamond debit,grant or original response differs.");
        using var mutation=JsonDocument.Parse(response.JsonPayload.Memory);
        if(mutation.RootElement.GetProperty("version").GetUInt64()!=r.Sequence || mutation.RootElement.GetProperty("idempotency_replayed").GetBoolean())
            throw new InvalidDataException("Timed receipt mutation does not identify its real commit.");
    }
    public static void ValidateState(SaveData data)
    {
        var records=data.Operations.Where(pair=>IsReceipt(pair.Value)).ToArray();var roles=data.Accounts.Where(account=>account.World is not null).ToArray();
        if(data.GuildTimedShop is not { } state)
        {
            if(records.Length!=0 || data.Accounts.Any(account=>account.GuildTimedShopRuleVersion is not null))throw new InvalidDataException("Timed history or activation marker has no independent domain.");
            return;
        }
        if(state.Version!=Version || state.SourceSha256!=GuildTimedShopCatalog.SourceSha256 || state.ActivatedAtMs<=0 || !Hex(state.ActivationBeforeSha256) ||
            state.SeedHex is not { Length:64 } || !state.SeedHex.All(char.IsAsciiHexDigit) || state.SeedHex!=state.SeedHex.ToUpperInvariant() || !Hex(state.ActivationSignature) ||
            state.PublicCounts is null || state.PersonalCounts is null || state.ObservedAtMs<state.ActivatedAtMs || state.NextSequence!=checked((ulong)records.Length+1) ||
            data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null || data.GuildDungeon is null ||
            roles.Any(account=>account.GuildTimedShopRuleVersion!=Version) || data.Accounts.Any(account=>account.World is null && account.GuildTimedShopRuleVersion is not null))
            throw new InvalidDataException("Timed shop activation,source,seed,role or sequence is invalid.");
        if(!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(state.ActivationSignature),Convert.FromHexString(ActivationSignature(data,state))))
            throw new InvalidDataException("Timed activation identity/seed differs from its independent authority signature.");
        var replay=NewState(state.ActivatedAtMs,state.ActivationBeforeSha256,Convert.FromHexString(state.SeedHex));replay.ActivationSignature=state.ActivationSignature;
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        foreach(var (key,record) in records.OrderBy(pair=>pair.Value.GuildTimedShopReceipt?.Sequence))
        {
            ValidateCommitted(data,key,record);var r=record.GuildTimedShopReceipt!;
            if(r.Sequence!=replay.NextSequence || r.AtMs<replay.ObservedAtMs || r.BeforeStateSha256!=Hash(replay) || !Select(state,r.Expected.GuildId,r.WindowSequence).SequenceEqual(r.Draws) || !r.Draws.Any(draw=>draw.SourceId==r.SourceId))
                throw new InvalidDataException("Timed source RNG,mapping,clock or before-state chain differs.");
            var offer=GuildTimedShopCatalog.Shared.Offers[r.SourceId];
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.DungeonNextSequence,warBound,research);
            var publication=GuildResearchPublication.Read(GuildFeatureActionResponse.Parser.ParseFrom(r.Response).Grant)!;
            if(r.GuildLevel!=progress.Rule.Level || r.GuildLevel<offer.GuildLevel || publication.Entry.Guild.Level!=r.GuildLevel || publication.Entry.Guild.Experience!=progress.Experience || publication.Entry.Guild.MaximumExperience!=progress.Rule.MaximumExperience)
                throw new InvalidDataException("Timed source qualification/publication differs from the frozen three-domain actual income prefix.");
            var publicKey=CountKey(r.Expected.GuildId,r.WindowSequence,r.SourceId);var personalKey=CountKey(r.AccountId,r.WindowSequence,r.SourceId);
            if(r.PublicBefore!=replay.PublicCounts.GetValueOrDefault(publicKey) || r.PersonalBefore!=replay.PersonalCounts.GetValueOrDefault(personalKey) || r.PublicBefore>=offer.PublicLimit || r.PersonalBefore>=offer.PersonalLimit)
                throw new InvalidDataException("Timed shared/personal stock was reset,exceeded or detached across guild membership.");
            replay.PublicCounts[publicKey]=checked(r.PublicBefore+1);replay.PersonalCounts[personalKey]=checked(r.PersonalBefore+1);replay.NextSequence=checked(r.Sequence+1);replay.ObservedAtMs=r.AtMs;
            if(r.AfterStateSha256!=Hash(replay))throw new InvalidDataException("Timed source transition differs from its protected after-state.");
        }
        if(Hash(replay)!=Hash(state))throw new InvalidDataException("Timed current seed/mapping/stock cannot be rebuilt from all exact protected purchases.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);if(data.GuildTimedShop is null)return;FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var record in data.Operations.Values.Where(IsReceipt))
        {
            var r=record.GuildTimedShopReceipt!;var input=r.BeforeGrant;var world=EnterWorldResponse.Parser.ParseFrom(input.World);
            var account=new AccountRecord { AccountId=r.AccountId,Username="source-rebuild",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",
                World=input.World,PartnerState=input.Partners,NextHeroInstanceId=input.NextHero,NextEquipmentInstanceId=input.NextEquipment,
                HeartMethods=input.Heart, SoulCore=input.Core,Titles=input.Titles };
            var offer=GuildTimedShopCatalog.Shared.Offers[r.SourceId];rewards.Value.Validate([offer.Reward]);
            world.Wallet.Baseline.Currencies.Single(row=>row.CurrencyId==3).Balance-=offer.Cost.Quantity;
            var grant=rewards.Value.Grant(account,world,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs),[offer.Reward]);
            var response=GuildFeatureActionResponse.Parser.ParseFrom(r.Response);var publication=GuildResearchPublication.Read(response.Grant)!;
            grant=GuildResearchPublication.Stamp(grant,publication.Entry,r.AccountId,world.Formation.Baseline.CombatPower);
            if(!grant.Equals(response.Grant) || FormationReceiptPolicy.Hash(world.ToByteArray())!=r.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!)!=r.AfterPartnersSha256 || account.NextHeroInstanceId!=r.AfterNextHero || account.NextEquipmentInstanceId!=r.AfterNextEquipment)
                throw new InvalidDataException("Timed real acquisition grant,absolute assets,cursors or after-world cannot be rebuilt from its exact source inputs.");
        }
    }
}
