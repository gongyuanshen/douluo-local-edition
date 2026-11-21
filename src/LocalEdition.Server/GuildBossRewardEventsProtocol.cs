using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed record GuildBossRewardEvents(ulong OwnerId,bool Enabled,IReadOnlyList<GuildBossPendingReward> Pending);
public static class GuildBossRewardEventsProtocol
{
    public const int Field=19018;
    public const string Schema="guild-boss-reward-events-v1";
    public static GuildBossState Bind(GuildBossState state,ulong owner,bool enabled,IReadOnlyList<GuildBossPendingReward> rows)
    {
        var value=new GuildBossRewardEvents(owner,enabled,rows);Validate(value);var(clean,_)=Separate(state);using var stream=new MemoryStream();stream.Write(clean);
        using(var output=new CodedOutputStream(stream,true)){output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(Payload(value)));output.Flush();}
        return GuildBossState.Parser.ParseFrom(stream.ToArray());
    }
    public static GuildBossRewardEvents Read(GuildBossState state)
    {
        var(_,payload)=Separate(state);if(payload is null)throw Invalid();using var input=new CodedInputStream(payload);
        if(input.ReadTag()!=10 || input.ReadString()!=Schema || input.ReadTag()!=18 || input.ReadString()!=GuildBossCatalog.SourceSha256 || input.ReadTag()!=24)throw Invalid();var owner=input.ReadUInt64();if(input.ReadTag()!=32)throw Invalid();var enabled=input.ReadBool();var rows=new List<GuildBossPendingReward>();uint tag;
        while((tag=input.ReadTag())!=0)
        {
            if(tag!=42)throw Invalid();using var row=new CodedInputStream(input.ReadBytes().ToByteArray());if(row.ReadTag()!=10)throw Invalid();var eventId=row.ReadString();if(row.ReadTag()!=16)throw Invalid();var guild=row.ReadUInt64();if(row.ReadTag()!=24)throw Invalid();var generation=row.ReadUInt64();if(row.ReadTag()!=32)throw Invalid();var rank=row.ReadUInt32();if(row.ReadTag()!=40)throw Invalid();var damage=row.ReadUInt64();var rewards=new List<ResourceRewardSummary>();
            while((tag=row.ReadTag())!=0){if(tag!=50)throw Invalid();rewards.Add(ResourceRewardSummary.Parser.ParseFrom(row.ReadBytes()));}rows.Add(new(eventId,guild,generation,rank,damage,rewards));
        }
        var value=new GuildBossRewardEvents(owner,enabled,rows);Validate(value);if(!payload.AsSpan().SequenceEqual(Payload(value)))throw Invalid();return value;
    }
    private static void Validate(GuildBossRewardEvents value)
    {
        if(value.OwnerId==0 || !value.Enabled && value.Pending.Count!=0 || value.Pending.Select(row=>row.EventId).Distinct(StringComparer.Ordinal).Count()!=value.Pending.Count || !value.Pending.Select(row=>row.EventId).SequenceEqual(value.Pending.Select(row=>row.EventId).Order(StringComparer.Ordinal)))throw Invalid();
        foreach(var row in value.Pending){_=GuildBossRewardService.BusinessDay(row.EventId);if(row.GuildId==0 || row.MembershipGeneration==0 || row.Rank is <1 or >100 || row.Rewards.Count==0 || row.Rewards.Any(reward=>reward.Quantity==0 || !reward.Equals(new ResourceRewardSummary {RewardType=reward.RewardType,DefinitionId=reward.DefinitionId,Quantity=reward.Quantity})))throw Invalid();}
    }
    private static byte[] Payload(GuildBossRewardEvents value)
    {
        using var stream=new MemoryStream();using var output=new CodedOutputStream(stream,true);output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString(Schema);output.WriteTag(2,WireFormat.WireType.LengthDelimited);output.WriteString(GuildBossCatalog.SourceSha256);output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(value.OwnerId);output.WriteTag(4,WireFormat.WireType.Varint);output.WriteBool(value.Enabled);
        foreach(var pending in value.Pending)
        {
            using var rowStream=new MemoryStream();using(var row=new CodedOutputStream(rowStream,true)){row.WriteTag(1,WireFormat.WireType.LengthDelimited);row.WriteString(pending.EventId);row.WriteTag(2,WireFormat.WireType.Varint);row.WriteUInt64(pending.GuildId);row.WriteTag(3,WireFormat.WireType.Varint);row.WriteUInt64(pending.MembershipGeneration);row.WriteTag(4,WireFormat.WireType.Varint);row.WriteUInt32(pending.Rank);row.WriteTag(5,WireFormat.WireType.Varint);row.WriteUInt64(pending.Damage);foreach(var reward in pending.Rewards){row.WriteTag(6,WireFormat.WireType.LengthDelimited);row.WriteBytes(reward.ToByteString());}row.Flush();}output.WriteTag(5,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(rowStream.ToArray()));
        }
        output.Flush();return stream.ToArray();
    }
    private static(byte[] Clean,byte[]? Payload) Separate(GuildBossState state)
    {
        var raw=state.ToByteArray();using var input=new CodedInputStream(raw);using var clean=new MemoryStream();byte[]? payload=null;
        while(!input.IsAtEnd){var start=input.Position;var tag=input.ReadTag();if(WireFormat.GetTagFieldNumber(tag)==Field){if(payload is not null || tag!=WireFormat.MakeTag(Field,WireFormat.WireType.LengthDelimited))throw Invalid();payload=input.ReadBytes().ToByteArray();}else{input.SkipLastField();clean.Write(raw,(int)start,(int)(input.Position-start));}}return(clean.ToArray(),payload);
    }
    private static InvalidDataException Invalid()=>new("Boss state requires canonical19018 guild-boss-reward-events-v1 source/owner/enabled/ordered actual pending events.");
}
