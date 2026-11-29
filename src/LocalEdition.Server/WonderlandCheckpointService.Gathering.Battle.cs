using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    private WonderlandGatheringBattle PlayGathering(SaveData data, AccountRecord attacker, EnterWorldResponse world,
        AccountRecord defender, EnterWorldResponse opponent, uint configuration, DateTimeOffset now, ByteString operationId,
        WonderlandGatheringBattle? original)
    {
        var key = Key(attacker.AccountId, operationId);
        var attack = Clone(attacker); var defend = Clone(defender);
        var currentInputs = original is null ? new SoulCoreBattleRoleInputs.BeforeCurrentAction(data) : null;
        var attackSource = original?.AttackerSource ?? currentInputs!.Capture(attack);
        var defendSource = original?.DefenderSource ?? currentInputs!.Capture(defend);
        var attackHistory = original is null ? null : attackSource.Restore(attack, data, key);
        var defendHistory = original is null ? null : defendSource.Restore(defend, data, key);
        var attackResearch = original is null ? GuildResearchEffects.Capture(data, attack.AccountId) : original.AttackerResearch;
        var defendResearch = original is null ? GuildResearchEffects.Capture(data, defend.AccountId) : original.DefenderResearch;
        var attackWorld = GuildResearchEffects.Bind(world.Clone(), attackResearch);
        var defenseWorld = GuildResearchEffects.Bind(opponent.Clone(), defendResearch);
        // Reuse the exact captured research contexts, not today's guild membership on source replay.
        var keys = original is null ? dungeon.ReadHomeBattleEquipmentKeys([attack.AccountId, defend.AccountId]) : null;
        var allies = keys is null
            ? dungeon.PrepareCurrentBattlePlayers(data, attack, attackWorld, now, attackHistory, dressPvp: true)
            : dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, attack, attackWorld, now, keys[attack.AccountId], dressPvp: true);
        var defense = keys is null
            ? dungeon.PrepareCurrentBattlePlayers(data, defend, defenseWorld, now, defendHistory, dressPvp: true)
            : dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, defend, defenseWorld, now, keys[defend.AccountId], dressPvp: true);
        var enemies = defense.Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u });
        var cursor = 0;
        int ReplayDraw(int upper)
        {
            if (original is null || cursor >= original.Draws.Length || original.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("Gathering battle lost the exact original RNG bound/order.");
            return original.Draws[cursor++].Value;
        }
        var run = DungeonBattleSimulation.Simulate(BattleId(attacker.AccountId, operationId),
            new BattleScenario(configuration, GatheringVersion) { BattleType = 8 }, allies.Concat(enemies).ToArray(), original is null ? draw : ReplayDraw);
        var raw = run.Script.ToByteArray(); using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, true)) gzip.Write(raw);
        var packed = compressed.ToArray();
        var result = new BattleResult { BattleId = run.Script.BattleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(packed), FrozenScriptUncompressedSize = checked((uint)raw.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(raw)),
            Settlement = new BattleSettlement { Completion = run.Script.Completion, Rounds = run.Script.Rounds,
                Damage = run.Script.Events.Last().Completed.TotalFriendDamage } };
        var fact = new WonderlandGatheringBattle(run.Script.BattleId, attackSource, defendSource, attackResearch, defendResearch,
            run.Actors.ToArray(), run.RandomDraws.ToArray(), raw, packed, result.ToByteArray());
        if (original is not null && (cursor != original.Draws.Length ||
            !JsonSerializer.SerializeToUtf8Bytes(fact).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(original))))
            throw new InvalidDataException("Gathering actual both-role source actors/tape/frozen script/result replay differs.");
        return fact;
    }

    private static bool GatheringWon(WonderlandGatheringBattle battle) =>
        BattleResult.Parser.ParseFrom(battle.Result).Settlement.Completion == BattleCompletionReason.Victory;
}
