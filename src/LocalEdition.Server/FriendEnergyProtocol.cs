using DLHH.Protocol.Social.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record FriendEnergyPublication(uint Command, WorldPublicationStamp Stamp, EnterWorldResponse World, TaskView Tasks, IMessage Body);
public static class FriendEnergyProtocol
{
    public const int Field = 19011;
    public const string Version = "friend-energy-full-publication-v1";
    public static byte[] Stamp(IMessage response, uint command, EnterWorldResponse world, TaskView tasks, WorldPublicationStamp stamp)
    {
        RequireBody(response, command); var (plain, old) = Separate(response);
        if (old is not null || stamp.AccountId == 0 || world.Profile.Baseline.Role.PlayerId != stamp.AccountId)
            throw new InvalidDataException("Friend publication already stamped or has another actual owner.");
        var snapshot = Snapshot(world); ResourceRecovery.Validate(snapshot); ValidateDay(snapshot, tasks);
        using var payload = new MemoryStream(); using (var output = new CodedOutputStream(payload, true))
        {
            void Text(int id, string value) { output.WriteTag(id, WireFormat.WireType.LengthDelimited); output.WriteString(value); }
            void Number(int id, ulong value) { output.WriteTag(id, WireFormat.WireType.Varint); output.WriteUInt64(value); }
            void Bytes(int id, byte[] value) { output.WriteTag(id, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(value)); }
            Text(1, Version); Number(2, command); Number(3, stamp.AccountId); Text(4, FriendEnergyMigration.Version);
            Text(5, stamp.ActivationId); Number(6, stamp.CommitSequence); Text(7, FormationReceiptPolicy.Hash(plain));
            Bytes(8, snapshot.ToByteArray()); Bytes(9, tasks.ToByteArray()); output.Flush();
        }
        using var result = new MemoryStream(); result.Write(plain);
        using (var output = new CodedOutputStream(result, true)) { output.WriteTag(Field, WireFormat.WireType.LengthDelimited); output.WriteBytes(ByteString.CopyFrom(payload.ToArray())); output.Flush(); }
        HeartMethodProtocol.RequireFrameSize(result.Length); return result.ToArray();
    }
    public static FriendEnergyPublication Read(IMessage response, uint command, ulong accountId)
    {
        RequireBody(response, command); var (plain, payload) = Separate(response);
        if (payload is null) throw new InvalidDataException("Friend response lacks its required complete publication.");
        var text = new Dictionary<int,string>(); var number = new Dictionary<int,ulong>(); var bytes = new Dictionary<int,byte[]>(); var seen = new HashSet<int>();
        using(var input = new CodedInputStream(payload))
        {
            uint tag; while((tag = input.ReadTag()) != 0)
            {
                var id = WireFormat.GetTagFieldNumber(tag); var wire = WireFormat.GetTagWireType(tag);
                if(!seen.Add(id)) throw new InvalidDataException("Duplicate friend publication field.");
                if(id is 1 or 4 or 5 or 7 && wire == WireFormat.WireType.LengthDelimited) text.Add(id,input.ReadString());
                else if(id is 2 or 3 or 6 && wire == WireFormat.WireType.Varint) number.Add(id,input.ReadUInt64());
                else if(id is 8 or 9 && wire == WireFormat.WireType.LengthDelimited) bytes.Add(id,input.ReadBytes().ToByteArray());
                else throw new InvalidDataException("Unknown friend publication field or wire type.");
            }
        }
        if(!seen.Order().SequenceEqual(Enumerable.Range(1,9)) || text[1] != Version || text[4] != FriendEnergyMigration.Version ||
            number[2] != command || number[3] != accountId || accountId == 0 || !WorldPublicationPolicy.IsActivationId(text[5]) || text[7] != FormationReceiptPolicy.Hash(plain))
            throw new InvalidDataException("Friend publication lost exact source, owner, command, identity or original-body hash.");
        var world = EnterWorldResponse.Parser.ParseFrom(bytes[8]); var tasks = TaskView.Parser.ParseFrom(bytes[9]);
        if(world.Profile?.Baseline?.Role?.PlayerId != accountId || world.Inventory?.Baseline is null || world.Wallet?.Baseline is null || world.Formation?.Baseline is null ||
            world.Ready is null || world.Social is null || world.Heroes.Count == 0 || world.StageProgress.Count == 0 || !world.Equals(Snapshot(world)))
            throw new InvalidDataException("Friend publication has incomplete or foreign domains.");
        ResourceRecovery.Validate(world); ValidateDay(world,tasks);
        return new(command,new(text[5],number[6],accountId),world,tasks,response.Descriptor.Parser.ParseFrom(plain));
    }
    private static void ValidateDay(EnterWorldResponse world, TaskView tasks)
    {
        if(world.Ready.ServerTimeMs == 0 || world.Ready.ServerTimeMs > long.MaxValue || world.Social.BusinessDay != ForbiddenFriendService.Day((long)world.Ready.ServerTimeMs) ||
            tasks.DailyBusinessDay.Replace("-", "", StringComparison.Ordinal) != world.Social.BusinessDay.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
            world.Social.EnergyClaimTotal != ForbiddenFriendService.DailyEnergyLimit || world.Social.EnergyClaimRemaining > world.Social.EnergyClaimTotal)
            throw new InvalidDataException("Friend publication task/social day, recovery timestamp or actual claim quota differs.");
    }
    private static EnterWorldResponse Snapshot(EnterWorldResponse world)
    {
        var result = HeartMethodProtocol.SnapshotOnly(world); result.Ready = world.Ready.Clone(); result.Social = world.Social.Clone();
        result.StageProgress.Add(world.StageProgress.Select(row => row.Clone())); return result;
    }
    private static (byte[] Plain,byte[]? Payload) Separate(IMessage response)
    {
        var raw = response.ToByteArray(); using var clean = new MemoryStream(); byte[]? payload = null;
        using var input = new CodedInputStream(raw); while(!input.IsAtEnd)
        {
            var start = input.Position; var tag = input.ReadTag();
            if(WireFormat.GetTagFieldNumber(tag) == Field)
            { if(payload is not null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited) throw new InvalidDataException("Duplicate/wrong-wire friend publication marker."); payload = input.ReadBytes().ToByteArray(); }
            else { input.SkipLastField(); clean.Write(raw,checked((int)start),checked((int)(input.Position-start))); }
        }
        return(clean.ToArray(),payload);
    }
    private static void RequireBody(IMessage response,uint command)
    {
        var valid = command switch {125 => response is SendFriendRequestResponse,126 => response is ResolveFriendRequestResponse,127 => response is ChangeSocialRelationResponse,
            129 => response is SendFriendEnergyResponse,130 => response is ClaimFriendEnergyResponse,263 => response is GetSocialOverviewResponse,
            236 => response is GetTaskViewResponse,237 => response is ClaimTaskRewardResponse,_ => false};
        if(!valid || response.Descriptor.FindFieldByNumber(Field) is not null) throw new InvalidDataException("Friend publication command/type is invalid or collides with an original field.");
    }
}
