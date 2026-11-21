using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class SignInProgress
{
    public uint TotalClaims { get; set; }
    public uint LastClaimBusinessDay { get; set; }
}

public sealed partial class SignInService
{
    public const uint DefinitionId = 10000000;
    public const uint AdvancedDefinitionId = 10000023;
    public const ulong ActivityId = 8000000000000020;
    public const uint WindowId = 1;
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly SignInCatalog _catalog;
    private readonly BanxiaResourceCatalog _resources;
    private readonly AcquisitionRewards _rewards;

    public SignInService(LocalStore store, TimeProvider clock, string catalogRoot)
    {
        _store = store; _clock = clock;
        _catalog = new SignInCatalog(catalogRoot);
        _resources = new BanxiaResourceCatalog(catalogRoot);
        _rewards = new AcquisitionRewards(catalogRoot);
        _rewards.Validate(_catalog.Groups.SelectMany(group => group.Days)
            .SelectMany(day => day.NormalRewards.Concat(day.PremiumRewards)).Select(reward => reward.Summary()));
    }

    public void RefreshHome(EnterWorldResponse world, SignInProgress? state, DateTimeOffset now)
    {
        var entry = world.Home.Baseline.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId, WindowId = WindowId };
            world.Home.Baseline.Activities.Add(entry);
        }
        entry.RedDot = (state?.LastClaimBusinessDay ?? 0) != BusinessDay(now);
        // Sign-in is the current producer of Home's daily boundary. The original
        // activity snapshot compares this field, so even true -> true red dots
        // publish one changed snapshot at midnight through the existing ping push.
        world.Home.Baseline.NextBoundaryMs = checked((ulong)NextMidnight(now).ToUnixTimeMilliseconds());
    }

    public GetHomeActivityDetailResponse GetDetail(ulong accountId, GetHomeActivityDetailRequest request)
    {
        RequireIdentity(request.ActivityId, request.WindowId);
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            // Explicit activation: this save had no sign-in feature before this policy.
            account.SignInState ??= new SignInProgress();
            var detail = BuildDetail(data, account, world, account.SignInState, now);
            RefreshHome(world, account.SignInState, now);
            account.World = world.ToByteArray();
            return new GetHomeActivityDetailResponse { SignIn = detail };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        RequireIdentity(request.ActivityId, request.WindowId);
        if (request.ActionKind == ActivityActionKind.SignInAdvanced) return ExecuteAdvanced(accountId, request);
        if (request.ActionKind != ActivityActionKind.SignInNormal)
            throw Reject(ResultCode.UnsupportedCommand, "Only ordinary sign-in claims are published; recharge/advanced eligibility is not provided.");
        if (request.OpId.Length != 16 || request.ActionId != 1 || request.TargetType != 0 || request.Quantity != 1 ||
            request.Choice != 0 || request.RuleId.Length != 0)
            throw Reject(ResultCode.BadPayload, "Ordinary sign-in requires a 16-byte operation ID, action 1, quantity 1 and no extra selectors.");
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            account.SignInState ??= new SignInProgress();
            var state = account.SignInState;
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Activity operation ID was committed with different parameters.");
                ResourceMigration.ValidateOperationResources(saved);
                SignInCatalog.ValidateOperationSource(saved);
                if (saved.SignInRuleVersion is null) throw new InvalidDataException("Sign-in receipt has no published source.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                _rewards.Reconcile(replay.Grant, world);
                replay.SignIn = BuildDetail(data, account, world, state, now);
                replay.Replayed = true;
                RefreshHome(world, state, now);
                account.World = world.ToByteArray();
                return replay;
            }
            var detail = BuildDetail(data, account, world, state, now);
            if (!detail.NormalClaimable) throw Reject(ResultCode.ActivityUnavailable, "The ordinary reward for this UTC+8 business day has already been claimed.");
            var day = _catalog.Groups.Single(group => group.RewardSet == detail.NormalRewardSet).Days[checked((int)detail.NormalCurrentDay - 1)];
            var multiplier = day.VipDoubleLevel > 0 && world.Profile.Baseline.VipLevel >= day.VipDoubleLevel ? 2uL : 1uL;
            var grant = _rewards.Grant(account, world, _clock.GetUtcNow(), day.NormalRewards.Select(reward => reward.Summary(multiplier)));
            state.TotalClaims = checked(state.TotalClaims + 1);
            state.LastClaimBusinessDay = BusinessDay(now);
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId, ActionKind = request.ActionKind,
                ActionId = request.ActionId, TargetType = request.TargetType, ActionCount = 1, Grant = grant,
                SignIn = BuildDetail(data, account, world, state, now)
            };
            RefreshHome(world, state, now);
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                SignInRuleVersion = SignInCatalog.Version, SignInSourceSha256 = SignInCatalog.ManifestSha256
            });
            return response;
        });
    }

    private SignInDetail BuildDetail(SaveData data, AccountRecord account, EnterWorldResponse world, SignInProgress state, DateTimeOffset now)
    {
        var today = BusinessDay(now);
        if (state.LastClaimBusinessDay > today) throw new InvalidDataException("Sign-in save contains a claim after the current UTC+8 business day.");
        var claimedToday = state.LastClaimBusinessDay == today;
        var cycleIndex = claimedToday ? (state.TotalClaims - 1) / 30 : state.TotalClaims / 30;
        var claimed = claimedToday ? (state.TotalClaims - 1) % 30 + 1 : state.TotalClaims % 30;
        var currentDay = claimedToday ? claimed : claimed + 1;
        var group = _catalog.Groups[checked((int)(cycleIndex % 2))];
        var preview = _catalog.RoulettePreviews.Single(row => world.Profile.Baseline.Role.Level >= row.MinimumLevel &&
            world.Profile.Baseline.Role.Level <= row.MaximumLevel);
        var nextMidnight = NextMidnight(now);
        var detail = new SignInDetail
        {
            ActivityId = ActivityId, WindowId = WindowId, Published = true, ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()),
            // ActivityCenterPage synthesizes both sign-in tabs only inside this window;
            // its Home definition filter does not admit the sign-in definition IDs.
            StartsAtMs = checked((ulong)nextMidnight.AddDays(-1).ToUnixTimeMilliseconds()),
            EndsAtMs = checked((ulong)nextMidnight.ToUnixTimeMilliseconds()),
            NormalRewardSet = group.RewardSet, NormalCurrentDay = currentDay, NormalClaimedDays = claimed, NormalClaimable = !claimedToday,
            AdvancedRewardSet = group.RewardSet, AdvancedCurrentDay = currentDay,
            RouletteRechargeReached = false, RouletteDrawn = false, RedDot = !claimedToday,
            RefreshAtMs = checked((ulong)nextMidnight.ToUnixTimeMilliseconds())
        };
        detail.Days.Add(group.Days.Select(day => new SignInDayReward
        {
            Day = day.Day, VipDoubleLevel = day.VipDoubleLevel,
            NormalRewards = { day.NormalRewards.Select(reward => reward.Configured()) },
            PremiumRewards = { day.PremiumRewards.Select(reward => reward.Configured()) }
        }));
        detail.RouletteEntries.Add(preview.Entries.Select((reward, index) => new SignInRouletteEntry
            { Slot = checked((uint)index + 1), Reward = reward.Configured() }));
        if (data.SignInAdvancedActivation is not null) return ProjectAdvanced(data, account, detail, today);
        detail.AdvancedDays.Add(group.Days.Select(day => new SignInAdvancedDay
            { Day = day.Day, State = 0, Rewards = { day.PremiumRewards.Select(reward => reward.Configured()) } }));
        return detail;
    }

    public static void ValidateProgress(SignInProgress? state)
    {
        if (state is null) return;
        if (state.TotalClaims == 0 ? state.LastClaimBusinessDay != 0 :
            !DateOnly.TryParseExact(state.LastClaimBusinessDay.ToString(CultureInfo.InvariantCulture), "yyyyMMdd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new InvalidDataException("Sign-in progress has an inconsistent claim count or invalid business date.");
    }

    private static uint BusinessDay(DateTimeOffset now)
    {
        var date = now.ToOffset(TimeSpan.FromHours(8));
        return checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
    }
    private static DateTimeOffset NextMidnight(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        return new DateTimeOffset(local.Year, local.Month, local.Day, 0, 0, 0, local.Offset).AddDays(1);
    }
    private static void RequireIdentity(ulong activityId, uint windowId)
    {
        if (activityId != ActivityId || windowId != WindowId)
            throw Reject(ResultCode.ActivityUnavailable, "The requested sign-in activity/window is not published.");
    }
    private static AccountRecord RequireAccount(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw Reject(ResultCode.InvalidCredentials, "Account is absent from the save.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Sign-in requires an existing role.");
        return account;
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
