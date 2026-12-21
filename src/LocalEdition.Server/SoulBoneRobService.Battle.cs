using System.Buffers.Binary;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulBone.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    public RobSoulBoneResponse Rob(ulong accountId, RobSoulBoneRequest request)
    {
        Operation(request.ActionId);
        var fragment = Fragment(request.FragmentItemId);
        var targetPlayerId = SoulBoneRobWireSchema.ReadRequestTargetPlayerId(request);
        if (targetPlayerId != 0)
            return RobPlayer(accountId, request, targetPlayerId, fragment);
        var maximum = Maximum(request);
        return _store.CommitWithBattleEquipmentOwners((data, equipmentKeys) =>
        {
            var (account, world, _, partners, _) = Read(data, accountId, equipmentKeys);
            var key = Key(accountId, 48, request.ActionId);
            if (Replay(data, key, request, request.ActionId, 48, out var receipt))
            {
                var replay = RobSoulBoneResponse.Parser.ParseFrom(receipt.Response);
                Reconcile(replay.LootMutation, world); replay.LootMutation.Replayed = true;
                return replay;
            }
            if (request.Mode != SoulBoneRobMode.OneKey)
            {
                RequireSibling(world, fragment.DefinitionId);
                if (account.SoulBoneRob!.CandidateFragmentItemId != request.FragmentItemId ||
                    !account.SoulBoneRob.CandidateDefinitionIds.Contains(request.OpponentDefinitionId))
                    throw Reject(ResultCode.SoulBoneTargetInvalid, "Choose an opponent from this account's last published list for the requested source fragment.");
            }
            var coreBefore=DungeonService.CoreContext(account);
            var response = new RobSoulBoneResponse { ActionId = request.ActionId, ActionStatus = SoulBoneActionStatus.Sealed,
                StopReason = SoulBoneRobStopReason.AttemptCompleted, LootMutation = new SoulBoneRobMutation() };
            var random = new List<SoulBoneRobRandomDraw>(); var battles = new List<SoulBoneRobBattleEvidence>();
            uint energyItems = 0;
            if (ItemCount(world, request.FragmentItemId) > 0)
            {
                response.StopReason = SoulBoneRobStopReason.AlreadyAcquired;
                Reconcile(response.LootMutation, world);
                Save(data, key, 48, request, response, random, battles, 0);
                return response;
            }
            var now = _clock.GetUtcNow(); ResourceRecovery.Settle(world, now);
            var commitMs = now.ToUnixTimeMilliseconds();
            var festivalWindowId = FestivalActivityService.ActiveWindowForBattle(data, commitMs, out var festivalTable, 2003u);
            var festivalDrops = new List<NormalDropReward>();
            var titleBefore=TitleEffects.Capture(account,world,now);
            var committedEquipment = equipmentKeys(accountId);
            var energy = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8);
            var dayEnsured = false;
            for (uint sequence = 1; sequence <= maximum; sequence++)
            {
                if (energy.Balance < 2)
                {
                    if (request.Mode != SoulBoneRobMode.OneKey || !request.AutoUseEnergyItem)
                    { response.StopReason = SoulBoneRobStopReason.EnergyNotEnough; break; }
                    if (ItemCount(world, 40002) == 0)
                    { response.StopReason = SoulBoneRobStopReason.EnergyItemNotEnough; break; }
                    EnsureDay();
                    // Native auto-use is reached only below2; one source sausage restores its full10.
                    SpendItem(world, 40002, 1);
                    energy.Balance = checked(energy.Balance + _catalog.SoulBones.Source.RobEnergyItemRestore);
                    energyItems = checked(energyItems + 1);
                }
                EnsureDay();
                energy.Balance -= 2;
                var opponentId = request.Mode == SoulBoneRobMode.OneKey
                    ? checked((uint)Draw(random, sequence, "opponent", 10) + 1) : request.OpponentDefinitionId;
                var npc = _catalog.Npcs[opponentId];
                var playerLevel = world.Profile.Baseline.Role.Level;
                var players = _dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world, now, committedEquipment, frozenTitle:titleBefore);
                var enemies = _catalog.CreateNpcEnemies(_dungeonCatalog.Enemies, npc.Level);
                var battle = DungeonBattleSimulation.Simulate(BattleId(request.ActionId, sequence),
                    new BattleScenario(101, SoulBoneRobCatalog.Version) { BattleType = 6 }, players.Concat(enemies).ToArray(), _battleDraw);
                var script = battle.Script.ToByteArray();
                battles.Add(new(sequence, npc.DefinitionId, npc.Level, playerLevel, script, Hash(script), battle.Actors,
                    battle.Draws, battle.Impacts, battle.AttributeDraws, battle.RandomDraws, battle.Targets, battle.Effects, battle.FinalHealthByPosition));
                var run = new SoulBoneRobRunResult { Sequence = sequence, Experience = checked(playerLevel * 10),
                    SoulCoins = checked((uint)(500 + Draw(random, sequence, "base-soul-coins", 501))) };
                var won = battle.Script.Completion == BattleCompletionReason.Victory;
                run.Won = won && Draw(random, sequence, "target-drop", 10000) < SoulBoneRobCatalog.SuccessBasisPoints(fragment.Quality);
                run.FragmentQuantity = run.Won ? 1uL : 0uL;
                var pool = _catalog.Pool(playerLevel);
                var cardValue = Draw(random, sequence, "card", pool.WeightTotal);
                var boundary = 0;
                var selected = pool.Rows.First(row => (boundary = checked(boundary + row.Weight)) > cardValue);
                var quantity = selected.Quantity == 0
                    ? checked((ulong)(500 + Draw(random, sequence, "dynamic-card-soul-coins", 501))) : selected.Quantity;
                run.CardReward = new SoulBoneRobRewardSummary { RewardType = selected.RewardType, DefinitionId = selected.DefinitionId, Quantity = quantity };
                var grants = new List<ResourceRewardSummary>
                {
                    new() { RewardType = 52, Quantity = run.SoulCoins },
                    new() { RewardType = selected.RewardType, DefinitionId = selected.DefinitionId, Quantity = quantity }
                };
                if (run.Won) grants.Add(new() { RewardType = 4, DefinitionId = request.FragmentItemId, Quantity = 1 });
                if (won && festivalTable is not null)
                {
                    foreach (var drop in festivalTable.Drops)
                    {
                        if (Draw(random, sequence, $"festival-2003-{drop.SourceIndex}", 10000) < drop.Odds)
                        {
                            grants.Add(new() { RewardType = drop.RewardType, DefinitionId = drop.DefinitionId, Quantity = drop.Quantity });
                            festivalDrops.Add(new NormalDropReward(drop.RewardType, drop.DefinitionId, drop.Quantity));
                        }
                    }
                }
                _rewards.Grant(account, world, now, grants);
                PlayerProgression.AddExperience(world, partners, _dungeonCatalog, _growth, run.Experience, HeartMethodService.Context(account.HeartMethods,now,SoulCoreService.CombatContext(account.SoulCore),titleBefore), account);
                account.PartnerState = partners.ToByteArray();
                ResourceRecovery.AfterMutation(world);
                AddProgress(Block(world), 101, 1);
                DailyTaskService.Record(account, DailyTaskService.SoulBoneRobCounter, 1);
                response.Runs.Add(run);
                response.ProcessedTotal = sequence; response.AppliedTotal = sequence; response.SealedTotal = sequence;
                response.GainedExperience = checked(response.GainedExperience + run.Experience);
                response.GainedSoulCoins = checked(response.GainedSoulCoins + run.SoulCoins);
                if (ItemCount(world, request.FragmentItemId) > 0)
                { response.StopReason = SoulBoneRobStopReason.FragmentAcquired; break; }
                if (sequence == maximum) response.StopReason = request.Mode == SoulBoneRobMode.OneKey
                    ? SoulBoneRobStopReason.ActionLimit : SoulBoneRobStopReason.AttemptCompleted;
            }
            response.UsedEnergyItem = energyItems != 0;
            if (battles.Count == 0)
                festivalWindowId = null;
            if (festivalWindowId is not null)
            {
                FestivalActivityService.RefreshHome(data, world, now);
                ResourceRecovery.AfterMutation(world);
            }
            Reconcile(response.LootMutation, world);
            account.World = world.ToByteArray();
            Save(data, key, 48, request, response, random, battles, energyItems,coreBefore,titleBefore,
                festivalWindowId, festivalWindowId is null ? null : FestivalActivityService.AggregateRewards(festivalDrops),
                battles.Count == 0 ? null : commitMs);
            return response;

            void EnsureDay()
            {
                if (dayEnsured) return;
                DailyTaskService.EnsureDay(account, world, now); dayEnsured = true;
            }
        });
    }

    private static ulong BattleId(ByteString action, uint sequence)
    {
        Span<byte> input = stackalloc byte[20]; action.Span.CopyTo(input);
        BinaryPrimitives.WriteUInt32LittleEndian(input[16..], sequence);
        var identity = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(input));
        if (identity == 0) throw new InvalidDataException("The exact soul-bone battle action/sequence produced an invalid zero battle identity.");
        return identity;
    }
}
