#nullable enable
using System.IO;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.SoulWeapon.V1;
using Google.Protobuf;

namespace LocalEdition.PlayerActions
{
    // 公共阵容的可选扩展只存在于读响应中，不向战斗、结算、存档或签名快照加字段。
    public sealed class ArenaGearWire
    {
        public const string Feature = "arena-lineup-gear-v1";
        const int Field = 50016;

        public bool SoulRecorded { get; set; }
        public bool GuardRecorded { get; set; }
        public SoulWeaponInstance? Soul { get; set; }
        public string SoulName { get; set; } = "";
        public uint SoulIcon { get; set; }
        public ArenaHiddenWeaponAppearance? Guard { get; set; }
        public HiddenWeaponGuardProjection? GuardStats { get; set; }

        void Validate(ArenaLineupMember member)
        {
            if (member.Hero == null || member.Position < 1 || member.Position > 6)
                throw new InvalidDataException("竞技阵容的成员或位置无效。");
            if (Soul != null && (!SoulRecorded || Soul.OwnerHeroInstanceId != member.Hero.HeroInstanceId ||
                Soul.SoulWeaponInstanceId == 0 || Soul.SoulWeaponDefinitionId == 0 || Soul.StrengthenLevel == 0 ||
                Soul.Attributes == null || SoulIcon == 0 || string.IsNullOrWhiteSpace(SoulName) ||
                Soul.PendingWashes.Count != 0 || Soul.Washes.Count != 0 || Soul.NextStrengthenAttributes != null))
                throw new InvalidDataException("竞技阵容魂兵信息与该成员不符。");
            if ((Guard == null) != (GuardStats == null) || (Guard != null && (!GuardRecorded ||
                Guard.DefinitionId == 0 || Guard.Quality == 0 || string.IsNullOrWhiteSpace(Guard.Name) ||
                string.IsNullOrWhiteSpace(Guard.IconPath) || GuardStats!.HiddenWeaponInstanceId == 0 ||
                GuardStats.Position < 1 || GuardStats.Position > 6 ||
                GuardStats.HeroInstanceId != member.Hero.HeroInstanceId)))
                throw new InvalidDataException("竞技阵容守护暗器与该成员不符。");
        }

        public void Publish(ArenaLineupMember member)
        {
            Validate(member);
            if (ArenaLineupMember.Descriptor.FindFieldByNumber(Field) != null || Extension(member) != null)
                throw new InvalidDataException("竞技阵容装备扩展字段已占用。");
            using var payload = new MemoryStream();
            using var data = new CodedOutputStream(payload, true);
            data.WriteString(Feature);
            data.WriteBool(SoulRecorded);
            data.WriteBool(GuardRecorded);
            data.WriteBool(Soul != null);
            if (Soul != null)
            {
                data.WriteMessage(Soul);
                data.WriteString(SoulName);
                data.WriteUInt32(SoulIcon);
            }
            data.WriteBool(Guard != null);
            if (Guard != null)
            {
                data.WriteMessage(Guard);
                data.WriteMessage(GuardStats);
            }
            data.Flush();
            using var stream = new MemoryStream();
            using var output = new CodedOutputStream(stream, true);
            output.WriteTag(Field, WireFormat.WireType.LengthDelimited);
            output.WriteBytes(ByteString.CopyFrom(payload.ToArray()));
            output.Flush();
            member.MergeFrom(stream.ToArray());
        }

        static ByteString? Extension(ArenaLineupMember member)
        {
            using var input = new CodedInputStream(member.ToByteArray());
            ByteString? bytes = null;
            while (input.ReadTag() is uint tag && tag != 0)
            {
                if (WireFormat.GetTagFieldNumber(tag) != Field) { input.SkipLastField(); continue; }
                if (bytes != null || WireFormat.GetTagWireType(tag) != WireFormat.WireType.LengthDelimited)
                    throw new InvalidDataException("竞技阵容装备扩展重复或编码错误。");
                bytes = input.ReadBytes();
            }
            return bytes;
        }

        public static ArenaGearWire Read(ArenaLineupMember member)
        {
            var bytes = Extension(member);
            // 历史记录没写扩展 ≠ 两件均未佩戴。
            if (bytes == null) return new ArenaGearWire();
            using var data = new CodedInputStream(bytes.ToByteArray());
            if (data.ReadString() != Feature) throw new InvalidDataException("竞技阵容装备版本不匹配。");
            var value = new ArenaGearWire { SoulRecorded = data.ReadBool(), GuardRecorded = data.ReadBool() };
            if (data.ReadBool())
            {
                value.Soul = SoulWeaponInstance.Parser.ParseFrom(data.ReadBytes());
                value.SoulName = data.ReadString();
                value.SoulIcon = data.ReadUInt32();
            }
            if (data.ReadBool())
            {
                value.Guard = ArenaHiddenWeaponAppearance.Parser.ParseFrom(data.ReadBytes());
                value.GuardStats = HiddenWeaponGuardProjection.Parser.ParseFrom(data.ReadBytes());
            }
            if (!data.IsAtEnd) throw new InvalidDataException("竞技阵容装备数据存在多余字段。");
            value.Validate(member);
            return value;
        }
    }
}
