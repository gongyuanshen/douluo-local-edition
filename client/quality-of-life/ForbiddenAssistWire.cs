#nullable enable
using System;
using System.IO;
using DLHH.Protocol.ForbiddenLand.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions;

public static class ForbiddenAssistWire
{
    public const int AssistedFriendFieldNumber = 6;

    public static ExecuteForbiddenLandActionResponse WithAssistedFriend(
        ExecuteForbiddenLandActionResponse response,
        ForbiddenLandPatrolFriend friend)
    {
        if (response == null)
        {
            throw new ArgumentNullException(nameof(response));
        }
        if (friend == null)
        {
            throw new ArgumentNullException(nameof(friend));
        }
        if (ExecuteForbiddenLandActionResponse.Descriptor.FindFieldByNumber(AssistedFriendFieldNumber) != null)
        {
            throw new InvalidDataException("ExecuteForbiddenLandActionResponse already defines field 6.");
        }
        byte[] raw = response.ToByteArray();
        byte[] stripped = StripField(raw, AssistedFriendFieldNumber);
        byte[] friendBytes = friend.ToByteArray();
        using MemoryStream stream = new MemoryStream(stripped.Length + friendBytes.Length + 16);
        stream.Write(stripped, 0, stripped.Length);
        using (CodedOutputStream output = new CodedOutputStream(stream, true))
        {
            output.WriteTag(AssistedFriendFieldNumber, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(friendBytes));
            output.Flush();
        }
        return ExecuteForbiddenLandActionResponse.Parser.ParseFrom(stream.ToArray());
    }

    public static ForbiddenLandPatrolFriend? ReadAssistedFriend(ExecuteForbiddenLandActionResponse? response)
    {
        if (response == null)
        {
            return null;
        }
        byte[] raw = response.ToByteArray();
        using CodedInputStream input = new CodedInputStream(raw);
        byte[]? payload = null;
        int count = 0;
        while (!input.IsAtEnd)
        {
            uint tag = input.ReadTag();
            if (tag == 0)
            {
                break;
            }
            if (WireFormat.GetTagFieldNumber(tag) == AssistedFriendFieldNumber)
            {
                if (WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                {
                    throw new InvalidDataException("AssistedFriend field 6 has unexpected wire type.");
                }
                if (++count != 1)
                {
                    throw new InvalidDataException("AssistedFriend field 6 appeared more than once.");
                }
                payload = input.ReadBytes().ToByteArray();
            }
            else
            {
                input.SkipLastField();
            }
        }
        return payload == null ? null : ForbiddenLandPatrolFriend.Parser.ParseFrom(payload);
    }

    private static byte[] StripField(byte[] bytes, int fieldNumber)
    {
        using CodedInputStream input = new CodedInputStream(bytes);
        using MemoryStream plain = new MemoryStream(bytes.Length);
        while (!input.IsAtEnd)
        {
            int start = checked((int)input.Position);
            uint tag = input.ReadTag();
            if (tag == 0)
            {
                break;
            }
            if (WireFormat.GetTagFieldNumber(tag) == fieldNumber)
            {
                input.SkipLastField();
            }
            else
            {
                input.SkipLastField();
                plain.Write(bytes, start, checked((int)input.Position) - start);
            }
        }
        return plain.ToArray();
    }
}
