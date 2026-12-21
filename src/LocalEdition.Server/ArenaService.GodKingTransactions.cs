using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.GodKing.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public BattleResult GodKingBattle(ulong id, StartGodKingBattleRequest request)
    {
        Operation(request.OperationId);
        if (!request.Equals(new StartGodKingBattleRequest { OperationId = request.OperationId })) throw Reject(ResultCode.BadPayload, "神王匹配不接受伪造目标或额外字段。");
        return _store.CommitWithBattleEquipmentOwners((data, equipmentForOwner) =>
        {
            var now = _clock.GetUtcNow(); RequireGodKingCurrent(data); SettleDue(data, now);
            var (account, world) = ReadGodKing(data, id, now); var key = Key(id, 208, request.OperationId);
            if (GodReplay(data, key, request, out var old))
            {
                var replay = BattleResult.Parser.ParseFrom(old!.Response); var commit = ArenaCommit.Parser.ParseFrom(replay.StateOps);
                ReconcileRuler(commit, account, world); SetGodCommit(commit, data, data.GodKing!, account, world, now);
                commit.Replayed = true; replay.StateOps = commit.ToByteString(); account.World = world.ToByteArray(); return replay;
            }
            if (!GodMatchesOpen(now)) throw Reject(ResultCode.ActivityUnavailable, "本赛季已于周日22点结算，周一零点开启下一赛季。");
            RequireGodMatchRemaining(data.GodKing!, id, now);
            var pool = GodOpponents(data, account, world, now).ToArray(); var opponent = pool.FirstOrDefault();
            if (opponent.Account is null) throw Reject(ResultCode.ActivityUnavailable, "同服没有另一位30级真实角色，未扣匹配次数。");
            var before = GodCopy(data.GodKing!); account.World = world.ToByteArray(); var frozen = Copy(account);
            var target = Copy(opponent.Account); target.World = opponent.World.ToByteArray();
            var candidates = pool.Select(value =>
            {
                var frozenCandidate = Copy(value.Account); frozenCandidate.World = value.World.ToByteArray();
                return new GodKingMatchCandidate(frozenCandidate, SoulCoreBattleRoleInputs.Capture(data, value.Account));
            }).ToArray();
            var inputs = SoulCoreBattleRoleInputs.Capture(data, account); var targetInputs = SoulCoreBattleRoleInputs.Capture(data, target);
            var equipment = equipmentForOwner(id);
            var targetEquipment = equipmentForOwner(target.AccountId);
            var run = PlayGodKing(data, account, world, target, request, now, null, null, null, equipment, targetEquipment);
            var response = ApplyGodBattle(data, data.GodKing!, account, world, target, run, now,
                equipmentKeys: equipment, targetEquipmentKeys: targetEquipment);
            account.World = world.ToByteArray();
            SaveGodKing(data, "battle", id, now.ToUnixTimeMilliseconds(), request.ToByteArray(), response.ToByteArray(), before, frozen, target,
                account.World, inputs, targetInputs, GodEvidence(run), candidates, key);
            return response;
        });
    }
    private DungeonBattleRun PlayGodKing(SaveData data, AccountRecord account, EnterWorldResponse world, AccountRecord target, StartGodKingBattleRequest request,
        DateTimeOffset now, SeaTrialBattleEvidence? frozen, SoulCoreBattleRoleInputs.HistorySelection? history, SoulCoreBattleRoleInputs.HistorySelection? targetHistory,
        IReadOnlyList<string>? equipmentKeys = null, IReadOnlyList<string>? targetEquipmentKeys = null)
    {
        var attackers = Prepare(data, account, world, now, history, equipmentKeys: equipmentKeys); var defenderWorld = World(target);
        var enemies = Prepare(data, target, defenderWorld, now, targetHistory, equipmentKeys: targetEquipmentKeys)
            .Select(x => x with { Position = x.HiddenWeapon is null ? checked(x.Position + 6) : 14u });
        var cursor = 0;
        int Draw(int upper)
        {
            if (frozen is not null)
            {
                if (cursor >= frozen.RandomDraws.Count || frozen.RandomDraws[cursor].UpperBound != upper) throw new InvalidDataException("GodKing source random order or bound changed.");
                return frozen.RandomDraws[cursor++].Value;
            }
            var sample = _battleDraw(upper);
            if (sample < 0 || sample >= upper) throw new InvalidDataException("GodKing random draw is outside its actual engine range.");
            return sample;
        }
        var run = DungeonBattleSimulation.Simulate(BattleIdentity(account.AccountId, 208, request.OperationId, 1), new BattleScenario(9000003, GodKingCatalog.Version) { BattleType = 26 }, attackers.Concat(enemies).ToArray(), Draw);
        if (frozen is not null && (cursor != frozen.RandomDraws.Count || !GodSame(GodEvidence(run), frozen))) throw new InvalidDataException("GodKing frozen actors, full battle, random values, effects or final HP changed.");
        return run;
    }
    private static void RequireGodMatchRemaining(GodKingWorldState state, ulong id, DateTimeOffset now)
    {
        var quota = CurrentGodSeason(state, now)?.Participants.GetValueOrDefault(id)?.Quotas.GetValueOrDefault(GodDay(now));
        if (quota is not null && quota.FreeUsed == 10 && quota.BoughtUsed == quota.Bought)
            throw Reject(ResultCode.ShopPurchaseLimit, "今日神王匹配次数已用完。");
    }
    private static SeaTrialBattleEvidence GodEvidence(DungeonBattleRun run) => new(run.Script.BattleId, 9000003, run.Script.ToByteArray(), run.Actors, run.Draws, run.Impacts, run.AttributeDraws, run.RandomDraws, run.Targets, run.Effects, run.FinalHealthByPosition.OrderBy(x => x.Key).ToDictionary(x => x.Key, x => x.Value));
    private BattleResult ApplyGodBattle(SaveData data, GodKingWorldState state, AccountRecord account, EnterWorldResponse world, AccountRecord target, DungeonBattleRun run, DateTimeOffset now,
        SoulCoreBattleRoleInputs.HistorySelection? history = null, SoulCoreBattleRoleInputs.HistorySelection? targetHistory = null,
        IReadOnlyList<string>? equipmentKeys = null, IReadOnlyList<string>? targetEquipmentKeys = null)
    {
        var season = GodSeason(state, now); var player = PlayerForWorld(data, account, world, 0, false, now, history, equipmentKeys);
        var participant = GodParticipant(season, account.AccountId, player); var quota = GodQuota(participant, now);
        if (quota.BoughtUsed < quota.Bought) quota.BoughtUsed++;
        else if (quota.FreeUsed < GodKingRules.DailyFreeMatches) quota.FreeUsed++;
        else throw Reject(ResultCode.ShopPurchaseLimit, "今日神王匹配次数已用完。");
        ObserveGodPower(state, participant, player, state.NextSequence);
        var won = run.Script.Completion == BattleCompletionReason.Victory; var grade = GodKingRules.Grade(participant.Points);
        var change = won ? grade.WinPoints : grade.LossPoints;
        participant.Points = checked(participant.Points + change); participant.Matches = checked(participant.Matches + 1);
        if (won) participant.Wins = checked(participant.Wins + 1); else participant.Losses = checked(participant.Losses + 1);
        participant.ReachedSequence = state.NextSequence;
        var commit = new ArenaCommit { RankBefore = account.Arena?.Rank ?? 0, BattleCompletion = run.Script.Completion, GodKingWon = won, GodKingPointChange = change,
            GodKingTarget = PlayerForWorld(data, target, World(target), 0, true, now, targetHistory, targetEquipmentKeys) };
        ReconcileRuler(commit, account, world); SetGodCommit(commit, data, state, account, world, now);
        return Envelope(run, commit);
    }
    private void SetGodCommit(ArenaCommit commit, SaveData data, GodKingWorldState state, AccountRecord account, EnterWorldResponse world, DateTimeOffset now)
    {
        var projection = GodKingProjection(data, state, account, world, now, false);
        commit.GodKingGradeId = projection.GradeId; commit.GodKingPoints = projection.Points; commit.GodKingMatchCount = projection.MatchCount;
        commit.GodKingDailyRewardState = projection.DailyRewardState; commit.GodKingDailyRewardGradeId = projection.DailyRewardGradeId;
        commit.GodKingSeasonId = projection.SeasonId; commit.GodKingWins = projection.Wins; commit.GodKingLosses = projection.Losses;
    }
    private bool GodReplay(SaveData data, string key, IMessage request, out OperationRecord? old)
    {
        if (!data.Operations.TryGetValue(key, out old)) return false;
        ValidateGodKingOperation(key, old);
        if (old.RequestSha256 != Hash(request.ToByteArray())) throw Reject(ResultCode.RequestConflict, "神王操作号已经属于另一份真实请求。");
        ValidateGodKingSource(data, key, old.GodKingReceipt!); return true;
    }
    public BuyGodKingMatchCountResponse BuyGodKingMatches(ulong id, BuyGodKingMatchCountRequest request)
    {
        Operation(request.OperationId);
        if (request.Count == 0 || !request.Equals(new BuyGodKingMatchCountRequest { OperationId = request.OperationId, Count = request.Count })) throw Reject(ResultCode.BadPayload, "神王购次要求正整数及原操作号。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireGodKingCurrent(data); SettleDue(data, now);
            var (account, world) = ReadGodKing(data, id, now); var key = Key(id, 209, request.OperationId);
            if (GodReplay(data, key, request, out var old))
            {
                var replay = BuyGodKingMatchCountResponse.Parser.ParseFrom(old!.Response); replay.Replayed = true;
                replay.State = GodKingProjection(data, data.GodKing!, account, world, now, false, liveTitles: true); _rewards.Reconcile(replay.Grant, world); account.World = world.ToByteArray(); return replay;
            }
            account.World = world.ToByteArray(); var before = GodCopy(data.GodKing!); var frozen = Copy(account); var inputs = SoulCoreBattleRoleInputs.Capture(data, account);
            var response = ApplyGodPurchase(data, data.GodKing!, account, world, request, now); account.World = world.ToByteArray();
            SaveGodKing(data, "buy", id, now.ToUnixTimeMilliseconds(), request.ToByteArray(), response.ToByteArray(), before, frozen, afterWorld: account.World, roleInputs: inputs, key: key);
            return response;
        });
    }
    private BuyGodKingMatchCountResponse ApplyGodPurchase(SaveData data, GodKingWorldState state, AccountRecord account, EnterWorldResponse world, BuyGodKingMatchCountRequest request, DateTimeOffset now, SoulCoreBattleRoleInputs.HistorySelection? history = null)
    {
        if (!GodMatchesOpen(now)) throw Reject(ResultCode.ActivityUnavailable, "神王赛季已经结算，无法购买本赛季次数。");
        var season = GodSeason(state, now); var participant = GodParticipant(season, account.AccountId, PlayerForWorld(data, account, world, 0, false, now, history)); var quota = GodQuota(participant, now);
        if (checked(quota.Bought + request.Count) > GodKingRules.BuyLimit(world.Profile.Baseline.VipLevel)) throw Reject(ResultCode.ShopPurchaseLimit, "今日神王购买次数达到原VIP上限。");
        var price = checked((ulong)GodKingRules.PurchaseCost * request.Count); var diamonds = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 3);
        if (diamonds.Balance < price) throw Reject(ResultCode.ShopCurrencyNotEnough, "购买神王次数所需钻石不足。");
        diamonds.Balance -= price; quota.Bought = checked(quota.Bought + request.Count);
        var grant = _rewards.Grant(account, world, now, []);
        return new BuyGodKingMatchCountResponse { State = GodKingProjection(data, state, account, world, now, false), Costs = { new ArenaReward { RewardType = 95, Quantity = price } }, Grant = grant };
    }
    public ClaimGodKingDailyRewardResponse ClaimGodKingDaily(ulong id, ClaimGodKingDailyRewardRequest request)
    {
        Operation(request.OperationId);
        if (!request.Equals(new ClaimGodKingDailyRewardRequest { OperationId = request.OperationId })) throw Reject(ResultCode.BadPayload, "神王日奖领取参数无效。");
        return _store.Commit(data =>
        {
            var now = _clock.GetUtcNow(); RequireGodKingCurrent(data); SettleDue(data, now);
            var (account, world) = ReadGodKing(data, id, now); var key = Key(id, 210, request.OperationId);
            if (GodReplay(data, key, request, out var old))
            {
                var replay = ClaimGodKingDailyRewardResponse.Parser.ParseFrom(old!.Response); replay.Replayed = true;
                replay.State = GodKingProjection(data, data.GodKing!, account, world, now, false, liveTitles: true); _rewards.Reconcile(replay.Grant, world); account.World = world.ToByteArray(); return replay;
            }
            account.World = world.ToByteArray(); var before = GodCopy(data.GodKing!); var frozen = Copy(account); var inputs = SoulCoreBattleRoleInputs.Capture(data, account);
            var response = ApplyGodClaim(data, data.GodKing!, account, world, now); account.World = world.ToByteArray();
            SaveGodKing(data, "claim", id, now.ToUnixTimeMilliseconds(), request.ToByteArray(), response.ToByteArray(), before, frozen, afterWorld: account.World, roleInputs: inputs, key: key);
            return response;
        });
    }
    private ClaimGodKingDailyRewardResponse ApplyGodClaim(SaveData data, GodKingWorldState state, AccountRecord account, EnterWorldResponse world, DateTimeOffset now, SoulCoreBattleRoleInputs.HistorySelection? history = null)
    {
        var award = state.Seasons.Values.SelectMany(x => x.DailyAwards).Where(x => x.AccountId == account.AccountId && !x.Claimed).OrderBy(x => x.CutoffMs).FirstOrDefault()
            ?? throw Reject(ResultCode.RequestConflict, "没有实际冻结且尚未领取的神王日奖。");
        var rewards = GodKingRules.Grades.Single(x => x.GradeId == award.GradeId).DailyRewards;
        var grant = _rewards.Grant(account, world, now, rewards.Select(ArenaCatalog.Summary)); award.Claimed = true;
        return new ClaimGodKingDailyRewardResponse { State = GodKingProjection(data, state, account, world, now, false, history), Rewards = { rewards.Select(x => x.Clone()) }, Grant = grant };
    }
}
