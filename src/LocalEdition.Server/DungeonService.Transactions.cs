using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    private const string TransactionRuleVersion = "personal-dungeon-transactions-v1";

    public ClaimDungeonBoxResponse ClaimBox(ulong accountId, ClaimDungeonBoxRequest request)
    {
        if(SeaTrialService.IsChapter(request.ChapterId)||SeaTrialService.IsStage(request.StageId))return Trials.ClaimBox(accountId,request);
        RequireOperationId(request.OpId);
        var bytes = request.ToByteArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var key = TransactionKey(accountId, CommandId.ClaimDungeonBox, request.OpId);
        return _store.Commit(data =>
        {
            var (account, world) = ReadRole(data, accountId);
            var acceptedAt = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs));
            if (data.Operations.TryGetValue(key, out var committed))
            {
                var replay = ReadTransaction(committed, hash, bytes, CommandId.ClaimDungeonBox, ClaimDungeonBoxResponse.Parser);
                if (NormalChapterExtension.IsChapter(request.ChapterId) && committed.MapBoxRuleVersion != NormalChapterExtension.Version)
                    throw new InvalidDataException("Committed extension box lacks its chapter 175–200 source identity.");
                if (request.Kind == DungeonBoxKind.Checkpoint && committed.MapBoxRuleVersion is null && committed.EliteRuleVersion is null && committed.MemoryRuleVersion is null)
                    throw new InvalidDataException("Committed checkpoint-box receipt is missing its required map-box source identity.");
                if (!replay.OpId.Equals(request.OpId) || replay.Kind != request.Kind || replay.ChapterId != request.ChapterId ||
                    replay.StageId != request.StageId || replay.Tier != request.Tier || replay.Grant is null)
                    throw new InvalidDataException("Committed dungeon box identity or grant is inconsistent with its request.");
                ReconcileBoxes(replay, world, acceptedAt);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (request.Kind is not (DungeonBoxKind.ChapterStar or DungeonBoxKind.Checkpoint or DungeonBoxKind.AllChapters))
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, "The requested dungeon box kind is not implemented.");
            if (request.Kind == DungeonBoxKind.ChapterStar && (request.ChapterId == 0 || request.StageId != 0 || request.Tier is < 1 or > 3) ||
                request.Kind == DungeonBoxKind.Checkpoint && (request.ChapterId == 0 || request.StageId == 0 || request.Tier != 0) ||
                request.Kind == DungeonBoxKind.AllChapters && (request.ChapterId != 0 || request.StageId != 0 || request.Tier != 0))
                throw new CommandRejectedException(ResultCode.DungeonBoxInvalid, "Box chapter, stage and tier do not match the original request contract.");
            var chosen = new List<(ChapterStageProgress Chapter, DungeonBoxRule Box)>();
            if (request.Kind == DungeonBoxKind.Checkpoint)
            {
                RequireChapter(request.ChapterId);
                var box = _catalog.MapBoxesForChapter(request.ChapterId).SingleOrDefault(row => row.StageId == request.StageId)
                    ?? throw new CommandRejectedException(ResultCode.DungeonBoxInvalid, "This chapter and checkpoint have no configured map box.");
                var chapter = CurrentChapter(world, request.ChapterId, acceptedAt);
                var progress = chapter.Checkpoints.SingleOrDefault(row => row.StageId == request.StageId);
                if (progress is null || progress.PassedStarMask == 0)
                    throw new CommandRejectedException(ResultCode.DungeonBoxNotReady, "The map box requires a cleared checkpoint with at least one historical star.");
                if (progress.CheckpointBoxClaimed)
                    throw new CommandRejectedException(ResultCode.DungeonBoxAlreadyClaimed, "This map box has already been claimed.");
                chosen.Add((chapter, box));
            }
            else if (request.Kind == DungeonBoxKind.ChapterStar)
            {
                RequireChapter(request.ChapterId);
                var chapter = CurrentChapter(world, request.ChapterId, acceptedAt);
                var box = _catalog.StarBoxesForChapter(request.ChapterId).SingleOrDefault(row => row.Tier == request.Tier)
                    ?? throw new CommandRejectedException(ResultCode.DungeonBoxInvalid,"This chapter has no source star-box reward for that tier.");
                if (chapter.ClaimedStarThresholds.Contains(box.RequiredStars))
                    throw new CommandRejectedException(ResultCode.DungeonBoxAlreadyClaimed, "This chapter-star threshold has already been claimed.");
                if (ChapterStars(chapter) < box.RequiredStars)
                    throw new CommandRejectedException(ResultCode.DungeonBoxNotReady, "The chapter has insufficient historical stars for this box.");
                chosen.Add((chapter, box));
            }
            else
            {
                var existing = world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters).Select(row => row.ChapterId).ToHashSet();
                foreach (var chapterDefinition in _catalog.PlayableChapters.Where(row => existing.Contains(row.ChapterId)))
                {
                    var chapter = CurrentChapter(world, chapterDefinition.ChapterId, acceptedAt);
                    var stars = ChapterStars(chapter);
                    chosen.AddRange(_catalog.StarBoxesForChapter(chapter.ChapterId).OrderBy(row => row.Tier)
                        .Where(box => stars >= box.RequiredStars && !chapter.ClaimedStarThresholds.Contains(box.RequiredStars))
                        .Select(box => (chapter, box)));
                    chosen.AddRange(_catalog.MapBoxesForChapter(chapter.ChapterId)
                        .Where(box => chapter.Checkpoints.Any(row => row.StageId == box.StageId && row.PassedStarMask != 0 && !row.CheckpointBoxClaimed))
                        .Select(box => (chapter, box)));
                }
                if (chosen.Count == 0)
                    throw new CommandRejectedException(ResultCode.DungeonBoxNotReady, "No unclaimed normal star or map box is currently eligible.");
            }
            var rewards = chosen.SelectMany(value => value.Box.Rewards).GroupBy(row => (row.RewardType, row.DefinitionId))
                .OrderBy(group => group.Key.RewardType).ThenBy(group => group.Key.DefinitionId)
                .Select(group => new DungeonRewardSummary { RewardType = group.Key.RewardType, DefinitionId = group.Key.DefinitionId,
                    Quantity = group.Aggregate(0uL, (total, row) => checked(total + row.Quantity)) }).ToArray();
            foreach (var (chapter, box) in chosen)
                if (box.Kind == DungeonBoxKind.Checkpoint)
                    chapter.Checkpoints.Single(row => row.StageId == box.StageId).CheckpointBoxClaimed = true;
                else chapter.ClaimedStarThresholds.Add(box.RequiredStars);
            foreach (var chapter in chosen.Select(row => row.Chapter).DistinctBy(chapter => chapter.ChapterId))
            {
                var thresholds = chapter.ClaimedStarThresholds.Order().ToArray();
                chapter.ClaimedStarThresholds.Clear();
                chapter.ClaimedStarThresholds.Add(thresholds);
            }
            var response = new ClaimDungeonBoxResponse
            {
                OpId = request.OpId, Kind = request.Kind, ChapterId = request.ChapterId, StageId = request.StageId,
                Tier = request.Tier, StageType = request.Kind == DungeonBoxKind.AllChapters ? 0 : _catalog.GetChapter(request.ChapterId).ChapterType,
                Grant = new ResourceGrantCommit { Rewards = { rewards.Select(row => new ResourceRewardSummary
                    { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }) } }
            };
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            ApplyBoxRewards(account, world, partners, response.Grant, rewards);
            if (response.Grant.HeroUpserts.Count != 0) _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, acceptedAt));
            ReconcileBoxes(response, world, acceptedAt);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            SaveTransaction(data, key, hash, bytes, response, CommandId.ClaimDungeonBox, chosen[0].Chapter.AttemptBusinessDay,
                chosen.Any(row => row.Box.Kind == DungeonBoxKind.Checkpoint && _catalog.GetChapter(row.Chapter.ChapterId).ChapterType == 1),
                extensionBoxes: chosen.Any(row => NormalChapterExtension.IsChapter(row.Chapter.ChapterId)),
                eliteSource: chosen.Any(row => _catalog.GetChapter(row.Chapter.ChapterId).ChapterType == 2),
                eliteExtension: chosen.Any(row => EliteChapterExtension.IsChapter(row.Chapter.ChapterId)),
                memorySource: chosen.Any(row => _catalog.GetChapter(row.Chapter.ChapterId).ChapterType == 4),
                committedAtMs: acceptedAt.ToUnixTimeMilliseconds());
            return response;
        });
    }

    public PurchaseDungeonAttemptsResponse PurchaseAttempts(ulong accountId, PurchaseDungeonAttemptsRequest request)
    {
        RequireOperationId(request.OpId);
        if (request.StageId == 0) throw new CommandRejectedException(ResultCode.BadPayload, "Attempt purchase requires an explicit stage ID.");
        var bytes = request.ToByteArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var key = TransactionKey(accountId, CommandId.PurchaseDungeonAttempts, request.OpId);
        return _store.Commit(data =>
        {
            var (account, world) = ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                var replay = ReadTransaction(committed, hash, bytes, CommandId.PurchaseDungeonAttempts, PurchaseDungeonAttemptsResponse.Parser);
                if (!replay.OpId.Equals(request.OpId) || replay.StageId != request.StageId || replay.ChapterId != _catalog.GetStage(request.StageId).ChapterId)
                    throw new InvalidDataException("Committed dungeon attempt purchase identity is inconsistent with its request.");
                ReconcilePurchase(replay, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            var stage = RequireStage(request.StageId);
            RequireUnlocked(world, stage);
            var chapter = CurrentChapter(world, stage.ChapterId);
            var progress = chapter.Checkpoints.SingleOrDefault(row => row.StageId == stage.StageId);
            var maximum = AttemptMaximum(stage, world.Profile.Baseline.VipLevel);
            if (progress is null || progress.UsedCount < stage.DailyLimit || progress.PurchasedCount >= maximum)
                throw new CommandRejectedException(ResultCode.DungeonAttemptPurchaseLimit, "A reset requires exhausted attempts and remaining daily VIP purchase quota.");
            var cost = AttemptCost(stage, progress.PurchasedCount);
            var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            if (diamonds.Balance < cost)
                throw new CommandRejectedException(ResultCode.DungeonDiamondNotEnough, "The diamond balance is insufficient for the next attempt reset.");
            diamonds.Balance -= cost;
            progress.UsedCount = 0;
            progress.PurchasedCount++;
            var response = new PurchaseDungeonAttemptsResponse
                { OpId = request.OpId, ChapterId = stage.ChapterId, StageId = stage.StageId, DiamondCost = cost };
            ReconcilePurchase(response, world);
            account.World = world.ToByteArray();
            SaveTransaction(data, key, hash, bytes, response, CommandId.PurchaseDungeonAttempts, chapter.AttemptBusinessDay, eliteSource: stage.StageType == 2, eliteExtension: EliteChapterExtension.IsStage(stage.StageId));
            return response;
        });
    }

    public AdvanceDungeonSweepResponse AdvanceSweep(ulong accountId, AdvanceDungeonSweepRequest request)
    {
        RequireOperationId(request.ActionId);
        if (request.PrivilegePlan is not null) return AdvancePrivilegeSweep(accountId, request);
        if (request.StageId == 0) throw new CommandRejectedException(ResultCode.BadPayload, "Sweep requires an explicit stage ID.");
        var bytes = request.ToByteArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var key = TransactionKey(accountId, CommandId.AdvanceDungeonSweep, request.ActionId);
        return _store.Commit(data =>
        {
            var (account, world) = ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var committed))
            {
                var replay = ReadTransaction(committed, hash, bytes, CommandId.AdvanceDungeonSweep, AdvanceDungeonSweepResponse.Parser);
                BeastDiscoveryEvidence.ValidateSource(committed, (ushort)CommandId.AdvanceDungeonSweep, accountId, Beasts.Catalog);
                if (!replay.ActionId.Equals(request.ActionId) || replay.SealedTotal != 1 || replay.ProcessedTotal != 1 ||
                    replay.AppliedTotal != 1 || replay.Runs.Count != 1 || replay.Runs[0].Index != 1 ||
                    replay.Runs[0].StageId != request.StageId || replay.Commit is null ||
                    replay.Commit.ChapterId != _catalog.GetStage(request.StageId).ChapterId)
                    throw new InvalidDataException("Committed single-sweep request, run cursor or chapter is inconsistent.");
                if (committed.DropRuleVersion is not null)
                {
                    var audit = ReadDropAudit(committed, request.StageId, true, request.AutoSell);
                    FestivalActivityService.ValidateDungeonDropOperation(committed, key, (ushort)CommandId.AdvanceDungeonSweep);
                    var rewards = FestivalActivityService.CombineDungeonRewards(audit.NetRewards, committed.FestivalDrop, committed.LuckyDrawStageDrop);
                    if (!replay.Commit.Rewards.SequenceEqual(rewards) || !replay.Runs[0].Rewards.SequenceEqual(rewards) ||
                        !replay.CumulativeRewards.SequenceEqual(rewards))
                        throw new InvalidDataException("Committed sweep net rewards differ from the frozen normal-drop audit.");
                }
                Reconcile(replay.Commit, world, CurrentChapter(world, replay.Commit.ChapterId));
                var current = replay.Commit.StageType == 4 || data.Beasts is null ? null : Beasts.CurrentInvasion(data, accountId);
                replay.Runs[0].LargePveInvasionJson = current is null ? ByteString.Empty : ByteString.CopyFrom(current);
                replay.Runs[0].DiscoveredLargePveInvasionJson = ByteString.Empty;
                replay.Replayed = true; replay.Commit.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (request.DesiredTotal != 1)
                throw new CommandRejectedException(ResultCode.BadPayload, "The ordinary single-sweep entry requires DesiredTotal=1.");
            if (request.AutoUseStaminaItem || request.AutoBuyAttempts || request.AutoStrongEnemy || request.PrivilegeMode || request.PrivilegePlan is not null)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, "Automatic stamina, attempt buying, strong enemies and privilege sweeps are not implemented.");
            var stage = RequireStage(request.StageId);
            RequireUnlocked(world, stage);
            var chapter = CurrentChapter(world, stage.ChapterId);
            var progress = chapter.Checkpoints.SingleOrDefault(row => row.StageId == stage.StageId);
            if (progress is null || progress.PassedStarMask != 7)
                throw new CommandRejectedException(ResultCode.DungeonSweepNotAllowed, "Single sweep requires this stage's historical three-star result.");
            var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5);
            if (stamina.Balance < stage.StaminaCost)
                throw new CommandRejectedException(ResultCode.DungeonStaminaNotEnough, "Single sweep has insufficient stamina.");
            if (stage.StageType == 4 ? MemoryAttempts(world).UsedCount >= 5 : progress.UsedCount >= stage.DailyLimit)
                throw new CommandRejectedException(ResultCode.DungeonDailyLimit, "Single sweep has exhausted this stage's daily attempts.");
            DailyTaskService.EnsureDay(account, world, _clock.GetUtcNow());
            var level = world.Profile.Baseline.Role.Level;
            var experience = checked((ulong)level * 10 * (stage.StaminaCost / 5));
            var coins = checked(((54uL * level + 325) / 10) * 10 * (stage.StaminaCost / 5));
            var titleCapturedAt=DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs));
            var titleContext=TitleEffects.Capture(account,world,titleCapturedAt);
            var researchContext=GuildResearchEffects.Read(world);
            experience=checked((ulong)decimal.Floor(GuildResearchEffects.Experience(researchContext,experience,stage.StageType)));
            var titleEconomy=titleContext is null?null:TitleEffects.Economy(titleContext,stage.StageType,level,stage.StaminaCost,true,researchContext);
            if(titleEconomy is not null){experience=titleEconomy.Experience;coins=titleEconomy.SoulCoins;}
            var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == 1);
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
            stamina.Balance -= stage.StaminaCost;
            progress.UsedCount++;
            if (stage.StageType == 4) MemoryAttempts(world).UsedCount++;
            var soulCoins = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
            soulCoins.Balance = checked(soulCoins.Balance + coins);
            PlayerProgression.AddExperience(world, partners, _catalog, _growth, experience, HeartMethodService.Context(account.HeartMethods,titleCapturedAt,SoulCoreService.CombatContext(account.SoulCore),titleContext), account);
            ResourceRecovery.AfterMutation(world);
            var response = new AdvanceDungeonSweepResponse
            {
                ActionId = request.ActionId, SealedTotal = 1, ProcessedTotal = 1, AppliedTotal = 1,
                StopReason = DungeonSweepStopReason.Sealed, CumulativeBaseExperience = experience, CumulativeBaseSoulCoins = coins,
                Commit = new DungeonBattleCommit { ChapterId = stage.ChapterId, StageType = stage.StageType, BaseExperience = experience, BaseSoulCoins = coins },
                Runs = { new DungeonSweepRunResult { Index = 1, StageId = stage.StageId, BaseExperience = experience, BaseSoulCoins = coins } }
            };
            var sweepAt = _clock.GetUtcNow();
            var sweepAtMs = sweepAt.ToUnixTimeMilliseconds();
            var dropAudit = RollDrops(stage, true, request.AutoSell);
            var luckyDrawStageDrop = RollLuckyDrawStageDrop(data, stage, level, true, sweepAtMs);
            ApplyNormalDrops(account, world, partners, response.Commit, dropAudit);
            ApplyLuckyDrawStageDrop(world, response.Commit, luckyDrawStageDrop);
            var festivalDrop = FestivalActivityService.RollDungeonDrop(data, stage, true, sweepAt, _dropDraw);
            if (festivalDrop is { Rewards.Length: > 0 })
            {
                var festivalSummaries = NormalDropCatalog.Summaries(festivalDrop.Rewards);
                ApplyBoxRewards(account, world, partners, new ResourceGrantCommit(), festivalSummaries);
                response.Commit.Rewards.Add(festivalSummaries);
            }
            if (festivalDrop is not null)
                FestivalActivityService.RefreshHome(data, world, sweepAt);
            if (LuckyDrawMigration.IsActivated(data) && sweepAtMs >= data.FormationReceiptAudit!.LuckyDraw!.AtMs)
                LuckyDrawService.RefreshHome(data, world, sweepAt);
            if (festivalDrop is not null)
                ResourceRecovery.AfterMutation(world);
            response.Runs[0].Rewards.Add(response.Commit.Rewards.Select(row => row.Clone()));
            response.CumulativeRewards.Add(response.Commit.Rewards.Select(row => row.Clone()));
            var discovery = stage.StageType == 4 ? null : Beasts.Discover(data, account, world, true, _beastDraw);
            response.Runs[0].LargePveInvasionJson = discovery?.Current is null ? ByteString.Empty : ByteString.CopyFrom(discovery.Current);
            response.Runs[0].DiscoveredLargePveInvasionJson = discovery?.Discovered is null ? ByteString.Empty : ByteString.CopyFrom(discovery.Discovered);
            Reconcile(response.Commit, world, chapter);
            DailyTaskService.Record(account, stage.StageType switch {2=>DailyTaskService.EliteCounter,4=>DailyTaskService.MemoryCounter,_=>DailyTaskService.MainLineCounter}, 1);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            SaveTransaction(data, key, hash, bytes, response, CommandId.AdvanceDungeonSweep, chapter.AttemptBusinessDay,
                dropAudit: dropAudit, discovery: discovery is null ? null : BeastDiscoveryEvidence.Create(world.Profile.Baseline.Role.Level, discovery), eliteSource: stage.StageType == 2, eliteExtension: EliteChapterExtension.IsStage(stage.StageId), memorySource: stage.StageType == 4,titleEconomy:titleEconomy,
                researchIncome:researchContext is null?null:new(researchContext,stage.StageType,level,stage.StaminaCost,true,experience),
                luckyDrawStageDrop: luckyDrawStageDrop, festivalDrop: festivalDrop, committedAtMs: sweepAtMs);
            BeastDiscoveryEvidence.ValidateSource(data.Operations[key], (ushort)CommandId.AdvanceDungeonSweep, accountId, Beasts.Catalog);
            return response;
        });
    }

    private static uint ChapterStars(ChapterStageProgress chapter) => chapter.Checkpoints.Aggregate(0u,
        (total, row) => checked(total + (uint)System.Numerics.BitOperations.PopCount(row.PassedStarMask)));

    private void ApplyBoxRewards(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        ResourceGrantCommit grant, IEnumerable<DungeonRewardSummary> rewards)
    {
        foreach (var reward in rewards)
        {
            if (reward.RewardType == 1)
            {
                grant.HeroUpserts.Add(InventoryRewards.GrantPartners(account, world, partners, _growth, reward.DefinitionId, checked((uint)reward.Quantity)));
                continue;
            }
            if (reward.RewardType == 2)
            {
                grant.EquipmentUpserts.Add(InventoryRewards.GrantEquipment(account, world, _catalog.Game, reward.DefinitionId, checked((uint)reward.Quantity)));
                continue;
            }
            if (reward.RewardType == 4)
            {
                var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.DefinitionId);
                if (item is null) { item = new ItemStack { ItemId = reward.DefinitionId }; world.Inventory.Baseline.Items.Add(item); }
                item.Quantity = checked(item.Quantity + reward.Quantity);
                continue;
            }
            var currencyId = reward.RewardType switch { 52 => 2u, 51 or 95 => 3u, 58 => 58u, 61 => 61u,
                _ => throw new InvalidDataException($"Unsupported dungeon-box reward type {reward.RewardType}.") };
            var currency = currencyId is 58 or 61 ? world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == currencyId)
                : world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == currencyId);
            if (currency is null) { currency = new DLHH.Protocol.Wallet.V1.CurrencyBalance { CurrencyId = currencyId }; world.Wallet.Baseline.Currencies.Add(currency); }
            currency.Balance = checked(currency.Balance + reward.Quantity);
        }
    }

    private void ApplyNormalDrops(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        DungeonBattleCommit commit, NormalDropAudit audit)
    {
        var rewards = NormalDropCatalog.Summaries(audit.NetRewards);
        var grant = new ResourceGrantCommit();
        ApplyBoxRewards(account, world, partners, grant, rewards);
        commit.Rewards.Add(rewards);
        commit.HeroUpserts.Add(grant.HeroUpserts);
        commit.EquipmentUpserts.Add(grant.EquipmentUpserts);
    }

    private void ReconcileBoxes(ClaimDungeonBoxResponse response, EnterWorldResponse world, DateTimeOffset acceptedAt)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < response.Grant.HeroUpserts.Count; index++)
        {
            var granted = response.Grant.HeroUpserts[index];
            if (!heroes.TryGetValue(granted.HeroInstanceId, out var current) || current.HeroDefinitionId != granted.HeroDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "The map-box partner was consumed or changed; re-login to synchronize. The recorded claim will not grant it again.");
            response.Grant.HeroUpserts[index] = current.Clone();
        }
        var equipment = world.Equipment.SelectMany(block => block.BaselineChunk.Equipment).ToDictionary(row => row.EquipmentInstanceId);
        for (var index = 0; index < response.Grant.EquipmentUpserts.Count; index++)
        {
            var granted = response.Grant.EquipmentUpserts[index];
            if (!equipment.TryGetValue(granted.EquipmentInstanceId, out var current) || current.EquipmentDefinitionId != granted.EquipmentDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "The map-box equipment was consumed or changed; re-login to synchronize. The recorded claim will not grant it again.");
            response.Grant.EquipmentUpserts[index] = current.Clone();
        }
        foreach (var id in world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters)
                     .Where(row => _catalog.ContainsChapter(row.ChapterId)).Select(row => row.ChapterId).ToArray())
            _ = CurrentChapter(world, id, acceptedAt);
        response.ChapterProgresses.Clear();
        response.ChapterProgresses.Add(world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters)
            .Where(row => _catalog.ContainsChapter(row.ChapterId)).OrderBy(row => _catalog.GetChapter(row.ChapterId).DisplayOrder).Select(row => row.Clone()));
        if (response.Kind != DungeonBoxKind.AllChapters) response.ChapterProgress = CurrentChapter(world, response.ChapterId, acceptedAt).Clone();
        var items = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        response.Grant.ItemStacks.Clear();
        response.Grant.ItemStacks.Add(_itemIds.Select(id => new ItemStack { ItemId = id, Quantity = items.GetValueOrDefault(id) }));
        response.Grant.CurrencyBalances.Clear();
        response.Grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => new ResourceCurrencyBalanceSet
            { CurrencyId = row.CurrencyId, Balance = row.Balance }));
    }

    private void ReconcilePurchase(PurchaseDungeonAttemptsResponse response, EnterWorldResponse world)
    {
        var chapter = CurrentChapter(world, response.ChapterId);
        var progress = chapter.Checkpoints.Single(row => row.StageId == response.StageId);
        var stage = _catalog.GetStage(response.StageId);
        var vip = world.Profile.Baseline.VipLevel;
        var maximum = AttemptMaximum(stage, vip);
        var remaining = progress.PurchasedCount < maximum ? maximum - progress.PurchasedCount : 0;
        var nextVip = stage.StageType == 2 ? vip switch { 0 => 1u, 1 or 2 => 3u, 3 or 4 => 5u, _ => 0u } : vip switch { 0 => 1u, 1 or 2 => 3u, 3 or 4 => 5u, >= 5 and < 12 => 12u, >= 12 and < 16 => 16u, _ => 0u };
        var nextCost = remaining == 0 ? 0 : AttemptCost(stage, progress.PurchasedCount);
        var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
        response.ChapterProgress = chapter.Clone();
        response.DiamondBalance = new CurrencyBalanceSet { CurrencyId = 3, Balance = diamonds.Balance };
        response.Purchase = new DungeonAttemptPurchaseView
        {
            PurchasedCount = progress.PurchasedCount, MaximumPurchases = maximum, RemainingPurchases = remaining,
            NextCost = nextCost, ResetCount = stage.DailyLimit, NextVipLevel = nextVip,
            NextVipMaximumPurchases = nextVip == 0 ? 0 : AttemptMaximum(stage, nextVip),
            CanPurchaseNow = IsUnlocked(world, stage) && progress.UsedCount >= stage.DailyLimit && remaining != 0 && diamonds.Balance >= nextCost
        };
    }

    private static void RequireOperationId(ByteString id)
    {
        if (id.Length != 16) throw new CommandRejectedException(ResultCode.BadPayload, "Dungeon transaction requires a16-byte operation/action ID.");
    }
    private static string TransactionKey(ulong owner, CommandId command, ByteString operation) => $"{owner}/{(uint)command}/{Convert.ToHexString(operation.Span)}";
    private static T ReadTransaction<T>(OperationRecord committed, string hash, byte[] request, CommandId command, MessageParser<T> parser) where T : IMessage<T>
    {
        if (committed.GuildResearchIncome is { } researchIncome)
            GuildResearchEffects.ValidateEconomicOperation(TransactionKey(researchIncome.Context.AccountId,command,AdvanceDungeonSweepRequest.Parser.ParseFrom(request).ActionId), committed, (ushort)command);
        ResourceMigration.ValidateOperationResources(committed);
        DungeonCatalog.ValidateMapBoxOperationSource(committed);
        NormalDropCatalog.ValidateOperationSource(committed);
        EliteDungeonCatalog.ValidateOperationSource(committed, (ushort)command);
        MemoryDungeonCatalog.ValidateOperationSource(committed, (ushort)command);
        if (committed.RequestSha256 != hash)
            throw new CommandRejectedException(ResultCode.RequestConflict, "Dungeon transaction ID was committed with different request parameters.");
        var saved = JsonSerializer.Deserialize<SavedDungeonTransaction>(committed.Response)
            ?? throw new InvalidDataException("Committed dungeon transaction audit is null.");
        if (saved.DropRuleVersion != committed.DropRuleVersion)
            throw new InvalidDataException("Committed dungeon transaction is missing or has conflicting normal-drop metadata.");
        if (saved.RuleVersion is not (TransactionRuleVersion or EliteDungeonCatalog.TransactionVersion or MemoryDungeonCatalog.TransactionVersion) || saved.Command != (uint)command || saved.Request is null ||
            !saved.Request.AsSpan().SequenceEqual(request) || saved.Response is not { Length: > 0 })
            throw new InvalidDataException("Committed dungeon transaction request, command, version or response is inconsistent.");
        if(saved.RuleVersion == EliteDungeonCatalog.TransactionVersion &&
            (committed.EliteRuleVersion != EliteDungeonCatalog.Version || !EliteChapterExtension.IsAcceptedEliteSource(committed.EliteSourceSha256)))
            throw new InvalidDataException("Committed elite transaction is missing its independently frozen source identity.");
        return parser.ParseFrom(saved.Response);
    }
    private void SaveTransaction(SaveData data, string key, string hash, byte[] request, IMessage response, CommandId command, uint businessDay,
        bool hasMapBoxes = false, NormalDropAudit? dropAudit = null, BeastDiscoveryReceipt? discovery = null, bool eliteSource = false, bool eliteExtension = false, bool memorySource = false,TitleEconomicAudit? titleEconomy=null,GuildResearchIncomeAudit? researchIncome=null, LuckyDrawStageDropAudit? luckyDrawStageDrop = null, FestivalSpecialRewardAudit? festivalDrop = null, long? committedAtMs = null, bool extensionBoxes = false)
    {
        data.Operations.Add(key, new OperationRecord
        {
            TitleEconomy=titleEconomy,
            GuildResearchContext=researchIncome?.Context,
            GuildResearchIncome=researchIncome,
            ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _catalog.Resources.SourceSha256,
            MapBoxRuleVersion = extensionBoxes ? NormalChapterExtension.Version : hasMapBoxes ? DungeonCatalog.MapBoxVersion : null,
            MapBoxSourceSha256 = extensionBoxes ? NormalChapterExtension.Sha256 : hasMapBoxes ? DungeonCatalog.MapBoxManifestSha256 : null,
            TaskRuleVersion = command == CommandId.AdvanceDungeonSweep ? TaskCatalog.Version : null,
            TaskSourceSha256 = command == CommandId.AdvanceDungeonSweep ? TaskCatalog.ManifestSha256 : null,
            EliteRuleVersion = eliteSource ? EliteDungeonCatalog.Version : null,
            EliteSourceSha256 = eliteSource ? (eliteExtension ? EliteChapterExtension.Sha256 : EliteDungeonCatalog.ManifestSha256) : null,
            MemoryRuleVersion = memorySource ? MemoryDungeonCatalog.Version : null,
            MemorySourceSha256 = memorySource ? MemoryDungeonCatalog.ManifestSha256 : null,
            DropRuleVersion = dropAudit is not null ? DropVersion(dropAudit.StageId) : null,
            DropSourceSha256 = dropAudit is not null ? DropSource(dropAudit.StageId) : null,
            DropAudit = dropAudit is not null ? JsonSerializer.SerializeToUtf8Bytes(dropAudit) : null,
            LuckyDrawStageDrop = luckyDrawStageDrop,
            FestivalDrop = festivalDrop,
            BeastDiscovery = discovery,
            RequestSha256 = hash, CommittedAtMs = committedAtMs ?? _clock.GetUtcNow().ToUnixTimeMilliseconds(),
            Response = JsonSerializer.SerializeToUtf8Bytes(new SavedDungeonTransaction(eliteSource ? EliteDungeonCatalog.TransactionVersion : memorySource ? MemoryDungeonCatalog.TransactionVersion : TransactionRuleVersion, (uint)command, businessDay, request, response.ToByteArray(),
                dropAudit is not null ? DropVersion(dropAudit.StageId) : null, discovery?.RuleVersion, memorySource ? MemoryDungeonCatalog.Version : null))
        });
        if(titleEconomy is not null||researchIncome is not null||luckyDrawStageDrop is not null||festivalDrop is not null)FormationReceiptPolicy.AddCurrent(data,key,data.Operations[key]);
    }
    private sealed record SavedDungeonTransaction(string RuleVersion, uint Command, uint BusinessDay, byte[] Request, byte[] Response,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? DropRuleVersion = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? BeastDiscoveryRuleVersion = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? MemoryRuleVersion = null);
}
