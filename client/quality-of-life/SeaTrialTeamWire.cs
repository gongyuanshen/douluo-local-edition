#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using DLHH.Protocol.Dungeon.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    // N33 海神试炼 2–3 人跨服组队共享协议与线型工具（服务端与客户端共用编译）：
    // - CMD 258/259 特性键：sea-trial-team-v1
    // - Push CMD：289（SeaTrialTeamChangedPush，已于 #73 登记）
    // - StartDungeonBattleRequest 自定义字段（trials 号段 50150–50159，已于 #73 登记）：
    //   50150 = team_room_id (uint64 varint)
    //   50151 = team_version (uint64 varint)
    public static class SeaTrialTeamWire
    {
        public const string Feature = "sea-trial-team-v1";
        public const ushort PushCommandId = 289;
        public const int TeamRoomIdField = 50150;
        public const int TeamVersionField = 50151;

        public static StartDungeonBattleRequest WriteTeamBinding(StartDungeonBattleRequest request, ulong roomId, ulong version)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (roomId == 0 || version == 0)
                throw new InvalidDataException("SeaTrial team battle binding requires positive room_id and version.");

            var clean = StripTeamBinding(request);
            using var ms = new MemoryStream();
            using (var output = new CodedOutputStream(ms, leaveOpen: true))
            {
                clean.WriteTo(output);
                output.WriteTag(TeamRoomIdField, WireFormat.WireType.Varint);
                output.WriteUInt64(roomId);
                output.WriteTag(TeamVersionField, WireFormat.WireType.Varint);
                output.WriteUInt64(version);
                output.Flush();
            }
            return StartDungeonBattleRequest.Parser.ParseFrom(ms.ToArray());
        }

        public static bool TryReadTeamBinding(StartDungeonBattleRequest? request, out ulong roomId, out ulong version)
        {
            roomId = 0;
            version = 0;
            if (request == null) return false;

            var bytes = request.ToByteArray();
            if (bytes.Length == 0) return false;

            bool hasRoom = false;
            bool hasVersion = false;
            using var input = new CodedInputStream(bytes);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                int field = WireFormat.GetTagFieldNumber(tag);
                WireFormat.WireType wire = WireFormat.GetTagWireType(tag);
                if (field == TeamRoomIdField)
                {
                    if (hasRoom || wire != WireFormat.WireType.Varint)
                        throw new InvalidDataException("SeaTrial team_room_id field 50150 is duplicate or not varint.");
                    roomId = input.ReadUInt64();
                    hasRoom = true;
                }
                else if (field == TeamVersionField)
                {
                    if (hasVersion || wire != WireFormat.WireType.Varint)
                        throw new InvalidDataException("SeaTrial team_version field 50151 is duplicate or not varint.");
                    version = input.ReadUInt64();
                    hasVersion = true;
                }
                else
                {
                    input.SkipLastField();
                }
            }

            if (!hasRoom && !hasVersion) return false;
            if (!hasRoom || !hasVersion || roomId == 0 || version == 0)
                throw new InvalidDataException("SeaTrial team battle request must supply both positive 50150(team_room_id) and 50151(team_version).");
            return true;
        }

        public static StartDungeonBattleRequest StripTeamBinding(StartDungeonBattleRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            return new StartDungeonBattleRequest
            {
                OpId = request.OpId,
                StageId = request.StageId
            };
        }

        public static bool HasOnlyKnownOrTeamFields(StartDungeonBattleRequest request)
        {
            if (request == null) return false;
            var bytes = request.ToByteArray();
            using var input = new CodedInputStream(bytes);
            uint tag;
            while ((tag = input.ReadTag()) != 0)
            {
                int field = WireFormat.GetTagFieldNumber(tag);
                if (field != 1 && field != 2 && field != TeamRoomIdField && field != TeamVersionField)
                    return false;
                input.SkipLastField();
            }
            return true;
        }
    }

    public sealed class SeaTrialTeamStateDto
    {
        public SeaTrialTeamRoomDto? room { get; set; }
        public SeaTrialTeamInvitationDto[] invitations { get; set; } = Array.Empty<SeaTrialTeamInvitationDto>();
        public bool replayed { get; set; }
    }

    public sealed class SeaTrialTeamRoomDto
    {
        public ulong room_id { get; set; }
        public uint stage_id { get; set; }
        public ulong leader_player_id { get; set; }
        public ulong version { get; set; }
        public string status { get; set; } = "ready";
        public bool claimed { get; set; }
        public uint[] chosen { get; set; } = Array.Empty<uint>();
        public SeaTrialTeamMemberDto[] members { get; set; } = Array.Empty<SeaTrialTeamMemberDto>();
        public long created_at_ms { get; set; }
        public long expires_at_ms { get; set; }
    }

    public sealed class SeaTrialTeamMemberDto
    {
        public ulong player_id { get; set; }
        public uint zone_id { get; set; }
        public string zone_name { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public uint level { get; set; }
        public uint vip_level { get; set; }
        public uint avatar_id { get; set; }
        public uint quality { get; set; }
        public uint model_id { get; set; }
        public ulong battle_power { get; set; }
        public bool online { get; set; }
        public SeaTrialTeamFighterDto[] fighters { get; set; } = Array.Empty<SeaTrialTeamFighterDto>();
    }

    public sealed class SeaTrialTeamFighterDto
    {
        public uint source_index { get; set; }
        public uint definition_id { get; set; }
        public uint icon_id { get; set; }
        public uint quality { get; set; }
        public string name { get; set; } = string.Empty;
        public bool starter { get; set; }
        public bool hidden_weapon { get; set; }
    }

    public sealed class SeaTrialTeamInvitationDto
    {
        public string invitation_id { get; set; } = string.Empty;
        public ulong room_id { get; set; }
        public uint stage_id { get; set; }
        public ulong sender_player_id { get; set; }
        public string sender_name { get; set; } = string.Empty;
        public uint zone_id { get; set; }
        public string zone_name { get; set; } = string.Empty;
        public uint level { get; set; }
        public uint avatar_id { get; set; }
        public uint quality { get; set; }
        public long expires_at_ms { get; set; }
    }

    public sealed class SeaTrialOnlinePlayersDto
    {
        public uint stage_id { get; set; }
        public SeaTrialOnlinePlayerDto[] players { get; set; } = Array.Empty<SeaTrialOnlinePlayerDto>();
    }

    public sealed class SeaTrialOnlinePlayerDto
    {
        public ulong player_id { get; set; }
        public uint zone_id { get; set; }
        public string zone_name { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public uint level { get; set; }
        public uint vip_level { get; set; }
        public uint avatar_id { get; set; }
        public uint quality { get; set; }
        public ulong battle_power { get; set; }
    }

    public sealed class SeaTrialTeamActionRequestDto
    {
        public ulong room_id { get; set; }
        public ulong version { get; set; }
        public uint stage_id { get; set; }
        public ulong target_player_id { get; set; }
        public string invitation_id { get; set; } = string.Empty;
        public bool accept { get; set; }
        public uint[]? chosen { get; set; }
        public uint position_one { get; set; }
        public uint position_two { get; set; }
    }
}
