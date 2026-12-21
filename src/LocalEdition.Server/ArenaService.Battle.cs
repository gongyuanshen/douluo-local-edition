using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public BattleResult Battle(ulong id, StartArenaBattleRequest request)
    {
        Operation(request.OperationId);
        if (request.TargetRank == 0 || !request.TargetRobot && request.TargetPlayerId == 0)
            throw Reject(ResultCode.BadPayload, "Arena single battle requires the exact published target identity.");
        return Fight(id, 61, request.OperationId, request, request.TargetRank, 1, false, request.TargetRobot, request.TargetPlayerId);
    }
    public BattleResult Series(ulong id, RunArenaSeriesRequest request)
    {
        Operation(request.OperationId);
        if (request.TargetRank == 0 || request.Count is < 1 or > 99)
            throw Reject(ResultCode.BadPayload, "Native arena series requires a source target and count1–99.");
        return Fight(id, 62, request.OperationId, request, request.TargetRank, request.Count, request.AutoUseEnergyItem, null, null);
    }
    private BattleResult Fight(ulong id, ushort command, ByteString operation, IMessage request, uint targetRank, uint count, bool autoUse, bool? robot, ulong? targetId) => _store.CommitWithBattleEquipmentOwners((data,equipmentKeys) =>
    {
        var now = _clock.GetUtcNow();
        SettleDue(data, now);
        var attackerEquipment = equipmentKeys(id);
        var training = new DungeonService.BattleTrainingInputs();
        var (account, world) = Read(data, id, now, attackerEquipment, training);
        var key = Key(id, command, operation);
        if (data.Operations.TryGetValue(key, out var prior))
        {
            ValidateOperationSource(prior, command);
            if (prior.RequestSha256 != Hash(request.ToByteArray()))
                throw Reject(ResultCode.RequestConflict, "The actual arena battle operation already belongs to different parameters.");
            ValidateSource(data, prior.ArenaReceipt!);
            var result = BattleResult.Parser.ParseFrom(prior.Response);
            var commit = ArenaCommit.Parser.ParseFrom(result.StateOps);
            var touchedExt = commit.ItemStacks.Select(x => x.ItemId).Where(itemId => !_items.Contains(itemId)).ToHashSet();
            ReconcileBattle(commit, account, world, touchedExt);
            commit.Replayed = true;
            result.StateOps = ByteString.CopyFrom(commit.ToByteArray());
            account.World = world.ToByteArray();
            return result;
        }
        if (account.Arena is null)
            throw Reject(ResultCode.RequestConflict, "Read the real arena candidates before challenging.");
        if (command == 62 && world.Profile.Baseline.Role.Level < 40 && world.Profile.Baseline.VipLevel < 4)
            throw Reject(ResultCode.ActivityUnavailable, "Source arena series requires player40 orVIP4.");
        var target = Target(data, account, targetRank, robot, targetId);
        var ms = now.ToUnixTimeMilliseconds();
        if (account.Arena.LastBattleAtMs != 0 && ms - account.Arena.LastBattleAtMs < 500)
            throw Reject(ResultCode.RequestConflict, "竞技请求过快；已提交战斗之间需要500毫秒，不会重复扣费或计次。");
        var before = Copy(account);
        before.World = world.ToByteArray();
        var defenderEquipment = target.Robot ? null : equipmentKeys(target.Identity);
        if (!target.Robot)
        {
            var actualDefender = Account(data, target.Identity);
            var frozenDefender = World(actualDefender);
            _ = _battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data,actualDefender,frozenDefender,now,defenderEquipment!,dressPvp:true,training:training);
            actualDefender.World = frozenDefender.ToByteArray();
        }
        var defender = target.Robot ? null : Copy(Account(data, target.Identity));
        Dictionary<ulong,SoulCoreBattleRoleInputs>? roleInputs=null;
        if(before.SoulCore is not null||defender?.SoulCore is not null)
        {
            var sourceInputs=new SoulCoreBattleRoleInputs.BeforeCurrentAction(data);
            roleInputs=new(){[id]=sourceInputs.Capture(before)};
            if(defender is not null)roleInputs.Add(defender.AccountId,sourceInputs.Capture(defender));
        }
        var random = new List<ArenaRandomDraw>();
        var evidence = new List<ArenaBattleEvidence>();
        var energyItems = 0u;
        var initialRank = account.Arena.Rank;
        var rankSequenceBefore = data.Arena!.NextBattleSequence;
        var commitResult = new ArenaCommit { RankBefore = initialRank };
        var festivalWindowId = FestivalActivityService.ActiveWindowForBattle(data, ms, out var festivalTable, 2002u);
        var touchedExtensionItems = new HashSet<uint>();
        DungeonBattleRun? first = null;
        for (uint run = 1; run <= count; run++)
        {
            var energy = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 8);
            if (energy.Balance < 2)
            {
                if (!autoUse || Items(world, 40002) == 0)
                    break;
                SpendItem(world, 40002, 1);
                energy.Balance = checked(energy.Balance + 10);
                energyItems++;
            }
            DailyTaskService.EnsureDay(account, world, now);
            energy.Balance -= 2;
            var playerLevel = world.Profile.Baseline.Role.Level;
            var attackers = _battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data,account,world,now,attackerEquipment,dressPvp:true,training:training);
            // Exact C player rage/skills/passives are retained; unlike source-NPC construction, no player+2 override is introduced.
            var targetWorld = target.Robot ? null : World(Account(data, target.Identity));
            var enemies = target.Robot ? _catalog.NpcActors(target.Identity) : _battle.PrepareCurrentBattlePlayersWithEquipmentKeys(data,Account(data,target.Identity),targetWorld!,now,defenderEquipment!,dressPvp:true,training:training).Select(a => a with { Position = a.HiddenWeapon is null ? checked(a.Position + 6) : 14u }).ToArray();
            var battleDraws = new List<ArenaRandomDraw>();
            var battleId = BattleIdentity(id, command, operation, run);
            var battle = DungeonBattleSimulation.Simulate(battleId, new BattleScenario(targetRank, ArenaCatalog.Version) { BattleType = 8 }, attackers.Concat(enemies).ToArray(), upper =>
            {
                var value = _battleDraw(upper);
                if (value < 0 || value >= upper)
                    throw new InvalidDataException("Arena battle RNG returned a value outside the requested actual interval.");
                battleDraws.Add(new(run, "battle", upper, value));
                return value;
            });
            first ??= battle;
            var won = battle.Script.Completion == BattleCompletionReason.Victory;
            var oldRank = account.Arena.Rank;
            var oldHighest = account.Arena.HighestRank;
            var currentTarget = data.Arena!.Ranks.Single(p => p.Value == target).Key;
            if (won && currentTarget < oldRank)
            {
                data.Arena.Ranks[oldRank] = target;
                data.Arena.Ranks[currentTarget] = new(false, id);
                account.Arena.Rank = currentTarget;
                if (!target.Robot)
                    Account(data, target.Identity).Arena!.Rank = oldRank;
                account.Arena.HighestRank = Math.Min(oldHighest, currentTarget);
            }
            var transition = new ArenaRankTransition(data.Arena.NextBattleSequence++, oldRank, account.Arena.Rank, oldHighest, account.Arena.HighestRank);
            var prestige = won ? 300uL : 150uL;
            var coins = checked((ulong)(500 + Draw(random, run, "base-soul-coins", 501)));
            var xp = checked((ulong)playerLevel * 10);
            var normal = new[] { new ArenaReward { RewardType = 59, Quantity = prestige }, new ArenaReward { RewardType = 52, Quantity = coins }, new ArenaReward { RewardType = 7, Quantity = xp } };
            var grants = normal.Where(r => r.RewardType != 7).Select(ArenaCatalog.Summary).ToList();
            ArenaReward? card = null;
            if (won)
            {
                var pool = _catalog.Pool(playerLevel);
                var pick = Draw(random, run, "card", pool.WeightTotal);
                var boundary = 0;
                var branch = pool.Branches.First(b => (boundary = checked(boundary + b.Weight)) > pick);
                var quantity = branch.Quantity == 0 ? checked((ulong)(500 + Draw(random, run, "dynamic-card-soul-coins", 501))) : branch.Quantity;
                card = new()
                {
                    RewardType = branch.RewardType,
                    DefinitionId = branch.DefinitionId,
                    Quantity = quantity
                };
                grants.Add(ArenaCatalog.Summary(card));
            }
            var firstHighest = checked(FirstValue(account.Arena.HighestRank) - FirstValue(oldHighest));
            if (firstHighest > 0)
            {
                var reward = new ArenaReward { RewardType = 95, Quantity = firstHighest };
                grants.Add(ArenaCatalog.Summary(reward));
                commitResult.BreakthroughRewards.Add(reward);
            }
            var festivalRunRewards = new List<ArenaReward>();
            if (won && festivalTable is not null)
            {
                foreach (var drop in festivalTable.Drops)
                {
                    if (Draw(random, run, $"festival-2002-{drop.SourceIndex}", 10000) < drop.Odds)
                    {
                        var festReward = new ArenaReward
                        {
                            RewardType = drop.RewardType,
                            DefinitionId = drop.DefinitionId,
                            Quantity = drop.Quantity
                        };
                        grants.Add(ArenaCatalog.Summary(festReward));
                        festivalRunRewards.Add(festReward);
                        if (!_items.Contains(drop.DefinitionId))
                            touchedExtensionItems.Add(drop.DefinitionId);
                    }
                }
            }
            _rewards.Grant(account, world, now, grants);
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
            PlayerProgression.AddExperience(world, partners, _dungeons, _growth, xp, HeartMethodService.Context(account, now), account);
            account.PartnerState = partners.ToByteArray();
            ResourceRecovery.AfterMutation(world);
            DailyTaskService.Record(account, DailyTaskService.ArenaCounter, 1);
            commitResult.Rewards.Add(normal.Select(r => r.Clone()).Concat(festivalRunRewards.Select(r => r.Clone())));
            var row = new ArenaSeriesResult { Index = run, Won = won, MaximumPlayerLevel = world.Profile.Baseline.Role.Level == 180, Rewards = { normal.Select(r => r.Clone()).Concat(festivalRunRewards.Select(r => r.Clone())) } };
            if (card is not null)
            {
                row.CardReward = card.Clone();
                if (run == 1)
                    commitResult.CardReward = card.Clone();
            }
            commitResult.SeriesResults.Add(row);
            var bytes = battle.Script.ToByteArray();
            evidence.Add(new(run, battleId, transition.Sequence, playerLevel, target.Robot ? ArenaCatalog.NpcLevel(target.Identity) : targetWorld!.Profile.Baseline.Role.Level,
                bytes, Hash(bytes), battle.Actors.ToArray(), battleDraws.ToArray(), transition));
        }
        if (first is null)
            throw Reject(ResultCode.ShopCurrencyNotEnough, "实际精力不足2，且没有明确授权可用的精力香肠；本请求未开始任何战斗。");
        account.Arena.LastBattleAtMs = ms;
        if (festivalWindowId is not null)
        {
            FestivalActivityService.RefreshHome(data, world, now);
            ResourceRecovery.AfterMutation(world);
        }
        account.World = world.ToByteArray();
        ReconcileBattle(commitResult, account, world, touchedExtensionItems);
        commitResult.BattleCompletion = first.Script.Completion;
        var response = Envelope(first, commitResult);
        var receipt = new ArenaReceipt
        {
            RoleInputs=roleInputs,
            Command = command,
            AccountId = id,
            Request = request.ToByteArray(),
            Response = response.ToByteArray(),
            AtMs = ms,
            RankSequenceBefore = rankSequenceBefore,
            BeforeAccount = before,
            BeforeTarget = defender,
            Target = target,
            TargetRank = targetRank,
            AfterWorld = account.World,
            AfterPartnerState = account.PartnerState!,
            AfterAccount = Copy(account),
            RandomDraws = random.ToArray(),
            Battles = evidence.ToArray(),
            EnergyItems = energyItems,
            FestivalWindowId = festivalWindowId
        };
        Save(data, key, request, response, receipt);
        return response;
    });
    private static ulong FirstValue(uint rank) => rank < 5001 ? 5001u - rank : 0;
    private int Draw(List<ArenaRandomDraw> values, uint run, string kind, int upper)
    {
        var value = _rewardDraw(upper);
        if (value < 0 || value >= upper)
            throw new InvalidDataException("Arena reward RNG returned a value outside the complete source interval.");
        values.Add(new(run, kind, upper, value));
        return value;
    }
    private static ulong BattleIdentity(ulong id, ushort command, ByteString op, uint run)
    {
        Span<byte> input = stackalloc byte[30];
        BinaryPrimitives.WriteUInt64LittleEndian(input, id);
        BinaryPrimitives.WriteUInt16LittleEndian(input[8..], command);
        op.Span.CopyTo(input[10..]);
        BinaryPrimitives.WriteUInt32LittleEndian(input[26..], run);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(input));
        return value == 0 ? throw new InvalidDataException("Exact arena action produced a zero battle identity.") : value;
    }
    private static BattleResult Envelope(DungeonBattleRun battle, ArenaCommit commit)
    {
        var bytes = battle.Script.ToByteArray();
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, true))
            gzip.Write(bytes);
        return new()
        {
            BattleId = battle.Script.BattleId,
            Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(buffer.ToArray()),
            FrozenScriptUncompressedSize = (uint)bytes.Length,
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(bytes)),
            StateOps = ByteString.CopyFrom(commit.ToByteArray()),
            Settlement = new()
            {
                Completion = battle.Script.Completion,
                Rounds = battle.Script.Rounds,
                SkipAllowed = true
            }
        };
    }
    private void ReconcileBattle(ArenaCommit commit, AccountRecord account, EnterWorldResponse world, IReadOnlySet<uint>? touchedExtensionItems = null)
    {
        commit.RankAfter = account.Arena!.Rank;
        commit.HighestRank = account.Arena.HighestRank;
        commit.CurrencyBalances.Clear();
        commit.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(c => c.Clone()));
        var quantities = world.Inventory.Baseline.Items.ToDictionary(i => i.ItemId, i => i.Quantity);
        commit.ItemStacks.Clear();
        commit.ItemStacks.Add(_items.Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        if (touchedExtensionItems is { Count: > 0 })
            commit.ItemStacks.Add(touchedExtensionItems.Where(id => !_items.Contains(id)).Order().Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        commit.PlayerLevel = world.Profile.Baseline.Role.Level;
        commit.ExperienceBalance = world.Profile.Baseline.Experience;
        commit.RequiredExperience = commit.PlayerLevel == 180 ? 0 : _dungeons.Experience.Levels.Single(l => l.Level == commit.PlayerLevel + 1).EffectiveExperience;
        commit.ProtagonistUpsert = world.Heroes.SelectMany(b => b.BaselineChunk.Heroes).Single(h => h.HeroInstanceId == 1).Clone();
        commit.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }
}
