using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ForbiddenService
{
    private readonly LocalStore store;
    private readonly TimeProvider clock;
    private readonly ForbiddenCatalog catalog;
    private readonly AcquisitionRewards rewards;
    private readonly Lazy<DungeonService> dungeon;
    private readonly HeroGrowth growth;
    private readonly string catalogRoot;
    private readonly Func<int, int> draw;
    private readonly Lazy<ForbiddenShopCatalog> forbiddenShop;
    private readonly ForbiddenAssistConfig assistConfig;
    private readonly bool recordAssistRule;
    public ForbiddenService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null, ForbiddenAssistConfig? assistConfig = null)
    {
        this.store = store; this.clock = clock; this.catalogRoot = catalogRoot; catalog = new(catalogRoot); rewards = new(catalogRoot);
        this.assistConfig = assistConfig ?? ForbiddenAssistConfig.Load(catalogRoot);
        recordAssistRule = true;
        rewards.Validate(catalog.AllRewards());
        this.assistConfig.ValidateAgainst(rewards);
        this.draw = draw ?? System.Security.Cryptography.RandomNumberGenerator.GetInt32;
        growth = new HeroGrowth(Path.Combine(catalogRoot, "formation-catalog.json"), Path.Combine(catalogRoot, "partner-development-catalog.json"));
        dungeon = new(() => new(store, clock, new DungeonCatalog(catalogRoot), Path.Combine(catalogRoot, "ItemCatalog.bytes"), growth));
        forbiddenShop = new(() => new ForbiddenShopCatalog(catalogRoot));
    }
    public ForbiddenCatalog Catalog => catalog;
    public ForbiddenAssistConfig AssistConfig => assistConfig;

    public static ForbiddenWorldState NewWorld() => new()
    { RuleVersion = ForbiddenCatalog.Version, SourceSha256 = ForbiddenCatalog.ManifestSha256, NextRankSequence = 1,
        Friends = new() { NextSequence = 1, Accepted = [], Pending = [] } };
    public static ForbiddenAccountState NewUnopenedAccount() => new()
    { RuleVersion = ForbiddenCatalog.Version, SourceSha256 = ForbiddenCatalog.ManifestSha256, Opened = false,
        StateVersion = 0, NextOperationSequence = 0, NextRunId = 0, NextJobId = 0, FrozenDayVip = 0, RunsConsumedToday = 0,
        NextAttributeBundleId = 0, NextSecretShelfId = 0, HighestAchievementSequence = 0, PendingBoxes = [], PatrolLands = [], WorkedMilliseconds = 0, PatrolDayTimes = [], PrivilegePeriods = [], LastShopOperationSequence = 0, ShopOpenedAtMs = 0, InitialShop = [] };

    public GetForbiddenLandConfigResponse GetConfig(ulong accountId) => store.Commit(data =>
    {
        var (account, world, progress) = Read(data, accountId);
        if (!progress.Opened) Open(progress, world);
        SettleDay(progress, world);
        Bind(account, world);
        account.World = world.ToByteArray();
        return ForbiddenProtocol.WithWallet(new GetForbiddenLandConfigResponse
        { EncodedCatalog = ByteString.CopyFrom(catalog.NativeCatalog), State = world.ForbiddenLand.Baseline.Clone() }, accountId, world);
    });

    private (AccountRecord Account, EnterWorldResponse World, ForbiddenAccountState Progress) Read(SaveData data, ulong accountId)
    {
        RequireCurrent(data);
        ValidateSourceReceipts(data);
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Forbidden request has no authenticated local account.");
        if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "Forbidden request requires a real role.");
        var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        if (world.Profile.Baseline.Role.Level < 22)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Forbidden land opens at source level22.");
        var progress = account.Forbidden ?? throw new InvalidDataException("An active forbidden domain lost its explicit new-role or migration eligibility.");
        if (progress.SecretShelf is { } shelf) catalog.ValidateSecretShelf(shelf);
        foreach (var box in progress.PendingBoxes)
            if (!catalog.Table("sjzdBoxAward").ContainsKey(box.BoxId) || ForbiddenCatalog.U(catalog.Table("sjzdmonster")[box.BoxId], "layerid") != box.LayerId)
                throw new InvalidDataException("Pending forbidden box has another exact source floor/layer identity.");
        if (progress.Opened)
        {
            var state = world.ForbiddenLand.Baseline;
            if ((ulong)state.FreeAttemptsRemaining + progress.RunsConsumedToday !=
                    (ulong)ForbiddenCatalog.U(catalog.Table("viptimes")[progress.FrozenDayVip], "sjzd") + state.PurchasedAttempts ||
                state.NextAttemptCost != checked(100u * (state.PurchasedAttempts + 1)) ||
                (progress.AttributeBundleId == 0) != (state.AttributeChoices.Count == 0) ||
                (progress.AttributeBundleFloor == 0) != (progress.AttributeBundleId == 0))
                throw new InvalidDataException("Forbidden current daily entry balance or source attribute bundle is not closed.");
        }
        ResourceRecovery.Settle(world, clock.GetUtcNow());
        // A canonical replay still returns the current authoritative wallet.
        // Persist that actual settlement in this same transaction; otherwise
        // the replay could advertise a recovered balance the save never owned.
        account.World = world.ToByteArray();
        return (account, world, progress);
    }

    private void Open(ForbiddenAccountState progress, EnterWorldResponse world)
    {
        var empty = world.ForbiddenLand.Baseline.Clone(); empty.BusinessDay = 0;
        if (!empty.Equals(new ForbiddenLandState()))
            throw new InvalidDataException("Unopened forbidden state contains unauthenticated progress; explicit source repair is required.");
        progress.Opened = true; progress.StateVersion = 1;
        progress.NextOperationSequence = 1; progress.NextRunId = 1; progress.NextJobId = 1;
        progress.NextAttributeBundleId = 1; progress.NextSecretShelfId = 1;
        progress.ShopOpenedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds();
        progress.InitialShop = world.Shop.Baseline.ToByteArray();
        progress.PatrolLands = Enumerable.Range(1, 6).Select(id => new ForbiddenPatrolLandProgress { LandId = (uint)id, Epoch = 1, SkillLevel = 0 }).ToList();
        progress.FrozenDayVip = world.Profile.Baseline.VipLevel;
        var state = new ForbiddenLandState { BusinessDay = Day(clock.GetUtcNow()),
            FreeAttemptsRemaining = ForbiddenCatalog.U(catalog.Table("viptimes")[progress.FrozenDayVip], "sjzd"),
            MaximumPurchasedAttempts = ForbiddenCatalog.U(catalog.Table("viptimes")[progress.FrozenDayVip], "sjzd_unfree_count"),
            NextAttemptCost = 100, PatrolAssistsRemaining = assistConfig.DailyAssistLimit, PatrolPrivilegeRewardDay = Day(clock.GetUtcNow()),
            Extreme = new ForbiddenLandExtremeState { BusinessDay = Day(clock.GetUtcNow()), MaximumChallenges = 3,
                MaximumPurchases = ForbiddenCatalog.U(catalog.Table("viptimes")[progress.FrozenDayVip], "buyjxtz"),
                FirstWinBits = ByteString.CopyFrom(new byte[3]) } };
        foreach (var id in catalog.Table("jdxl").Keys.Order())
            state.PatrolLands.Add(new ForbiddenLandPatrolLandState { LandId = id, Opened = id == 1 });
        world.ForbiddenLand.Baseline = state;
    }

    private void SettleDay(ForbiddenAccountState progress, EnterWorldResponse world)
    {
        var state = world.ForbiddenLand.Baseline; var day = Day(clock.GetUtcNow());
        if (state.BusinessDay > day) throw new InvalidDataException("Forbidden business day moved backwards.");
        if (state.BusinessDay != day)
        {
            state.BusinessDay = day; progress.FrozenDayVip = world.Profile.Baseline.VipLevel;
            state.FreeAttemptsRemaining = ForbiddenCatalog.U(catalog.Table("viptimes")[progress.FrozenDayVip], "sjzd");
            state.PurchasedAttempts = 0; progress.RunsConsumedToday = 0; state.NextAttemptCost = 100;
            state.Extreme.BusinessDay = day; state.Extreme.ChallengesUsed = 0; state.Extreme.ChallengesBought = 0;
            state.Extreme.MaximumChallenges = 3; state.PatrolAssistsUsed = 0; state.PatrolAssistsRemaining = assistConfig.DailyAssistLimit;
            state.PatrolPrivilegeRewardDay = day; state.PatrolPrivilegeRewardTimes = 0;
            progress.StateVersion = checked(progress.StateVersion + 1);
        }
        // Purchase eligibility uses actual current VIP; free daily allocation freezes only at first settlement.
        state.MaximumPurchasedAttempts = ForbiddenCatalog.U(catalog.Table("viptimes")[world.Profile.Baseline.VipLevel], "sjzd_unfree_count");
        state.Extreme.MaximumPurchases = ForbiddenCatalog.U(catalog.Table("viptimes")[world.Profile.Baseline.VipLevel], "buyjxtz");
    }

    internal static uint Day(DateTimeOffset now)
    { var local = now.ToOffset(TimeSpan.FromHours(8)); return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day)); }

    private void Bind(AccountRecord account, EnterWorldResponse world)
    {
        var progress = account.Forbidden!;
        ProjectPatrol(account, world.ForbiddenLand.Baseline);
        world.ForbiddenLand.Baseline.Extreme = ForbiddenProtocol.WithBinding(world.ForbiddenLand.Baseline.Extreme,
            ExtremeBinding(account.AccountId, world.ForbiddenLand.Baseline.Extreme));
        world.ForbiddenLand.Baseline = ForbiddenProtocol.WithBinding(world.ForbiddenLand.Baseline,
            Binding(account, world.ForbiddenLand.Baseline, progress));
        world.ForbiddenLand.Baseline = ForbiddenProtocol.WithSecret(world.ForbiddenLand.Baseline, account.AccountId, progress.SecretShelf,
            progress.SecretShelf is null ? 0 : SecretPrice(catalog.Table("sjzdsecret")[progress.SecretShelf.DefinitionId], world.Profile.Baseline.VipLevel));
    }
    private static ForbiddenBusinessBinding Binding(AccountRecord account, ForbiddenLandState state, ForbiddenAccountState progress) =>
        new(ForbiddenCatalog.ManifestSha256, account.AccountId, progress.ActiveRun?.RunId ?? 0, progress.AttributeBundleId,
            progress.SecretShelf?.ShelfId ?? 0, 0, 0, 0, 0, state.NextAttemptCost, 0);
    private static ForbiddenBusinessBinding ExtremeBinding(ulong accountId, ForbiddenLandExtremeState state) =>
        new(ForbiddenCatalog.ManifestSha256, accountId, 0, 0, 0, 0, 0, 0, 0, checked(30uL + 10uL * state.ChallengesBought), state.BusinessDay);

    public static void RequireCurrent(SaveData data)
    {
        if (data.Forbidden is null || data.Forbidden.RuleVersion != ForbiddenCatalog.Version || data.Forbidden.SourceSha256 != ForbiddenCatalog.ManifestSha256)
            throw new CommandRejectedException(ResultCode.ActivityUnavailable, "Forbidden domain requires explicit paired-backup migration before use.");
    }

    public static void ValidateShape(SaveData data)
    {
        if (data.Forbidden is null)
        {
            if (data.Accounts.Any(account => account.Forbidden is not null))
                throw new InvalidDataException("Inactive forbidden domain contains account state.");
            return;
        }
        if (data.Forbidden.RuleVersion != ForbiddenCatalog.Version || data.Forbidden.SourceSha256 != ForbiddenCatalog.ManifestSha256 || data.Forbidden.NextRankSequence == 0)
            throw new InvalidDataException("Forbidden domain source or rank cursor is invalid.");
        ForbiddenMigration.ValidateMetadata(data);
        foreach (var account in data.Accounts)
        {
            if (account.World is null)
            { if (account.Forbidden is not null) throw new InvalidDataException("Forbidden progress exists without a real role."); continue; }
            var progress = account.Forbidden ?? throw new InvalidDataException("Active forbidden domain lost a role's explicit eligibility.");
            if (progress.RuleVersion != ForbiddenCatalog.Version || progress.SourceSha256 != ForbiddenCatalog.ManifestSha256 || progress.FrozenDayVip > 27)
                throw new InvalidDataException("Forbidden account source identity or frozen source VIP is invalid.");
            var state = EnterWorldResponse.Parser.ParseFrom(account.World).ForbiddenLand.Baseline;
            if (!progress.Opened)
            {
                var empty = state.Clone(); empty.BusinessDay = 0;
                if (!empty.Equals(new ForbiddenLandState()) || progress.StateVersion != 0 || progress.NextOperationSequence != 0 ||
                    progress.NextRunId != 0 || progress.NextJobId != 0 || progress.FrozenDayVip != 0 || progress.RunsConsumedToday != 0 || progress.ActiveRun is not null ||
                    progress.NextAttributeBundleId != 0 || progress.NextSecretShelfId != 0 || progress.HighestAchievementSequence != 0 || progress.PendingBoxes is null || progress.PendingBoxes.Count != 0 ||
                    progress.AttributeBundleId != 0 || progress.AttributeBundleFloor != 0 || progress.SecretShelf is not null ||
                    progress.PatrolLands is null || progress.PatrolLands.Count != 0 || progress.WorkedMilliseconds != 0 || progress.PatrolDayTimes is null || progress.PatrolDayTimes.Count != 0 || progress.PrivilegePeriods is null || progress.PrivilegePeriods.Count != 0 ||
                    progress.LastShopOperationSequence != 0 || progress.ShopOpenedAtMs != 0 || progress.InitialShop is null || progress.InitialShop.Length != 0)
                    throw new InvalidDataException("Unopened forbidden state contains unknown history or nonzero cursors.");
                continue;
            }
            if (progress.StateVersion == 0 || progress.NextOperationSequence == 0 || progress.NextRunId == 0 || progress.NextJobId == 0 ||
                progress.ShopOpenedAtMs <= 0 || progress.InitialShop is not { Length: > 0 } || progress.LastShopOperationSequence >= progress.NextOperationSequence ||
                progress.NextAttributeBundleId == 0 || progress.NextSecretShelfId == 0 || progress.PendingBoxes is null ||
                progress.PatrolLands is null || progress.PatrolLands.Count != 6 || progress.PatrolLands.Select(row => row.LandId).Distinct().Count() != 6 ||
                progress.PatrolLands.Any(row => row.LandId is < 1 or > 6 || row.Epoch == 0 || row.SkillLevel > 5) || progress.PatrolDayTimes is null || progress.PrivilegePeriods is null ||
                state.BusinessDay == 0 || state.PatrolLands.Count != 6 || !state.PatrolLands.Select(row => row.LandId).Order().SequenceEqual(new uint[] { 1, 2, 3, 4, 5, 6 }) ||
                state.Extreme is null || state.Extreme.BusinessDay != state.BusinessDay || state.Extreme.FirstWinBits.Length != 3 ||
                state.Extreme.MaximumChallenges != checked(3u + state.Extreme.ChallengesBought) || state.Extreme.ChallengesUsed > state.Extreme.MaximumChallenges ||
                (state.Extreme.FirstWinBits.Span[2] & 0xF0) != 0 || ForbiddenProtocol.ExtremeBinding(state.Extreme) != ExtremeBinding(account.AccountId, state.Extreme) ||
                state.PatrolAssistsUsed > ForbiddenAssistConfig.MaxDailyAssistLimit || (ulong)state.PatrolAssistsUsed + state.PatrolAssistsRemaining is < 1 or > ForbiddenAssistConfig.MaxDailyAssistLimit || state.PatrolPrivilegeRewardTimes > 5 ||
                state.PatrolPrivilegeRewardDay != state.BusinessDay ||
                (progress.ActiveRun is null) != (state.ActiveLayer == 0) ||
                progress.ActiveRun is { } run && (run.RunId == 0 || run.RunId >= progress.NextRunId || run.LayerId != state.ActiveLayer || run.StartedAtMs <= 0 || run.ClaimedMilestoneIds is null || run.IssuedBoxIds is null))
                throw new InvalidDataException("Forbidden account state lost its complete six-land/day/source cursor closure.");
            ValidatePrivilegeProjection(progress, state);
            if (state.Progress.Select(row => row.FloorId).Distinct().Count() != state.Progress.Count ||
                state.Progress.Any(row => row.FloorId == 0 || row.MaximumStars is < 1 or > 3) ||
                state.TotalStars != checked((ulong)state.Progress.Sum(row => row.MaximumStars)) ||
                state.HighestFloor != state.Progress.Select(row => row.FloorId).DefaultIfEmpty(0u).Max())
                throw new InvalidDataException("Forbidden permanent stars/highest floor differ from the actual unique per-floor progress cache.");
            if (ForbiddenProtocol.StateBinding(state) != Binding(account, state, progress))
                throw new InvalidDataException("Forbidden business projection differs from the actual source/account/run/bundle/shelf identities.");
            var secret = ForbiddenProtocol.SecretProjection(state);
            if ((secret is null) != (progress.SecretShelf is null) || secret is not null && secret.Shelf != progress.SecretShelf)
                throw new InvalidDataException("Forbidden resolved-secret projection differs from its actual persistent source shelf.");
            var pending = progress.PendingBoxes.FirstOrDefault();
            if ((pending is null) != (state.PendingBox is null) || pending is not null &&
                (state.PendingBox is null || pending.OpenCount >= 5 || state.PendingBox.BoxId != pending.BoxId || state.PendingBox.LayerId != pending.LayerId ||
                 state.PendingBox.OpenCount != pending.OpenCount || state.PendingBox.StackCount != 1 ||
                 ForbiddenProtocol.BoxBinding(state) != new ForbiddenBusinessBinding(ForbiddenCatalog.ManifestSha256, account.AccountId,
                     pending.RunId, 0, 0, 0, pending.BoxId, 0, 0, BoxPrices[pending.OpenCount], pending.OpenCount)) ||
                progress.PendingBoxes.Any(box => box.RunId == 0 || box.RunId >= progress.NextRunId || box.OpenCount >= 5) ||
                progress.PendingBoxes.Select(box => (box.RunId, box.BoxId)).Distinct().Count() != progress.PendingBoxes.Count)
                throw new InvalidDataException("Forbidden FIFO box projection differs from its real run/source/tier/price identity.");
        }
        ValidateReceiptSequences(data);
        ValidateShopPurchaseHistory(data);
        ForbiddenFriendService.ValidateShape(data);
    }
}

