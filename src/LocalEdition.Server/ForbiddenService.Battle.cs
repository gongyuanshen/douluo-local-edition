using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    public BattleResult StartBattle(ulong accountId, StartForbiddenLandBattleRequest request)
    {
        var patrol = request.PatrolLandId != 0; var extreme = request.Extreme;
        if (request.OpId.Length != 16 || (extreme
                ? patrol || request.Difficulty != 0 || !catalog.Table("sjzdjxtz").ContainsKey(request.FloorId)
                : patrol ? request.FloorId != 0 || request.Difficulty != 0 || !catalog.Table("jdxl").ContainsKey(request.PatrolLandId)
                : !catalog.Table("sjzdmonster").ContainsKey(request.FloorId) || request.Difficulty is < 1 or > 3))
            throw new CommandRejectedException(ResultCode.BadPayload, "Forbidden battle requires its exact regular floor/difficulty or patrol land and16-byte operation; routes cannot be mixed.");
        var expected = ForbiddenProtocol.ExpectedBinding(request);
        if (extreme ? expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, accountId, 0, 0, 0, 0, 0, 0, 0, 0, 0) : patrol ? expected != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, accountId, 0, 0, 0, 0, 0, 0, request.PatrolLandId, 0, 0) :
            expected.AccountId != accountId || expected.RunId == 0 || expected.BundleId != 0 || expected.ShelfId != 0 ||
            expected.JobId != 0 || expected.TreasureId != 0 || expected.TargetAccountId != 0 || expected.LandId != 0 || expected.QuotedDiamondCost != 0 || expected.Phase != 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "Forbidden battle requires only the actual account/source/run or conquest-land identity for its explicit mode.");
        var key = $"{accountId}/139/{Convert.ToHexString(request.OpId.Span)}"; var hash = Hash(request.ToByteArray());
        return store.CommitWithBattleEquipmentKeys(accountId,(data,equipmentKeys) =>
        {
            var (account, world, progress) = Read(data, accountId);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateOperationSource(old, 139);
                if (old.RequestSha256 != hash) throw new CommandRejectedException(ResultCode.RequestConflict, "Forbidden battle operation ID was committed with different source parameters.");
                var replay = BattleResult.Parser.ParseFrom(old.Response);
                var commit = ForbiddenLandBattleCommit.Parser.ParseFrom(replay.StateOps);
                commit.Replayed = true; commit.State = world.ForbiddenLand.Baseline.Clone(); rewards.Reconcile(commit.Grant, world);
                replay.StateOps = ByteString.CopyFrom(ForbiddenProtocol.WithWallet(commit, accountId, world).ToByteArray()); return replay;
            }
            var accepted = clock.GetUtcNow(); ResourceRecovery.Settle(world, accepted);
            var reducer = new ForbiddenService(this, new ReceiptTime(accepted.ToUnixTimeMilliseconds()), draw);
            var (response, receipt) = reducer.ReduceForbiddenBattle(data, account, world, request, expected, data, committedEquipmentKeys:equipmentKeys);
            data.Operations.Add(key, new OperationRecord { RequestSha256 = hash, Response = receipt.Response, CommittedAtMs = receipt.AtMs,
                ReceiptFormat = ForbiddenCatalog.Version, ForbiddenRuleVersion = ForbiddenCatalog.Version, ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256,
                ForbiddenReceipt = receipt, ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256 });
            FormationReceiptPolicy.AddCurrent(data, key, data.Operations[key]);
            return response;
        });
    }

    // The same source reducer serves actual transactions and detached verification.
    // It never calls Commit, authenticates a header or signs reconstructed history.
    private (BattleResult Response, ForbiddenReceipt Receipt) ReduceForbiddenBattle(SaveData data, AccountRecord account, EnterWorldResponse world,
        StartForbiddenLandBattleRequest request, ForbiddenBusinessBinding expected, SaveData history, SoulCoreBattleRoleInputs.HistorySelection? historyKeys = null,
        IReadOnlyList<string>? committedEquipmentKeys = null, FormationReceiptPolicy.StartupAudit? startupAudit = null)
    {
        var accountId = account.AccountId; var progress = account.Forbidden!; var patrol = request.PatrolLandId != 0; var extreme = request.Extreme;
        if (!progress.Opened) throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Forbidden battle requires its explicitly opened actual domain state.");
        SettleDay(progress, world);
        var state = world.ForbiddenLand.Baseline;
        if (extreme)
        {
            if (state.HighestFloor <= ForbiddenCatalog.U(catalog.Table("sjzdjxtz")[request.FloorId], "needlevel"))
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Extreme challenge requires actual highest floor strictly greater than this exact source threshold.");
            if (state.Extreme.ChallengesUsed >= state.Extreme.MaximumChallenges)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "No actual daily extreme challenge attempt remains.");
        }
        else if (patrol)
        {
            if (world.Profile.Baseline.Role.Level < 32 || !state.PatrolLands.Single(row => row.LandId == request.PatrolLandId).Opened)
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Patrol conquest requires source level32 and the actual preceding land conquest.");
            if (state.PatrolLands.Single(row => row.LandId == request.PatrolLandId).Conquered)
                throw new CommandRejectedException(ResultCode.RequestConflict, "This actual patrol land was already conquered and cannot reissue its first reward.");
        }
        else if (progress.ActiveRun is not { } run || run.RunId != expected.RunId || state.CurrentFloor != request.FloorId)
            throw new CommandRejectedException(ResultCode.RequestConflict, "The quoted forbidden run/next room is no longer the actual active run.");
        var stage = catalog.Table(extreme ? "sjzdjxtz" : patrol ? "jdxl" : "sjzdmonster")[patrol ? request.PatrolLandId : request.FloorId];
        if (!patrol && !extreme && ForbiddenCatalog.U(stage, "layerid") != progress.ActiveRun!.LayerId)
            throw new InvalidDataException("Active forbidden run/room source layer mismatch.");
        var now = clock.GetUtcNow();
        var currentPlayers = committedEquipmentKeys is null
            ? dungeon.Value.PrepareCurrentBattlePlayers(history, account, world, now, historyKeys, startupAudit: startupAudit)
            : dungeon.Value.PrepareCurrentBattlePlayersWithEquipmentKeys(history, account, world, now, committedEquipmentKeys);
        var players = patrol || extreme ? currentPlayers : WithRunAttributes(currentPlayers, state);
        Bind(account, world); state = world.ForbiddenLand.Baseline;
        var before = Copy(account); before.World = world.ToByteArray();
        var rankBefore = data.Forbidden!.NextRankSequence;
        var formationId = ForbiddenCatalog.U(stage, extreme ? "formation" : patrol ? "monsterid" : "formationid" + request.Difficulty);
        var battleId = BattleIdentity(accountId, request.OpId);
        var battle = DungeonBattleSimulation.Simulate(battleId, new(patrol ? request.PatrolLandId : request.FloorId, ForbiddenCatalog.Version) { BattleType = extreme ? 9u : patrol ? 14u : 5u },
            players.Concat(catalog.Enemies(formationId)).ToArray(), draw);
        var condition = patrol || extreme ? Condition(patrol ? request.PatrolLandId : request.FloorId, 1, 0, battle) : Condition(catalog, request.FloorId, battle);
        var acquired = new List<ResourceRewardSummary>(); var random = new List<ForbiddenRandomDraw>();
        var first = extreme ? !ExtremeFirstWon(state.Extreme, request.FloorId) : patrol || !state.Progress.Any(row => row.FloorId == request.FloorId);
        if (extreme)
        {
            state.Extreme.ChallengesUsed = checked(state.Extreme.ChallengesUsed + 1);
            if (condition.Qualified)
            {
                var reward = ForbiddenCatalog.Ordered(stage.GetProperty("winget2")).Select(value => value.GetUInt32()).ToArray();
                acquired.Add(ForbiddenCatalog.Reward(reward[0], reward[1], reward[2]));
                if (first)
                {
                    acquired.Add(ForbiddenCatalog.Reward(62, 0, stage.GetProperty("winget1").GetUInt64()));
                    var bits = state.Extreme.FirstWinBits.ToByteArray(); var index = checked((int)request.FloorId - 1);
                    bits[index / 8] |= checked((byte)(1 << (index % 8))); state.Extreme.FirstWinBits = ByteString.CopyFrom(bits);
                }
            }
        }
        else if (patrol && condition.Qualified)
        {
            state.PatrolLands.Single(row => row.LandId == request.PatrolLandId).Conquered = true;
            if (request.PatrolLandId < 6) state.PatrolLands.Single(row => row.LandId == request.PatrolLandId + 1).Opened = true;
            acquired.AddRange(ForbiddenCatalog.Ordered(stage.GetProperty("enc")).Select(row => ForbiddenCatalog.Reward(row)));
        }
        else if (!patrol && !extreme)
        {
            state.AttributeChoices.Clear(); progress.AttributeBundleId = 0; progress.AttributeBundleFloor = 0;
            if (condition.Qualified) Qualified(data, account, world, request.FloorId, request.Difficulty, acquired, random);
            else EndRun(progress, state);
            ForbiddenDailyMigration.RecordChallenge(account, world, clock.GetUtcNow());
        }
        progress.StateVersion = checked(progress.StateVersion + 1);
        var sequence = progress.NextOperationSequence; progress.NextOperationSequence = checked(sequence + 1);
        var grant = rewards.Grant(account, world, clock.GetUtcNow(), acquired);
        Bind(account, world);
        var commitResult = ForbiddenProtocol.WithWallet(new ForbiddenLandBattleCommit { State = world.ForbiddenLand.Baseline.Clone(), Grant = grant,
            EarnedStars = !patrol && !extreme && condition.Qualified ? request.Difficulty : 0, Victory = condition.Qualified, FirstWin = condition.Qualified && first }, accountId, world);
        var response = Envelope(battle, commitResult);
        account.World = world.ToByteArray();
        var receipt = new ForbiddenReceipt { Command = 139, AccountId = accountId, Sequence = sequence,
            AtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(), Request = request.ToByteArray(), Response = response.ToByteArray(),
            BeforeAccount = before, AfterAccount = Copy(account), RankSequenceBefore = rankBefore, RankSequenceAfter = data.Forbidden!.NextRankSequence, RandomDraws = [], Battle = new(battleId, formationId, battle.Script.ToByteArray(),
                battle.Actors.ToArray(), battle.RandomDraws.ToArray(), condition, random.ToArray()) };
        return (response, receipt);
    }

    private static bool ExtremeFirstWon(ForbiddenLandExtremeState state, uint id)
    { var index = checked((int)id - 1); return (state.FirstWinBits.Span[index / 8] & (1 << (index % 8))) != 0; }

    private IReadOnlyList<BattleCombatant> WithRunAttributes(IReadOnlyList<BattleCombatant> actors, ForbiddenLandState state)
    {
        var selected = state.SelectedAttributes.Select(pick => catalog.Table("sjzdprop")[pick.DefinitionId]).ToArray();
        decimal Rate(string field) => selected.Where(row => row.GetProperty("attrname").GetString() == field).Sum(row => ForbiddenCatalog.Number(row, "var"));
        uint Ppm(string field) => checked((uint)(Rate(field) * 10000m));
        return actors.Select(actor =>
        {
            if (actor.HiddenWeapon is not null) return actor;
            var hero = actor.Hero.Clone();
            hero.Health = checked((ulong)decimal.Floor(hero.Health * (100m + Rate("maxhp")) / 100m));
            hero.DodgePartsPerMillion = checked(hero.DodgePartsPerMillion + Ppm("dodge"));
            hero.CriticalChancePartsPerMillion = checked(hero.CriticalChancePartsPerMillion + Ppm("crichance"));
            hero.AntiCriticalChancePartsPerMillion = checked(hero.AntiCriticalChancePartsPerMillion + Ppm("anticrichance"));
            hero.DamageAddPartsPerMillion = checked(hero.DamageAddPartsPerMillion + Ppm("damadd"));
            hero.DamageReducePartsPerMillion = checked(hero.DamageReducePartsPerMillion + Ppm("damsub"));
            hero.HitPartsPerMillion = checked(hero.HitPartsPerMillion + Ppm("hit"));
            return actor with { Hero = hero, InitialCurrentHp = null, RageProfile = new(1000, 4, 1),
                HitBonusPartsPerMillion = checked(actor.HitBonusPartsPerMillion + Ppm("hit")) };
        }).ToArray();
    }

    private void Qualified(SaveData data, AccountRecord account, EnterWorldResponse world, uint floor, uint difficulty,
        List<ResourceRewardSummary> acquired, List<ForbiddenRandomDraw> random)
    {
        var progress = account.Forbidden!; var run = progress.ActiveRun!; var state = world.ForbiddenLand.Baseline;
        var previousStars = state.TotalStars; var previousHighest = state.HighestFloor;
        var record = state.Progress.SingleOrDefault(row => row.FloorId == floor);
        if (record is null) { record = new ForbiddenLandFloorProgress { FloorId = floor }; state.Progress.Add(record); }
        record.MaximumStars = Math.Max(record.MaximumStars, difficulty);
        state.TotalStars = checked((uint)state.Progress.Sum(row => row.MaximumStars)); state.HighestFloor = Math.Max(state.HighestFloor, floor);
        state.AvailableStars = checked(state.AvailableStars + difficulty);
        if (state.TotalStars != previousStars || state.HighestFloor != previousHighest)
        { progress.HighestAchievementSequence = data.Forbidden!.NextRankSequence; data.Forbidden.NextRankSequence = checked(data.Forbidden.NextRankSequence + 1); }
        if (catalog.Table("sjzdenc").TryGetValue(floor, out var milestone))
        {
            if (run.ClaimedMilestoneIds.Contains(floor)) throw new InvalidDataException("A source milestone repeated inside one actual ordered run.");
            acquired.AddRange(ForbiddenCatalog.Triplets(milestone.GetProperty("enc" + difficulty).GetString()!)); run.ClaimedMilestoneIds.Add(floor);
        }
        if (catalog.Table("sjzdBoxAward").TryGetValue(floor, out var box))
        {
            if (run.IssuedBoxIds.Contains(floor)) throw new InvalidDataException("A source box repeated inside one actual ordered run.");
            acquired.AddRange(ForbiddenCatalog.Ordered(box.GetProperty("enclist")).Select(row => ForbiddenCatalog.Reward(row)));
            progress.PendingBoxes.Add(new(run.RunId, run.LayerId, floor, 0)); run.IssuedBoxIds.Add(floor);
        }
        var eligible = catalog.Table("sjzdsecret").Values.Where(row => ForbiddenCatalog.U(row, "level") <= world.Profile.Baseline.Role.Level)
            .OrderBy(row => ForbiddenCatalog.U(row, "defineid")).ToArray();
        state.ActiveSecretId = 0; progress.SecretShelf = null;
        if (eligible.Length != 0)
        {
            var offered = eligible[Sample(random, "secret-row", floor, eligible.Length)];
            var id = ForbiddenCatalog.U(offered, "defineid");
            var rowDraw = random[^1]; var pool = catalog.SecretPool(id);
            var selected = ForbiddenCatalog.SecretSelectorDefinitionIds.Contains(id)
                ? Sample(random, "secret-group:" + pool.Key, id, pool.Members.Count) : 0;
            var groupDraw = ForbiddenCatalog.SecretSelectorDefinitionIds.Contains(id) ? random[^1] : null;
            var resolved = ForbiddenCatalog.Reward(ForbiddenCatalog.U(offered, "enctype"), pool.Members[selected], offered.GetProperty("num").GetUInt64());
            progress.SecretShelf = new(progress.NextSecretShelfId, run.RunId, floor, id, world.Profile.Baseline.Role.Level, catalog.SecretSourceKey(id),
                ForbiddenCatalog.U(offered, "enctype"), ForbiddenCatalog.U(offered, "id"), ForbiddenCatalog.U(offered, "param"),
                resolved, pool.Key, pool.Sha256, rowDraw, groupDraw, false);
            progress.NextSecretShelfId = checked(progress.NextSecretShelfId + 1); state.ActiveSecretId = id;
        }
        var rooms = catalog.Table("sjzdmonster").Values.Where(row => ForbiddenCatalog.U(row, "layerid") == run.LayerId)
            .Select(row => ForbiddenCatalog.U(row, "defineid")).Order().ToArray();
        var index = Array.IndexOf(rooms, floor);
        if (index == rooms.Length - 1)
        {
            var first = !state.ClaimedLayerRewards.Contains(run.LayerId);
            var reward = catalog.Table("sjzdLayer")[run.LayerId].GetProperty(first ? "awardlist" : "ordinaryawardlist");
            acquired.AddRange(ForbiddenCatalog.Ordered(reward).Select(row => ForbiddenCatalog.Reward(row)));
            if (first) state.ClaimedLayerRewards.Add(run.LayerId);
            EndRun(progress, state);
        }
        else
        {
            state.CurrentFloor = rooms[index + 1]; progress.AttributeBundleId = progress.NextAttributeBundleId;
            progress.AttributeBundleFloor = floor;
            progress.NextAttributeBundleId = checked(progress.NextAttributeBundleId + 1);
            foreach (var tier in Enumerable.Range(1, 3))
            {
                var candidates = catalog.Table("sjzdprop").Values.Where(row => ForbiddenCatalog.U(row, "id") == tier)
                    .OrderBy(row => ForbiddenCatalog.U(row, "defineid")).ToArray();
                if (candidates.Length != 7) throw new InvalidDataException("Forbidden source attribute tier lost one of its exact seven options.");
                state.AttributeChoices.Add(ForbiddenCatalog.U(candidates[Sample(random, "attribute-tier" + tier, floor, candidates.Length)], "defineid"));
            }
        }
        ProjectPendingBox(account, state);
    }

    private int Sample(List<ForbiddenRandomDraw> audit, string kind, uint sourceId, int maximum)
    { var value = draw(maximum); if (value < 0 || value >= maximum) throw new InvalidDataException("Forbidden RNG returned a value outside the exact complete source interval."); audit.Add(new(kind, sourceId, maximum, value)); return value; }
    private static void EndRun(ForbiddenAccountState progress, ForbiddenLandState state)
    { progress.ActiveRun = null; progress.AttributeBundleId = 0; progress.AttributeBundleFloor = 0; progress.SecretShelf = null; state.ActiveLayer = 0; state.CurrentFloor = 0; state.AvailableStars = 0; state.SelectedAttributes.Clear(); state.AttributeChoices.Clear(); state.ActiveSecretId = 0; }
    private static readonly ulong[] BoxPrices = [30, 50, 70, 100, 150];
    private static void ProjectPendingBox(AccountRecord account, ForbiddenLandState state)
    {
        var box = account.Forbidden!.PendingBoxes.FirstOrDefault();
        state.PendingBox = box is null ? null : ForbiddenProtocol.WithBinding(new ForbiddenLandPendingBox
            { BoxId = box.BoxId, LayerId = box.LayerId, OpenCount = box.OpenCount, StackCount = 1 },
            new(ForbiddenCatalog.ManifestSha256, account.AccountId, box.RunId, 0, 0, 0, box.BoxId, 0, 0, BoxPrices[box.OpenCount], box.OpenCount));
    }

    private static ForbiddenCondition Condition(ForbiddenCatalog source, uint floor, DungeonBattleRun battle)
    {
        var row = source.Table("sjzdwintype")[floor]; var kind = ForbiddenCatalog.U(row, "wintype"); var parameter = ForbiddenCatalog.U(row, "param");
        return Condition(floor, kind, parameter, battle);
    }
    private static ForbiddenCondition Condition(uint floor, uint kind, uint parameter, DungeonBattleRun battle)
    {
        var players = battle.Actors.Where(actor => actor.Position is >= 1 and <= 6).ToArray();
        var maximum = players.Aggregate(BigInteger.Zero, (sum, actor) => sum + DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(actor.HeroSnapshot).Health);
        var current = players.Aggregate(BigInteger.Zero, (sum, actor) => sum + battle.FinalHealthByPosition[actor.Position]);
        var died = checked((uint)battle.Script.Events.Where(entry => entry.ActorDied?.ActorId is >= 1 and <= 6).Select(entry => entry.ActorDied.ActorId).Distinct().Count());
        var wiped = battle.FinalHealthByPosition.Where(pair => pair.Key is >= 7 and <= 12).All(pair => pair.Value == 0);
        var survived = players.Any(actor => battle.FinalHealthByPosition[actor.Position] > 0);
        var rule = kind switch { 1 => true, 2 => battle.Script.Rounds <= parameter, 3 => current * 100 > maximum * parameter,
            4 => died <= parameter, _ => throw new InvalidDataException($"Forbidden direct source floor{floor} has unknown win condition{kind}.") };
        return new(floor, kind, parameter, battle.Script.Rounds, current.ToString(System.Globalization.CultureInfo.InvariantCulture),
            maximum.ToString(System.Globalization.CultureInfo.InvariantCulture), died, wiped && survived && rule);
    }
    private static ulong BattleIdentity(ulong accountId, ByteString operation)
    {
        Span<byte> bytes = stackalloc byte[24]; BinaryPrimitives.WriteUInt64LittleEndian(bytes, accountId); operation.Span.CopyTo(bytes[8..]);
        var result = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
        return result == 0 ? throw new InvalidDataException("Forbidden actual operation produced a zero battle identity.") : result;
    }
    private static BattleResult Envelope(DungeonBattleRun battle, ForbiddenLandBattleCommit commit)
    {
        var bytes = battle.Script.ToByteArray(); using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, true)) gzip.Write(bytes);
        return new BattleResult { BattleId = battle.Script.BattleId, Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(buffer.ToArray()), FrozenScriptUncompressedSize = checked((uint)bytes.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(bytes)), StateOps = ByteString.CopyFrom(commit.ToByteArray()),
            Settlement = new() { Completion = battle.Script.Completion, Rounds = battle.Script.Rounds, SkipAllowed = true } };
    }
}
