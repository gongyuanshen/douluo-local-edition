using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record BeastBattleRun(BattleResult Result, DungeonBattleRun Run, ulong[] RemainingHp, ulong Damage);
public sealed record BeastBattleHealthCommit(string RuleVersion, string SourceSha256, uint DefinitionId,
    uint MonsterLevel, ulong[] BeforeHp, ulong[] AfterHp, ulong Damage);

public static class BeastBattleSimulation
{
    public static BeastBattleRun Run(ulong battleId, BeastCatalog catalog, uint definitionId, uint level,
        IReadOnlyList<ulong> currentHp, IReadOnlyList<BattleCombatant> players, bool fullAttack, Func<int, int> draw)
    {
        var attackers = players.Select(value =>
        {
            var hero = value.Hero.Clone();
            var breakthrough = value.HiddenWeapon is null ? hero.BreakthroughLevel : players.Single(row => row.Hero.HeroInstanceId == 1 && row.HiddenWeapon is null).Hero.BreakthroughLevel;
            hero.Attack = checked((ulong)decimal.Round(hero.Attack * (breakthrough + 1m) * (fullAttack ? 2.5m : 1m),
                0, MidpointRounding.ToEven));
            return value with { Hero = hero };
        }).ToArray();
        var definition = catalog.Invasions[definitionId];
        var run = DungeonBattleSimulation.Simulate(battleId,
            new BattleScenario(definition.FormationId, BeastCatalog.Version) { BattleType = 7 },
            attackers.Concat(catalog.CreateEnemies(definitionId, level, currentHp)).ToArray(), draw);
        var remaining = Enumerable.Range(7, 6).Select(position => run.FinalHealthByPosition[(uint)position]).ToArray();
        var damage = currentHp.Aggregate(0uL, (sum, amount) => checked(sum + amount)) -
            remaining.Aggregate(0uL, (sum, amount) => checked(sum + amount));
        var auditedDamage = run.Impacts.Where(value => value.TargetActorId is >= 7 and <= 12)
            .Aggregate(0uL, (sum, value) => checked(sum + value.HpLoss));
        if (damage != auditedDamage)
            throw new InvalidDataException("Beast damage audit differs from the persisted enemy HP loss.");
        var script = run.Script.ToByteArray();
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(script);
        var response = new BattleResult
        {
            BattleId = battleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(compressed.ToArray()), FrozenScriptUncompressedSize = checked((uint)script.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(script)),
            StateOps = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new BeastBattleHealthCommit(BeastCatalog.Version,
                BeastCatalog.ManifestSha256, definitionId, level, currentHp.ToArray(), remaining.ToArray(), damage))),
            Settlement = new BattleSettlement { Completion = run.Script.Completion, Rounds = run.Script.Rounds, Damage = damage }
        };
        return new(response, run, remaining, damage);
    }
}
