using DLHH.Protocol.Battle.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SoulCoreBattleBase(string Version,string SourceSha256,ulong AccountId,ulong Sequence,uint BaseId,uint ResourceId)
{
    public const string CurrentVersion="soul-core-battle-base-v1";
    internal static SoulCoreBattleBase? Capture(AccountRecord account,SoulCoreCatalog catalog)
    {
        if(account.SoulCore is not {} core)return null;
        catalog.CombatAttributes(SoulCoreService.CombatContext(core)!);
        return new(CurrentVersion,SoulCoreCatalog.SourceSha256,account.AccountId,core.Sequence,core.BattleBaseId,catalog.Bases[core.BattleBaseId].Resource);
    }
    public void Validate()
    {
        var expected=BaseId switch{1001=>0u,1002=>70002u,1003=>70003u,1004=>70004u,_=>throw new InvalidDataException("Unknown exact source Core battle base.")};
        if(Version!=CurrentVersion||SourceSha256!=SoulCoreCatalog.SourceSha256||AccountId==0||ResourceId!=expected)
            throw new InvalidDataException("Core actor base source, account, version or resource differs.");
    }
    public string Path(bool enemy,bool highlighted)
    {
        Validate();return ResourceId!=0?"shenhe/zhandoudizuo/"+ResourceId+".png":"battle/"+(enemy?"difang":"wofang")+"dizuo"+(highlighted?"_faguang":"")+".png";
    }
}

public static class SoulCoreBattleBaseProtocol
{
    public const int Field=19004;
    public static BattleActorBaseline Stamp(BattleActorBaseline actor,SoulCoreBattleBase? profile)
    {
        if(profile is null)return actor;profile.Validate();if(actor.Kind==(BattleActorKind)3)throw new InvalidDataException("Hidden weapon cannot carry a hero Core base capsule.");
        using var payload=new MemoryStream();using(var output=new CodedOutputStream(payload,true))
        {
            output.WriteTag(1,WireFormat.WireType.LengthDelimited);output.WriteString(profile.Version);
            output.WriteTag(2,WireFormat.WireType.LengthDelimited);output.WriteString(profile.SourceSha256);
            output.WriteTag(3,WireFormat.WireType.Varint);output.WriteUInt64(profile.AccountId);
            output.WriteTag(4,WireFormat.WireType.Varint);output.WriteUInt64(profile.Sequence);
            output.WriteTag(5,WireFormat.WireType.Varint);output.WriteUInt32(profile.BaseId);
            output.WriteTag(6,WireFormat.WireType.Varint);output.WriteUInt32(profile.ResourceId);output.Flush();
        }
        using var stream=new MemoryStream();stream.Write(actor.ToByteArray());using(var output=new CodedOutputStream(stream,true))
        {output.WriteTag(Field,WireFormat.WireType.LengthDelimited);output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));output.Flush();}
        return BattleActorBaseline.Parser.ParseFrom(stream.ToArray());
    }
    public static SoulCoreBattleBase? Read(BattleActorBaseline actor)
    {
        byte[]? payload=null;using(var input=new CodedInputStream(actor.ToByteArray())){uint tag;while((tag=input.ReadTag())!=0)
        {if(WireFormat.GetTagFieldNumber(tag)!=Field){input.SkipLastField();continue;}if(tag!=WireFormat.MakeTag(Field,WireFormat.WireType.LengthDelimited)||payload is not null)throw new InvalidDataException("Core actor base capsule is duplicated or has another wire type.");payload=input.ReadBytes().ToByteArray();}}
        if(payload is null)return null;
        using var data=new CodedInputStream(payload);var seen=new HashSet<uint>();string? version=null,source=null;ulong owner=0,sequence=0;uint id=0,resource=0,field;
        while((field=data.ReadTag())!=0){if(!seen.Add(field))throw new InvalidDataException("Core actor base capsule has a duplicate field.");switch(field)
        {case 10:version=data.ReadString();break;case 18:source=data.ReadString();break;case 24:owner=data.ReadUInt64();break;case 32:sequence=data.ReadUInt64();break;case 40:id=data.ReadUInt32();break;case 48:resource=data.ReadUInt32();break;default:throw new InvalidDataException("Core actor base capsule has an unknown field or wire type.");}}
        if(seen.Count!=6)throw new InvalidDataException("Core actor base capsule is incomplete.");var result=new SoulCoreBattleBase(version!,source!,owner,sequence,id,resource);result.Validate();if(actor.Kind==(BattleActorKind)3)throw new InvalidDataException("Hidden weapon cannot carry a hero Core base capsule.");return result;
    }
}
