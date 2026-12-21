using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    public PreviewSoulWeaponLifecycleResponse PreviewLifecycle(ulong id, PreviewSoulWeaponLifecycleRequest request)
    {
        ValidatePreview(request); var data = store.Read(); var (account, world, _, _, _) = heroes.ReadRole(data, id);
        RequireOpen(world); ValidateInvestments(account, world); var quote = Quote(account, world, request);
        var expires = checked((ulong)clock.GetUtcNow().AddMinutes(5).ToUnixTimeMilliseconds());
        var preview = new SoulWeaponPreview(Version, SoulWeaponSourceCatalog.SourceSha256, SoulWeaponSourceCatalog.PolicySha256, id, expires,
            (uint)request.Kind, request.SoulWeaponInstanceIds.ToArray(), request.TargetSoulWeaponDefinitionId,
            request.SoulWeaponInstanceIds.Select(x => Fingerprint(account, Owned(world, x))).ToArray());
        var payload = JsonSerializer.SerializeToUtf8Bytes(preview);
        return new() { ExpiresAtMs = expires, PreviewToken = ByteString.CopyFrom(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey, payload)).ToArray()), Refunds = { quote.Refunds }, Costs = { quote.Costs } };
    }
    private static ConfirmSoulWeaponLifecycleResponse ApplyLifecycle(AccountRecord account, EnterWorldResponse world, ConfirmSoulWeaponLifecycleRequest r, DateTimeOffset at, byte[] signingKey)
    {
        var payload = r.PreviewToken.Span[..^32];
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(signingKey, payload), r.PreviewToken.Span[^32..])) throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵预览签名无效。");
        SoulWeaponPreview preview;
        try { preview = JsonSerializer.Deserialize<SoulWeaponPreview>(payload) ?? throw new JsonException("Null preview."); }
        catch (JsonException error) { throw Reject(ResultCode.SoulWeaponTargetInvalid, "魂兵预览无效：" + error.Message); }
        if (preview.Version != Version || preview.SourceSha256 != SoulWeaponSourceCatalog.SourceSha256 || preview.PolicySha256 != SoulWeaponSourceCatalog.PolicySha256 ||
            preview.AccountId != account.AccountId || preview.Kind != (uint)r.Kind || preview.ExpiresAtMs <= checked((ulong)at.ToUnixTimeMilliseconds()))
            throw Reject(ResultCode.SoulWeaponRuleChanged, "魂兵预览账号、操作、规则或有效期已改变。");
        var selectors = new PreviewSoulWeaponLifecycleRequest { Kind = r.Kind, SoulWeaponInstanceIds = { preview.InstanceIds }, TargetSoulWeaponDefinitionId = preview.TargetDefinitionId };
        ValidatePreview(selectors);
        if (!preview.InstanceIds.Select(x => Fingerprint(account, Owned(world, x))).SequenceEqual(preview.Fingerprints)) throw Reject(ResultCode.SoulWeaponStateChanged, "魂兵或实际投入已在预览后改变。");
        var quote = Quote(account, world, selectors);
        foreach (var cost in quote.Costs) Pay(world, cost.RewardType, cost.DefinitionId, cost.Quantity);
        var response = new ConfirmSoulWeaponLifecycleResponse { Mutation = new(), Costs = { quote.Costs }, Refunds = { quote.Refunds } };
        if (r.Kind == SoulWeaponLifecycleKind.Mirror)
        { var item = Owned(world, preview.InstanceIds[0]); item.SoulWeaponDefinitionId = preview.TargetDefinitionId; StopSessions(account, item.SoulWeaponInstanceId); }
        else
        {
            foreach (var id in preview.InstanceIds)
            {
                var item = Owned(world, id); StopSessions(account, id);
                if (r.Kind == SoulWeaponLifecycleKind.Rebirth)
                {
                    item.StrengthenLevel = 1; item.StrengthenExperience = 0; item.AdvanceLevel = 0; item.StarLevel = 0;
                    item.Washes.Clear(); item.PendingWashes.Clear(); Investment(account, id).Costs.Clear();
                }
                else { Domain(world).BaselineChunk.SoulWeapons.Remove(item); account.SoulWeaponState!.Investments.Remove(id); response.Mutation.RemovedSoulWeaponInstanceIds.Add(id); }
            }
            foreach (var refund in quote.Refunds)
                if (refund.RewardType == 34)
                    for (ulong i = 0; i < refund.Quantity; i++) Create(account, world, refund.DefinitionId, "RefundedMaterial");
                else Add(world, refund.RewardType, refund.DefinitionId, refund.Quantity);
        }
        return response;
    }
    private static (SoulWeaponRewardSummary[] Refunds, SoulWeaponRewardSummary[] Costs) Quote(AccountRecord account, EnterWorldResponse world, PreviewSoulWeaponLifecycleRequest r)
    {
        var selected = r.SoulWeaponInstanceIds.Select(x => Owned(world, x)).ToArray();
        if (selected.Any(x => x.OwnerHeroInstanceId != 0)) throw Reject(ResultCode.SoulWeaponWorn, "请先卸下所选魂兵。");
        var refunds = new Google.Protobuf.Collections.RepeatedField<SoulWeaponRewardSummary>();
        var costs = new Google.Protobuf.Collections.RepeatedField<SoulWeaponRewardSummary>();
        if (r.Kind == SoulWeaponLifecycleKind.Mirror)
        {
            if (selected[0].SoulWeaponDefinitionId == r.TargetSoulWeaponDefinitionId) throw Reject(ResultCode.SoulWeaponTargetInvalid, "镜像目标必须是另一种魂兵。");
            foreach (var cost in Policy.GetProperty("mirror_costs").EnumerateArray()) AddReward(costs, N(cost, "reward_type"), 0, N(cost, "quantity"));
        }
        else
        {
            if (r.Kind == SoulWeaponLifecycleKind.Rebirth && selected[0].StrengthenLevel <= 1 && selected[0].AdvanceLevel == 0 && selected[0].StarLevel == 0)
                throw Reject(ResultCode.SoulWeaponTargetInvalid, "重生须已有强化、进阶或升星成长。");
            if (r.Kind == SoulWeaponLifecycleKind.Rebirth)
                foreach (var cost in Policy.GetProperty("rebirth_costs").EnumerateArray()) AddReward(costs, N(cost, "reward_type"), 0, N(cost, "quantity"));
            foreach (var item in selected)
            {
                foreach (var group in Investment(account, item.SoulWeaponInstanceId).Costs.GroupBy(x => (x.Kind, x.RewardType, x.DefinitionId)))
                {
                    if (group.Key.Kind is "Lock" or "CastDiamond") continue;
                    var quantity = group.Aggregate(0uL, (n, x) => checked(n + x.Quantity));
                    if (group.Key.Kind is "Wash" or "Cast") quantity /= 2;
                    AddReward(refunds, group.Key.RewardType, group.Key.DefinitionId, quantity);
                }
                if (r.Kind == SoulWeaponLifecycleKind.Recycle)
                    foreach (var refund in Policy.GetProperty("recycle_rewards").EnumerateArray()) AddReward(refunds, N(refund, "reward_type"), N(refund, "definition_id"), N(refund, "quantity"));
            }
            var bodies = refunds.Where(x => x.RewardType == 34).Aggregate(0uL, (n, x) => checked(n + x.Quantity));
            var after = checked((ulong)Items(world).Length - (r.Kind == SoulWeaponLifecycleKind.Recycle ? (ulong)selected.Length : 0) + bodies);
            if (after > Domain(world).BagCapacity) throw Reject(ResultCode.SoulWeaponTargetInvalid, "返还真实成品后魂兵背包容量不足。");
        }
        return (refunds.ToArray(), costs.ToArray());
    }
    private static void ValidatePreview(PreviewSoulWeaponLifecycleRequest r)
    {
        if (r.Kind is not (SoulWeaponLifecycleKind.Recycle or SoulWeaponLifecycleKind.Rebirth or SoulWeaponLifecycleKind.Mirror) ||
            r.SoulWeaponInstanceIds.Count is < 1 or > 5 || r.SoulWeaponInstanceIds.Any(x => x == 0) || r.SoulWeaponInstanceIds.Distinct().Count() != r.SoulWeaponInstanceIds.Count ||
            r.Kind != SoulWeaponLifecycleKind.Recycle && r.SoulWeaponInstanceIds.Count != 1 ||
            r.Kind == SoulWeaponLifecycleKind.Mirror && !Catalog.ContainsDefinition(r.TargetSoulWeaponDefinitionId) || r.Kind != SoulWeaponLifecycleKind.Mirror && r.TargetSoulWeaponDefinitionId != 0)
            throw Reject(ResultCode.BadPayload, "魂兵预览需要原协议明确操作、唯一目标集合及有效镜像种类。");
    }
    public ListSoulWeaponRankingsResponse Rankings(ulong id, ListSoulWeaponRankingsRequest request)
    {
        if (!request.Equals(new ListSoulWeaponRankingsRequest())) throw Reject(ResultCode.BadPayload, "魂兵排行不接受额外字段。");
        var data = store.Read(); var (_, current, _, _, _) = heroes.ReadRole(data, id); RequireOpen(current);
        var candidates = data.Accounts.Where(x => x.World is not null).SelectMany(account =>
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World); ValidateInvestments(account, world);
            return Items(world).Select(item => (Account: account, World: world, Item: item, Power: RankingPower(item)))
                .OrderByDescending(x => x.Power).ThenByDescending(x => x.Item.AdvanceLevel).ThenByDescending(x => x.Item.StarLevel).ThenByDescending(x => x.Item.StrengthenLevel).ThenBy(x => x.Item.SoulWeaponInstanceId).Take(1);
        }).OrderByDescending(x => x.Power).ThenByDescending(x => x.Item.AdvanceLevel).ThenByDescending(x => x.Item.StarLevel)
            .ThenByDescending(x => x.Item.StrengthenLevel).ThenBy(x => x.Account.AccountId).ThenBy(x => x.Item.SoulWeaponInstanceId).Take(50).ToArray();
        return new() { Rankings = { candidates.Select((x, index) => new SoulWeaponRankingEntry
        {
            Rank = checked((uint)index + 1), PlayerId = x.Account.AccountId, PlayerName = x.World.Profile.Baseline.Role.Name, ServerName = "本地区",
            SoulWeaponInstanceId = x.Item.SoulWeaponInstanceId, SoulWeaponDefinitionId = x.Item.SoulWeaponDefinitionId,
            AdvanceLevel = x.Item.AdvanceLevel, TitleId = Slots(x.Item), CombatPower = x.Power
        }) } };
    }
    private static ulong RankingPower(SoulWeaponInstance item)
    {
        var copy = item.Clone(); Catalog.Apply(copy); var a = copy.Attributes;
        ulong Flat(ulong value, uint basis) => checked((ulong)decimal.Floor(value * (1 + basis / 10000m)));
        return HeroCombatPower.Calculate(new HeroSummary
        {
            Attack = Flat(a.Attack, a.AttackBasisPoints), Health = Flat(a.Health, a.HealthBasisPoints), PhysicalDefense = Flat(a.PhysicalDefense, a.PhysicalDefenseBasisPoints), MagicDefense = Flat(a.MagicDefense, a.MagicDefenseBasisPoints),
            HitPartsPerMillion = checked(a.HitBasisPoints * 100), DodgePartsPerMillion = checked(a.DodgeBasisPoints * 100), CriticalChancePartsPerMillion = checked(a.CriticalBasisPoints * 100), AntiCriticalChancePartsPerMillion = checked(a.AntiCriticalBasisPoints * 100),
            DamageAddPartsPerMillion = checked(a.DamageAddBasisPoints * 100), DamageReducePartsPerMillion = checked(a.DamageReduceBasisPoints * 100),
            GoodDamageAddPartsPerMillion = checked(a.DamageAddGoodBasisPoints * 100), GoodDamageReducePartsPerMillion = checked(a.DamageReduceGoodBasisPoints * 100),
            EvilDamageAddPartsPerMillion = checked(a.DamageAddEvilBasisPoints * 100), EvilDamageReducePartsPerMillion = checked(a.DamageReduceEvilBasisPoints * 100),
            NeutralDamageAddPartsPerMillion = checked(a.DamageAddNeutralBasisPoints * 100), NeutralDamageReducePartsPerMillion = checked(a.DamageReduceNeutralBasisPoints * 100),
            BeastDamageAddPartsPerMillion = checked(a.DamageAddBeastBasisPoints * 100), BeastDamageReducePartsPerMillion = checked(a.DamageReduceBeastBasisPoints * 100)
        });
    }
}
