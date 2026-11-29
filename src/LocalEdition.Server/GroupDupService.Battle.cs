using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record GroupDupActorOwner(ulong AccountId, uint SourceIndex, uint Position, ulong HeroInstanceId);

public sealed record GroupDupBattleFact(ulong BattleId, uint StageId, long CreatedAtMs, bool Won,
    GroupDupActorOwner[] Owners, DungeonBattleActorSnapshot[] Actors, DungeonBattleRandomDraw[] Draws,
    byte[] Script, byte[] ScriptGzip)
{
    internal GroupDupBattle ToBattle() => new()
    {
        BattleId = BattleId.ToString(CultureInfo.InvariantCulture),
        Win = Won,
        Available = true,
        CreatedAtMs = checked((ulong)CreatedAtMs),
        FrozenScriptGzip = ByteString.CopyFrom(ScriptGzip)
    };
}

internal sealed record GroupDupAward(GroupDupSettlement Settlement, bool ConsumedAttempt, bool RefundedAttempt);

internal static class GroupDupBattleRules
{
    internal const string Version = GroupDupCatalog.Version;
    internal const uint BattleType = 22;

    internal static GroupDupBattleFact Run(DungeonService dungeon, SaveData data, AccountRecord leader,
        EnterWorldResponse leaderWorld, AccountRecord? member, EnterWorldResponse? memberWorld,
        GroupDupCatalog catalog, uint stageId, IReadOnlyList<uint> chosen, DateTimeOffset now,
        ulong battleId, Func<int, int>? draw = null) =>
        RunCore(dungeon, data, leader, leaderWorld, member, memberWorld, catalog, stageId, chosen, now, battleId, draw, null);

    internal static GroupDupBattleFact RunWithCommittedEquipment(DungeonService dungeon, SaveData data, AccountRecord leader,
        EnterWorldResponse leaderWorld, AccountRecord? member, EnterWorldResponse? memberWorld,
        GroupDupCatalog catalog, uint stageId, IReadOnlyList<uint> chosen, DateTimeOffset now,
        ulong battleId, Func<int, int>? draw, Func<ulong, IReadOnlyList<string>> equipmentKeys) =>
        RunCore(dungeon, data, leader, leaderWorld, member, memberWorld, catalog, stageId, chosen, now, battleId, draw, equipmentKeys);

    private static GroupDupBattleFact RunCore(DungeonService dungeon, SaveData data, AccountRecord leader,
        EnterWorldResponse leaderWorld, AccountRecord? member, EnterWorldResponse? memberWorld,
        GroupDupCatalog catalog, uint stageId, IReadOnlyList<uint> chosen, DateTimeOffset now,
        ulong battleId, Func<int, int>? draw, Func<ulong, IReadOnlyList<string>>? equipmentKeys)
    {
        // Detached two-role fixtures still partition their own ledger; live starts already own the published index.
        var equipmentHistory = equipmentKeys is null && member is not null ? new SoulCoreBattleRoleInputs.BeforeCurrentAction(data) : null;
        var source = SourceActors(leader, leaderWorld);
        IReadOnlyList<(BattleCombatant Actor, GroupDupActorOwner Owner)> selected;
        if (member is null)
        {
            selected = source.Values.ToArray();
        }
        else
        {
            foreach (var (index, actor) in SourceActors(member, memberWorld!, 7))
                source.Add(index, actor);
            if (chosen.Count != 7 || chosen.Take(6).Any(index => index is 7 or >= 14) ||
                chosen[6] is not (0 or 7 or 14) || chosen.Where(index => index != 0).Distinct().Count() != chosen.Count(index => index != 0))
                throw Reject("共战阵容必须包含六个魂师位置和一个暗器位置，且不能重复。");

            selected = chosen.Select((index, position) => (index, position)).Where(x => x.index != 0).Select(x =>
            {
                if (!source.TryGetValue(x.index, out var actor))
                    throw Reject($"共战阵容引用了未上阵的来源位置 {x.index}。");
                var position = x.position == 6 ? 13u : (uint)x.position + 1;
                return (actor.Actor with { Position = position }, actor.Owner with { Position = position });
            }).ToArray();
            if (!selected.Any(x => x.Owner is { AccountId: var id, HeroInstanceId: 1, SourceIndex: <= 6 } && id == leader.AccountId) ||
                !selected.Any(x => x.Owner.AccountId == member.AccountId))
                throw Reject("共战阵容需要队长主角和至少一位实际队友的出战单位。");
        }

        var scenario = new BattleScenario(stageId, Version) { BattleType = BattleType };
        var run = DungeonBattleSimulation.Simulate(battleId, scenario,
            selected.Select(x => x.Actor).Concat(catalog.CreateEnemies(stageId)).ToArray(), draw ?? RandomNumberGenerator.GetInt32);
        var script = run.Script.ToByteArray();
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(script);
        return new(battleId, stageId, now.ToUnixTimeMilliseconds(), run.Script.Completion == BattleCompletionReason.Victory,
            selected.Select(x => x.Owner).OrderBy(x => x.Position).ToArray(), run.Actors.ToArray(), run.RandomDraws.ToArray(), script, output.ToArray());

        Dictionary<uint, (BattleCombatant Actor, GroupDupActorOwner Owner)> SourceActors(AccountRecord account,
            EnterWorldResponse world, uint offset = 0)
        {
            // Preparation refreshes the panel. Capture from a clone so selecting a fighter never mutates either persisted world.
            var keys = equipmentKeys is null ? equipmentHistory?.EquipmentKeys(account.AccountId) : equipmentKeys(account.AccountId);
            var actors = keys is null
                ? dungeon.PrepareCurrentBattlePlayers(data, account, world.Clone(), now)
                : dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world.Clone(), now, keys);
            var formation = world.Formation.Baseline.Formations.Single(row => row.FormationId == 1);
            return actors.Select(actor =>
            {
                var index = offset + (actor.HiddenWeapon is null
                    ? checked((uint)(formation.MainHeroInstanceIds.IndexOf(actor.Hero.HeroInstanceId) + 1))
                    : 7u);
                return (Index: index, Actor: actor, Owner: new GroupDupActorOwner(account.AccountId, index, actor.Position, actor.Hero.HeroInstanceId));
            }).ToDictionary(x => x.Index, x => (x.Actor, x.Owner));
        }
    }

    internal static GroupDupBattleFact RunCross(
        DungeonService leaderDungeon, SaveData leaderData, AccountRecord leader, EnterWorldResponse leaderWorld,
        DungeonService memberDungeon, SaveData memberData, AccountRecord member, EnterWorldResponse memberWorld,
        GroupDupCatalog catalog, uint stageId, IReadOnlyList<uint> chosen, DateTimeOffset now,
        ulong battleId, Func<int, int>? draw = null)
    {
        var leaderKeys = leaderDungeon.ReadHomeBattleEquipmentKeys(ReferenceEquals(leaderDungeon, memberDungeon)
            ? [leader.AccountId, member.AccountId] : [leader.AccountId]);
        var memberKeys = ReferenceEquals(leaderDungeon, memberDungeon)
            ? leaderKeys : memberDungeon.ReadHomeBattleEquipmentKeys([member.AccountId]);
        var source = CrossSourceActors(leaderDungeon, leaderData, leader, leaderWorld, leaderKeys[leader.AccountId], 0);
        foreach (var (index, actor) in CrossSourceActors(memberDungeon, memberData, member, memberWorld, memberKeys[member.AccountId], 7))
            source.Add(index, actor);
        if (chosen.Count != 7 || chosen.Take(6).Any(index => index is 7 or >= 14) ||
            chosen[6] is not (0 or 7 or 14) || chosen.Where(index => index != 0).Distinct().Count() != chosen.Count(index => index != 0))
            throw Reject("共战阵容必须包含六个魂师位置和一个暗器位置，且不能重复。");

        var selected = chosen.Select((index, position) => (index, position)).Where(x => x.index != 0).Select(x =>
        {
            if (!source.TryGetValue(x.index, out var actor))
                throw Reject($"共战阵容引用了未上阵的来源位置 {x.index}。");
            var position = x.position == 6 ? 13u : (uint)x.position + 1;
            return (Actor: actor.Actor with { Position = position }, Owner: actor.Owner with { Position = position });
        }).ToArray();
        if (!selected.Any(x => x.Owner is { AccountId: var id, HeroInstanceId: 1, SourceIndex: <= 6 } && id == leader.AccountId) ||
            !selected.Any(x => x.Owner.AccountId == member.AccountId))
            throw Reject("共战阵容需要队长主角和至少一位实际队友的出战单位。");

        var scenario = new BattleScenario(stageId, Version) { BattleType = BattleType };
        var run = DungeonBattleSimulation.Simulate(battleId, scenario,
            selected.Select(x => x.Actor).Concat(catalog.CreateEnemies(stageId)).ToArray(), draw ?? RandomNumberGenerator.GetInt32);
        var script = run.Script.ToByteArray();
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            gzip.Write(script);
        return new(battleId, stageId, now.ToUnixTimeMilliseconds(), run.Script.Completion == BattleCompletionReason.Victory,
            selected.Select(x => x.Owner).OrderBy(x => x.Position).ToArray(), run.Actors.ToArray(), run.RandomDraws.ToArray(), script, output.ToArray());

        Dictionary<uint, (BattleCombatant Actor, GroupDupActorOwner Owner)> CrossSourceActors(
            DungeonService dSvc, SaveData zData, AccountRecord account, EnterWorldResponse world, IReadOnlyList<string> keys, uint offset)
        {
            var actors = dSvc.PrepareCurrentBattlePlayersWithEquipmentKeys(zData, account, world.Clone(), now, keys);
            var formation = world.Formation.Baseline.Formations.Single(row => row.FormationId == 1);
            return actors.Select(actor =>
            {
                var index = offset + (actor.HiddenWeapon is null
                    ? checked((uint)(formation.MainHeroInstanceIds.IndexOf(actor.Hero.HeroInstanceId) + 1))
                    : 7u);
                return (Index: index, Actor: actor, Owner: new GroupDupActorOwner(account.AccountId, index, actor.Position, actor.Hero.HeroInstanceId));
            }).ToDictionary(x => x.Index, x => (x.Actor, x.Owner));
        }
    }

    internal static GroupDupAward CalculateAward(ulong accountId, uint stageId, bool group, bool won, bool firstClear,
        bool eligible, DateTimeOffset now, uint score, uint currency, IReadOnlyList<GroupDupReward> rewards)
    {
        var hour = now.ToOffset(TimeSpan.FromHours(8)).Hour;
        var doubleScore = hour is >= 12 and < 14 or >= 18 and < 22;
        var consumed = won && eligible;
        var refunded = won && !group && firstClear;
        var settlement = new GroupDupSettlement
        {
            PlayerId = accountId, StageId = stageId, Group = group, DoubleScore = doubleScore, FirstClear = refunded,
            ClaimedAtMs = checked((ulong)now.ToUnixTimeMilliseconds())
        };
        if (consumed)
        {
            settlement.BaseScore = checked(score * (doubleScore ? 2u : 1u));
            settlement.BonusScore = group ? checked((settlement.BaseScore + 4) / 5) : 0;
            settlement.BaseCurrency = currency;
            settlement.BonusCurrency = group ? checked((currency + 4) / 5) : 0;
            settlement.Score = checked(settlement.BaseScore + settlement.BonusScore);
            settlement.Rewards.Add(rewards.Select(row => row.Clone()));
            var crystals = settlement.Rewards.Single(row => row.RewardType == 87);
            crystals.Quantity = checked(crystals.Quantity + settlement.BonusCurrency);
        }
        return new(settlement, consumed, refunded);
    }

    internal static void ValidateReplay(GroupDupBattleFact fact)
    {
        var scenario = new BattleScenario(fact.StageId, Version) { BattleType = BattleType };
        var drawIndex = 0;
        var replay = DungeonBattleSimulation.Simulate(fact.BattleId, scenario,
            fact.Actors.Select(WorldBossService.RestoreActor).ToArray(), upper =>
            {
                if (drawIndex >= fact.Draws.Length || fact.Draws[drawIndex].UpperBound != upper)
                    throw new InvalidDataException("GroupDup battle replay lost its exact recorded RNG bounds.");
                return fact.Draws[drawIndex++].Value;
            });
        using var gzip = new GZipStream(new MemoryStream(fact.ScriptGzip), CompressionMode.Decompress);
        using var payload = new MemoryStream();
        gzip.CopyTo(payload);
        if (drawIndex != fact.Draws.Length || !replay.RandomDraws.SequenceEqual(fact.Draws) ||
            !replay.Script.ToByteArray().AsSpan().SequenceEqual(fact.Script) || !payload.ToArray().AsSpan().SequenceEqual(fact.Script) ||
            fact.Won != (replay.Script.Completion == BattleCompletionReason.Victory))
            throw new InvalidDataException("GroupDup battle replay differs from its recorded inputs, outcome or frozen script.");
    }

    private static CommandRejectedException Reject(string message) => new(ResultCode.DungeonFormationInvalid, message);
}
