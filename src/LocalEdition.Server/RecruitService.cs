using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class RecruitService
{
    public RecruitU06Service U06 {get;}
    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly HeroGrowth _growth;
    private readonly RecruitCatalog _catalog;
    private readonly BanxiaResourceCatalog _resources;
    private readonly uint[] _itemIds;
    private readonly Func<int, int> _draw;

    public RecruitService(LocalStore store, TimeProvider clock, string catalogRoot, HeroGrowth growth, Func<int, int>? draw = null)
    {
        _store = store; _clock = clock; _growth = growth; _draw = draw ?? RandomNumberGenerator.GetInt32;
        _catalog = new RecruitCatalog(catalogRoot);
        U06=new(store,clock,catalogRoot,growth,draw);
        _resources = new BanxiaResourceCatalog(catalogRoot);
        _itemIds = new InventoryCatalog(catalogRoot).Items.Definitions.Select(row => row.DefinitionId).ToArray();
        foreach (var candidate in _catalog.Pools.Values.SelectMany(pool => pool.Candidates))
        {
            var hero = growth.Partners.CreateHero(candidate.DefinitionId, 2);
            growth.Awakening.Validate(hero);
            _ = growth.PartnerBattle.For(hero);
        }
    }

    internal static void InitializeLegacyPools(ShopBaseline shop)
    {
        // Empty is the historical pre-recruitment state, with no grants or counters to preserve.
        if (shop.RecruitPools.Count == 0)
        {
            shop.RecruitPools.Add(new ShopRecruitPoolState { PoolId = 1 });
            shop.RecruitPools.Add(new ShopRecruitPoolState { PoolId = 2, GuaranteeRemaining = 10 });
        }
    }

    public static void Settle(ShopBaseline shop, DateTimeOffset now)
    {
        InitializeLegacyPools(shop);
        var date = now.ToOffset(TimeSpan.FromHours(8));
        var day = checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day));
        if (shop.BusinessDay == day) return;
        shop.BusinessDay = day;
        foreach (var purchase in shop.Purchases.Where(row=>!SoulCoreCatalog.IsScoreOffer(row.OfferId))) purchase.Purchased = 0; // Core52 quotas advance only with their protected Core transition.
        foreach (var pool in shop.RecruitPools.Where(row=>row.PoolId is 1 or 2)) pool.FreeUsed = 0;
    }

    public static void Validate(ShopBaseline shop)
    {
        if (shop.RecruitPools.Count == 0) return;
        if (!shop.RecruitPools.Select(row => row.PoolId).Order().SequenceEqual(new uint[] { 1, 2 }) && !shop.RecruitPools.Select(row => row.PoolId).Order().SequenceEqual(new uint[] { 1, 2, 3, 10 }))
            throw new InvalidDataException("Recruit state must contain the exact legacy pools or explicitly activated U06 pools.");
        foreach(var pool in shop.RecruitPools.Where(row=>row.PoolId is 3 or 10))
            if(pool.GuaranteeRemaining!=0||pool.FirstFreeGrantConsumed||pool.PoolId==3&&(pool.FreeUsed>1||pool.FreeUsed>pool.DrawCount||pool.ShenyuLucky>int.MaxValue)||pool.PoolId==10&&(pool.FreeUsed!=0||pool.FreeReadyAtMs!=0||pool.ShenyuLucky!=0||pool.DrawCount%20!=0))throw new InvalidDataException("U06 shop counters are invalid.");
        foreach (var pool in shop.RecruitPools.Where(row=>row.PoolId is 1 or 2))
            if (pool.FreeUsed > (pool.PoolId == 1 ? 5u : 1u) || pool.FreeUsed > pool.DrawCount ||
                pool.ShenyuLucky != 0 || pool.PoolId == 1 && (pool.GuaranteeRemaining != 0 || pool.FirstFreeGrantConsumed) ||
                pool.PoolId == 2 && (pool.GuaranteeRemaining is < 1 or > 10 || pool.FirstFreeGrantConsumed && pool.DrawCount == 0))
                throw new InvalidDataException($"Recruit pool {pool.PoolId} has invalid persisted counters.");
    }

    public RecruitShopResponse Draw(ulong accountId, RecruitShopRequest request)
    {
        if(request.PoolId==10)return U06.Twenty(accountId,request);
        if (request.OpId.Length != 16 || request.DrawCount is not (1 or 10))
            throw new CommandRejectedException(ResultCode.BadPayload, "Recruit requires a 16-byte operation ID and one or ten draws.");
        var key = $"{accountId}/{(uint)CommandId.RecruitShop}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
        return _store.Commit(data =>
        {
            var account = data.Accounts.SingleOrDefault(row => row.AccountId == accountId)
                ?? throw new CommandRejectedException(ResultCode.InvalidCredentials, "Recruit account is absent from the save.");
            if (account.World is null) throw new CommandRejectedException(ResultCode.RoleRequired, "Recruitment requires an existing role.");
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            Settle(world.Shop.Baseline, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                ResourceMigration.ValidateOperationResources(saved);
                RecruitCatalog.ValidateOperationSource(saved.RecruitRuleVersion, saved.RecruitSourceSha256);
                if (saved.RecruitRuleVersion is null) throw new InvalidDataException("Recruit receipt has no approved rules source.");
                if (saved.RequestSha256 != hash)
                    throw new CommandRejectedException(ResultCode.RequestConflict, "Recruit operation ID was committed with different parameters.");
                var replay = RecruitShopResponse.Parser.ParseFrom(saved.Response);
                Reconcile(replay.Mutation, world);
                replay.Mutation.Replayed = true;
                account.World = world.ToByteArray();
                return replay;
            }
            if (!_catalog.Pools.TryGetValue(request.PoolId, out var rule))
                throw new CommandRejectedException(ResultCode.ShopRecruitPoolInvalid, "Only ordinary and premium recruitment are published.");
            if ((ulong)world.Heroes.Sum(block => block.BaselineChunk.Heroes.Count) + request.DrawCount > PartnerCatalog.MaximumOwnedCount)
                throw new CommandRejectedException(ResultCode.ItemResourceAtLimit, $"The complete recruit batch exceeds the {PartnerCatalog.MaximumOwnedCount}-instance partner capacity.");
            var pool = world.Shop.Baseline.RecruitPools.Single(row => row.PoolId == request.PoolId);
            var free = request.DrawCount == 1 && pool.FreeUsed < rule.FreeDailyLimit &&
                pool.FreeReadyAtMs <= checked((ulong)now.ToUnixTimeMilliseconds());
            DailyTaskService.EnsureDay(account, world, now);
            if (free)
            {
                pool.FreeUsed++;
                pool.FreeReadyAtMs = checked((ulong)now.AddSeconds(rule.FreeCooldownSeconds).ToUnixTimeMilliseconds());
            }
            else
            {
                var token = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == rule.TokenItemId);
                if (token is not null && token.Quantity >= request.DrawCount)
                {
                    token.Quantity -= request.DrawCount;
                    if (token.Quantity == 0) world.Inventory.Baseline.Items.Remove(token);
                }
                else
                {
                    if (request.PoolId == 1)
                        throw new CommandRejectedException(ResultCode.ShopRecruitTokenNotEnough, "Ordinary recruitment requires enough tokens for the entire batch.");
                    var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
                    var price = request.DrawCount == 1 ? rule.SingleDiamondCost : rule.TenDiamondCost;
                    if (diamonds.Balance < price)
                        throw new CommandRejectedException(ResultCode.ShopCurrencyNotEnough, "Premium recruitment requires enough diamonds for the entire batch.");
                    diamonds.Balance -= price;
                }
            }
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState);
            var response = new RecruitShopResponse { Mutation = new ShopMutation() };
            for (uint index = 0; index < request.DrawCount; index++)
            {
                RecruitCandidate selected;
                if (rule.GuaranteeCycle != 0 && pool.GuaranteeRemaining == 1)
                {
                    // The approved due-orange guarantee takes priority; a pending fixed free grant remains pending.
                    var candidates = rule.Candidates.Where(row => row.Quality >= rule.GuaranteeMinimumQuality).ToArray();
                    selected = candidates[_draw(candidates.Length)];
                }
                else if (free && rule.FirstFreeHeroDefinitionId != 0 && !pool.FirstFreeGrantConsumed)
                {
                    selected = rule.Candidates.Single(row => row.DefinitionId == rule.FirstFreeHeroDefinitionId);
                    pool.FirstFreeGrantConsumed = true;
                }
                else
                {
                    selected = rule.Candidates[_draw(rule.Candidates.Length)];
                }
                response.Mutation.HeroUpserts.Add(InventoryRewards.GrantPartners(account, world, partners, _growth, selected.DefinitionId, 1));
                // The original result consumer displays one animation per row, including repeated definitions.
                response.Mutation.Rewards.Add(new ShopRewardSummary { RewardType = 1, DefinitionId = selected.DefinitionId, Quantity = 1 });
                pool.DrawCount = checked(pool.DrawCount + 1);
                if (rule.GuaranteeCycle != 0)
                    pool.GuaranteeRemaining = selected.Quality >= rule.GuaranteeMinimumQuality ? rule.GuaranteeCycle : checked(pool.GuaranteeRemaining - 1);
            }
            _growth.ApplyFormation(world, partners, HeartMethodService.Context(account, _clock.GetUtcNow()));
            ResourceRecovery.AfterMutation(world);
            Reconcile(response.Mutation, world);
            DailyTaskService.Record(account, request.PoolId == 1 ? DailyTaskService.OrdinaryRecruitCounter : DailyTaskService.PremiumRecruitCounter, request.DrawCount);
            account.World = world.ToByteArray();
            account.PartnerState = partners.ToByteArray();
            data.Operations.Add(key, new OperationRecord
            {
                RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
                ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = _resources.SourceSha256,
                TaskRuleVersion = TaskCatalog.Version, TaskSourceSha256 = TaskCatalog.ManifestSha256,
                RecruitRuleVersion = RecruitCatalog.Version, RecruitSourceSha256 = RecruitCatalog.ManifestSha256
            });
            return response;
        });
    }

    private void Reconcile(ShopMutation mutation, EnterWorldResponse world)
    {
        var heroes = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).ToDictionary(row => row.HeroInstanceId);
        for (var index = 0; index < mutation.HeroUpserts.Count; index++)
        {
            var granted = mutation.HeroUpserts[index];
            if (!heroes.TryGetValue(granted.HeroInstanceId, out var current) || current.HeroDefinitionId != granted.HeroDefinitionId)
                throw new CommandRejectedException(ResultCode.RequestConflict, "操作已完成，招募伙伴已消耗或改变，请重新登录同步；不会再次扣发。");
            mutation.HeroUpserts[index] = current.Clone();
        }
        mutation.Shop = world.Shop.Clone();
        mutation.Currencies.Clear();
        mutation.Currencies.Add(world.Wallet.Baseline.Currencies.Select(row => new ShopCurrencyState { CurrencyId = row.CurrencyId, Balance = row.Balance }));
        var items = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        mutation.Items.Clear();
        mutation.Items.Add(_itemIds.Select(id => new ShopItemState { ItemId = id, Quantity = items.GetValueOrDefault(id) }));
    }
}
