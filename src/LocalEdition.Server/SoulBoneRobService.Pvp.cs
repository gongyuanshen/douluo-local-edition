using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Mail.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    public const string PvpReceiptFormat = SoulBoneRobWireSchema.PvpReceiptFormat;
    private const string PvpVictimMailTitle = "神骨碎片被夺";
    private const ulong VictimMailLifetimeMs = 7UL * 86_400_000UL;

    public static bool IsPvpReceipt(OperationRecord operation) =>
        operation.ReceiptFormat == PvpReceiptFormat;

    public static IReadOnlyList<ItemStack> CurrentSoulBoneFragmentStacks(EnterWorldResponse world) =>
        world.Inventory.Baseline.Items
            .Where(item => item.ItemId is >= 48001 and <= 48108 && item.Quantity > 0)
            .OrderBy(item => item.ItemId)
            .Select(item => item.Clone())
            .ToArray();

    internal static bool HasPvpVictimMailAction(MailEntry mail) => (int)mail.Action == SoulBoneRobWireSchema.VictimMailAction;

    internal static void VerifyPvpVictimMail(ulong accountId, MailEntry mail, IEnumerable<SoulBoneRobPvpEvidence> sources)
    {
        var match = sources.SingleOrDefault();
        if (match is null || match.VictimAccountId != accountId || match.VictimMailBytes is null ||
            !ImmutableMailBytes(mail).AsSpan().SequenceEqual(match.VictimMailBytes))
            throw new InvalidDataException("Soul-bone PvP victim mail differs from its signed robbery receipt.");
    }

    internal static ILookup<ulong, SoulBoneRobPvpEvidence> IndexPvpVictimMailSources(SaveData data) =>
        data.Operations.Values
            .Where(IsPvpReceipt)
            .Select(op => JsonSerializer.Deserialize<SoulBoneRobReceipt>(op.Response)?.Pvp)
            .OfType<SoulBoneRobPvpEvidence>()
            .Where(HasPvpVictimMailEvidence)
            .ToLookup(pvp => pvp.VictimMailId);

    private static bool HasPvpVictimMailEvidence(SoulBoneRobPvpEvidence pvp) =>
        pvp is { StolenFragmentQuantity: > 0, VictimMailId: > 0, VictimMailBytes: not null };

    private static byte[] ImmutableMailBytes(MailEntry mail)
    {
        var copy = mail.Clone();
        copy.Read = false;
        copy.Claimed = false;
        return copy.ToByteArray();
    }

    private ulong FamilyFragmentTotal(EnterWorldResponse world, uint soulBoneDefinitionId) =>
        _catalog.SoulBones.ComposeRules[soulBoneDefinitionId].FragmentItemIds
            .Aggregate(0UL, (sum, id) => checked(sum + ItemCount(world, id)));

    private bool CanRobPlayerFragment(AccountRecord candidate, ulong attackerId, uint fragmentItemId, uint soulBoneDefinitionId, DateTimeOffset now,
        out EnterWorldResponse candidateWorld)
    {
        candidateWorld = null!;
        if (candidate.AccountId == attackerId || candidate.World is null) return false;
        var world = EnterWorldResponse.Parser.ParseFrom(candidate.World);
        if (!CanRobProjectedFragment(world, fragmentItemId, soulBoneDefinitionId, now)) return false;
        candidateWorld = world;
        return true;
    }

    private bool CanRobProjectedFragment(EnterWorldResponse world, uint fragmentItemId, uint soulBoneDefinitionId, DateTimeOffset now)
    {
        ResourceRecovery.Settle(world, now);
        if (world.Profile.Baseline.Role.Level < _catalog.SoulBones.Source.FeatureGates.FeatureLevel) return false;
        var robState = Block(world).RobState;
        if (robState.ImmunityExpiresAtMs > (ulong)now.ToUnixTimeMilliseconds()) return false;
        if (ItemCount(world, fragmentItemId) < 1) return false;
        return FamilyFragmentTotal(world, soulBoneDefinitionId) >= 2;
    }

    private static uint[] DeployedPartnerDefinitionIds(EnterWorldResponse world)
    {
        var heroes = world.Heroes.SelectMany(chunk => chunk.BaselineChunk.Heroes).ToDictionary(h => h.HeroInstanceId);
        var formation = world.Formation.Baseline.Formations.SingleOrDefault(f => f.FormationId == 1);
        if (formation is null) return [];
        return formation.MainHeroInstanceIds
            .Where(heroInstanceId => heroInstanceId != 0 && heroes.ContainsKey(heroInstanceId))
            .Select(heroInstanceId => heroes[heroInstanceId].HeroDefinitionId)
            .ToArray();
    }

    private ListSoulBoneRobOpponentsResponse ListPvpAwareOpponents(SaveData data, AccountRecord account, EnterWorldResponse world,
        uint fragmentItemId, (uint DefinitionId, uint Quality) fragment)
    {
        var now = _clock.GetUtcNow();
        var eligible = new List<AccountRecord>();
        foreach (var peer in data.Accounts.OrderBy(a => a.AccountId))
        {
            if (peer.AccountId == account.AccountId || peer.World is null) continue;
            var peerWorld = WorldService.ReadSavedWorldDomains(peer.World,
                [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.WalletFieldNumber,
                 EnterWorldResponse.ReadyFieldNumber, EnterWorldResponse.SoulBonesFieldNumber, EnterWorldResponse.InventoryFieldNumber]);
            if (CanRobProjectedFragment(peerWorld, fragmentItemId, fragment.DefinitionId, now))
                eligible.Add(peer);
        }

        if (eligible.Count == 0)
        {
            account.SoulBoneRob!.CandidatePlayerAccountIds = null;
            return ListNpcOnlyOpponents(account, world, fragmentItemId, fragment);
        }

        var draws = new List<SoulBoneRobRandomDraw>();
        var playerIds = new ulong[3];
        var npcIds = new uint[3];
        var opponents = new List<SoulBoneRobOpponent>(3);
        var playerSlots = Math.Min(2, eligible.Count);
        var pool = eligible.ToList();
        for (var i = 0; i < playerSlots; i++)
        {
            var pick = Draw(draws, checked((uint)i + 1), "player-candidate", pool.Count);
            var chosen = pool[pick];
            pool.RemoveAt(pick);
            playerIds[i] = chosen.AccountId;
            var peerWorld = WorldService.ReadSavedWorldDomains(chosen.World!,
                [EnterWorldResponse.ProfileFieldNumber, EnterWorldResponse.HeroesFieldNumber, EnterWorldResponse.FormationFieldNumber]);
            var role = peerWorld.Profile.Baseline.Role;
            var baseOpponent = new SoulBoneRobOpponent
            {
                OpponentDefinitionId = 0,
                Name = role.Name,
                Level = role.Level,
                SuccessBasisPoints = SoulBoneRobCatalog.PlayerSuccessBasisPoints(fragment.Quality)
            };
            opponents.Add(SoulBoneRobWireSchema.StampOpponent(baseOpponent, chosen.AccountId, DeployedPartnerDefinitionIds(peerWorld)));
        }

        var remainingNpcs = _catalog.Npcs.Keys.Order().ToList();
        for (var i = playerSlots; i < 3; i++)
        {
            var pick = Draw(draws, checked((uint)i + 1), "candidate", remainingNpcs.Count);
            var npcId = remainingNpcs[pick];
            remainingNpcs.RemoveAt(pick);
            npcIds[i] = npcId;
            var npc = _catalog.Npcs[npcId];
            opponents.Add(new SoulBoneRobOpponent
            {
                OpponentDefinitionId = npcId,
                Name = npc.Name,
                Level = npc.Level,
                SuccessBasisPoints = SoulBoneRobCatalog.SuccessBasisPoints(fragment.Quality)
            });
        }

        account.SoulBoneRob!.CandidateFragmentItemId = fragmentItemId;
        account.SoulBoneRob.CandidateDefinitionIds = npcIds;
        account.SoulBoneRob.CandidatePlayerAccountIds = playerIds;
        account.SoulBoneRob.CandidateDraws = draws.ToArray();

        var result = new ListSoulBoneRobOpponentsResponse { State = Block(world).RobState.Clone() };
        result.Opponents.Add(opponents);
        account.World = world.ToByteArray();
        return result;
    }

    private RobSoulBoneResponse RobPlayer(ulong attackerId, RobSoulBoneRequest request, ulong targetPlayerId, (uint DefinitionId, uint Quality) fragment)
    {
        if (request.Mode != SoulBoneRobMode.Single || request.DesiredTotal != 1u || request.OpponentDefinitionId != 0 || request.AutoUseEnergyItem)
            throw Reject(ResultCode.BadPayload, "Real-player soul-bone robbery supports only Single mode (desired_total=1, opponent_definition_id=0, auto_use_energy_item=false).");

        return _store.CommitWithBattleEquipmentOwners((data,equipmentKeys) =>
        {
            if (data.SoulBoneRob?.PvpActivation is null)
                throw Reject(ResultCode.UnsupportedCommand, "Soul-bone real-player robbery is not activated on this save.");

            var (attacker, attackerWorld, _, partners, _) = Read(data, attackerId, equipmentKeys);
            var key = Key(attackerId, 48, request.ActionId);
            if (Replay(data, key, request, request.ActionId, 48, out var replayReceipt))
            {
                var replay = RobSoulBoneResponse.Parser.ParseFrom(replayReceipt.Response);
                Reconcile(replay.LootMutation, attackerWorld);
                replay.LootMutation.Replayed = true;
                if (replayReceipt.Pvp is { PvpBattleResultBytes.Length: > 0 } replayPvp)
                    replay = SoulBoneRobWireSchema.StampPvpBattleResult(replay, replayPvp.PvpBattleResultBytes);
                return replay;
            }

            RequireSibling(attackerWorld, fragment.DefinitionId);
            if (attacker.SoulBoneRob!.CandidateFragmentItemId != request.FragmentItemId ||
                attacker.SoulBoneRob.CandidatePlayerAccountIds is not { } candidatePlayers ||
                !candidatePlayers.Contains(targetPlayerId) ||
                targetPlayerId == attackerId)
                throw Reject(ResultCode.SoulBoneTargetInvalid, "Choose a real-player opponent from this account's last published list for the requested source fragment.");

            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(attackerWorld, now);
            var commitMs = now.ToUnixTimeMilliseconds();

            var response = new RobSoulBoneResponse
            {
                ActionId = request.ActionId,
                ActionStatus = SoulBoneActionStatus.Sealed,
                StopReason = SoulBoneRobStopReason.AttemptCompleted,
                LootMutation = new SoulBoneRobMutation()
            };

            if (ItemCount(attackerWorld, request.FragmentItemId) > 0)
            {
                response.StopReason = SoulBoneRobStopReason.AlreadyAcquired;
                Reconcile(response.LootMutation, attackerWorld);
                attacker.World = attackerWorld.ToByteArray();
                SavePvpZeroRun(data, key, request, response, targetPlayerId, attacker, commitMs);
                return response;
            }

            var energy = attackerWorld.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 8);
            if (energy.Balance < 2)
            {
                response.StopReason = SoulBoneRobStopReason.EnergyNotEnough;
                Reconcile(response.LootMutation, attackerWorld);
                attacker.World = attackerWorld.ToByteArray();
                SavePvpZeroRun(data, key, request, response, targetPlayerId, attacker, commitMs);
                return response;
            }

            var victim = data.Accounts.SingleOrDefault(a => a.AccountId == targetPlayerId && a.World is not null)
                ?? throw Reject(ResultCode.SoulBoneTargetInvalid, "Target real-player account is unavailable.");
            var (_, victimWorld, _, _, _) = _heroes.ReadRole(data, targetPlayerId, committedEquipmentKeys: equipmentKeys(victim.AccountId));
            ResourceRecovery.Settle(victimWorld, now);
            if (victimWorld.Profile.Baseline.Role.Level < _catalog.SoulBones.Source.FeatureGates.FeatureLevel)
                throw Reject(ResultCode.SoulBoneTargetInvalid, "Target real-player account is below level 15.");

            var victimRobState = Block(victimWorld).RobState;
            var victimImmunityBefore = checked((long)victimRobState.ImmunityExpiresAtMs);
            if (victimRobState.ImmunityExpiresAtMs > (ulong)commitMs)
                throw Reject(ResultCode.ActivityUnavailable, "对方正在休战保护中。");

            if (ItemCount(victimWorld, request.FragmentItemId) < 1 ||
                FamilyFragmentTotal(victimWorld, fragment.DefinitionId) < 2)
                throw Reject(ResultCode.SoulBoneStateChanged, "该神骨碎片已被其他玩家夺走。");

            // Freeze pre-battle account snapshots after resource recovery settlement so actor/world replay is exact.
            attacker.World = attackerWorld.ToByteArray();
            victim.World = victimWorld.ToByteArray();
            var beforeAttackerBytes = JsonSerializer.SerializeToUtf8Bytes(PvpFrozenAccount(attacker));
            var beforeVictimBytes = JsonSerializer.SerializeToUtf8Bytes(PvpFrozenAccount(victim));
            var sourceInputs = new SoulCoreBattleRoleInputs.BeforeCurrentAction(data);
            var attackerInputs = sourceInputs.Capture(attacker);
            var victimInputs = sourceInputs.Capture(victim);
            var attackerResearch = GuildResearchEffects.Capture(data, attacker.AccountId);
            var victimResearch = GuildResearchEffects.Capture(data, victim.AccountId);
            var coreBefore = DungeonService.CoreContext(attacker);
            var titleBefore = TitleEffects.Capture(attacker, attackerWorld, now);

            var attackerRobBlock = Block(attackerWorld);
            var attackerImmunityBefore = checked((long)attackerRobBlock.RobState.ImmunityExpiresAtMs);

            DailyTaskService.EnsureDay(attacker, attackerWorld, now);
            energy.Balance -= 2;
            if (attackerRobBlock.RobState.ImmunityExpiresAtMs > (ulong)commitMs)
                attackerRobBlock.RobState.ImmunityExpiresAtMs = 0;

            var attackerLevel = attackerWorld.Profile.Baseline.Role.Level;
            var victimLevel = victimWorld.Profile.Baseline.Role.Level;

            var allies = _dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, attacker,
                GuildResearchEffects.Bind(attackerWorld.Clone(), attackerResearch), now, equipmentKeys(attacker.AccountId), dressPvp: true);
            var enemies = _dungeon.PrepareCurrentBattlePlayersWithEquipmentKeys(data, victim,
                    GuildResearchEffects.Bind(victimWorld.Clone(), victimResearch), now, equipmentKeys(victim.AccountId), dressPvp: true)
                .Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u })
                .ToArray();

            var battleRun = DungeonBattleSimulation.Simulate(
                BattleId(request.ActionId, 1),
                new BattleScenario(101, SoulBoneRobWireSchema.Version) { BattleType = 6 },
                allies.Concat(enemies).ToArray(),
                _battleDraw);

            var rawScript = battleRun.Script.ToByteArray();
            var battleResultBytes = BuildPvpBattleResultBytes(battleRun, rawScript);
            var battles = new[]
            {
                new SoulBoneRobBattleEvidence(1, 0, victimLevel, attackerLevel, rawScript, Hash(rawScript),
                    battleRun.Actors, battleRun.Draws, battleRun.Impacts, battleRun.AttributeDraws,
                    battleRun.RandomDraws, battleRun.Targets, battleRun.Effects, battleRun.FinalHealthByPosition)
            };

            var random = new List<SoulBoneRobRandomDraw>();
            var run = new SoulBoneRobRunResult
            {
                Sequence = 1,
                Experience = checked(attackerLevel * 10),
                SoulCoins = checked((uint)(500 + Draw(random, 1, "base-soul-coins", 501)))
            };
            var wonBattle = battleRun.Script.Completion == BattleCompletionReason.Victory;
            var targetChance = SoulBoneRobCatalog.PlayerSuccessBasisPoints(fragment.Quality);
            run.Won = wonBattle && Draw(random, 1, "target-drop", 10000) < targetChance;
            run.FragmentQuantity = run.Won ? 1UL : 0UL;

            var pool = _catalog.Pool(attackerLevel);
            var cardValue = Draw(random, 1, "card", pool.WeightTotal);
            var boundary = 0;
            var selected = pool.Rows.First(row => (boundary = checked(boundary + row.Weight)) > cardValue);
            var cardQuantity = selected.Quantity == 0
                ? checked((ulong)(500 + Draw(random, 1, "dynamic-card-soul-coins", 501)))
                : selected.Quantity;
            run.CardReward = new SoulBoneRobRewardSummary
            {
                RewardType = selected.RewardType,
                DefinitionId = selected.DefinitionId,
                Quantity = cardQuantity
            };

            var festivalWindowId = FestivalActivityService.ActiveWindowForBattle(data, commitMs, out var festivalTable, 2003u);
            var festivalDrops = new List<NormalDropReward>();
            var grants = new List<ResourceRewardSummary>
            {
                new() { RewardType = 52, Quantity = run.SoulCoins },
                new() { RewardType = selected.RewardType, DefinitionId = selected.DefinitionId, Quantity = cardQuantity }
            };
            if (run.Won)
                grants.Add(new() { RewardType = 4, DefinitionId = request.FragmentItemId, Quantity = 1 });

            if (wonBattle && festivalTable is not null)
            {
                foreach (var drop in festivalTable.Drops)
                {
                    if (Draw(random, 1, $"festival-2003-{drop.SourceIndex}", 10000) < drop.Odds)
                    {
                        grants.Add(new() { RewardType = drop.RewardType, DefinitionId = drop.DefinitionId, Quantity = drop.Quantity });
                        festivalDrops.Add(new NormalDropReward(drop.RewardType, drop.DefinitionId, drop.Quantity));
                    }
                }
            }

            uint stolenQty = 0;
            ulong victimMailId = 0;
            byte[]? victimMailBytes = null;
            if (run.Won)
            {
                stolenQty = 1;
                SpendItem(victimWorld, request.FragmentItemId, 1);
                var victimMail = BuildVictimBattleMail(attackerId, attackerWorld.Profile.Baseline.Role.Name, request.ActionId, request.FragmentItemId, commitMs);
                if (victimWorld.Mailbox.Baseline.Mails.Any(m => m.MailId == victimMail.MailId))
                    throw new InvalidDataException("Soul-bone PvP victim mail ID collided with an existing mail.");
                victimWorld.Mailbox.Baseline.Mails.Add(victimMail);
                MailService.ValidateMailbox(victimWorld.Mailbox);
                victimMailId = victimMail.MailId;
                victimMailBytes = ImmutableMailBytes(victimMail);
                ResourceRecovery.AfterMutation(victimWorld);
                victim.World = victimWorld.ToByteArray();
            }

            _rewards.Grant(attacker, attackerWorld, now, grants);
            PlayerProgression.AddExperience(attackerWorld, partners, _dungeonCatalog, _growth, run.Experience,
                HeartMethodService.Context(attacker.HeartMethods, now, SoulCoreService.CombatContext(attacker.SoulCore), titleBefore), attacker);
            attacker.PartnerState = partners.ToByteArray();
            ResourceRecovery.AfterMutation(attackerWorld);
            AddProgress(attackerRobBlock, 101, 1);
            DailyTaskService.Record(attacker, DailyTaskService.SoulBoneRobCounter, 1);

            response.Runs.Add(run);
            response.ProcessedTotal = 1;
            response.AppliedTotal = 1;
            response.SealedTotal = 1;
            response.GainedExperience = run.Experience;
            response.GainedSoulCoins = run.SoulCoins;
            response.StopReason = run.Won ? SoulBoneRobStopReason.FragmentAcquired : SoulBoneRobStopReason.AttemptCompleted;

            if (festivalWindowId is not null)
            {
                FestivalActivityService.RefreshHome(data, attackerWorld, now);
                ResourceRecovery.AfterMutation(attackerWorld);
            }

            Reconcile(response.LootMutation, attackerWorld);
            attacker.World = attackerWorld.ToByteArray();
            victim.World = victimWorld.ToByteArray();

            var stampedResponse = SoulBoneRobWireSchema.StampPvpBattleResult(response, battleResultBytes);
            var pvpEvidence = new SoulBoneRobPvpEvidence(
                SoulBoneRobWireSchema.Version,
                targetPlayerId,
                beforeAttackerBytes,
                beforeVictimBytes,
                Hash(attacker.World),
                Hash(victim.World),
                attackerInputs,
                victimInputs,
                attackerResearch,
                victimResearch,
                attackerImmunityBefore,
                victimImmunityBefore,
                stolenQty,
                victimMailId,
                victimMailBytes,
                battleResultBytes);

            SavePvp(data, key, request, stampedResponse, random, battles, coreBefore, titleBefore,
                festivalWindowId, festivalWindowId is null ? null : FestivalActivityService.AggregateRewards(festivalDrops),
                commitMs, pvpEvidence);
            return stampedResponse;
        });
    }

    private MailEntry BuildVictimBattleMail(ulong attackerId, string attackerName, ByteString actionId, uint fragmentItemId, long commitMs)
    {
        var actionHex = Convert.ToHexString(actionId.Span);
        var id = BinaryPrimitives.ReadUInt64BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(
            FormattableString.Invariant($"{SoulBoneRobWireSchema.Version}/{attackerId}/{actionHex}/victim-mail")))) & (ulong)long.MaxValue;
        if (id == 0)
            throw new InvalidDataException("Soul-bone PvP victim mail produced a zero MailId.");
        var fragmentName = _itemNames.GetValueOrDefault(fragmentItemId, $"神骨碎片({fragmentItemId})");
        var createdMs = checked((ulong)commitMs);
        return new MailEntry
        {
            MailId = id,
            Category = MailCategory.Battle,
            Action = (MailAction)SoulBoneRobWireSchema.VictimMailAction,
            Title = PvpVictimMailTitle,
            Content = $"{attackerName}在神骨抢夺中夺走了您的【{fragmentName}】×1，使用休战令可保护神骨碎片不被夺走。",
            CreatedAtMs = createdMs,
            ExpiresAtMs = checked(createdMs + VictimMailLifetimeMs)
        };
    }

    private static byte[] BuildPvpBattleResultBytes(DungeonBattleRun run, byte[] rawScript)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(rawScript);
        var packed = compressed.ToArray();
        var totalDamage = run.Script.Events.LastOrDefault(e => e.Completed is not null)?.Completed.TotalFriendDamage ?? 0UL;
        var envelope = new BattleResult
        {
            BattleId = run.Script.BattleId,
            Compression = BattleScriptCompression.Gzip,
            FrozenScript = ByteString.CopyFrom(packed),
            FrozenScriptUncompressedSize = checked((uint)rawScript.Length),
            FrozenScriptSha256 = ByteString.CopyFrom(SHA256.HashData(rawScript)),
            Settlement = new BattleSettlement
            {
                Completion = run.Script.Completion,
                Rounds = run.Script.Rounds,
                Damage = totalDamage,
                SkipAllowed = true
            }
        };
        return envelope.ToByteArray();
    }

    private static AccountRecord PvpFrozenAccount(AccountRecord source) => new()
    {
        AccountId = source.AccountId,
        Username = "soul-bone-pvp-source",
        PasswordSalt = [],
        PasswordHash = [],
        ResumeCredential = [],
        RegistrationId = [],
        RegistrationRequestHash = "",
        World = source.World?.ToArray(),
        PartnerState = source.PartnerState?.ToArray(),
        ObservedWorldInteractionAtMs = source.ObservedWorldInteractionAtMs,
        HeartMethods = source.HeartMethods,
        SoulCore = source.SoulCore,
        Titles = source.Titles,
        DressState = source.DressState
    };

    private void SavePvpZeroRun(SaveData data, string key, RobSoulBoneRequest request, RobSoulBoneResponse response,
        ulong targetPlayerId, AccountRecord attacker, long commitMs)
    {
        var emptyInputs = SoulCoreBattleRoleInputs.Capture(data, attacker);
        var emptyResearch = GuildResearchEffects.Capture(data, attacker.AccountId);
        var pvpEvidence = new SoulBoneRobPvpEvidence(
            SoulBoneRobWireSchema.Version,
            targetPlayerId,
            [],
            [],
            Hash(attacker.World!),
            "",
            emptyInputs,
            emptyInputs,
            emptyResearch,
            emptyResearch,
            0,
            0,
            0,
            0,
            null,
            []);
        SavePvp(data, key, request, response, [], [], null, null, null, null, commitMs, pvpEvidence);
    }

    private void SavePvp(SaveData data, string key, RobSoulBoneRequest request, RobSoulBoneResponse response,
        IReadOnlyList<SoulBoneRobRandomDraw> draws, IReadOnlyList<SoulBoneRobBattleEvidence> battles,
        SoulCoreDungeonContext? frozenCore, TitleCombatContext? frozenTitle,
        uint? festivalWindowId, NormalDropReward[]? festivalRewards, long commitMs, SoulBoneRobPvpEvidence pvp)
    {
        var effectiveCore = battles.Count == 0 ? null : frozenCore;
        var effectiveTitle = battles.Count == 0 ? null : frozenTitle;
        var effectiveFestivalWindowId = battles.Count == 0 ? null : festivalWindowId;
        var effectiveFestivalRewards = effectiveFestivalWindowId is null ? null : (festivalRewards ?? []);
        var receipt = new SoulBoneRobReceipt(
            SoulBoneRobCatalog.Version,
            SoulBoneRobCatalog.ManifestSha256,
            48,
            request.ToByteArray(),
            response.ToByteArray(),
            draws.ToArray(),
            battles.ToArray(),
            0,
            effectiveCore,
            effectiveTitle,
            effectiveFestivalWindowId,
            effectiveFestivalRewards,
            pvp);

        var operation = new OperationRecord
        {
            ReceiptFormat = PvpReceiptFormat,
            SoulBoneRobRuleVersion = SoulBoneRobCatalog.Version,
            SoulBoneRobSourceSha256 = SoulBoneRobCatalog.ManifestSha256,
            RequestSha256 = Hash(receipt.Request),
            TitleContext = receipt.TitleBefore,
            Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
            CommittedAtMs = commitMs,
            TaskRuleVersion = battles.Count != 0 ? TaskCatalog.Version : null,
            TaskSourceSha256 = battles.Count != 0 ? TaskCatalog.ManifestSha256 : null
        };
        ValidateCommitted(operation, request.ActionId, 48);
        data.Operations.Add(key, operation);
        FormationReceiptPolicy.AddCurrent(data, key, operation);
        ValidatePvpSourceReceipt(data, key, receipt, commitMs);
    }

    private static void ValidateCommittedPvp(OperationRecord operation, SoulBoneRobReceipt receipt, ByteString operationId)
    {
        var pvp = receipt.Pvp ?? throw new InvalidDataException("Soul-bone PvP receipt lacks its PvP evidence block.");
        if (pvp.Version != SoulBoneRobWireSchema.Version || pvp.VictimAccountId == 0 || receipt.EnergyItemsUsed != 0)
            throw new InvalidDataException("Soul-bone PvP receipt version, victim identity or energy-item usage is invalid.");
        var rob = RobSoulBoneRequest.Parser.ParseFrom(receipt.Request);
        var wireTargetId = SoulBoneRobWireSchema.ReadRequestTargetPlayerId(rob);
        if (wireTargetId != pvp.VictimAccountId || rob.OpponentDefinitionId != 0 ||
            rob.Mode != SoulBoneRobMode.Single || rob.DesiredTotal != 1u || rob.AutoUseEnergyItem)
            throw new InvalidDataException("Soul-bone PvP request disagrees with Single real-player wire parameters.");
        var result = RobSoulBoneResponse.Parser.ParseFrom(receipt.Response);
        if (!rob.ActionId.Equals(operationId) || !result.ActionId.Equals(operationId) ||
            result.Runs.Count > 1 || result.ProcessedTotal != result.Runs.Count ||
            result.AppliedTotal != result.ProcessedTotal || result.SealedTotal != result.ProcessedTotal ||
            result.ActionStatus != SoulBoneActionStatus.Sealed || receipt.Battles.Length != result.Runs.Count ||
            result.LootMutation is null || result.LootMutation.Replayed || result.LootMutation.RobState is null ||
            result.StopReason == SoulBoneRobStopReason.Unspecified || result.UsedEnergyItem ||
            result.GainedExperience != result.Runs.Aggregate(0UL, (sum, row) => checked(sum + row.Experience)) ||
            result.GainedSoulCoins != result.Runs.Aggregate(0UL, (sum, row) => checked(sum + row.SoulCoins)))
            throw new InvalidDataException("Soul-bone PvP response metadata is inconsistent.");

        if (result.Runs.Count == 0)
        {
            if (pvp.StolenFragmentQuantity != 0 || pvp.VictimMailId != 0 || pvp.VictimMailBytes is not null ||
                pvp.PvpBattleResultBytes.Length != 0 ||
                result.StopReason is not (SoulBoneRobStopReason.AlreadyAcquired or SoulBoneRobStopReason.EnergyNotEnough))
                throw new InvalidDataException("Zero-run soul-bone PvP receipt carries unexpected battle or theft artifacts.");
            return;
        }

        if (!SoulBoneRobWireSchema.TryReadPvpBattleResult(result, out var wireBattleBytes) ||
            wireBattleBytes is null || !wireBattleBytes.AsSpan().SequenceEqual(pvp.PvpBattleResultBytes))
            throw new InvalidDataException("Soul-bone PvP response lacks exact matching #16 pvp_battle_result wire bytes.");

        var run = result.Runs[0];
        var battle = receipt.Battles[0];
        var script = BattleFrozenScript.Parser.ParseFrom(battle.FrozenScript);
        var envelope = BattleResult.Parser.ParseFrom(pvp.PvpBattleResultBytes);
        if (run.Sequence != 1 || battle.Sequence != 1 || battle.OpponentDefinitionId != 0 ||
            battle.NpcLevel is < 15 or > 180 || battle.PlayerLevel is < 15 or > 180 ||
            Hash(battle.FrozenScript) != battle.FrozenScriptSha256 ||
            envelope.BattleId != script.BattleId || envelope.FrozenScriptUncompressedSize != (uint)battle.FrozenScript.Length ||
            !envelope.FrozenScriptSha256.Span.SequenceEqual(SHA256.HashData(battle.FrozenScript)) ||
            script.BattleId == 0 || script.Rounds == 0 || !script.Events.Any(row => row.ActionStarted is not null) ||
            run.Experience != battle.PlayerLevel * 10 || run.SoulCoins is < 500 or > 1000 ||
            run.FragmentQuantity != (run.Won ? 1UL : 0UL) ||
            pvp.StolenFragmentQuantity != (run.Won ? 1u : 0u) ||
            (pvp.StolenFragmentQuantity == 1) != (pvp.VictimMailId != 0 && pvp.VictimMailBytes is { Length: > 0 }) ||
            run.Won && script.Completion != BattleCompletionReason.Victory ||
            run.CardReward is null || run.CardReward.Quantity == 0 ||
            !battle.Actors.Any(a => a.Position is >= 1 and <= 6) ||
            !battle.Actors.Any(a => a.Position is >= 7 and <= 12))
            throw new InvalidDataException("Soul-bone PvP battle receipt has invalid actors, theft count, mail or BattleResult envelope.");

        // Attacker truce MUST be cleared (<= commitMs or 0) if it was active before paid real-player combat.
        if (pvp.AttackerImmunityBeforeMs > operation.CommittedAtMs && result.LootMutation.RobState.ImmunityExpiresAtMs != 0)
            throw new InvalidDataException("Paid real-player soul-bone robbery failed to clear attacker truce.");
        if (pvp.VictimImmunityBeforeMs > operation.CommittedAtMs)
            throw new InvalidDataException("Soul-bone PvP receipt attacked a victim under active truce.");
    }

    private void ValidatePvpSourceReceipt(SaveData data, string key, SoulBoneRobReceipt receipt, long committedAtMs)
    {
        var pvp = receipt.Pvp ?? throw new InvalidDataException("Soul-bone PvP receipt lacks PvP evidence.");
        var attackerId = ulong.Parse(key.Split('/')[0], System.Globalization.CultureInfo.InvariantCulture);
        if (pvp.VictimAccountId == attackerId)
            throw new InvalidDataException("Soul-bone PvP receipt cannot target self.");
        var request = RobSoulBoneRequest.Parser.ParseFrom(receipt.Request);
        var result = RobSoulBoneResponse.Parser.ParseFrom(receipt.Response);
        var fragment = Fragment(request.FragmentItemId);
        if (result.Runs.Count == 0) return;

        var now = DateTimeOffset.FromUnixTimeMilliseconds(committedAtMs);
        var attackerBefore = JsonSerializer.Deserialize<AccountRecord>(pvp.BeforeAttackerAccount)
            ?? throw new InvalidDataException("Missing frozen attacker account in soul-bone PvP receipt.");
        var victimBefore = JsonSerializer.Deserialize<AccountRecord>(pvp.BeforeVictimAccount)
            ?? throw new InvalidDataException("Missing frozen victim account in soul-bone PvP receipt.");
        if (attackerBefore.AccountId != attackerId || victimBefore.AccountId != pvp.VictimAccountId ||
            attackerBefore.World is null || victimBefore.World is null ||
            attackerBefore.PartnerState is null || victimBefore.PartnerState is null)
            throw new InvalidDataException("Soul-bone PvP frozen participant snapshots are incomplete.");

        var attackerWorld = EnterWorldResponse.Parser.ParseFrom(attackerBefore.World);
        var victimWorld = EnterWorldResponse.Parser.ParseFrom(victimBefore.World);
        if (ItemCount(victimWorld, request.FragmentItemId) < 1 ||
            FamilyFragmentTotal(victimWorld, fragment.DefinitionId) < 2 ||
            Block(victimWorld).RobState.ImmunityExpiresAtMs > (ulong)committedAtMs)
            throw new InvalidDataException("Soul-bone PvP frozen victim violated fragment family-seed protection or truce.");

        var attackerHistory = pvp.AttackerInputs.Restore(attackerBefore, data, key);
        var victimHistory = pvp.VictimInputs.Restore(victimBefore, data, key);
        var allies = _dungeon.PrepareCurrentBattlePlayers(data, attackerBefore, GuildResearchEffects.Bind(attackerWorld.Clone(), pvp.AttackerResearch), now, attackerHistory, dressPvp: true);
        var enemies = _dungeon.PrepareCurrentBattlePlayers(data, victimBefore, GuildResearchEffects.Bind(victimWorld.Clone(), pvp.VictimResearch), now, victimHistory, dressPvp: true)
            .Select(actor => actor with { Position = actor.HiddenWeapon is null ? checked(actor.Position + 6) : 14u })
            .ToArray();

        var battle = receipt.Battles[0];
        var cursor = 0;
        var replayBattle = DungeonBattleSimulation.Simulate(
            BattleId(request.ActionId, 1),
            new BattleScenario(101, SoulBoneRobWireSchema.Version) { BattleType = 6 },
            allies.Concat(enemies).ToArray(),
            upper =>
            {
                if (cursor >= battle.RandomDraws.Count || battle.RandomDraws[cursor].UpperBound != upper)
                    throw new InvalidDataException("Soul-bone PvP battle RNG tape differs from engine execution.");
                return battle.RandomDraws[cursor++].Value;
            });

        if (cursor != battle.RandomDraws.Count ||
            !replayBattle.Script.ToByteArray().SequenceEqual(battle.FrozenScript) ||
            !Same(replayBattle.Actors, battle.Actors) ||
            !Same(replayBattle.Draws, battle.Draws) ||
            !Same(replayBattle.Impacts, battle.Impacts) ||
            !Same(replayBattle.AttributeDraws, battle.AttributeDraws) ||
            !Same(replayBattle.RandomDraws, battle.RandomDraws) ||
            !Same(replayBattle.Targets, battle.Targets) ||
            !Same(replayBattle.Effects, battle.Effects) ||
            !Same(replayBattle.FinalHealthByPosition.OrderBy(r => r.Key).ToArray(), battle.FinalHealthByPosition.OrderBy(r => r.Key).ToArray()))
            throw new InvalidDataException("Soul-bone PvP frozen script or actor/impact trace differs from exact engine replay.");

        var run = result.Runs[0];
        var draws = receipt.RandomDraws.ToDictionary(row => row.Kind);
        var expectedKinds = new HashSet<string> { "base-soul-coins", "card" };
        int DrawVal(string kind, int upper)
        {
            if (!draws.TryGetValue(kind, out var d) || d.Sequence != 1 || d.UpperBound != upper || d.Value < 0 || d.Value >= upper)
                throw new InvalidDataException($"Soul-bone PvP draw {kind} is missing or out of bounds.");
            return d.Value;
        }
        if (run.SoulCoins != 500 + DrawVal("base-soul-coins", 501))
            throw new InvalidDataException("Soul-bone PvP base soul-coin draw mismatch.");

        var completion = replayBattle.Script.Completion;
        var drop = false;
        if (completion == BattleCompletionReason.Victory)
        {
            expectedKinds.Add("target-drop");
            drop = DrawVal("target-drop", 10000) < SoulBoneRobCatalog.PlayerSuccessBasisPoints(fragment.Quality);
        }
        if (run.Won != drop)
            throw new InvalidDataException("Soul-bone PvP drop outcome disagrees with PlayerSuccessBasisPoints.");

        var pool = _catalog.Pool(battle.PlayerLevel);
        var cardVal = DrawVal("card", pool.WeightTotal);
        var cum = 0;
        var card = pool.Rows.First(row => (cum = checked(cum + row.Weight)) > cardVal);
        ulong cardQty = card.Quantity;
        if (card.Quantity == 0)
        {
            expectedKinds.Add("dynamic-card-soul-coins");
            cardQty = checked((ulong)(500 + DrawVal("dynamic-card-soul-coins", 501)));
        }

        var festivalTable = receipt.FestivalWindowId is { } fwid ? FestivalActivityService.RequireWindowTableAt(fwid, committedAtMs, 2003u) : null;
        var expectedFestivalDrops = new List<NormalDropReward>();
        if (completion == BattleCompletionReason.Victory && festivalTable is not null)
        {
            foreach (var rule in festivalTable.Drops)
            {
                var fKind = $"festival-2003-{rule.SourceIndex}";
                expectedKinds.Add(fKind);
                if (DrawVal(fKind, 10000) < rule.Odds)
                    expectedFestivalDrops.Add(new NormalDropReward(rule.RewardType, rule.DefinitionId, rule.Quantity));
            }
        }
        if (run.CardReward.RewardType != card.RewardType || run.CardReward.DefinitionId != card.DefinitionId ||
            run.CardReward.Quantity != cardQty || !expectedKinds.SetEquals(draws.Keys))
            throw new InvalidDataException("Soul-bone PvP card or festival draw set mismatch.");

        if (festivalTable is not null)
        {
            var aggregated = FestivalActivityService.AggregateRewards(expectedFestivalDrops);
            if (receipt.FestivalRewards is null || !receipt.FestivalRewards.SequenceEqual(aggregated))
                throw new InvalidDataException("Soul-bone PvP SpecialReward (2003) rewards differ from recorded draws.");
        }

        // Verify exact victim after-world mutation (-1 fragment + deterministic Battle Mail iff run.Won, else 0 change).
        var replayedVictimWorld = victimWorld.Clone();
        if (run.Won)
        {
            SpendItem(replayedVictimWorld, request.FragmentItemId, 1);
            var expectedMail = BuildVictimBattleMail(attackerId, attackerWorld.Profile.Baseline.Role.Name, request.ActionId, request.FragmentItemId, committedAtMs);
            if (expectedMail.MailId != pvp.VictimMailId || !ImmutableMailBytes(expectedMail).AsSpan().SequenceEqual(pvp.VictimMailBytes))
                throw new InvalidDataException("Soul-bone PvP victim mail differs from deterministic formula.");
            replayedVictimWorld.Mailbox.Baseline.Mails.Add(expectedMail);
            ResourceRecovery.AfterMutation(replayedVictimWorld);
        }
        if (Hash(replayedVictimWorld.ToByteArray()) != pvp.AfterVictimWorldSha256)
            throw new InvalidDataException("Soul-bone PvP victim after-world differs from exact ownership-transfer & mail replay.");
    }
}
