using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Mail.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public static class WorldBossGuildService
{
    public const string Version="WB-guild-v1";
    private static IEnumerable<(string Key,OperationRecord Record,WorldBossOperationReceipt Receipt)> Attacks(SaveData data)
    {
        foreach(var (key,record) in data.Operations)
        {
            if(record.ReceiptFormat!=WorldBossService.ReceiptFormat)continue;
            var receipt=JsonSerializer.Deserialize<WorldBossOperationReceipt>(record.Response)
                ?? throw new InvalidDataException("World Boss operation receipt is null.");
            if(ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request).Action=="world-attack")
                yield return (key,record,receipt);
        }
    }
    private static string Signature(SaveData data,WorldBossGuildWorldState state)
    {
        var copy=WorldBossService.Copy(state);copy.Signature="";
        return Convert.ToHexString(HMACSHA256.HashData((data.FormationReceiptAuthority??throw new InvalidDataException("Guild rank requires original authority.")).SigningKey,JsonSerializer.SerializeToUtf8Bytes(copy)));
    }
    private static void Seal(SaveData data)=>data.WorldBossGuild!.Signature=Signature(data,data.WorldBossGuild);
    public static void Activate(SaveData data,long at,string beforeHash)
    {
        if(data.WorldBossGuild is not null)throw new InvalidDataException("World Boss guild rank is already activated.");
        if(data.Guilds is null || data.WorldBosses is null || at<data.Guilds.ObservedAtMs || at<data.WorldBosses.ObservedAtMs ||
            at<=0 || beforeHash.Length!=64 || !beforeHash.All(char.IsAsciiHexDigit))throw new InvalidDataException("Guild rank requires current organization/world Boss and exact activation identity.");
        data.WorldBossGuild=new(){Version=Version,SourceSha256=WorldBossCatalog.ManifestSha256,ActivatedAtMs=at,ActivationBeforeSha256=beforeHash,
            LegacyAttackKeys=Attacks(data).Select(x=>x.Key).Order(StringComparer.Ordinal).ToArray()};
        foreach(var account in data.Accounts.Where(x=>x.World is not null))account.WorldBossGuildRuleVersion=Version;
        Seal(data);
    }
    public static void Capture(SaveData data,string key,OperationRecord operation)
    {
        if(data.WorldBossGuild is not {} state)return;
        var r=JsonSerializer.Deserialize<WorldBossOperationReceipt>(operation.Response)!;
        if(ExecuteFeatureActionRequest.Parser.ParseFrom(r.Request).Action!="world-attack")return;
        if(r.AtMs<state.ActivatedAtMs)throw new InvalidDataException("World Boss guild attack precedes activation.");
        var prefix=data.Guilds!.NextSequence;var membership=GuildService.AuthorizationAt(data,r.AccountId,prefix).Membership;
        using var body=JsonDocument.Parse(ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response).ResultJson.Memory);
        state.Contributions.Add(key,new(key,FormationReceiptPolicy.RecordHash(operation),r.PeriodId,r.AccountId,prefix,membership,body.RootElement.GetProperty("honor").GetUInt64()));
        Seal(data);
    }
    public static WorldBossGuildRank[] Ranked(SaveData data,string period,ulong guildPrefix)
    {
        if(data.WorldBossGuild is not {} state)return [];
        return Ranked(data,new GuildService.AuthorizationHistory(data,guildPrefix),guildPrefix,
            state.Contributions.Values.Where(row=>row.PeriodId==period));
    }

    private static WorldBossGuildRank[] Ranked(SaveData data,GuildService.AuthorizationHistory history,ulong guildPrefix,
        IEnumerable<WorldBossGuildContribution> contributions)
    {
        var members=history.RoleIds.Select(id=>(Id:id,Membership:history.At(id,guildPrefix).Membership))
            .Where(row=>row.Membership.GuildId!=0).ToDictionary(row=>row.Id,row=>row.Membership);
        var honor=new Dictionary<ulong,ulong>();
        foreach(var contribution in contributions)
            if(members.TryGetValue(contribution.AccountId,out var membership) && membership==contribution.Membership)
                honor[membership.GuildId]=checked(honor.GetValueOrDefault(membership.GuildId)+contribution.Honor);
        return members.GroupBy(row=>row.Value.GuildId).Select(group=>
        {
            var guild=data.Guilds!.Guilds[group.Key];
            return new WorldBossGuildRank(group.Key,guild.Name,guild.CreatedAtMs,honor.GetValueOrDefault(group.Key),group.Select(row=>row.Key).Order().ToArray());
        }).Where(x=>x.Honor>0).OrderByDescending(x=>x.Honor).ThenBy(x=>x.CreatedAtMs).ThenBy(x=>x.GuildId).ToArray();
    }
    private static ulong PrefixAt(SaveData data,long at)=>GuildService.OrganizationSequenceBefore(data,at);
    public static void Settle(SaveData data,DateTimeOffset now,WorldBossCatalog catalog)
    {
        if(data.WorldBossGuild is not {} state)return;
        GuildService.AuthorizationHistory? history=null;
        ILookup<string,WorldBossGuildContribution>? contributions=null;
        foreach(var period in data.WorldBosses!.Periods.Values.Where(x=>x.ClosesAtMs<=now.ToUnixTimeMilliseconds()&&x.ClosesAtMs>=state.ActivatedAtMs).OrderBy(x=>x.ClosesAtMs))
        {
            if(state.Settlements.ContainsKey(period.Id))continue;
            history??=new(data,data.Guilds!.NextSequence);
            contributions??=state.Contributions.Values.ToLookup(row=>row.PeriodId,StringComparer.Ordinal);
            var prefix=PrefixAt(data,period.ClosesAtMs);var ranks=Ranked(data,history,prefix,contributions[period.Id]);var awards=new List<WorldBossGuildAward>();
            foreach(var row in ranks.Take(3).Select((rank,i)=>(Row:rank,Rank:(uint)i+1)))
            foreach(var id in row.Row.Members)
            {
                var reward=catalog.GuildRankRewards[row.Rank];var account=WorldService.RequireAccount(data,id);var world=WorldService.ReadSavedWorld(account);
                var mailId=checked(world.Mailbox.Baseline.Mails.Select(x=>x.MailId).DefaultIfEmpty(0UL).Max()+1);
                var mail=new MailEntry {MailId=mailId,Category=MailCategory.Battle,Title="世界Boss宗门榜奖励",
                    Content=$"{period.Id} 宗门排名{row.Rank}，宗门荣誉{row.Row.Honor}。期末成员奖励长期保留。",CreatedAtMs=(ulong)period.ClosesAtMs,ExpiresAtMs=BeastService.PermanentRankMailExpiryMs};
                mail.Attachments.Add(new MailAttachment {RewardType=4,DefinitionId=reward,Quantity=1});world.Mailbox.Baseline.Mails.Add(mail);MailService.ValidateMailbox(world.Mailbox);account.World=world.ToByteArray();
                awards.Add(new(id,row.Row.GuildId,row.Rank,reward,mailId));
            }
            state.Settlements.Add(period.Id,new(period.Id,period.ClosesAtMs,prefix,ranks,awards.ToArray()));
        }
        Seal(data);
    }
    public static void Validate(SaveData data)
    {
        if(data.WorldBossGuild is not {} state)
        {if(data.Accounts.Any(x=>x.WorldBossGuildRuleVersion is not null))throw new InvalidDataException("Guild rank marker exists without its domain.");return;}
        if(state.Version!=Version || state.SourceSha256!=WorldBossCatalog.ManifestSha256 || state.ActivatedAtMs<=0 || state.ActivationBeforeSha256.Length!=64 ||
            !state.ActivationBeforeSha256.All(char.IsAsciiHexDigit) || state.Signature!=Signature(data,state) || data.Guilds is null || data.WorldBosses is null ||
            data.Accounts.Any(x=>x.World is not null&&x.WorldBossGuildRuleVersion!=Version))throw new InvalidDataException("World Boss guild rank lost source, activation, role marker or HMAC.");
        var legacyKeys=state.LegacyAttackKeys.ToHashSet(StringComparer.Ordinal);
        if(legacyKeys.Count!=state.LegacyAttackKeys.Length)
            throw new InvalidDataException("Guild rank journal omitted or fabricated world attacks.");
        var validated=0;
        GuildService.AuthorizationHistory? history=null;
        foreach(var (key,record,r) in Attacks(data))
        {
            if(legacyKeys.Remove(key))continue;
            if(!state.Contributions.TryGetValue(key,out var row))
                throw new InvalidDataException("Guild rank journal omitted or fabricated world attacks.");
            history??=new(data,data.Guilds.NextSequence);
            using var json=JsonDocument.Parse(ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response).ResultJson.Memory);
            if(row.OperationKey!=key || row.RecordHash!=FormationReceiptPolicy.RecordHash(record) || r.AtMs<state.ActivatedAtMs || row.PeriodId!=r.PeriodId || row.AccountId!=r.AccountId ||
                row.Membership!=history.At(r.AccountId,row.GuildNextSequence).Membership || row.Honor!=json.RootElement.GetProperty("honor").GetUInt64())throw new InvalidDataException("Guild rank contribution differs from original protected battle and organization prefix.");
            validated++;
        }
        if(legacyKeys.Count!=0 || validated!=state.Contributions.Count)
            throw new InvalidDataException("Guild rank journal omitted or fabricated world attacks.");
        ILookup<string,WorldBossGuildContribution>? contributions=null;
        foreach(var (key,row) in state.Settlements)
        {
            history??=new(data,data.Guilds.NextSequence);
            contributions??=state.Contributions.Values.ToLookup(contribution=>contribution.PeriodId,StringComparer.Ordinal);
            var period=data.WorldBosses.Periods[key];var expected=Ranked(data,history,row.GuildNextSequence,contributions[key]);
            if(row.PeriodId!=key || row.ClosesAtMs!=period.ClosesAtMs || !period.Settled || row.GuildNextSequence!=PrefixAt(data,row.ClosesAtMs) ||
                JsonSerializer.Serialize(expected.Select(x=>new{x.GuildId,x.CreatedAtMs,x.Honor,x.Members}))!=JsonSerializer.Serialize(row.Ranks.Select(x=>new{x.GuildId,x.CreatedAtMs,x.Honor,x.Members})))throw new InvalidDataException("Guild rank settlement differs from its historical member/score snapshot.");
            var recipients=expected.Take(3).SelectMany((rank,i)=>rank.Members.Select(id=>(Id:id,Guild:rank.GuildId,Rank:(uint)i+1,Item:40151u+(uint)i))).ToArray();
            if(!recipients.SequenceEqual(row.Awards.Select(x=>(x.AccountId,x.GuildId,x.Rank,x.ItemId))))throw new InvalidDataException("Guild rank rewards differ from source top-three boxes or member roster.");
            foreach(var award in row.Awards)
            {
                var mail=WorldService.ReadSavedWorld(WorldService.RequireAccount(data,award.AccountId)).Mailbox.Baseline.Mails.Single(x=>x.MailId==award.MailId);
                if(mail.CreatedAtMs!=(ulong)row.ClosesAtMs || mail.ExpiresAtMs!=BeastService.PermanentRankMailExpiryMs || mail.Attachments.Count!=1 || mail.Attachments[0].RewardType!=4 ||
                    mail.Attachments[0].DefinitionId!=award.ItemId || mail.Attachments[0].Quantity!=1)throw new InvalidDataException("Guild rank actual mail differs from its immutable award.");
            }
        }
        if(data.WorldBosses.Periods.Values.Any(x=>x.Settled&&x.ClosesAtMs>=state.ActivatedAtMs&&!state.Settlements.ContainsKey(x.Id)))throw new InvalidDataException("A settled world Boss period omitted its guild settlement.");
    }
}
