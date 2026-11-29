using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class FieldFightService
{
    private FieldFightBattle Play(SaveData data, AccountRecord attacker, EnterWorldResponse world, AccountRecord defender,
        EnterWorldResponse opponent, FieldFightDefinition slot, DateTimeOffset now, ByteString operationId, FieldFightBattle? original)
    {
        var key = Key(attacker.AccountId, operationId);
        var attack = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(attacker))!;
        var defend = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(defender))!;
        var currentInputs = original is null ? new SoulCoreBattleRoleInputs.BeforeCurrentAction(data) : null;
        var attackSource = original?.AttackerSource ?? currentInputs!.Capture(attack);
        var defendSource = original?.DefenderSource ?? currentInputs!.Capture(defend);
        var attackHistory = original is null ? null : attackSource.Restore(attack, data, key);
        var defendHistory = original is null ? null : defendSource.Restore(defend, data, key);
        var attackResearch = original is null ? GuildResearchEffects.Capture(data, attack.AccountId) : original.AttackerResearch;
        var defendResearch = original is null ? GuildResearchEffects.Capture(data, defend.AccountId) : original.DefenderResearch;
        var attackWorld = GuildResearchEffects.Bind(world.Clone(), attackResearch);
        // Only ExecuteLocal's fresh challenge holds the correct home transaction; frozen plays use their recorded prefix.
        var keys = original is null ? dungeon.ReadHomeBattleEquipmentKeys([attack.AccountId, defend.AccountId]) : null;
        var allies = keys is null
            ? dungeon.PrepareCurrentBattlePlayers(data, attack, attackWorld, now, attackHistory, dressPvp: true)
            : dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, attack, attackWorld, now, keys[attack.AccountId], dressPvp: true);
        var defendWorld = GuildResearchEffects.Bind(opponent.Clone(), defendResearch);
        var defense = keys is null
            ? dungeon.PrepareCurrentBattlePlayers(data, defend, defendWorld, now, defendHistory, dressPvp: true)
            : dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, defend, defendWorld, now, keys[defend.AccountId], dressPvp: true);
        var enemies = defense.Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u });
        var cursor = 0;
        int ReplayDraw(int upper)
        {
            if (original is null || cursor >= original.Draws.Length || original.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("Field-fight RNG source bound/order differs.");
            return original.Draws[cursor++].Value;
        }
        // Source UI27/internal77 are not target battle IDs: the existing real PVP engine is Type8, scoped by exact global slot StageId.
        var run = DungeonBattleSimulation.Simulate(BattleId(attacker.AccountId, operationId),
            new BattleScenario(slot.StageId, Version) { BattleType = 8 }, allies.Concat(enemies).ToArray(), original is null ? draw : ReplayDraw);
        var raw = run.Script.ToByteArray(); using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, true)) gzip.Write(raw);
        var packed = compressed.ToArray();
        var result = new BattleResult { BattleId = run.Script.BattleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(packed), FrozenScriptUncompressedSize = checked((uint)raw.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(raw)),
            Settlement = new BattleSettlement { Completion = run.Script.Completion, Rounds = run.Script.Rounds,
                Damage = run.Script.Events.Last().Completed.TotalFriendDamage } };
        var fact = new FieldFightBattle(now.ToUnixTimeMilliseconds(), run.Script.BattleId, attackSource, defendSource, attackResearch, defendResearch,
            run.Actors.ToArray(), run.RandomDraws.ToArray(), raw, packed, result.ToByteArray());
        if (original is not null && (cursor != original.Draws.Length ||
            !JsonSerializer.SerializeToUtf8Bytes(fact).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(original))))
            throw new InvalidDataException("Field-fight full PVP actors/tape/frozen script/result source replay differs.");
        return fact;
    }
    private static bool Won(FieldFightBattle battle) => BattleResult.Parser.ParseFrom(battle.Result).Settlement.Completion == BattleCompletionReason.Victory;
    private static ulong BattleId(ulong owner, ByteString operationId)
    {
        Span<byte> source = stackalloc byte[26]; BinaryPrimitives.WriteUInt64LittleEndian(source, owner);
        BinaryPrimitives.WriteUInt16LittleEndian(source[8..], 259); operationId.Span.CopyTo(source[10..]);
        var id = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(source));
        return id != 0 ? id : throw new InvalidDataException("Field operation produced a zero battle identity.");
    }
}
