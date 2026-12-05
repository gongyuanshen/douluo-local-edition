using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Task.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class DailyTaskState
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CounterRuleVersion { get; set; }
    public required string BusinessDay { get; set; }
    public required uint LevelAtReset { get; set; }
    public required Dictionary<string, ulong> Counters { get; set; }
    public required List<uint> ClaimedDefinitionIds { get; set; }
}

public sealed class DailyTaskService
{
    public const string ForbiddenCounterVersion = "daily-task-counters-v13";
    public const string ForbiddenChallengeCounter = "D_SjzdFight";
    public const string DungeonCounterVersion = "daily-task-counters-v12";
    public const string GuildDungeonCounter = "D_FacDupCount";
    public static IReadOnlyList<string> DungeonCounterKeys => GuildCounterKeys.Concat([GuildDungeonCounter]).ToArray();
    public const string GuildCounterVersion = "daily-task-counters-v11";
    public const string GuildFlipCounter = "D_FacCard";
    public static IReadOnlyList<string> GuildCounterKeys => FriendCounterKeys.Concat([GuildFlipCounter]).ToArray();
    public const string FriendCounterVersion = "daily-task-counters-v10";
    public const string FriendGiftCounter = "D_FriendGift";
    public static IReadOnlyList<string> FriendCounterKeys => CounterKeys.Concat([FriendGiftCounter]).ToArray();
    public const string CounterVersion = "daily-task-counters-v9";
    public const string PatrolCounterVersion = "daily-task-counters-v8";
    public const string ShenyuCounter = "D_ShenYu";
    public const string ArenaCounterVersion = "daily-task-counters-v7";
    public const string PatrolAssistCounter = "D_CompleteRiots";
    public const string PatrolHoursCounter = "D_PracticeTime";
    public const string MidasCounterVersion = "daily-task-counters-v6";
    public const string ArenaCounter = "D_JJC";
    public const string MemoryCounterVersion = "daily-task-counters-v5";
    public const string CombatCounterVersion = "daily-task-counters-v4";
    public const string GrowthCounterVersion = "daily-task-counters-v3";
    public const string PreviousCounterVersion = "daily-task-counters-v2";
    // Audit label only: actual historical saves omitted CounterRuleVersion.
    public const string LegacyCounterVersion = "daily-task-counters-v1";
    public const string MainLineCounter = "D_MainLineDupCount";
    public const string StaminaPurchaseCounter = "D_BuyTiLi";
    public const string EnergyPurchaseCounter = "D_BuyJingLi";
    public const string OrdinaryRecruitCounter = "D_Offering1";
    public const string PremiumRecruitCounter = "D_Offering2";
    public const string EquipmentStrengthenCounter = "D_EquipQiangHua";
    public const string EquipmentRefineCounter = "D_EquipJingLian";
    public const string SoulCultivationCounter = "D_PartnerPeiYang";
    public const string SoulBoneComposeCounter = "D_FabaoCompose";
    public const string SoulBoneStrengthenCounter = "D_FabaoQiangHua";
    public const string BeastAttackCounter = "D_RiotMoster";
    public const string BeastShareCounter = "D_ShareRiotMoster";
    public const string EliteCounter = "D_EliteDupCount";
    public const string SoulBoneRobCounter = "D_FabaoRob";
    public const string MemoryCounter = "D_HeroDupCount";
    public const string MidasCounter = "D_MidasTouch";
    public static IReadOnlyList<string> LegacyCounterKeys { get; } = Array.AsReadOnly(new[]
        { MainLineCounter, StaminaPurchaseCounter, EnergyPurchaseCounter, OrdinaryRecruitCounter, PremiumRecruitCounter });
    public static IReadOnlyList<string> PreviousCounterKeys { get; } = Array.AsReadOnly(new[]
        { MainLineCounter, StaminaPurchaseCounter, EnergyPurchaseCounter, OrdinaryRecruitCounter, PremiumRecruitCounter,
            EquipmentStrengthenCounter, EquipmentRefineCounter, SoulCultivationCounter });
    public static IReadOnlyList<string> GrowthCounterKeys { get; } = Array.AsReadOnly(PreviousCounterKeys.Concat(new[]
        {SoulBoneComposeCounter,SoulBoneStrengthenCounter,BeastAttackCounter,BeastShareCounter}).ToArray());
    public static IReadOnlyList<string> CombatCounterKeys { get; } = Array.AsReadOnly(GrowthCounterKeys.Concat(new[]
        {EliteCounter,SoulBoneRobCounter}).ToArray());
    public static IReadOnlyList<string> MemoryCounterKeys { get; } = Array.AsReadOnly(CombatCounterKeys.Concat(new[]{MemoryCounter}).ToArray());
    public static IReadOnlyList<string> MidasCounterKeys { get; } = Array.AsReadOnly(MemoryCounterKeys.Concat(new[]{MidasCounter}).ToArray());
    public static IReadOnlyList<string> ArenaCounterKeys { get; } = Array.AsReadOnly(MidasCounterKeys.Concat(new[]{ArenaCounter}).ToArray());
    public static IReadOnlyList<string> PatrolCounterKeys { get; } = Array.AsReadOnly(ArenaCounterKeys.Concat(new[]{PatrolAssistCounter,PatrolHoursCounter}).ToArray());
    public static IReadOnlyList<string> CounterKeys { get; } = Array.AsReadOnly(PatrolCounterKeys.Concat(new[]{ShenyuCounter}).ToArray());
    public static IReadOnlyList<string> ForbiddenCounterKeys { get; } = Array.AsReadOnly(DungeonCounterKeys.Concat([ForbiddenChallengeCounter]).ToArray());
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly TaskCatalog _catalog;
    private readonly string _catalogRoot;
    private readonly BanxiaResourceCatalog _resources;
    private readonly AcquisitionRewards _rewards;
    private readonly Lazy<SeaTrialCatalog> _trials;
    private readonly Lazy<ForbiddenFriendService> _friends;

    public DailyTaskService(LocalStore store, TimeProvider clock, string catalogRoot)
    {
        _store = store; _clock = clock; _catalogRoot=catalogRoot;
        _catalog = new TaskCatalog(catalogRoot);
        _resources = new BanxiaResourceCatalog(catalogRoot);
        _rewards = new AcquisitionRewards(catalogRoot);
        _trials = new(()=>new(catalogRoot,new DungeonEnemyCatalog(catalogRoot)));
        _friends = new(()=>new(_store,_clock,_catalogRoot));
        _rewards.Validate(_catalog.Rules.Values.Where(TaskCatalog.Published).SelectMany(rule => rule.RewardTiers)
            .SelectMany(tier => tier.Rewards).Where(reward => reward.RewardType != 6).Select(Summary));
    }

    internal void WarmReadProjectionSources(SaveData data)
    {
        if (data.FriendEnergy is not null) _ = _friends.Value;
        if (data.Accounts.Any(account => account.SeaTrial is not null)) _ = _trials.Value;
    }
    // The caller must invoke this before a new counted operation changes player level.
    // Null is the explicitly approved legacy activation, never inferred historical progress.
    public static DailyTaskState EnsureDay(AccountRecord account, EnterWorldResponse world, DateTimeOffset now) =>
        EnsureDayForVersion(account, world, now, CurrentCounterVersion(account));

    internal static string CurrentCounterVersion(AccountRecord account) => (account.ForbiddenDailyRuleVersion, account.GuildDungeonRuleVersion, account.GuildEconomyRuleVersion, account.FriendEnergyRuleVersion) switch
    {
        (null, null, null, null) => CounterVersion,
        (null, null, null, FriendEnergyMigration.Version) => FriendCounterVersion,
        (null, null, GuildService.EconomyVersion, FriendEnergyMigration.Version) => GuildCounterVersion,
        (null, GuildDungeonService.Version, GuildService.EconomyVersion, FriendEnergyMigration.Version) => DungeonCounterVersion,
        (ForbiddenDailyMigration.Version, GuildDungeonService.Version, GuildService.EconomyVersion, FriendEnergyMigration.Version) => ForbiddenCounterVersion,
        _ => throw new InvalidDataException("Unknown or incomplete explicit daily-task domain activation.")
    };

    // Historical source reducers select from the immutable, signed after-account.
    // This does not migrate a receipt or accept an absent version as today's rules.
    internal static string ReplayCounterVersion(DailyTaskState? after)
    {
        if (after is null || after.CounterRuleVersion is null)
            throw new InvalidDataException("Historical daily-task replay requires its explicit signed after-state counter version.");
        ValidateState(after);
        return after.CounterRuleVersion;
    }

    internal static DailyTaskState EnsureDayForVersion(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, string counterVersion)
    {
        var keys = KeysForVersion(counterVersion);
        var day = now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (account.DailyTasks is { } existing)
        {
            ValidateState(existing);
            if (existing.CounterRuleVersion != counterVersion)
                throw new InvalidDataException($"Daily-task counters {existing.CounterRuleVersion} do not match required rules {counterVersion}. Current operations require explicit --migrate-task-counters; historical replay cannot change its frozen version.");
            var comparison = string.CompareOrdinal(existing.BusinessDay, day);
            if (comparison > 0) throw new InvalidDataException("Task business day moved backwards; no task state was changed.");
            if (comparison == 0) { if (keys.Contains(PatrolHoursCounter)) RefreshPatrolHours(account, existing, now); return existing; }
        }
        account.DailyTasks = new DailyTaskState
        {
            CounterRuleVersion = counterVersion,
            BusinessDay = day, LevelAtReset = world.Profile.Baseline.Role.Level,
            Counters = keys.ToDictionary(key => key, _ => 0uL), ClaimedDefinitionIds = []
        };
        if (keys.Contains(PatrolHoursCounter)) RefreshPatrolHours(account, account.DailyTasks, now);
        return account.DailyTasks;
    }

    private static void RefreshPatrolHours(AccountRecord account, DailyTaskState state, DateTimeOffset now)
    {
        var hours = ForbiddenService.CurrentPatrolDayMilliseconds(account, now) / 3600000;
        if (hours > int.MaxValue || state.Counters[PatrolHoursCounter] > hours)
            throw new InvalidDataException("Patrol daily counter exceeds exact actual source job time or supported integer range.");
        state.Counters[PatrolHoursCounter] = hours;
    }

    // Only successful new gameplay operations call this, within their existing LocalStore.Commit.
    public static void Record(AccountRecord account, string counterKey, ulong quantity)
    {
        if (!ForbiddenCounterKeys.Contains(counterKey) || quantity == 0)
            throw new ArgumentException("A task event requires a published counter and positive actual quantity.");
        var state = account.DailyTasks ?? throw new InvalidOperationException("EnsureDay must run before recording a task event.");
        var progress = checked(state.Counters[counterKey] + quantity);
        if (progress > int.MaxValue)
            throw new OverflowException($"Task counter {counterKey} exceeds the original client's exact integer range.");
        state.Counters[counterKey] = progress;
    }

    public static void ValidateState(DailyTaskState state)
    {
        var keys = KeysForVersion(state.CounterRuleVersion);
        if (!DateOnly.TryParseExact(state.BusinessDay, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            state.LevelAtReset is < 1 or > 180 || state.Counters is null ||
            state.Counters.Count != keys.Count || !keys.All(state.Counters.ContainsKey) ||
            state.Counters.Values.Any(value => value > int.MaxValue) ||
            state.ClaimedDefinitionIds is null || state.ClaimedDefinitionIds.Any(id => id == 0) ||
            state.ClaimedDefinitionIds.Distinct().Count() != state.ClaimedDefinitionIds.Count)
            throw new InvalidDataException("Daily task state has an invalid business day, frozen level, counter set or claimed identities.");
    }

    // Called only by the explicit save migration, inside its single existing store transaction.
    public static bool MigrateCounterState(DailyTaskState state)
    {
        ValidateState(state);
        if (state.CounterRuleVersion is CounterVersion or FriendCounterVersion or GuildCounterVersion or DungeonCounterVersion or ForbiddenCounterVersion) return false;
        foreach (var key in CounterKeys.Except(KeysForVersion(state.CounterRuleVersion))) state.Counters.Add(key,0);
        state.CounterRuleVersion = CounterVersion;
        return true;
    }

    public static void MigrateGuildCounterState(DailyTaskState state)
    {
        ValidateState(state);
        if (state.CounterRuleVersion != FriendCounterVersion)
            throw new InvalidDataException("Guild flip counters require explicitly activated friend-energy counters v10.");
        state.Counters.Add(GuildFlipCounter, 0);
        state.CounterRuleVersion = GuildCounterVersion;
    }

    public static void MigrateDungeonCounterState(DailyTaskState state)
    {
        ValidateState(state);
        if (state.CounterRuleVersion != GuildCounterVersion)
            throw new InvalidDataException("Guild dungeon counters require explicitly activated guild flip counters v11.");
        state.Counters.Add(GuildDungeonCounter,0);
        state.CounterRuleVersion = DungeonCounterVersion;
    }

    public static IReadOnlyList<string> KeysForVersion(string? version) => version switch
    {
        null=>LegacyCounterKeys,
        PreviousCounterVersion=>PreviousCounterKeys,
        GrowthCounterVersion=>GrowthCounterKeys,
        CombatCounterVersion=>CombatCounterKeys,
        MemoryCounterVersion=>MemoryCounterKeys,
        MidasCounterVersion=>MidasCounterKeys,
        ArenaCounterVersion=>ArenaCounterKeys,
        PatrolCounterVersion=>PatrolCounterKeys,
        CounterVersion=>CounterKeys,
        FriendCounterVersion=>FriendCounterKeys,
        GuildCounterVersion=>GuildCounterKeys,
        DungeonCounterVersion=>DungeonCounterKeys,
        ForbiddenCounterVersion=>ForbiddenCounterKeys,
        _=>throw new InvalidDataException("Daily task state has an unknown counter-rules version.")
    };

    public GetTaskViewResponse GetView(ulong accountId)
    {
        var projected = _store.ReadActivityProjection<GetTaskViewResponse?>(data =>
        {
            var saved = RequireAccount(data, accountId);
            // The older trial consumer needs a real commit for each fresh complete-world capture.
            if (data.FriendEnergy is null && data.SeaTrialRuleVersion is not null) return null;
            var now = _clock.GetUtcNow();
            if (data.TemporaryVipActivation is not null)
            {
                TemporaryVipService.ValidateBusinessTime(data, now);
                // The clock can cross expiry after the store's initial due check.
                if (TemporaryVipService.HasDue(data, now)) return null;
            }
            // Copy only task inputs, not unrelated investment history; Project/EnsureDay mutate their inputs.
            var account = new AccountRecord
            {
                AccountId = saved.AccountId, Username = saved.Username,
                PasswordSalt = saved.PasswordSalt.ToArray(), PasswordHash = saved.PasswordHash.ToArray(),
                ResumeCredential = saved.ResumeCredential.ToArray(), RegistrationId = saved.RegistrationId.ToArray(),
                RegistrationRequestHash = saved.RegistrationRequestHash, World = saved.World!.ToArray(),
                ForbiddenDailyRuleVersion = saved.ForbiddenDailyRuleVersion, GuildDungeonRuleVersion = saved.GuildDungeonRuleVersion,
                GuildEconomyRuleVersion = saved.GuildEconomyRuleVersion, FriendEnergyRuleVersion = saved.FriendEnergyRuleVersion,
                DailyTasks = JsonSerializer.Deserialize<DailyTaskState>(JsonSerializer.SerializeToUtf8Bytes(saved.DailyTasks)),
                Forbidden = JsonSerializer.Deserialize<ForbiddenAccountState>(JsonSerializer.SerializeToUtf8Bytes(saved.Forbidden)),
                SeaTrial = JsonSerializer.Deserialize<SeaTrialProgress>(JsonSerializer.SerializeToUtf8Bytes(saved.SeaTrial))
            };
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var tasksBefore = JsonSerializer.SerializeToUtf8Bytes(account.DailyTasks);
            var recovered = ResourceRecovery.Settle(world, now);
            if (account.DailyTasks is not null) _catalog.ValidateState(account.DailyTasks);
            _ = EnsureDay(account, world, now);
            if (recovered || !tasksBefore.AsSpan().SequenceEqual(
                    JsonSerializer.SerializeToUtf8Bytes(account.DailyTasks))) return null;
            var response = new GetTaskViewResponse { View = Project(account, world, now) };
            if (data.FriendEnergy is null) return response;
            // This is the store-owned, already fully validated read boundary, not a new commit.
            var stamp = WorldPublicationPolicy.ForAccount(data, accountId);
            world.Social = _friends.Value.Project(data, accountId, now);
            return GetTaskViewResponse.Parser.ParseFrom(FriendEnergyProtocol.Stamp(response, 236, world, response.View, stamp));
        });
        return projected ?? Publish(236,accountId,GetTaskViewResponse.Parser,data => ReadView(data, accountId));
    }

    private GetTaskViewResponse ReadView(SaveData data, ulong accountId)
    {
        var account = RequireAccount(data, accountId);
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        var now = _clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        if (account.DailyTasks is not null) _catalog.ValidateState(account.DailyTasks);
        var state = EnsureDay(account, world, now);
        account.World = world.ToByteArray();
        return new GetTaskViewResponse { View = Project(account,world,now) };
    }

    public ClaimTaskRewardResponse Claim(ulong accountId, ClaimTaskRewardRequest request)
    {
        if (request.OperationId.Length != 16 || request.DefinitionId == 0)
            throw Reject(ResultCode.BadPayload, "Task claim requires a 16-byte operation ID and nonzero definition ID.");
        var key = $"{accountId}/{(uint)CommandId.ClaimTaskReward}/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return Publish(237,accountId,ClaimTaskRewardResponse.Parser,data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (account.DailyTasks is not null) _catalog.ValidateState(account.DailyTasks);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ResourceMigration.ValidateOperationResources(saved);
                TaskCatalog.ValidateOperationSource(saved, (ushort)CommandId.ClaimTaskReward);
                if (account.DailyTasks is null) throw new InvalidDataException("Task receipt exists without its persisted task state.");
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Task operation ID was committed with different parameters.");
                var replay = ClaimTaskRewardResponse.Parser.ParseFrom(saved.Response);
                if (replay.OperationId != request.OperationId || replay.DefinitionId != request.DefinitionId || replay.Grant is null)
                    throw new InvalidDataException("Task receipt does not match its operation or definition identity.");
                replay.View = Project(account,world,now);
                _rewards.Reconcile(replay.Grant, world);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (!_catalog.Rules.TryGetValue(request.DefinitionId, out var rule))
                throw Reject(ResultCode.BadPayload, "The requested task definition is absent from the published source.");
            if (!TaskCatalog.Published(rule))
                throw Reject(ResultCode.UnsupportedCommand, "This task's gameplay counter is not implemented.");
            var state = EnsureDay(account, world, now);
            if (rule.Definition.GroupType == 1 && !state.Counters.ContainsKey(rule.Definition.CounterKey))
                throw Reject(ResultCode.ActivityUnavailable, "Task requires its explicitly activated gameplay source.");
            if (!rule.Eligible(state.LevelAtReset)) throw Reject(ResultCode.ActivityUnavailable, "This task is outside today's frozen level range.");
            if (state.ClaimedDefinitionIds.Contains(request.DefinitionId)) throw Reject(ResultCode.ActivityUnavailable, "This task reward has already been claimed today.");
            var progress = rule.Definition.GroupType == 2 ? _catalog.Score(state) : state.Counters[rule.Definition.CounterKey];
            if (progress < rule.Definition.Target) throw Reject(ResultCode.ActivityUnavailable, "This task has insufficient real progress or claimed daily score.");
            var committedAt = now.ToUnixTimeMilliseconds();
            var response = new ClaimTaskRewardResponse
            {
                OperationId = request.OperationId, DefinitionId = request.DefinitionId,
                Grant = _rewards.Grant(account, world, _clock.GetUtcNow(), rule.RewardsAt(state.LevelAtReset)
                    .Where(reward => reward.RewardType != 6).Select(Summary))
            };
            state.ClaimedDefinitionIds.Add(request.DefinitionId);
            response.View = Project(account,world,now);
            account.World = world.ToByteArray();
            var operation = new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = committedAt,
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                TaskRuleVersion = request.DefinitionId switch { 20=>TaskCatalog.ForbiddenVersion, 100=>TaskCatalog.FriendVersion, 230=>TaskCatalog.GuildVersion, 240=>TaskCatalog.DungeonVersion, _=>TaskCatalog.Version }, TaskSourceSha256 = TaskCatalog.ManifestSha256
            };
            data.Operations.Add(key, operation);
            if (request.DefinitionId == 20) FormationReceiptPolicy.AddCurrent(data, key, operation);
            return response;
        });
    }

    private T Publish<T>(uint command,ulong accountId,MessageParser<T> parser,Func<SaveData,T> mutation) where T:class,IMessage<T>
    {
        if(_store.Read().FriendEnergy is not null) return (T)_friends.Value.PublishCaptured(accountId,command,data=>mutation(data),Project);
        if(_store.Read().SeaTrialRuleVersion is null)return _store.Commit(mutation);
        var captured=_store.CommitPublished(accountId,mutation,(data,result,stamp)=>SeaTrialProtocol.Stamp(result,command,
            WorldService.ReadSavedWorld(WorldService.RequireAccount(data,accountId)),stamp));
        return parser.ParseFrom(captured.Payload.Span);
    }

    internal TaskView Project(AccountRecord account,EnterWorldResponse world,DateTimeOffset now)
    {
        var view=ProjectReceipt(account,world,now,CurrentCounterVersion(account));
        OrderForDisplay(view);
        return view;
    }

    internal TaskView ProjectReceipt(AccountRecord account,EnterWorldResponse world,DateTimeOffset now,string counterVersion)
    {
        var catalog=counterVersion==ForbiddenCounterVersion?_catalog:new TaskCatalog(_catalogRoot,counterVersion);
        if(account.DailyTasks is not null)catalog.ValidateState(account.DailyTasks);
        var result=View(EnsureDayForVersion(account,world,now,counterVersion),catalog);
        if(account.SeaTrial is not null)result.Achievements.Add(SeaTrialService.AchievementRows(account,world,_trials.Value));
        return result;
    }

    internal static void OrderForDisplay(TaskView view)
    {
        // The signed trial receipt keeps the source order; only player-facing copies use status order.
        var ordered=view.Daily.OrderBy(row=>row.State==2 ? 0u : row.State).ToArray();
        view.Daily.Clear();
        view.Daily.Add(ordered);
    }

    private static TaskView View(DailyTaskState state,TaskCatalog catalog)
    {
        var view = new TaskView { DailyBusinessDay = state.BusinessDay, DailyScore = catalog.Score(state) };
        TaskRow Row(TaskRule rule)
        {
            var progress = rule.Definition.GroupType == 2 ? view.DailyScore : state.Counters[rule.Definition.CounterKey];
            return new TaskRow
            {
                Definition = rule.Definition.Clone(), Progress = progress,
                State = state.ClaimedDefinitionIds.Contains(rule.Definition.DefinitionId) ? 3u : progress >= rule.Definition.Target ? 2u : 1u,
                Rewards = { rule.RewardsAt(state.LevelAtReset).Select(reward => new TaskReward
                    { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity }) }
            };
        }
        view.Daily.Add(catalog.Daily(state.LevelAtReset).OrderByDescending(rule=>rule.Definition.OrderWeight)
            .ThenBy(rule=>rule.Definition.DefinitionId).Select(Row));
        view.ScoreBoxes.Add(catalog.Rules.Values.Where(rule => rule.Definition.GroupType == 2)
            .OrderBy(rule => rule.Definition.Target).Select(Row));
        return view;
    }

    private static ResourceRewardSummary Summary(TaskRewardRule reward) => new()
    { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity };
    private static AccountRecord RequireAccount(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw Reject(ResultCode.InvalidCredentials, "Task account is absent from the save.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Daily tasks require an existing role.");
        return account;
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
