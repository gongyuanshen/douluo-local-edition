using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Mail.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;
namespace LocalEdition.Server;

public static class WorldBossGuildService
{
    public const string Version="WB-guild-v1";
    private static IEnumerable<KeyValuePair<string,OperationRecord>> Attacks(SaveData data)=>data.Operations.Where(x=>
        x.Value.ReceiptFormat==WorldBossService.ReceiptFormat && ExecuteFeatureActionRequest.Parser.ParseFrom(
            JsonSerializer.Deserialize<WorldBossOperationReceipt>(x.Value.Response)!.Request).Action=="world-attack");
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
        var members=data.Accounts.Where(x=>x.World is not null).Select(x=>(x.AccountId,Membership:GuildService.AuthorizationAt(data,x.AccountId,guildPrefix).Membership))
            .Where(x=>x.Membership.GuildId!=0).ToArray();
        return members.GroupBy(x=>x.Membership.GuildId).Select(group=>
        {
            var roster=group.OrderBy(x=>x.AccountId).ToArray();var guild=data.Guilds!.Guilds[group.Key];
            var honor=state.Contributions.Values.Where(x=>x.PeriodId==period && roster.Any(m=>m.AccountId==x.AccountId&&m.Membership==x.Membership))
                .Aggregate(0UL,(total,row)=>checked(total+row.Honor));
            return new WorldBossGuildRank(group.Key,guild.Name,guild.CreatedAtMs,honor,roster.Select(x=>x.AccountId).ToArray());
        }).Where(x=>x.Honor>0).OrderByDescending(x=>x.Honor).ThenBy(x=>x.CreatedAtMs).ThenBy(x=>x.GuildId).ToArray();
    }
    private static ulong PrefixAt(SaveData data,long at)=>GuildService.OrganizationSequenceBefore(data,at);
    public static void Settle(SaveData data,DateTimeOffset now,WorldBossCatalog catalog)
    {
        if(data.WorldBossGuild is not {} state)return;
        foreach(var period in data.WorldBosses!.Periods.Values.Where(x=>x.ClosesAtMs<=now.ToUnixTimeMilliseconds()&&x.ClosesAtMs>=state.ActivatedAtMs).OrderBy(x=>x.ClosesAtMs))
        {
            if(state.Settlements.ContainsKey(period.Id))continue;
            var prefix=PrefixAt(data,period.ClosesAtMs);var ranks=Ranked(data,period.Id,prefix);var awards=new List<WorldBossGuildAward>();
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
        var attacks=Attacks(data).ToDictionary(x=>x.Key,x=>x.Value);
        if(state.LegacyAttackKeys.Distinct().Count()!=state.LegacyAttackKeys.Length || state.LegacyAttackKeys.Any(x=>!attacks.ContainsKey(x)) ||
            !attacks.Keys.Except(state.LegacyAttackKeys).Order(StringComparer.Ordinal).SequenceEqual(state.Contributions.Keys.Order(StringComparer.Ordinal)))throw new InvalidDataException("Guild rank journal omitted or fabricated world attacks.");
        foreach(var (key,row) in state.Contributions)
        {
            var record=attacks[key];var r=JsonSerializer.Deserialize<WorldBossOperationReceipt>(record.Response)!;
            using var json=JsonDocument.Parse(ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response).ResultJson.Memory);
            if(row.OperationKey!=key || row.RecordHash!=FormationReceiptPolicy.RecordHash(record) || r.AtMs<state.ActivatedAtMs || row.PeriodId!=r.PeriodId || row.AccountId!=r.AccountId ||
                row.Membership!=GuildService.AuthorizationAt(data,r.AccountId,row.GuildNextSequence).Membership || row.Honor!=json.RootElement.GetProperty("honor").GetUInt64())throw new InvalidDataException("Guild rank contribution differs from original protected battle and organization prefix.");
        }
        foreach(var (key,row) in state.Settlements)
        {
            var period=data.WorldBosses.Periods[key];var expected=Ranked(data,key,row.GuildNextSequence);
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
