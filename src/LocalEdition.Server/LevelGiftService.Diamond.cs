using System.Text.Json;
using DLHH.Protocol.Activity.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record LevelGiftDiamondPurchase(string SourceSha256, uint TierId, uint Level, ulong Price, ulong DiamondsBefore, ulong FreeMask,
    LevelGiftExchangeGrantInput BeforeGrant, string AfterWorldSha256, string AfterPartnersSha256, ulong? AfterNextHero, ulong? AfterNextSoulBone, string AfterSoulBoneSha256);

public sealed partial class LevelGiftService
{
    internal const string DiamondReceiptFormat = LevelGiftDiamondProtocol.Version;
    private ExecuteActivityActionResponse ExecuteDiamond(ulong owner, ExecuteActivityActionRequest request)
    {
        if (request.OpId.Length != 16 || request.ActionId is < 1 or > 9 || !request.Equals(LevelGiftDiamondProtocol.Request(request.OpId, request.ActionId)))
            throw Reject(ResultCode.BadPayload, "等级特惠需要独立规则、原档位及完整规范参数。");
        var key = $"{owner}/{(uint)CommandId.ExecuteActivityAction}/{Convert.ToHexString(request.OpId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray()); _store.BindTemporaryVipClock(_clock);
        return _store.Commit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var prior))
                throw Reject(ResultCode.ActivityUnavailable, "本地钻石等级特惠已下线。");
            if (data.LevelGiftDiamondActivation is not { } activation) throw Reject(ResultCode.ActivityUnavailable, "等级特惠尚未显式启用。");
            var account = RequireAccount(data, owner); var world = WorldService.ReadSavedWorld(account);
            var now = data.TemporaryVipActivation is null ? _clock.GetUtcNow() : _store.TemporaryVipMutationTime(); var at = now.ToUnixTimeMilliseconds();
            if (at < activation.AtMs || account.ObservedWorldInteractionAtMs > (ulong)at || data.Operations.Any(p => p.Key.StartsWith(owner + "/179/", StringComparison.Ordinal) && IsDiamondReceipt(p.Value) && p.Value.CommittedAtMs > at))
                throw new InvalidDataException("Level gift diamond purchase clock predates activation or a saved observation.");
            ResourceRecovery.Settle(world, now);
            if (prior.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "等级礼包操作编号已用于其他参数。");
            if (prior.ReceiptFormat != DiamondReceiptFormat) throw new InvalidDataException("Level gift diamond replay lacks its independent receipt.");
            var replay = ExecuteActivityActionResponse.Parser.ParseFrom(prior.Response); _exchangeRewards.Value.Reconcile(replay.Grant, world);
            SetExchangeView(replay, account, world); replay.Replayed = true; account.World = world.ToByteArray(); return replay;
        });
    }
    private ResourceGrantCommit GrantDiamond(AccountRecord account, EnterWorldResponse world, DateTimeOffset now, LevelGiftDiamondTier tier)
    {
        var diamonds = world.Wallet.Baseline.Currencies.Single(r => r.CurrencyId == 3);
        if (diamonds.Balance < LevelGiftDiamondCatalog.Price) throw Reject(ResultCode.ShopCurrencyNotEnough, "钻石不足300，无法购买等级特惠。");
        _exchangeRewards.Value.Validate(tier.Summaries()); diamonds.Balance -= LevelGiftDiamondCatalog.Price;
        return _exchangeRewards.Value.Grant(account, world, now, tier.Summaries());
    }
    internal static bool IsDiamondReceipt(OperationRecord operation) => operation.ReceiptFormat == DiamondReceiptFormat || operation.LevelGiftDiamondPurchase is not null;
    internal static void ValidateDiamondOperation(OperationRecord operation, string key, ushort command)
    {
        if (!IsDiamondReceipt(operation)) return;
        if (operation.ReceiptFormat != DiamondReceiptFormat || command != 179 || operation.LevelGiftDiamondPurchase is not { TierId: >= 1 and <= 9, Level: >= 1 and <= 180,
                Price: 300, DiamondsBefore: >= 300, FreeMask: <= 511, BeforeGrant.World.Length: > 0, BeforeGrant.Partners.Length: > 0 } fact ||
            fact.SourceSha256 != LevelGiftDiamondCatalog.SourceSha256 || operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            operation.LevelGiftExchangePurchase is not null || operation.LevelGiftRuleVersion is not null || operation.LevelGiftSourceSha256 is not null)
            throw new InvalidDataException("Level gift diamond receipt lacks its exact independent source, gross price or frozen grant input.");
        var result = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response); var tier = LevelGiftDiamondCatalog.Shared.Tier(fact.TierId);
        var request = LevelGiftDiamondProtocol.Request(result.OpId, fact.TierId);
        if (result.OpId.Length != 16 || !key.EndsWith("/" + Convert.ToHexString(result.OpId.Span), StringComparison.Ordinal) || result.ActivityId != ActivityId || result.WindowId != 1 ||
            result.ActionKind != ActivityActionKind.PurchaseOffer || result.ActionId != fact.TierId || result.ActionCount != 1 || result.TargetType != 0 || result.RuleId != LevelGiftDiamondProtocol.RuleId ||
            result.LevelGiftPlayerLevel != fact.Level || result.LevelGiftClaimedMask != fact.FreeMask || result.Replayed || result.Grant is null ||
            !result.Grant.Rewards.SequenceEqual(tier.Summaries()) || operation.RequestSha256 != FormationReceiptPolicy.Hash(request.ToByteArray()) || fact.Level < tier.Level ||
            result.Grant.CurrencyBalances.Single(r => r.CurrencyId == 3).Balance != checked(fact.DiamondsBefore - 300 + 188))
            throw new InvalidDataException("Level gift diamond receipt differs from its canonical request, full source awards or gross diamond debit.");
    }
    public void ValidateDiamondSourceReceipts(SaveData data)
    {
        if (data.LevelGiftDiamondActivation is null) return;
        _exchangeRewards.Value.Validate(LevelGiftDiamondCatalog.Shared.Tiers.SelectMany(t => t.Summaries()));
        foreach (var (key, operation) in data.Operations)
        {
            if (operation.LevelGiftDiamondPurchase is not { } fact) continue;
            var tier = LevelGiftDiamondCatalog.Shared.Tier(fact.TierId); var world = EnterWorldResponse.Parser.ParseFrom(fact.BeforeGrant.World); var role = world.Profile.Baseline.Role;
            if (!key.StartsWith(role.PlayerId + "/179/", StringComparison.Ordinal) || role.Level != fact.Level || world.Ready.ServerTimeMs > (ulong)operation.CommittedAtMs ||
                world.Wallet.Baseline.Currencies.Single(r => r.CurrencyId == 3).Balance != fact.DiamondsBefore)
                throw new InvalidDataException("Level gift diamond source differs from its actual role, frozen balance or clock.");
            var account = JsonSerializer.Deserialize<AccountRecord>(JsonSerializer.SerializeToUtf8Bytes(RequireAccount(data, role.PlayerId)))!;
            account.World = fact.BeforeGrant.World.ToArray(); account.PartnerState = fact.BeforeGrant.Partners.ToArray(); account.NextHeroInstanceId = fact.BeforeGrant.NextHero;
            account.NextSoulBoneInstanceId = fact.BeforeGrant.NextSoulBone; account.SoulBoneInvestments = fact.BeforeGrant.SoulBones is null ? null : new(fact.BeforeGrant.SoulBones);
            account.HeartMethods = fact.BeforeGrant.Heart; account.SoulCore = fact.BeforeGrant.Core; account.Titles = fact.BeforeGrant.Titles; account.LevelGiftClaimedMask = fact.FreeMask;
            var grant = GrantDiamond(account, world, DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs), tier); RefreshHome(world, fact.FreeMask);
            var result = ExecuteActivityActionResponse.Parser.ParseFrom(operation.Response);
            if (!grant.Equals(result.Grant) || FormationReceiptPolicy.Hash(world.ToByteArray()) != fact.AfterWorldSha256 || FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256 ||
                account.NextHeroInstanceId != fact.AfterNextHero || account.NextSoulBoneInstanceId != fact.AfterNextSoulBone || SoulBoneHash(account) != fact.AfterSoulBoneSha256)
                throw new InvalidDataException("Level gift diamond receipt cannot be reproduced from exact gross debit, complete awards and frozen assets.");
        }
    }
}
