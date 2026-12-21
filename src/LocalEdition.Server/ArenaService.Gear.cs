using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
using LocalEdition.PlayerActions;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public const string LineupFeature = ArenaGearWire.Feature;

    // 仅在普通竞技场 253 和历史 258 的公开阵容上附加。共享的战斗/跨服冻结字节保持不变。
    private void PublishGear(ArenaPlayer player, EnterWorldResponse? world)
    {
        var catalog = new HiddenWeaponSourceCatalog();
        foreach (var member in player.Lineup)
        {
            var gear = new ArenaGearWire();
            if (player.Robot)
            {
                // 怪物目录是完整阵容源，不使用任何玩家背包。
                gear.SoulRecorded = gear.GuardRecorded = true;
                gear.Publish(member);
                continue;
            }
            if (world is null) throw new InvalidDataException("竞技场玩家阵容缺少同场世界快照。");
            var owner = member.Hero.HeroInstanceId;
            gear.SoulRecorded = world.SoulWeapons.Count != 0;
            gear.GuardRecorded = world.HiddenWeapons.Count != 0;
            var soul = world.SoulWeapons.SelectMany(block => block.BaselineChunk.SoulWeapons)
                .SingleOrDefault(item => item.OwnerHeroInstanceId == owner);
            if (soul is not null)
            {
                var definition = SoulWeaponSourceCatalog.Shared.Definition(soul.SoulWeaponDefinitionId);
                gear.SoulName = definition.GetProperty("name").GetString()!;
                gear.SoulIcon = definition.GetProperty("icon").GetUInt32();
                // 不公开未替换的洗练结果和下一等级属性。
                gear.Soul = new SoulWeaponInstance
                {
                    SoulWeaponInstanceId = soul.SoulWeaponInstanceId,
                    SoulWeaponDefinitionId = soul.SoulWeaponDefinitionId,
                    OwnerHeroInstanceId = owner,
                    StrengthenLevel = soul.StrengthenLevel,
                    AdvanceLevel = soul.AdvanceLevel,
                    StarLevel = soul.StarLevel,
                    Attributes = soul.Attributes.Clone()
                };
            }

            // 与 HeroGrowth 一致：守护跟主阵容槽，不跟战斗布阵位置；出战暗器 7 号位不是守护。
            var roster = world.Formation.Baseline.Formations.Single().MainHeroInstanceIds;
            var position = checked((uint)(roster.IndexOf(owner) + 1));
            if (position == 0) throw new InvalidDataException("竞技场战斗成员不在同场主阵容内。");
            var guard = HiddenWeaponService.Loadouts(world)
                .SingleOrDefault(row => row.Mode == HiddenWeaponLoadoutMode.Guard && row.Position == position);
            if (guard is not null)
            {
                var (item, stats) = HiddenWeaponService.ProjectGuard(world, guard, owner, catalog, _growth);
                var effective = HiddenWeaponSourceCatalog.EffectiveId(item.HiddenWeaponDefinitionId, item.Stage);
                var definition = catalog.Definition(effective);
                var icon = string.IsNullOrEmpty(definition.IconName)
                    ? definition.IconId.ToString(CultureInfo.InvariantCulture) : definition.IconName;
                gear.GuardStats = stats;
                gear.Guard = new ArenaHiddenWeaponAppearance
                {
                    DefinitionId = effective, Level = item.Level, Stage = item.Stage,
                    Name = definition.Name, Quality = definition.Quality, IconPath = "icon/anqiitem/" + icon + ".png"
                };
            }
            gear.Publish(member);
        }
    }

    public GetFeatureViewResponse ReadBattleLineup(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        // 只按调用者自己的原始操作索引。单战和连战都由第一场的 BattleId 锚定同次提交。
        string view = request.View;
        if (request.Feature != LineupFeature || view.Length != 35 || view[2] != '/' ||
            view[..2] is not ("61" or "62") || !view[3..].All(char.IsAsciiHexDigit) ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = LineupFeature, View = view }.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "竞技场阵容记录标识无效。");
        ushort command = ushort.Parse(view[..2], CultureInfo.InvariantCulture);
        var operation = ByteString.CopyFrom(Convert.FromHexString(view[3..]));
        if (view[3..] != Convert.ToHexString(operation.Span))
            throw Reject(ResultCode.BadPayload, "竞技场阵容记录标识不是标准格式。");
        var data = _store.Read();
        if (!data.Operations.TryGetValue(Key(accountId, command, operation), out var record))
            throw Reject(ResultCode.RequestConflict, "本人战斗记录中没有该场竞技。");
        ValidateOperationSource(record, command);
        var receipt = record.ArenaReceipt!;
        var battle = receipt.Battles[0];
        if (receipt.AccountId != accountId || battle.Run != 1 || battle.BattleId != BattleIdentity(accountId, command, operation, 1))
            throw new InvalidDataException("竞技场战斗与操作记录不匹配。");
        var actors = battle.Actors.Where(a => a.Position is >= 7 and <= 12 && a.HiddenWeapon is null)
            .Select(P3cActorSnapshotCodec.Restore).ToArray();
        if (actors.Length == 0) throw new InvalidDataException("竞技场战报缺少对手阵容。");
        ArenaPlayer player;
        if (receipt.Target!.Robot) player = NpcPlayer(receipt.Target, receipt.TargetRank, true, actors);
        else
        {
            var opponent = receipt.BeforeTarget!;
            var world = World(opponent);
            var formation = actors.Select(a => a with { Position = a.Position - 6 }).ToArray();
            player = PlayerForPreparedWorld(opponent, world, receipt.TargetRank, true, formation);
            PublishGear(player, world);
        }
        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
            {
                view, battle = battle.BattleId.ToString(CultureInfo.InvariantCulture),
                count = receipt.Battles.Length, player = player.ToByteArray()
            }))
        };
    }
}
