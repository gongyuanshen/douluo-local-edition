using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record LevelGiftExchangeGrantInput(byte[] World, byte[] Partners, ulong? NextHero, ulong? NextSoulBone,
    Dictionary<ulong, SoulBoneInvestment>? SoulBones, HeartMethodProgress? Heart, SoulCoreProgress? Core, TitleState? Titles);

public sealed record LevelGiftExchangePurchase(string SourceSha256, uint TierId, uint Choice, uint Level, long OpenedAtMs, long EndsAtMs,
    ulong Price, uint PurchasedBefore, ulong FreeMask, LevelGiftExchangeGrantInput BeforeGrant, string AfterWorldSha256,
    string AfterPartnersSha256, ulong? AfterNextHero, ulong? AfterNextSoulBone, string AfterSoulBoneSha256);

public sealed partial class LevelGiftService
{
    internal const string ExchangeReceiptFormat = "level-gift-exchange-72h-v1";
    private readonly Lazy<AcquisitionRewards> _exchangeRewards;

    private LevelGiftTier[] ProjectExchange(SaveData data, AccountRecord account, EnterWorldResponse world, DateTimeOffset now,
        IEnumerable<LevelGiftTier> tiers)
    {
        if (data.LevelGiftExchange is not { } state) return tiers.ToArray();
        var level = world.Profile.Baseline.Role.Level;
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.ActivatedAtMs) throw new InvalidDataException("Level-gift exchange read clock predates explicit activation.");
        var bought = Purchases(data, account.AccountId);
        var diamonds = world.Wallet.Baseline.Currencies.Single(balance => balance.CurrencyId == 3).Balance;
        return tiers.Select(row =>
        {
            var tier = LevelGiftExchangeCatalog.Shared.Tier(row.TierId);
            if (tier.Level != row.Level) throw new InvalidDataException("Free and paid level-gift sources disagree on tier identity.");
            var opening = LevelGiftExchangeMigration.Window(state, account.AccountId, tier.TierId);
            var starts = opening?.AtMs ?? 0;
            var ends = starts == 0 ? 0 : checked(starts + LevelGiftExchangeCatalog.WindowMs);
            var open = starts > 0 && at >= starts && at < ends && level >= tier.Level;
            var offers = tier.Offers.Select(offer =>
            {
                var count = bought.Contains((tier.TierId, offer.Index)) ? 1u : 0u;
                return offer.Project(open && count == 0 && diamonds >= offer.Price, count);
            }).ToArray();
            return LevelGiftExchangeProtocol.Bind(row, new((ulong)starts, (ulong)ends, offers));
        }).ToArray();
    }

    private ExecuteActivityActionResponse ExecuteExchange(ulong owner, ExecuteActivityActionRequest request) => _store.Commit(data =>
    {
        if (data.LevelGiftExchange is not { } state)
            throw Reject(ResultCode.UnsupportedCommand, "等级礼包钻石兑换尚未显式启用。");
        if (request.OpId.Length != 16 || request.ActionId is < 1 or > 9 || request.Choice is < 1 or > 3 ||
            !request.Equals(LevelGiftExchangeProtocol.Request(request.OpId, request.ActionId, request.Choice)))
            throw Reject(ResultCode.BadPayload, "等级礼包兑换需要一个原档位及源兑换行。");
        var key = $"{owner}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        var account = RequireAccount(data, owner);
        var world = WorldService.ReadSavedWorld(account);
        var now = _clock.GetUtcNow();
        ResourceRecovery.Settle(world, now);
        if (data.Operations.TryGetValue(key, out var prior))
        {
            if (prior.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "等级礼包操作编号已用于其他活动或兑换参数。");
            if (prior.ReceiptFormat != ExchangeReceiptFormat) throw new InvalidDataException("Level-gift exchange replay has no signed purchase receipt.");
            var replay = ExecuteActivityActionResponse.Parser.ParseFrom(prior.Response);
            _exchangeRewards.Value.Reconcile(replay.Grant, world);
            SetExchangeView(replay, account, world);
            replay.Replayed = true;
            account.World = world.ToByteArray();
            return replay;
        }

        var tier = LevelGiftExchangeCatalog.Shared.Tier(request.ActionId);
        var offer = tier.Offers[(int)request.Choice - 1];
        var level = world.Profile.Baseline.Role.Level;
        var at = now.ToUnixTimeMilliseconds();
        var opened = LevelGiftExchangeMigration.Window(state, owner, tier.TierId);
        if (at < state.ActivatedAtMs || opened is not null && at < opened.AtMs)
            throw new InvalidDataException("Level-gift exchange commit clock predates its signed activation or opening.");
        if (level < tier.Level || opened is null || at >= checked(opened.AtMs + LevelGiftExchangeCatalog.WindowMs))
            throw Reject(ResultCode.ActivityUnavailable, "尚未达到该等级或该礼包兑换时间已结束。");
        if (Purchases(data, owner).Contains((tier.TierId, offer.Index)))
            throw Reject(ResultCode.ShopPurchaseLimit, "该等级礼包兑换已购买一次。");

        account.World = world.ToByteArray();
        var input = new LevelGiftExchangeGrantInput(account.World, account.PartnerState!.ToArray(), account.NextHeroInstanceId,
            account.NextSoulBoneInstanceId, account.SoulBoneInvestments is null ? null : new(account.SoulBoneInvestments),
            account.HeartMethods, account.SoulCore, account.Titles);
        var response = new ExecuteActivityActionResponse
        {
            OpId = request.OpId, ActivityId = ActivityId, WindowId = WindowId, ActionKind = ActivityActionKind.PurchaseOffer,
            ActionId = tier.TierId, ActionCount = 1, RuleId = LevelGiftExchangeProtocol.RuleId,
            Grant = GrantExchange(account, world, now, offer)
        };
        SetExchangeView(response, account, world);
        account.World = world.ToByteArray();
        var fact = new LevelGiftExchangePurchase(LevelGiftExchangeCatalog.SourceSha256, tier.TierId, offer.Index, level, opened.AtMs,
            checked(opened.AtMs + LevelGiftExchangeCatalog.WindowMs), offer.Price, 0, account.LevelGiftClaimedMask ?? 0, input,
            FormationReceiptPolicy.Hash(account.World), FormationReceiptPolicy.Hash(account.PartnerState!), account.NextHeroInstanceId,
            account.NextSoulBoneInstanceId, SoulBoneHash(account));
        var record = new OperationRecord
        {
            RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = at, ReceiptFormat = ExchangeReceiptFormat,
            ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
            LevelGiftExchangePurchase = fact
        };
        data.Operations.Add(key, record);
        FormationReceiptPolicy.AddCurrent(data, key, record);
        return response;
    });

    internal static bool IsExchangeReceipt(OperationRecord operation) => operation.ReceiptFormat == ExchangeReceiptFormat || operation.LevelGiftExchangePurchase is not null;

    internal static void ValidateExchangeOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsExchangeReceipt(operation)) return;
        if (operation.ReceiptFormat != ExchangeReceiptFormat || command != (ushort)CommandId.ExecuteActivityAction ||
            operation.LevelGiftExchangePurchase is not { TierId: >= 1 and <= 9, Choice: >= 1 and <= 3, Level: >= 1 and <= 180,
                Price: > 0, PurchasedBefore: 0, FreeMask: <= 511, BeforeGrant.World.Length: > 0, BeforeGrant.Partners.Length: > 0 } fact ||
            fact.SourceSha256 != LevelGiftExchangeCatalog.SourceSha256 || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 || operation.LevelGiftRuleVersion is not null || operation.LevelGiftSourceSha256 is not null)
            throw new InvalidDataException("Level-gift exchange receipt does not have its separate audited source and purchase facts.");
        var response = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
        var request = LevelGiftExchangeProtocol.Request(response.OpId, fact.TierId, fact.Choice);
        if (response.OpId.Length != 16 || !key.EndsWith("/" + Convert.ToHexString(response.OpId.Span), StringComparison.Ordinal) ||
            response.ActivityId != ActivityId || response.WindowId != WindowId || response.ActionKind != ActivityActionKind.PurchaseOffer ||
            response.ActionId != fact.TierId || response.TargetType != 0 || response.ActionCount != 1 || response.RuleId != LevelGiftExchangeProtocol.RuleId ||
            response.LevelGiftPlayerLevel != fact.Level || response.LevelGiftClaimedMask != fact.FreeMask || response.Replayed || response.Grant is null ||
            operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()))
            throw new InvalidDataException("Level-gift exchange receipt does not match its original exact purchase request and result.");
    }

    public void ValidateExchangeSourceReceipts(SaveData data)
    {
        if (data.LevelGiftExchange is null) return;
        _ = _exchangeRewards.Value;
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.LevelGiftExchangePurchase is not { } fact) continue;
            var tier = LevelGiftExchangeCatalog.Shared.Tier(fact.TierId);
            var offer = tier.Offers[(int)fact.Choice - 1];
            var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeGrant.World);
            var player = world.Profile.Baseline.Role;
            if (!key.StartsWith(player.PlayerId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/179/", StringComparison.Ordinal) ||
                player.Level != fact.Level || player.Level < tier.Level || offer.Price != fact.Price ||
                world.Ready.ServerTimeMs > (ulong)operation.CommittedAtMs)
                throw new InvalidDataException($"Level-gift exchange {key} differs from its actual role, eligibility or source price.");
            var current = RequireAccount(data, player.PlayerId);
            var account = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(current))!;
            account.World = fact.BeforeGrant.World.ToArray();
            account.PartnerState = fact.BeforeGrant.Partners.ToArray();
            account.NextHeroInstanceId = fact.BeforeGrant.NextHero;
            account.NextSoulBoneInstanceId = fact.BeforeGrant.NextSoulBone;
            account.SoulBoneInvestments = fact.BeforeGrant.SoulBones is null ? null : new(fact.BeforeGrant.SoulBones);
            account.HeartMethods = fact.BeforeGrant.Heart;
            account.SoulCore = fact.BeforeGrant.Core;
            account.Titles = fact.BeforeGrant.Titles;
            account.LevelGiftClaimedMask = fact.FreeMask;
            var result = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            var grant = GrantExchange(account, world, DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs), offer);
            RefreshHome(world, fact.FreeMask);
            if (!grant.Equals(result.Grant) || FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256 ||
                FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256 ||
                account.NextHeroInstanceId != fact.AfterNextHero || account.NextSoulBoneInstanceId != fact.AfterNextSoulBone ||
                SoulBoneHash(account) != fact.AfterSoulBoneSha256)
                throw new InvalidDataException($"Level-gift exchange {key} cannot be reproduced from its exact cost, source grants and frozen assets.");
        }
    }

    private ResourceGrantCommit GrantExchange(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, LevelGiftExchangeOffer offer)
    {
        var diamonds = world.Wallet.Baseline.Currencies.Single(balance => balance.CurrencyId == 3);
        if (diamonds.Balance < offer.Price) throw Reject(ResultCode.ShopCurrencyNotEnough, "钻石不足以兑换该等级礼包。");
        diamonds.Balance -= offer.Price;
        return _exchangeRewards.Value.Grant(account, world, now, offer.Summaries());
    }

    private void SetExchangeView(ExecuteActivityActionResponse response, AccountRecord account, EnterWorldResponse world)
    {
        response.LevelGiftClaimedMask = account.LevelGiftClaimedMask ?? 0;
        response.LevelGiftPlayerLevel = world.Profile.Baseline.Role.Level;
        RefreshHome(world, response.LevelGiftClaimedMask);
    }

    private static HashSet<(uint Tier, uint Choice)> Purchases(SaveData data, ulong owner) => data.FormationReceiptAudit!.CurrentReceipts
        .Where(receipt => receipt.AccountId == owner && receipt.Command == (ushort)CommandId.ExecuteActivityAction)
        .Select(receipt => data.Operations[receipt.OperationKey].LevelGiftExchangePurchase).OfType<LevelGiftExchangePurchase>()
        .Select(fact => (fact.TierId, fact.Choice)).ToHashSet();

    private static string SoulBoneHash(AccountRecord account) => FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(account.SoulBoneInvestments));

    private static AcquisitionRewards CreateExchangeRewards(string catalogRoot)
    {
        var rewards = new AcquisitionRewards(catalogRoot);
        rewards.Validate(LevelGiftExchangeCatalog.Shared.Tiers.SelectMany(tier => tier.Offers).SelectMany(offer => offer.Summaries()));
        return rewards;
    }
}
