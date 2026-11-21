using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService
{
    private static ToggleSoulWeaponWashLockResponse ApplyLock(AccountRecord account, EnterWorldResponse world, ToggleSoulWeaponWashLockRequest r)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        var slot = item.Washes.SingleOrDefault(x => x.Position == r.Position) ?? throw Reject(ResultCode.SoulWeaponWashUnavailable, "指定位置没有可锁定的当前属性。");
        slot.Locked = !slot.Locked; item.PendingWashes.Clear(); StopSessions(account, item.SoulWeaponInstanceId);
        return new() { Mutation = new() };
    }
    private static ProposeSoulWeaponWashResponse ApplyWash(AccountRecord account, EnterWorldResponse world, ProposeSoulWeaponWashRequest r, Func<int, int> draw)
    {
        var item = Owned(world, r.SoulWeaponInstanceId); var totalSlots = Slots(item);
        if (totalSlots == 0) throw Reject(ResultCode.SoulWeaponWashUnavailable, "魂兵尚未开启洗练槽。");
        var locked = item.Washes.Where(x => x.Locked).Select(x => x.Position).ToHashSet();
        var positions = Enumerable.Range(1, checked((int)totalSlots)).Select(x => (uint)x).Where(x => !locked.Contains(x)).ToArray();
        if (positions.Length == 0) throw Reject(ResultCode.SoulWeaponAllLocked, "全部属性已锁定。");
        SoulWeaponWashSession? session = null;
        if (r.Mode == SoulWeaponWashMode.Auto)
        {
            var key = Convert.ToHexString(r.AutoSessionId.Span);
            if (account.SoulWeaponState!.WashSessions.TryGetValue(key, out session))
            {
                if (session.InstanceId != item.SoulWeaponInstanceId) throw Reject(ResultCode.RequestConflict, "自动洗练会话属于另一魂兵。");
                if (r.DesiredTotal < session.Processed) throw Reject(ResultCode.RequestConflict, "自动洗练累计目标不能倒退。");
                if (session.Stopped) return new() { Mutation = new(), AutoSessionId = r.AutoSessionId, ProcessedTotal = session.Processed, Stopped = true };
                if (session.Fingerprint != Fingerprint(account, item)) throw Reject(ResultCode.SoulWeaponStateChanged, "自动洗练状态已改变。");
            }
            else
            {
                StopSessions(account, item.SoulWeaponInstanceId);
                session = new() { InstanceId = item.SoulWeaponInstanceId, Fingerprint = Fingerprint(account, item) };
                account.SoulWeaponState.WashSessions.Add(key, session);
            }
        }
        else StopSessions(account, item.SoulWeaponInstanceId);
        var processed = session?.Processed ?? 0u; var stone = N(Policy, "wash_item_id");
        var stoneCost = checked((ulong)positions.Length * N(Policy, "wash_item_cost_per_unlocked_slot"));
        var lockCost = checked((ulong)locked.Count * N(Policy.GetProperty("wash_lock_cost"), "quantity_per_locked_slot"));
        while (processed < r.DesiredTotal)
        {
            if (!CanPay(world, 4, stone, stoneCost) || lockCost != 0 && !CanPay(world, 95, 0, lockCost))
            {
                if (session is null) throw Reject(!CanPay(world, 4, stone, stoneCost) ? ResultCode.SoulWeaponMaterialNotEnough : ResultCode.SoulWeaponCurrencyNotEnough, "洗练材料或锁槽钻石不足。");
                session.Stopped = true; break;
            }
            PayCultivation(account, world, item, "Wash", 4, stone, stoneCost);
            if (lockCost != 0) PayCultivation(account, world, item, "Lock", 95, 0, lockCost);
            item.PendingWashes.Clear();
            item.PendingWashes.Add(positions.Select(position => RollWash(position, null, draw)));
            processed++;
            if (session is not null)
            {
                session.Processed = processed;
                if (item.PendingWashes.Any(x => x.Color >= N(Policy, "wash_one_click_stop_color"))) { session.Stopped = true; break; }
            }
        }
        return new() { Mutation = new(), AutoSessionId = r.AutoSessionId, ProcessedTotal = processed, Stopped = session?.Stopped ?? false };
    }
    private static SoulWeaponWashAttribute RollWash(uint position, uint? fixedColor, Func<int, int> draw)
    {
        var rule = Weighted(Catalog.WashPool, x => checked((int)N(x, "weight")), draw);
        var weights = rule.GetProperty("selfweight").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var color = fixedColor ?? checked((uint)Weighted(Enumerable.Range(1, weights.Length).ToArray(), x => weights[x - 1], draw));
        var range = rule.GetProperty("value_range")[checked((int)color - 1)]; var minimum = N(range, "min"); var maximum = N(range, "max");
        return new() { Position = position, AttributeType = N(rule, "defineid"), Color = color, Value = checked(minimum + (uint)draw(checked((int)(maximum - minimum + 1)))) };
    }
    private static AcceptSoulWeaponWashResponse ApplyReplace(AccountRecord account, EnterWorldResponse world, AcceptSoulWeaponWashRequest r)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        if (item.PendingWashes.Count == 0) throw Reject(ResultCode.SoulWeaponWashUnavailable, "没有可替换的最新洗练候选。");
        foreach (var pending in item.PendingWashes)
        {
            var current = item.Washes.SingleOrDefault(x => x.Position == pending.Position);
            if (current is not null) item.Washes.Remove(current);
            item.Washes.Add(pending.Clone());
        }
        var ordered = item.Washes.OrderBy(x => x.Position).ToArray(); item.Washes.Clear(); item.Washes.Add(ordered);
        item.PendingWashes.Clear(); StopSessions(account, item.SoulWeaponInstanceId); return new() { Mutation = new() };
    }
    private static CastSoulWeaponResponse ApplyCast(AccountRecord account, EnterWorldResponse world, CastSoulWeaponRequest r, Func<int, int> draw)
    {
        var item = Owned(world, r.SoulWeaponInstanceId);
        var slot = item.Washes.SingleOrDefault(x => x.Position == r.Position) ?? throw Reject(ResultCode.SoulWeaponWashUnavailable, "铸魂目标槽尚无当前属性。");
        var material = Policy.GetProperty("cast_soul_materials").EnumerateArray().Single(x => N(x, "goods_definition_id") == r.MaterialDefinitionId);
        PayCultivation(account, world, item, "Cast", 4, r.MaterialDefinitionId, N(material, "quantity"));
        var result = RollWash(r.Position, N(material, "result_color"), draw); result.Locked = slot.Locked;
        item.Washes.Remove(slot); item.Washes.Add(result);
        var ordered = item.Washes.OrderBy(x => x.Position).ToArray(); item.Washes.Clear(); item.Washes.Add(ordered);
        item.PendingWashes.Clear(); StopSessions(account, item.SoulWeaponInstanceId); return new() { Mutation = new() };
    }
    private static void CompleteWash(ushort command, IMessage request, AccountRecord account, EnterWorldResponse world)
    {
        if (command != 103 || request is not ProposeSoulWeaponWashRequest { Mode: SoulWeaponWashMode.Auto } wash) return;
        account.SoulWeaponState!.WashSessions[Convert.ToHexString(wash.AutoSessionId.Span)].Fingerprint = Fingerprint(account, Owned(world, wash.SoulWeaponInstanceId));
    }
}
