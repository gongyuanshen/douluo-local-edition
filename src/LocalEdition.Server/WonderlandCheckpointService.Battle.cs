using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WonderlandCheckpointService
{
    private WonderlandCheckpointBattleFact Play(SaveData data, AccountRecord account, EnterWorldResponse world,
        uint checkpoint, DateTimeOffset now, ByteString operationId, WonderlandCheckpointBattleFact? original,
        SoulCoreBattleRoleInputs.HistorySelection? history, string version)
    {
        var players = dungeon.PrepareCurrentBattlePlayers(data, account, world.Clone(), now, history);
        var actors = players.Concat(catalog.CreateEnemies(checkpoint)).ToArray();
        var cursor = 0;
        int ReplayDraw(int upper)
        {
            if (original is null || cursor >= original.Draws.Length || original.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("Wonderland replay lost the exact recorded RNG bound/order.");
            return original.Draws[cursor++].Value;
        }
        var run = DungeonBattleSimulation.Simulate(BattleId(account.AccountId, operationId),
            new BattleScenario(checkpoint, version) { BattleType = 28 }, actors, original is null ? draw : ReplayDraw);
        var raw = run.Script.ToByteArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, true)) gzip.Write(raw);
        var packed = compressed.ToArray();
        var result = new BattleResult
        {
            BattleId = run.Script.BattleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(packed), FrozenScriptUncompressedSize = checked((uint)raw.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(raw)),
            Settlement = new BattleSettlement { Completion = run.Script.Completion, Rounds = run.Script.Rounds,
                Damage = run.Script.Events.Last().Completed.TotalFriendDamage }
        };
        var fact = new WonderlandCheckpointBattleFact(run.Script.BattleId, checkpoint, now.ToUnixTimeMilliseconds(),
            run.Actors.ToArray(), run.RandomDraws.ToArray(), raw, packed, result.ToByteArray());
        if (original is not null && (cursor != original.Draws.Length || !run.RandomDraws.SequenceEqual(original.Draws) ||
            !JsonSerializer.SerializeToUtf8Bytes(fact).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(original))))
            throw new InvalidDataException("Wonderland real source actors, RNG tape, script or BattleResult replay differs.");
        return fact;
    }

    private static bool BattleWon(WonderlandCheckpointBattleFact battle) =>
        BattleResult.Parser.ParseFrom(battle.Result).Settlement.Completion == BattleCompletionReason.Victory;

    private static ulong BattleId(ulong owner, ByteString operationId)
    {
        Span<byte> source = stackalloc byte[26];
        BinaryPrimitives.WriteUInt64LittleEndian(source, owner);
        BinaryPrimitives.WriteUInt16LittleEndian(source[8..], 259);
        operationId.Span.CopyTo(source[10..]);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(source));
        return value != 0 ? value : throw new InvalidDataException("Wonderland operation produced a zero battle identity.");
    }
}
