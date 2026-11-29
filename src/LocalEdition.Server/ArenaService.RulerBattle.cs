using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public BattleResult RulerBattle(ulong id, StartArenaRulerBattleRequest request)
    {
        Operation(request.OperationId);
        if (!request.Equals(new StartArenaRulerBattleRequest { OperationId = request.OperationId })) throw Reject(ResultCode.BadPayload, "霸主挑战不能携带额外字段。");
        var key = Key(id, 64, request.OperationId); var hash = Hash(request.ToByteArray());
        return _store.CommitWithBattleEquipmentOwners((data, equipmentForOwner) =>
        {
            var now = _clock.GetUtcNow(); RequireRulerCurrent(data); SettleDue(data, now);
            var (account, world) = ReadRuler(data, id, now);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidateRulerOperation(key, old);
                if (old.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "霸主操作号已属于另一份真实请求。");
                var receipt = ReadRulerReceipt(old); var replay = BattleResult.Parser.ParseFrom(receipt.Response);
                var commit = ArenaCommit.Parser.ParseFrom(replay.StateOps); ReconcileRuler(commit, account, world);
                commit.Replayed = true; commit.Ruler = RulerProjection(data, account, world, now); replay.StateOps = commit.ToByteString();
                account.World = world.ToByteArray(); return replay;
            }
            var period = LatestRuler(data.Ruler!) ?? throw Reject(ResultCode.ActivityUnavailable, "当前没有霸主期次。");
            var at = now.ToUnixTimeMilliseconds(); var source = period.SourceAccount;
            if (period.Settled || at < period.OpensAtMs || at >= period.ClosesAtMs || source is null || period.Lives == 0 || at < period.RestUntilMs)
                throw Reject(ResultCode.ActivityUnavailable, "霸主未开放、未产生真人、休息中或已经终局。");
            if (source.AccountId == id) throw Reject(ResultCode.ActivityUnavailable, "霸主不能挑战自己。");
            if (period.Participants.TryGetValue(id, out var prior) && prior.Attempts >= RulerCatalog.ChallengeLimit(world.Profile.Baseline.VipLevel))
                throw Reject(ResultCode.ShopPurchaseLimit, "本期霸主挑战次数已用完。");
            account.World = world.ToByteArray(); var beforeAccount = Copy(account); var before = RulerCopy(period);
            var inputs = SoulCoreBattleRoleInputs.Capture(data, account); var sequence = data.Ruler!.NextSequence++;
            var equipment = equipmentForOwner(id);
            var run = PlayRuler(data, account, world, period, request, now, null, null, equipment);
            ApplyRulerBattle(data, period, account, world, run, sequence, at, equipmentKeys: equipment);
            account.World = world.ToByteArray();
            var commitResult = new ArenaCommit { RankBefore = account.Arena?.Rank ?? 0, Ruler = RulerProjection(data, account, world, now), RulerDamage = RulerContribution(run), BattleCompletion = run.Script.Completion };
            ReconcileRuler(commitResult, account, world);
            var result = RulerEnvelope(run, commitResult); var evidence = RulerEvidence(run);
            SaveRuler(data, key, new(ArenaRulerCatalog.Version, ArenaRulerCatalog.ManifestSha256, "battle", id, sequence, at,
                request.ToByteArray(), result.ToByteArray(), before, RulerCopy(period), beforeAccount, account.World, inputs, evidence));
            if (period.Lives == 0) SettleRuler(data, period, at);
            return result;
        });
    }
    private DungeonBattleRun PlayRuler(SaveData data, AccountRecord account, EnterWorldResponse world, ArenaRulerPeriod period,
        StartArenaRulerBattleRequest request, DateTimeOffset now, SeaTrialBattleEvidence? frozen, SoulCoreBattleRoleInputs.HistorySelection? history,
        IReadOnlyList<string>? equipmentKeys = null)
    {
        var players = Prepare(data, account, world, now, history, equipmentKeys: equipmentKeys);
        var source = Copy(period.SourceAccount!); var sourceWorld = World(source);
        var sourceHistory = period.SourceInputs!.Restore(source, data, period.FreezeKey);
        var baseAt = DateTimeOffset.FromUnixTimeMilliseconds(period.FrozenAtMs);
        var boundaryKey = frozen is null ? null : Key(account.AccountId,64,request.OperationId);
        var defenseBuff = NightMarketBuffEffects.AtSignedPrefix(data,source.AccountId,boundaryKey,now);
        if (defenseBuff is not null) NightMarketBuffEffects.Bind(sourceWorld,defenseBuff);
        else if (NightMarketBuffEffects.Read(sourceWorld) is not null)
            throw new InvalidDataException("Frozen ruler Buff input has no original signed use prefix.");
        var enemies = _battle.PrepareFrozenBaseBattlePlayers(data,source,sourceWorld,baseAt,now,sourceHistory,
            TitleEffects.Capture(source,sourceWorld,baseAt)).Select(actor =>
        {
            var hero = actor.Hero.Clone(); var position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u;
            if (actor.HiddenWeapon is null) hero.Health = checked(hero.Health * 10);
            return actor with { Hero = hero, Position = position, InitialCurrentHp = actor.HiddenWeapon is null
                ? RulerScaledHealth(period.CurrentHp[position],period.MaximumHp[position],hero.Health) : null };
        }).ToArray();
        var cursor = 0;
        int Draw(int upper)
        {
            if (frozen is not null)
            {
                if (cursor >= frozen.RandomDraws.Count || frozen.RandomDraws[cursor].UpperBound != upper) throw new InvalidDataException("Ruler frozen random order/bound differs from the real engine.");
                return frozen.RandomDraws[cursor++].Value;
            }
            var sample = _battleDraw(upper);
            if (sample < 0 || sample >= upper) throw new InvalidDataException("Ruler battle RNG is outside its requested interval.");
            return sample;
        }
        var run = DungeonBattleSimulation.Simulate(BattleIdentity(account.AccountId, 64, request.OperationId, 1),
            new BattleScenario(9000002, ArenaRulerCatalog.Version) { BattleType = 23 }, players.Concat(enemies).ToArray(), Draw);
        if (frozen is not null)
        {
            NightMarketBuffEffects.ValidateFrozenPrefix(data,boundaryKey!,account.AccountId,now,run.Actors.Where(row=>row.Position<=6));
            NightMarketBuffEffects.ValidateFrozenPrefix(data,boundaryKey!,source.AccountId,now,run.Actors.Where(row=>row.Position is >=7 and <=12));
            if (cursor != frozen.RandomDraws.Count || !RulerSame(RulerEvidence(run), frozen)) throw new InvalidDataException("Ruler actual source actors, full script, RNG, impacts, effects or final HP were changed.");
        }
        return run;
    }
    internal static ulong RulerScaledHealth(ulong current,ulong previousMaximum,ulong nextMaximum)
    {
        if (previousMaximum==0||nextMaximum==0||current>previousMaximum) throw new InvalidDataException("Ruler proportional HP requires valid previous and current life limits.");
        // Preserve the user's approved health fraction exactly; ceil never kills a living unit through rounding.
        return checked((ulong)((new System.Numerics.BigInteger(current)*nextMaximum+previousMaximum-1)/previousMaximum));
    }
    private static ulong RulerContribution(DungeonBattleRun run) => run.Impacts.Where(x => (x.SourceActorId is >= 1 and <= 6 or 13) && x.TargetActorId is >= 7 and <= 12)
        .Aggregate(0UL, (sum, impact) => checked(sum + impact.HpLoss));
    private void ApplyRulerBattle(SaveData data, ArenaRulerPeriod period, AccountRecord account, EnterWorldResponse world, DungeonBattleRun run, ulong sequence, long at,
        SoulCoreBattleRoleInputs.HistorySelection? history = null, IReadOnlyList<string>? equipmentKeys = null)
    {
        if (!period.Participants.TryGetValue(account.AccountId, out var participant))
        {
            participant = new() { AccountId = account.AccountId, Player = PlayerForWorld(data, account, world, account.Arena?.Rank ?? 0, false,
                DateTimeOffset.FromUnixTimeMilliseconds(at), history, equipmentKeys).ToByteArray() };
            period.Participants.Add(account.AccountId, participant);
        }
        participant.Attempts = checked(participant.Attempts + 1);
        var damage = RulerContribution(run); participant.Damage = checked(participant.Damage + damage);
        if (damage > 0) participant.ReachedSequence = sequence;
        period.MaximumHp = period.MaximumHp.Keys.ToDictionary(x => x,
            x => DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(run.Actors.Single(row=>row.Position==x).HeroSnapshot).Health);
        period.CurrentHp = period.MaximumHp.Keys.ToDictionary(x => x, x => run.FinalHealthByPosition[x]);
        if (period.CurrentHp.Values.All(x => x == 0))
        {
            period.Lives = checked(period.Lives - 1);
            period.RestUntilMs = period.Lives == 0 ? 0 : checked(at + 10000);
        }
    }
    private static SeaTrialBattleEvidence RulerEvidence(DungeonBattleRun run) => new(run.Script.BattleId, 9000002, run.Script.ToByteArray(), run.Actors, run.Draws, run.Impacts,
        run.AttributeDraws, run.RandomDraws, run.Targets, run.Effects, run.FinalHealthByPosition.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value));
    private static BattleResult RulerEnvelope(DungeonBattleRun run, ArenaCommit commit)
    {
        var bytes = run.Script.ToByteArray(); using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, true)) gzip.Write(bytes);
        return new() { BattleId = run.Script.BattleId, Compression = BattleScriptCompression.Gzip, FrozenScript = ByteString.CopyFrom(buffer.ToArray()), FrozenScriptUncompressedSize = checked((uint)bytes.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(bytes)), StateOps = commit.ToByteString(),
            Settlement = new() { Completion = run.Script.Completion, Rounds = run.Script.Rounds, Damage = RulerContribution(run), SkipAllowed = true } };
    }
    private void ReconcileRuler(ArenaCommit commit, AccountRecord account, EnterWorldResponse world)
    {
        if (account.Arena is not null) { ReconcileBattle(commit, account, world); return; }
        // An account may challenge the ruler without having entered the ordinary arena board.
        commit.RankAfter = 0; commit.HighestRank = 0;
        commit.CurrencyBalances.Clear(); commit.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        var quantities = world.Inventory.Baseline.Items.ToDictionary(x => x.ItemId, x => x.Quantity);
        commit.ItemStacks.Clear(); commit.ItemStacks.Add(_items.Select(x => new ItemStack { ItemId = x, Quantity = quantities.GetValueOrDefault(x) }));
        commit.PlayerLevel = world.Profile.Baseline.Role.Level; commit.ExperienceBalance = world.Profile.Baseline.Experience;
        commit.RequiredExperience = commit.PlayerLevel == 180 ? 0 : _dungeons.Experience.Levels.Single(x => x.Level == commit.PlayerLevel + 1).EffectiveExperience;
        commit.ProtagonistUpsert = world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).Single(x => x.HeroInstanceId == 1).Clone(); commit.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }
}
