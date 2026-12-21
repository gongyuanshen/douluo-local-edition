using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenPrivilegeSweepRunAudit(long AtMs, NormalDropAudit Drops,
    BeastDiscoveryReceipt Discovery, ulong AttemptPurchaseCost, ForbiddenSweepStrongEnemyAudit StrongEnemy,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]TitleEconomicAudit? TitleIncome=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]LuckyDrawStageDropAudit? LuckyDrawDrop=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]FestivalSpecialRewardAudit? FestivalDrop=null);
public sealed class ForbiddenPrivilegeSweepAudit
{
    public required string Version { get; init; }
    public required string SourceSha256 { get; init; }
    public required string DropSourceSha256 { get; init; }
    public required string SalePolicy { get; init; }
    public required ulong AccountId { get; init; }
    public required byte[] Request { get; init; }
    public required AccountRecord BeforeAccount { get; init; }
    public required AccountRecord AfterAccount { get; init; }
    public required BeastWorldState BeforeBeasts { get; init; }
    public required BeastWorldState AfterBeasts { get; init; }
    public required ForbiddenPrivilegeSweepRunAudit[] Runs { get; init; }
    public required long[] AttemptTimes { get; init; }
    public required string StopCause { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RoundPrivilegeExperienceUp { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]public TitleCombatContext? TitleContext {get;init;}
}

public sealed partial class DungeonService
{
    public const string PrivilegeSweepFormat = "personal-forbidden-privilege-sweep-v2";
    private readonly ClientItemDefinition _sweepStaminaItem;
    private static T SweepCopy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value))!;

    private AdvanceDungeonSweepResponse AdvancePrivilegeSweep(ulong accountId, AdvanceDungeonSweepRequest request)
    {
        ValidatePrivilegePlan(request);
        var bytes = request.ToByteArray(); var hash = Convert.ToHexString(SHA256.HashData(bytes));
        var key = TransactionKey(accountId, CommandId.AdvanceDungeonSweep, request.ActionId);
        return _store.Commit(data =>
        {
            _privilegePlanForbidden.Value.ValidateCurrentSourceReceipts(data);
            var (account, world) = ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var old))
            {
                ValidatePrivilegeSweepOperation(old, (ushort)CommandId.AdvanceDungeonSweep, key);
                if (old.RequestSha256 != hash) throw new CommandRejectedException(ResultCode.RequestConflict, "Privilege sweep action was committed with another complete plan.");
                // The full source pass above already replayed this exact frozen operation.
                var replay = ReadPrivilegeResponse(old);
                Reconcile(replay.Commit, world, CurrentChapter(world, replay.Commit.ChapterId));
                PublishSweepChapters(replay.Commit, world);
                replay.Replayed = true; replay.Commit.Replayed = true; account.World = world.ToByteArray();
                return ForbiddenProtocol.WithSweep(replay, accountId, world, old.PrivilegeSweepAudit!.StopCause);
            }
            if (account.Forbidden is not { Opened: true })
                throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Privilege sweep requires the actual forbidden domain and its paid source rights.");
            account.World = world.ToByteArray(); var before = SweepCopy(account);
            var beforeBeasts = SweepCopy(data.Beasts ?? throw new InvalidDataException("Privilege sweep requires explicitly activated beast discovery state."));
            var titleContext=TitleEffects.Capture(account,world,DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs)));
            IReadOnlyList<string>? gearKeys = null;
            var (response, audits, times, stop) = ReducePrivilegeSweep(data, account, world, request, DailyTaskService.CurrentCounterVersion(account),titleContext,
                at => PrepareCurrentBattlePlayersWithEquipmentKeys(data, account, world, at,
                    gearKeys ??= _store.ReadBattleEquipmentKeysInDraft(data, accountId), frozenTitle:titleContext), roundPrivilegeExperienceUp:true);
            var audit = new ForbiddenPrivilegeSweepAudit { Version = PrivilegeSweepFormat, SourceSha256 = ForbiddenCatalog.ManifestSha256,
                DropSourceSha256 = NormalChapterExtension.DropSource(response), SalePolicy = "source-white-net-coin-no-instances-v1", AccountId = accountId, Request = bytes,
                BeforeAccount = before, AfterAccount = SweepCopy(account), BeforeBeasts = beforeBeasts, AfterBeasts = SweepCopy(data.Beasts!),
                Runs = audits, AttemptTimes = times, StopCause = stop,TitleContext=titleContext,RoundPrivilegeExperienceUp=true };
            var operation = new OperationRecord { ReceiptFormat = PrivilegeSweepFormat, PrivilegeSweepAudit = audit,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
                TaskRuleVersion = TaskCatalog.Version, TaskSourceSha256 = TaskCatalog.ManifestSha256,
                RequestSha256 = hash, CommittedAtMs = checked((long)world.Ready.ServerTimeMs),
                Response = JsonSerializer.SerializeToUtf8Bytes(new SavedDungeonTransaction(PrivilegeSweepFormat, (uint)CommandId.AdvanceDungeonSweep,
                    checked((uint)int.Parse(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs)).ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture))), bytes, response.ToByteArray())) };
            data.Operations.Add(key, operation);
            ValidatePrivilegeSweepOperation(operation, (ushort)CommandId.AdvanceDungeonSweep, key);
            _store.RegisterFinalReceipt(data, key, operation);
            return response;
        });
    }

    private void ValidatePrivilegePlan(AdvanceDungeonSweepRequest request)
    {
        var plan = request.PrivilegePlan;
        var exactPlan = plan is null ? null : new DungeonPrivilegeSweepPlan { DungeonType = plan.DungeonType, Times = plan.Times, StageIds = { plan.StageIds },
            AutoAddStamina = plan.AutoAddStamina, AutoBuyAttempts = plan.AutoBuyAttempts, AutoSell = plan.AutoSell, AutoStrongEnemy = plan.AutoStrongEnemy };
        if (plan is null || request.StageId != 0 || request.DesiredTotal != 0 || request.AutoUseStaminaItem || request.AutoBuyAttempts ||
            request.AutoSell || request.AutoStrongEnemy || request.PrivilegeMode || plan.DungeonType != 1 || plan.Times is < 1 or > 30 ||
            plan.StageIds.Count == 0 || plan.StageIds.Any(id => id == 0) || plan.StageIds.Distinct().Count() != plan.StageIds.Count ||
            checked((ulong)plan.StageIds.Count * plan.Times) > 30 || !plan.Equals(exactPlan) ||
            !request.Equals(new AdvanceDungeonSweepRequest { ActionId = request.ActionId, PrivilegePlan = exactPlan }))
            throw new CommandRejectedException(ResultCode.BadPayload, "A privilege plan requires only its exact normal-stage IDs,1..30 times and at most30 actual runs; top-level single-sweep options cannot be mixed.");
        foreach (var id in plan.StageIds)
            if (RequireStage(id).StageType != 1)
                throw new CommandRejectedException(ResultCode.UnsupportedCommand, "This approved privilege scope includes real normal stages; elite and memory stages retain their separate rules.");
    }

    private (AdvanceDungeonSweepResponse Response, ForbiddenPrivilegeSweepRunAudit[] Audits, long[] Times, string StopCause)
        ReducePrivilegeSweep(SaveData data, AccountRecord account, EnterWorldResponse world, AdvanceDungeonSweepRequest request, string taskCounterVersion,
            TitleCombatContext? titleContext, Func<DateTimeOffset,IReadOnlyList<BattleCombatant>> prepareBeastPlayers,
            bool roundPrivilegeExperienceUp, FestivalActivityService.HomeReplay? festivalReplay = null)
    {
        var plan = request.PrivilegePlan; var stages = plan.StageIds.OrderByDescending(id => id).Select(RequireStage).ToArray();
        foreach (var stage in stages)
        {
            RequireUnlocked(world, stage);
            if (CurrentChapter(world, stage.ChapterId, DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs))).Checkpoints.SingleOrDefault(row => row.StageId == stage.StageId)?.PassedStarMask != 7)
                throw new CommandRejectedException(ResultCode.DungeonSweepNotAllowed, "Every selected normal stage must have a real historical3star result.");
        }
        var response = new AdvanceDungeonSweepResponse { ActionId = request.ActionId,
            SealedTotal = checked((uint)stages.Length * plan.Times), StopReason = DungeonSweepStopReason.Sealed, Commit = new() { StageType = 1 } };
        var audits = new List<ForbiddenPrivilegeSweepRunAudit>(); var times = new List<long>(); var stop = "sealed";
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
        var sausageRule = _sweepStaminaItem.DirectResourceUse;
        if (sausageRule is null || sausageRule.CurrencyId != 5 || sausageRule.AmountPerItem == 0 || !sausageRule.AllowLastItemOverflow)
            throw new InvalidDataException("The exact source40003 resource-use contract is unavailable.");
        for (uint turn = 1; turn <= plan.Times; turn++)
        foreach (var stage in stages)
        {
            var now = _clock is SweepReplayClock replayClock ? replayClock.Next() : _clock.GetUtcNow(); times.Add(now.ToUnixTimeMilliseconds()); ResourceRecovery.Settle(world, now); NightMarketBuffEffects.Evaluate(world, now);
            var rate = account.Forbidden!.PrivilegePeriods.Where(row => row.DefinitionId is 4001 or 4002 && row.StartsAtMs <= now.ToUnixTimeMilliseconds() && row.EndsAtMs > now.ToUnixTimeMilliseconds())
                .Select(row => row.DefinitionId).Distinct().Sum(id => id == 4001 ? 10 : 30);
            if (rate == 0) { stop = "privilege-expired"; response.StopReason = DungeonSweepStopReason.Unspecified; goto Complete; }
            DailyTaskService.EnsureDayForVersion(account, world, now, taskCounterVersion);
            var chapter = CurrentChapter(world, stage.ChapterId, now); var progress = chapter.Checkpoints.Single(row => row.StageId == stage.StageId);
            var attemptCost = 0uL;
            if (progress.UsedCount >= stage.DailyLimit)
            {
                if (!plan.AutoBuyAttempts || progress.PurchasedCount >= AttemptMaximum(stage, world.Profile.Baseline.VipLevel))
                { stop = "daily-limit"; response.StopReason = DungeonSweepStopReason.DailyLimit; goto Complete; }
                attemptCost = AttemptCost(stage, progress.PurchasedCount);
                if (Balance(3) < attemptCost) { stop = "diamond-not-enough"; response.StopReason = DungeonSweepStopReason.DiamondNotEnough; goto Complete; }
            }
            var food = 0u; var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5);
            var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == 40003);
            if (stamina.Balance < stage.StaminaCost)
            {
                if (!plan.AutoAddStamina) { stop = "stamina-not-enough"; response.StopReason = DungeonSweepStopReason.StaminaNotEnough; goto Complete; }
                var missing = stage.StaminaCost - stamina.Balance;
                food = checked((uint)(missing / sausageRule.AmountPerItem + (missing % sausageRule.AmountPerItem == 0 ? 0uL : 1uL)));
                if (stack is null || stack.Quantity < food) { stop = "stamina-item-not-enough"; response.StopReason = DungeonSweepStopReason.StaminaItemNotEnough; goto Complete; }
                if (stamina.Balance >= sausageRule.UseLimit) throw new InvalidDataException("Automatic source sausage use would violate the existing item-use limit.");
            }
            // All costs for this concrete run are known before any payment or grant.
            if (attemptCost != 0) { world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3).Balance -= attemptCost; progress.UsedCount = 0; progress.PurchasedCount++; }
            if (food != 0)
            {
                stamina.Balance = checked(stamina.Balance + sausageRule.AmountPerItem * food); stack!.Quantity -= food;
                if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
            }
            stamina.Balance -= stage.StaminaCost; progress.UsedCount++;
            var level = world.Profile.Baseline.Role.Level;
            var experience = checked((ulong)level * 10 * (stage.StaminaCost / 5));
            var coins = checked(((54uL * level + 325) / 10) * 10 * (stage.StaminaCost / 5));
            var researchContext=GuildResearchEffects.Read(world);
            experience=checked((ulong)decimal.Floor(GuildResearchEffects.Experience(researchContext,experience,stage.StageType)));
            var titleIncome=titleContext is null?null:TitleEffects.Economy(titleContext,stage.StageType,level,stage.StaminaCost,true,researchContext);
            if(titleIncome is not null){experience=titleIncome.Experience;coins=titleIncome.SoulCoins;}
            var expBonus = PrivilegeExperienceBonus(experience, rate, roundPrivilegeExperienceUp || titleIncome is not null);
            var coinBonus = titleIncome is null?checked(coins*(ulong)rate/100):checked((ulong)decimal.Ceiling(coins*(decimal)rate/100m));
            world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance = checked(Balance(2) + coins + coinBonus);
            PlayerProgression.AddExperience(world, partners, _catalog, _growth, checked(experience + expBonus), HeartMethodService.Context(account.HeartMethods,now,SoulCoreService.CombatContext(account.SoulCore),titleContext), account);
            var drops = _catalog.NormalDrops.Roll(stage.StageId, true, plan.AutoSell, _dropDraw);
            var luckyDrawDrop = RollLuckyDrawStageDrop(data, stage, level, true, now.ToUnixTimeMilliseconds());
            // Approved revision: every AutoSell run uses the existing single-sweep
            // source net-reward contract, at every bag occupancy. No temporary
            // partner IDs, capacity exception or conditional fallback is created.
            var granted = new DungeonBattleCommit(); ApplyNormalDrops(account, world, partners, granted, drops);
            ApplyLuckyDrawStageDrop(world, null, luckyDrawDrop);
            var festivalDrop = FestivalActivityService.RollDungeonDrop(data, stage, true, now, _dropDraw, historical: festivalReplay is not null);
            if (festivalDrop is { Rewards.Length: > 0 })
                ApplyBoxRewards(account, world, partners, new DLHH.Protocol.Resource.V1.ResourceGrantCommit(), NormalDropCatalog.Summaries(festivalDrop.Rewards));
            if (festivalDrop is not null)
            {
                if (festivalReplay is null) FestivalActivityService.RefreshHome(data, world, now);
                else festivalReplay.Refresh(world, now);
            }
            response.Commit.HeroUpserts.Add(granted.HeroUpserts); response.Commit.EquipmentUpserts.Add(granted.EquipmentUpserts);
            var discovery = Beasts.DiscoverAt(data, account, world, true, _beastDraw, now);
            account.PartnerState = partners.ToByteArray();
            var strong = Beasts.AttackOwnedOnce(data, account, world, now, plan.AutoStrongEnemy, request.ActionId, checked(response.AppliedTotal + 1),
                _beastDraw, () => prepareBeastPlayers(now));
            var run = new DungeonSweepRunResult { Index = checked(response.AppliedTotal + 1), StageId = stage.StageId, PlanRun = turn,
                BaseExperience = experience, PrivilegeExperienceBonus = expBonus, BaseSoulCoins = coins, PrivilegeSoulCoinBonus = coinBonus,
                StaminaItemsUsed = food, StaminaItemsRemaining = checked((uint)(world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == 40003)?.Quantity ?? 0)),
                LargePveInvasionJson = discovery.Current is null ? ByteString.Empty : ByteString.CopyFrom(discovery.Current),
                DiscoveredLargePveInvasionJson = discovery.Discovered is null ? ByteString.Empty : ByteString.CopyFrom(discovery.Discovered),
                StrongEnemy = strong.Summary, Rewards = { NormalDropCatalog.Summaries(drops.NetRewards) } };
            run.Rewards.Add(strong.Audit.Rewards.Select(row => new DungeonRewardSummary { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }));
            run.Rewards.Add(LuckyDrawStageDropSummaries(luckyDrawDrop));
            if (festivalDrop is { Rewards.Length: > 0 })
                run.Rewards.Add(NormalDropCatalog.Summaries(festivalDrop.Rewards));
            run = ForbiddenProtocol.WithSweepStrongEnemy(run, account.AccountId, now.ToUnixTimeMilliseconds(), strong.Audit.Outcome, strong.Audit.InvasionId,
                strong.Audit.InvasionId == 0 ? [] : Beasts.SweepInvasionBytes(data, strong.Audit.InvasionId));
            response.Runs.Add(run); response.AppliedTotal++; response.ProcessedTotal++;
            response.CumulativeBaseExperience = checked(response.CumulativeBaseExperience + experience);
            response.CumulativePrivilegeExperienceBonus = checked(response.CumulativePrivilegeExperienceBonus + expBonus);
            response.CumulativeBaseSoulCoins = checked(response.CumulativeBaseSoulCoins + coins);
            response.CumulativePrivilegeSoulCoinBonus = checked(response.CumulativePrivilegeSoulCoinBonus + coinBonus);
            response.Commit.ChapterId = stage.ChapterId;
            response.CumulativeRewards.Add(run.Rewards.Select(row => row.Clone()));
            audits.Add(new(now.ToUnixTimeMilliseconds(), drops, BeastDiscoveryEvidence.Create(world.Profile.Baseline.Role.Level, discovery), attemptCost, strong.Audit,titleIncome, luckyDrawDrop, festivalDrop));
            DailyTaskService.Record(account, DailyTaskService.MainLineCounter, 1); ResourceRecovery.AfterMutation(world);
        }
    Complete:
        if (response.AppliedTotal == 0)
            throw new CommandRejectedException(stop switch { "privilege-expired" => ResultCode.ActivityUnavailable, "daily-limit" => ResultCode.DungeonDailyLimit,
                "diamond-not-enough" => ResultCode.DungeonDiamondNotEnough, "stamina-item-not-enough" => ResultCode.ItemNotEnough, _ => ResultCode.DungeonStaminaNotEnough }, "Privilege sweep completed no paid run: " + stop);
        var merged = response.CumulativeRewards.GroupBy(row => (row.RewardType, row.DefinitionId)).OrderBy(row => row.Key.RewardType).ThenBy(row => row.Key.DefinitionId)
            .Select(group => new DungeonRewardSummary { RewardType = group.Key.RewardType, DefinitionId = group.Key.DefinitionId, Quantity = group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)) }).ToArray();
        response.CumulativeRewards.Clear(); response.CumulativeRewards.Add(merged); response.Commit.Rewards.Add(merged);
        response.Commit.BaseExperience = response.CumulativeBaseExperience; response.Commit.PrivilegeExperienceBonus = response.CumulativePrivilegeExperienceBonus;
        response.Commit.BaseSoulCoins = response.CumulativeBaseSoulCoins; response.Commit.PrivilegeSoulCoinBonus = response.CumulativePrivilegeSoulCoinBonus;
        Reconcile(response.Commit, world, CurrentChapter(world, response.Commit.ChapterId, DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs)))); PublishSweepChapters(response.Commit, world);
        account.World = world.ToByteArray(); account.PartnerState = partners.ToByteArray();
        return (ForbiddenProtocol.WithSweep(response, account.AccountId, world, stop), audits.ToArray(), times.ToArray(), stop);
        ulong Balance(uint id) => world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == id).Balance;
    }

    private static ulong PrivilegeExperienceBonus(ulong experience, int rate, bool roundUp) =>
        roundUp ? checked((ulong)decimal.Ceiling(experience*(decimal)rate/100m)) : checked(experience*(ulong)rate/100);

    private void PublishSweepChapters(DungeonBattleCommit commit, EnterWorldResponse world)
    {
        commit.ChapterProgresses.Clear(); commit.ChapterProgresses.Add(world.StageProgress.SelectMany(block => block.BaselineChunk.Chapters)
            .Where(row => _catalog.ContainsChapter(row.ChapterId)).Select(row => row.Clone()));
    }

    private static AdvanceDungeonSweepResponse ReadPrivilegeResponse(OperationRecord operation)
    {
        var saved = JsonSerializer.Deserialize<SavedDungeonTransaction>(operation.Response) ?? throw new InvalidDataException("Privilege sweep transaction is null.");
        if (saved.RuleVersion != PrivilegeSweepFormat || saved.Command != (uint)CommandId.AdvanceDungeonSweep || saved.DropRuleVersion is not null ||
            saved.BeastDiscoveryRuleVersion is not null || saved.MemoryRuleVersion is not null || operation.PrivilegeSweepAudit is not { } audit || !saved.Request.AsSpan().SequenceEqual(audit.Request))
            throw new InvalidDataException("Privilege sweep wrapper has another source, command or request.");
        return AdvanceDungeonSweepResponse.Parser.ParseFrom(saved.Response);
    }

    public static void ValidatePrivilegeSweepOperation(OperationRecord operation, ushort command, string? key)
    {
        if (operation.ReceiptFormat != PrivilegeSweepFormat)
        {
            if (operation.PrivilegeSweepAudit is not null) throw new InvalidDataException("Privilege sweep evidence is attached to another receipt format.");
            return;
        }
        var audit = operation.PrivilegeSweepAudit;
        if (command != (ushort)CommandId.AdvanceDungeonSweep || audit is null || audit.Version != PrivilegeSweepFormat || audit.SourceSha256 != ForbiddenCatalog.ManifestSha256 ||
            audit.SalePolicy != "source-white-net-coin-no-instances-v1" || audit.AccountId == 0 || audit.BeforeAccount is null || audit.AfterAccount is null ||
            audit.BeforeBeasts is null || audit.AfterBeasts is null || audit.Runs is null || audit.AttemptTimes is null || audit.Runs.Length is < 1 or > 30 ||
            audit.BeforeAccount.AccountId != audit.AccountId || audit.AfterAccount.AccountId != audit.AccountId ||
            operation.RequestSha256 != Convert.ToHexString(SHA256.HashData(audit.Request)) || operation.BeastDiscovery is not null || operation.DropAudit is not null)
            throw new InvalidDataException("Privilege sweep has incomplete frozen source/owner/plan/actual run evidence.");
        var request = AdvanceDungeonSweepRequest.Parser.ParseFrom(audit.Request); var response = ReadPrivilegeResponse(operation);
        if (audit.DropSourceSha256 != NormalChapterExtension.DropSource(response))
            throw new InvalidDataException("Privilege sweep source hash does not match the applied stages.");
        var projection = ForbiddenProtocol.SweepProjection(response); var after = EnterWorldResponse.Parser.ParseFrom(audit.AfterAccount.World);
        var wallet = ForbiddenProtocol.WalletProjection(response.Commit);
        if (projection.AccountId != audit.AccountId || projection.StopCause != audit.StopCause || wallet.ServerTimeMs != after.Ready.ServerTimeMs || !wallet.Wallet.Equals(after.Wallet.Baseline))
            throw new InvalidDataException("Privilege sweep marker/complete wallet/time differs from its actual frozen after-account.");
        if (request.ActionId.Length != 16 || request.PrivilegePlan is null || response.ActionId != request.ActionId || response.Replayed || response.Commit is null || response.Commit.Replayed ||
            response.SealedTotal != checked((ulong)request.PrivilegePlan.StageIds.Count * request.PrivilegePlan.Times) || response.ProcessedTotal != response.AppliedTotal ||
            response.AppliedTotal != audit.Runs.Length || response.Runs.Count != audit.Runs.Length || response.AppliedTotal > response.SealedTotal ||
            audit.AttemptTimes.Length != audit.Runs.Length + (response.AppliedTotal < response.SealedTotal ? 1 : 0) ||
            audit.AttemptTimes.Any(time => time <= 0) || !audit.AttemptTimes.SequenceEqual(audit.AttemptTimes.Order()) ||
            key is not null && key != $"{audit.AccountId}/{command}/{Convert.ToHexString(request.ActionId.Span)}")
            throw new InvalidDataException("Privilege sweep native run count, frozen times or canonical request key differs.");
        for (var index = 0; index < audit.Runs.Length; index++)
        {
            var run = audit.Runs[index]; var wire = response.Runs[index];
            if (run.FestivalDrop is { } fd)
                FestivalActivityService.ValidateSpecialRewardAudit(fd, 2000u, run.AtMs);
            if (run.AtMs != audit.AttemptTimes[index] || wire.Index != index + 1 || run.Drops.StageId != wire.StageId || run.Discovery is null || run.StrongEnemy is null ||
                !wire.Rewards.SequenceEqual(NormalDropCatalog.Summaries(run.Drops.NetRewards)
                    .Concat(run.StrongEnemy.Rewards.Select(row => new DungeonRewardSummary { RewardType = row.RewardType, DefinitionId = row.DefinitionId, Quantity = row.Quantity }))
                    .Concat(LuckyDrawStageDropSummaries(run.LuckyDrawDrop))
                    .Concat(NormalDropCatalog.Summaries(run.FestivalDrop?.Rewards ?? []))))
                throw new InvalidDataException("Privilege sweep run source, native cursor or real net rewards differ.");
            var strong = ForbiddenProtocol.SweepStrongEnemyProjection(wire);
            if (strong.AccountId != audit.AccountId || strong.AtMs != run.AtMs || strong.Outcome != run.StrongEnemy.Outcome || strong.InvasionId != run.StrongEnemy.InvasionId ||
                run.StrongEnemy.Policy != BeastService.SweepAttackPolicy || (wire.StrongEnemy is not null) != (run.StrongEnemy.Outcome == "attacked"))
                throw new InvalidDataException("Privilege sweep actual beast execution/skip marker differs from its full source substep.");
            var single = new AdvanceDungeonSweepResponse { Runs = { wire.Clone() } };
            var discoveryOperation = new OperationRecord { BeastDiscovery = run.Discovery, RequestSha256 = operation.RequestSha256, CommittedAtMs = run.AtMs,
                Response = JsonSerializer.SerializeToUtf8Bytes(new { Response = single.ToByteArray(), BeastDiscoveryRuleVersion = BeastCatalog.Version }) };
            BeastDiscoveryEvidence.Validate(discoveryOperation, command);
        }
    }

    internal void ValidatePrivilegeSweepSource(SaveData data, OperationRecord operation)
    {
        ValidatePrivilegeSweepOperation(operation, (ushort)CommandId.AdvanceDungeonSweep, null);
        var audit = operation.PrivilegeSweepAudit!; var request = AdvanceDungeonSweepRequest.Parser.ParseFrom(audit.Request);
        if(audit.TitleContext is{} title&&!JsonSerializer.SerializeToUtf8Bytes(title).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(TitleEffects.Capture(audit.BeforeAccount,EnterWorldResponse.Parser.ParseFrom(audit.BeforeAccount.World),DateTimeOffset.FromUnixTimeMilliseconds(title.CapturedAtMs)))))throw new InvalidDataException("Privilege frozen title differs from actual transaction predecessor.");
        var clock = new SweepReplayClock(audit.AttemptTimes);
        var draws = new Queue<(int Maximum, int Value)>(audit.Runs.SelectMany(row =>
            row.Drops.Draws.Select(d => (d.Maximum, d.Value))
                .Concat((row.FestivalDrop?.Draws ?? []).Select(d => (d.UpperBound, d.Value)))));
        var beasts = new Queue<(int UpperBound,int Value)>(audit.Runs.SelectMany(row => row.Discovery.Audit.Draws.Select(value => (value.UpperBound,value.Value))
            .Concat(row.StrongEnemy.Draws.Select(value => (value.UpperBound,value.Value)))));
        var luckyDrops = new Queue<LuckyDrawStageDropAudit>(audit.Runs.Where(row => row.LuckyDrawDrop is not null).Select(row => row.LuckyDrawDrop!));
        var replay = new DungeonService(_store, clock, _catalog, Path.Combine(_catalog.CatalogRoot, "ItemCatalog.bytes"), _growth,
            _ => throw new InvalidDataException("Privilege sweep source replay requested an unrelated battle draw."),
            maximum => { if (!draws.TryDequeue(out var row) || row.Maximum != maximum) throw new InvalidDataException("Privilege sweep source drop RNG bounds differ."); return row.Value; },
            maximum => { if (!beasts.TryDequeue(out var row) || row.UpperBound != maximum) throw new InvalidDataException("Privilege sweep source beast RNG bounds differ."); return row.Value; },
            maximum => { if (!luckyDrops.TryDequeue(out var row) || row.UpperBound != maximum) throw new InvalidDataException("Privilege sweep source LuckyDraw RNG bounds differ."); return row.Sample; });
        replay.ValidatePrivilegePlan(request);
        var hasFestival = audit.Runs.Any(r => r.FestivalDrop is not null);
        var hasLucky = audit.Runs.Any(r => r.LuckyDrawDrop is not null);
        var opKey = $"{audit.AccountId}/{(ushort)CommandId.AdvanceDungeonSweep}/{Convert.ToHexString(request.ActionId.Span)}";
        var account = SweepCopy(audit.BeforeAccount); var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var detachedAudit = data.FormationReceiptAudit is null
            ? null
            : data.FormationReceiptAudit with
            {
                LuckyDraw = hasLucky ? data.FormationReceiptAudit.LuckyDraw : null,
                FestivalExchange = hasFestival ? data.FormationReceiptAudit.FestivalExchange : null
            };
        var detached = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId, TicketSigningKey = data.TicketSigningKey,
            Accounts = [account], Operations = hasFestival ? data.Operations : [], Beasts = SweepCopy(audit.BeforeBeasts), FormationReceiptAudit = detachedAudit, FormationReceiptAuthority = data.FormationReceiptAuthority };
        var festivalReplay = hasFestival ? new FestivalActivityService.HomeReplay(detached, account.AccountId, opKey) : null;
        SoulCoreBattleRoleInputs.HistorySelection? battleHistory = null;
        var result = replay.ReducePrivilegeSweep(detached, account, world, request, DailyTaskService.ReplayCounterVersion(audit.AfterAccount.DailyTasks),audit.TitleContext,
            at => replay.PrepareCurrentBattlePlayers(data, account, world, at,
                battleHistory ??= SoulCoreBattleRoleInputs.HistorySelection.BeforeCompleteSnapshot(data, account, opKey, operation), frozenTitle:audit.TitleContext),
            audit.RoundPrivilegeExperienceUp, festivalReplay);
        if (!clock.Exhausted || draws.Count != 0 || beasts.Count != 0 || luckyDrops.Count != 0 || result.StopCause != audit.StopCause ||
            !result.Response.Equals(ReadPrivilegeResponse(operation)) || !JsonSerializer.SerializeToUtf8Bytes(result.Audits).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(audit.Runs)) ||
            !JsonSerializer.SerializeToUtf8Bytes(account).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(audit.AfterAccount)) ||
            !JsonSerializer.SerializeToUtf8Bytes(detached.Beasts).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(audit.AfterBeasts)))
            throw new InvalidDataException("Privilege sweep source re-execution differs in costs, paid rights, actual instances/sales, XP, beast discovery, complete after-account or completed subset.");
    }
    private sealed class SweepReplayClock(long[] times) : TimeProvider
    {
        private int position;
        public bool Exhausted => position == times.Length;
        public DateTimeOffset Next() => position < times.Length ? DateTimeOffset.FromUnixTimeMilliseconds(times[position++])
            : throw new InvalidDataException("Privilege sweep source replay requested an extra time sample.");
        public override DateTimeOffset GetUtcNow() => throw new InvalidDataException("Privilege sweep source replay requested an implicit clock read outside a frozen run boundary.");
    }
}
