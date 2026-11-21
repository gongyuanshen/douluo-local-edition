using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record WorldBossBattleRun(BattleResult Result, DungeonBattleRun Run, ulong[] RemainingHp, ulong Damage);
public sealed record WorldBossBattleHealthCommit(string RuleVersion, string SourceSha256, uint MonsterLevel,
    uint Faction, ulong[] BeforeHp, ulong[] AfterHp, ulong Damage);

public static class WorldBossBattleSimulation
{
    public static WorldBossBattleRun Run(ulong battleId, WorldBossCatalog catalog, uint level,
        IReadOnlyList<ulong> currentHp, IReadOnlyList<BattleCombatant> players, uint faction, Func<int, int> draw)
    {
        if (faction is < 1 or > 4 || currentHp.Count != 1 || currentHp[0] == 0)
            throw new ArgumentException("World Boss battle requires a selected faction and one living shared HP cursor.");
        var run = DungeonBattleSimulation.Simulate(battleId,
            new BattleScenario(9000001, WorldBossCatalog.Version) { BattleType = 11, WorldBossFaction = faction },
            players.Concat(catalog.CreateEnemies(level, currentHp)).ToArray(), draw);
        ulong[] remaining = [run.FinalHealthByPosition[7]];
        var damage = checked(currentHp[0] - remaining[0]);
        var auditedDamage = run.Impacts.Where(value => value.TargetActorId == 7)
            .Aggregate(0ul, (sum, value) => checked(sum + value.HpLoss));
        if (damage != auditedDamage)
            throw new InvalidDataException("World Boss damage audit differs from its actual persisted HP loss.");
        var script = run.Script.ToByteArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(script);
        var response = new BattleResult
        {
            BattleId = battleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(compressed.ToArray()), FrozenScriptUncompressedSize = checked((uint)script.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(script)),
            StateOps = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new WorldBossBattleHealthCommit(WorldBossCatalog.Version,
                WorldBossCatalog.ManifestSha256, level, faction, currentHp.ToArray(), remaining, damage))),
            Settlement = new BattleSettlement { Completion = run.Script.Completion, Rounds = run.Script.Rounds, Damage = damage }
        };
        return new(response, run, remaining, damage);
    }
}
