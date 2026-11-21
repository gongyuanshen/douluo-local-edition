using System.Security.Cryptography;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class LevelGiftService
{
    // Local activity identities; tier IDs 1..9 encode the ascending source levels.
    public const uint DefinitionId = 23;
    public const ulong ActivityId = 8000000000001023;
    public const uint WindowId = 1;
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly LevelGiftCatalog _catalog;
    private readonly BanxiaResourceCatalog _resources;
    private readonly uint[] _itemIds;

    public LevelGiftService(LocalStore store, TimeProvider clock, string catalogRoot)
    {
        _store = store; _clock = clock;
        _catalog = new LevelGiftCatalog(catalogRoot);
        _exchangeRewards = new(() => CreateExchangeRewards(catalogRoot));
        _resources = new BanxiaResourceCatalog(catalogRoot);
        _itemIds = new InventoryCatalog(catalogRoot).Items.Definitions.Select(item => item.DefinitionId).ToArray();
    }

    public void RefreshHome(EnterWorldResponse world, ulong claimedMask)
    {
        var entry = world.Home.Baseline.Activities.SingleOrDefault(row => row.DefinitionId == DefinitionId);
        if (entry is null)
        {
            entry = new ActivityEntry { DefinitionId = DefinitionId, ActivityId = ActivityId, WindowId = WindowId };
            world.Home.Baseline.Activities.Add(entry);
        }
        entry.RedDot = _catalog.Tiers.Any(tier => world.Profile.Baseline.Role.Level >= tier.Level &&
            (claimedMask & (1uL << checked((int)tier.TierId - 1))) == 0);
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
            // Explicit feature activation: legacy saves never had level-gift claims.
            var claimed = account.LevelGiftClaimedMask ?? 0;
            RefreshHome(world, claimed);
            account.World = world.ToByteArray();
            var detail = new LevelGiftDetail
            {
                ActivityId = ActivityId, WindowId = WindowId, PlayerLevel = world.Profile.Baseline.Role.Level, ClaimedMask = claimed
            };
            var tiers = _catalog.Tiers.Select(tier => new LevelGiftTier
            {
                TierId = tier.TierId, Level = tier.Level,
                Claimed = (claimed & (1uL << checked((int)tier.TierId - 1))) != 0,
                Claimable = world.Profile.Baseline.Role.Level >= tier.Level && (claimed & (1uL << checked((int)tier.TierId - 1))) == 0,
                Rewards = { tier.Rewards.Select(reward => new ActivityConfiguredReward
                {
                    Kind = reward.RewardType == 4 ? ActivityConfiguredReward.Types.Kind.Item : ActivityConfiguredReward.Types.Kind.Currency,
                    DefinitionId = reward.RewardType == 4 ? reward.DefinitionId : reward.CurrencyId,
                    RewardType = reward.RewardType, Quantity = reward.Quantity
                }) }
            });
            detail.Tiers.Add(ProjectDiamond(data, account, world, now, ProjectExchange(data, account, world, now, tiers)));
            return new GetHomeActivityDetailResponse { LevelGift = detail };
        });
    }

    public ExecuteActivityActionResponse Execute(ulong accountId, ExecuteActivityActionRequest request)
    {
        RequireIdentity(request.ActivityId, request.WindowId);
        if (request.ActionKind == ActivityActionKind.PurchaseOffer)
        {
            if (request.RuleId == LevelGiftDiamondProtocol.RuleId) return ExecuteDiamond(accountId, request);
            if (request.RuleId == LevelGiftExchangeProtocol.RuleId) return ExecuteExchange(accountId, request);
            throw Reject(ResultCode.BadPayload, "等级礼包购买规则缺失或未知。");
        }
        if (request.ActionKind != ActivityActionKind.LevelGiftClaim)
            throw Reject(ResultCode.UnsupportedCommand, "Only the free level-gift claim action is published for this activity.");
        if (request.OpId.Length != 16 || request.ActionId is < 1 or > 9 || request.TargetType != 0 ||
            request.Quantity != 1 || request.Choice != 0 || request.RuleId.Length != 0)
            throw Reject(ResultCode.BadPayload, "Level gift claim requires a 16-byte operation ID, tier 1..9, quantity 1 and no extra selectors.");
        var key = $"{accountId}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = RequireAccount(data, accountId);
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Activity operation ID was committed with different parameters.");
                ResourceMigration.ValidateOperationResources(saved);
                LevelGiftCatalog.ValidateOperationSource(saved);
                if (saved.LevelGiftRuleVersion is null) throw new InvalidDataException("Level gift receipt has no published source.");
                var replay = ExecuteActivityActionResponse.Parser.ParseFrom(saved.Response);
                Reconcile(replay, world, account.LevelGiftClaimedMask ?? 0);
                replay.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            var tier = _catalog.Tiers.Single(row => row.TierId == request.ActionId);
            var claimed = account.LevelGiftClaimedMask ?? 0;
            var bit = 1uL << checked((int)tier.TierId - 1);
            if ((claimed & bit) != 0) throw Reject(ResultCode.ActivityUnavailable, "This free level gift has already been claimed.");
            if (world.Profile.Baseline.Role.Level < tier.Level)
                throw Reject(ResultCode.ActivityUnavailable, $"This free level gift requires player level {tier.Level}.");
            var response = new ExecuteActivityActionResponse
            {
                OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId,
                ActionKind = request.ActionKind, ActionId = request.ActionId, ActionCount = 1, Grant = new ResourceGrantCommit()
            };
            foreach (var reward in tier.Rewards)
            {
                if (reward.RewardType == 4)
                {
                    var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.DefinitionId);
                    if (stack is null) { stack = new ItemStack { ItemId = reward.DefinitionId }; world.Inventory.Baseline.Items.Add(stack); }
                    stack.Quantity = checked(stack.Quantity + reward.Quantity);
                }
                else
                {
                    var balance = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == reward.CurrencyId);
                    if (balance is null) { balance = new CurrencyBalance { CurrencyId = reward.CurrencyId }; world.Wallet.Baseline.Currencies.Add(balance); }
                    balance.Balance = checked(balance.Balance + reward.Quantity);
                }
                response.Grant.Rewards.Add(new ResourceRewardSummary
                    { RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity });
            }
            account.LevelGiftClaimedMask = claimed | bit;
            ResourceRecovery.AfterMutation(world);
            Reconcile(response, world, account.LevelGiftClaimedMask.Value);
            account.World = world.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                LevelGiftRuleVersion = LevelGiftCatalog.Version, LevelGiftSourceSha256 = LevelGiftCatalog.ManifestSha256
            });
            return response;
        });
    }

    private void Reconcile(ExecuteActivityActionResponse response, EnterWorldResponse world, ulong claimedMask)
    {
        response.LevelGiftClaimedMask = claimedMask;
        response.LevelGiftPlayerLevel = world.Profile.Baseline.Role.Level;
        response.Grant.CurrencyBalances.Clear();
        response.Grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row =>
            new ResourceCurrencyBalanceSet { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        var quantities = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        response.Grant.ItemStacks.Clear();
        response.Grant.ItemStacks.Add(_itemIds.Select(id => new ItemStack { ItemId = id, Quantity = quantities.GetValueOrDefault(id) }));
        RefreshHome(world, claimedMask);
    }

    private static void RequireIdentity(ulong activityId, uint windowId)
    {
        if (activityId != ActivityId || windowId != WindowId)
            throw Reject(ResultCode.ActivityUnavailable, "The requested level-gift activity/window is not published.");
    }
    private static AccountRecord RequireAccount(SaveData data, ulong accountId)
    {
        var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
            ?? throw Reject(ResultCode.InvalidCredentials, "Account is absent from the save.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Level gifts require an existing role.");
        return account;
    }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
