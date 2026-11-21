using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record SeaTrialPublication(uint Command,WorldPublicationStamp Stamp,EnterWorldResponse World,IMessage Body);

// A finite extension on the existing trial messages, using the same store publication
// identity/sequence and existing world blocks. Frozen economic receipts stay unchanged.
public static class SeaTrialProtocol
{
    public const int Field=19007;
    public const string Version="sea-trial-six-world-blocks-v1";
    public static byte[] Stamp(IMessage body,uint command,EnterWorldResponse world,WorldPublicationStamp stamp)
    {
        RequireBody(body,command);
        if(stamp.AccountId==0||world.Profile.Baseline.Role.PlayerId!=stamp.AccountId)
            throw new InvalidDataException("Trial publication has another actual owner.");
        var raw=Without(body.ToByteArray(),false);var snapshot=Snapshot(world);ResourceRecovery.Validate(snapshot);
        using var payload=new MemoryStream();using(var writer=new CodedOutputStream(payload,true))
        {
            void Text(int field,string value){writer.WriteTag(field,WireFormat.WireType.LengthDelimited);writer.WriteString(value);}
            void Number(int field,ulong value){writer.WriteTag(field,WireFormat.WireType.Varint);writer.WriteUInt64(value);}
            Text(1,Version);Number(2,command);Number(3,stamp.AccountId);Text(4,SeaTrialCatalog.ManifestSha256);
            Text(5,stamp.ActivationId);Number(6,stamp.CommitSequence);Text(7,FormationReceiptPolicy.Hash(raw));
            writer.WriteTag(8,WireFormat.WireType.LengthDelimited);writer.WriteBytes(ByteString.CopyFrom(snapshot.ToByteArray()));writer.Flush();
        }
        using var stream=new MemoryStream();stream.Write(raw);using(var writer=new CodedOutputStream(stream,true))
        {writer.WriteTag(Field,WireFormat.WireType.LengthDelimited);writer.WriteBytes(ByteString.CopyFrom(payload.ToArray()));writer.Flush();}
        HeartMethodProtocol.RequireFrameSize(stream.Length);return stream.ToArray();
    }
    public static SeaTrialPublication Read(IMessage response,uint command,ulong accountId)
    {
        RequireBody(response,command);var raw=response.ToByteArray();byte[]? marker=null;using(var reader=new CodedInputStream(raw))
        {
            uint tag;while((tag=reader.ReadTag())!=0)
            {
                if(WireFormat.GetTagFieldNumber(tag)!=Field){reader.SkipLastField();continue;}
                if(marker is not null||WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Trial publication marker is duplicate or has another wire type.");
                marker=reader.ReadBytes().ToByteArray();
            }
        }
        if(marker is null)throw new InvalidDataException("Trial response lacks its required full publication.");
        var text=new Dictionary<int,string>();var numbers=new Dictionary<int,ulong>();byte[]? world=null;var seen=new HashSet<int>();
        using(var reader=new CodedInputStream(marker))
        {
            uint tag;while((tag=reader.ReadTag())!=0)
            {
                var field=WireFormat.GetTagFieldNumber(tag);if(!seen.Add(field))throw new InvalidDataException("Trial publication repeats a field.");
                if(field is 1 or 4 or 5 or 7)
                {
                    if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.LengthDelimited)throw new InvalidDataException("Trial publication text has another wire type.");
                    text.Add(field,reader.ReadString());
                }
                else if(field is 2 or 3 or 6)
                {
                    if(WireFormat.GetTagWireType(tag)!=WireFormat.WireType.Varint)throw new InvalidDataException("Trial publication number has another wire type.");
                    numbers.Add(field,reader.ReadUInt64());
                }
                else if(field==8&&WireFormat.GetTagWireType(tag)==WireFormat.WireType.LengthDelimited)world=reader.ReadBytes().ToByteArray();
                else throw new InvalidDataException("Trial publication contains an unregistered field or wire type.");
            }
        }
        var clean=Without(raw,true);
        if(!seen.Order().SequenceEqual(Enumerable.Range(1,8))||text[1]!=Version||text[4]!=SeaTrialCatalog.ManifestSha256||
            numbers[2]!=command||numbers[3]!=accountId||accountId==0||!WorldPublicationPolicy.IsActivationId(text[5])||text[7]!=FormationReceiptPolicy.Hash(clean))
            throw new InvalidDataException("Trial publication complete source, command, account, activation or response identity differs.");
        var snapshot=EnterWorldResponse.Parser.ParseFrom(world!);
        if(snapshot.Profile?.Baseline?.Role?.PlayerId!=accountId||snapshot.Inventory?.Baseline is null||snapshot.Wallet?.Baseline is null||
            snapshot.Formation?.Baseline is null||snapshot.Ready is null||snapshot.Heroes.Count==0||snapshot.Heroes.Any(row=>row.BaselineChunk is null)||snapshot.StageProgress.Count==0||
            snapshot.StageProgress.Any(row=>row.BaselineChunk is null)||!snapshot.Equals(Snapshot(snapshot)))
            throw new InvalidDataException("Trial publication has partial or foreign world domains.");
        ResourceRecovery.Validate(snapshot);
        return new(command,new(text[5],numbers[6],accountId),snapshot,response.Descriptor.Parser.ParseFrom(clean));
    }
    private static EnterWorldResponse Snapshot(EnterWorldResponse world)
    {
        var result=new EnterWorldResponse{Profile=world.Profile.Clone(),Inventory=world.Inventory.Clone(),Wallet=world.Wallet.Clone(),Formation=world.Formation.Clone(),Ready=world.Ready.Clone()};
        result.Heroes.Add(world.Heroes.Select(row=>row.Clone()));result.StageProgress.Add(world.StageProgress.Select(row=>row.Clone()));return result;
    }
    private static byte[] Without(byte[] raw,bool remove)
    {
        using var source=new CodedInputStream(raw);using var clean=new MemoryStream();var count=0;
        while(!source.IsAtEnd)
        {
            var start=source.Position;var tag=source.ReadTag();source.SkipLastField();
            if(WireFormat.GetTagFieldNumber(tag)==Field)
            {
                if(!remove||++count>1)throw new InvalidDataException("Trial publication may not silently replace or duplicate an existing marker.");
                continue;
            }
            clean.Write(raw,checked((int)start),checked((int)(source.Position-start)));
        }
        return clean.ToArray();
    }
    private static void RequireBody(IMessage body,uint command)
    {
        var valid=command switch
        {
            33=>body is DLHH.Protocol.Battle.V1.BattleResult,
            67=>body is DLHH.Protocol.Dungeon.V1.ClaimDungeonBoxResponse,
            180=>body is DLHH.Protocol.Dungeon.V1.GetDungeonChapterViewResponse,
            191=>body is DLHH.Protocol.SeaTrial.V1.GetSeaTrialShopResponse,
            192=>body is DLHH.Protocol.SeaTrial.V1.GetSeaTrialPassRecordResponse,
            193=>body is DLHH.Protocol.SeaTrial.V1.PurchaseSeaTrialProductResponse,
            236=>body is DLHH.Protocol.Task.V1.GetTaskViewResponse,
            237=>body is DLHH.Protocol.Task.V1.ClaimTaskRewardResponse,
            _=>false
        };
        if(!valid)throw new InvalidDataException("Trial publication command and exact response type differ.");
    }
}
