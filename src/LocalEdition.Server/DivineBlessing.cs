using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

// Huanghun 5.0 GameCatalog.GodspeedGroups and Banxia 104 godspeed.lua agree on the
// conditions, 318 debit rows and all 520 attributes. GodDesc is not a stat source.
internal static partial class DivineBlessing
{
    internal const string Feature = "divine-blessing-v1";
    internal const string LegacySource = "9566AD616CF1B92C070EE81B61FE3B53D5B5B2D8F858696191EBEA8DE34551B3";
    internal const string Source = "1F0A0B7F8C28A6141B4735E5024B66030395D7D9F7F960F071C01CFBDF105021";
    internal const uint BreakSealItemId = 40738;
    internal const ulong RebirthDiamondCost = 200;
    internal const uint RebirthAction = 23;
    internal static readonly int[] LegacyLimits = [18, 10, 17, 23, 28, 20];
    internal const int MaxGroupLevel = 40;
    internal sealed record Cost(uint ItemId, ulong Quantity);
    internal sealed record Tier(uint Id, uint[] Condition, string Text, Cost[] Costs, Dictionary<string, decimal> Attributes);
    internal sealed record Group(uint Id, string Name, Tier[] Levels);
    internal sealed record Catalog(uint OpenLevel, int MainCount, Group[] Groups);
    internal sealed record RefundSummary(ulong Coins, ulong Stones, ulong Solid, ulong BreakSeals);
    internal static readonly Catalog Rules = Load();

    private static Catalog Load()
    {
        using var stream = typeof(DivineBlessing).Assembly.GetManifestResourceStream("DivineBlessing.source.json")
            ?? throw new InvalidDataException("Missing divine blessing table.");
        using var data = new MemoryStream();
        stream.CopyTo(data);
        var bytes = data.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Source)
            throw new InvalidDataException("Divine blessing table differs from the reviewed 240 levels.");
        var rules = JsonSerializer.Deserialize<Catalog>(bytes)!;
        if (rules.OpenLevel != 25 || rules.MainCount != 6 ||
            !rules.Groups.Select(g => g.Levels.Length).SequenceEqual([40, 40, 40, 40, 40, 40]) ||
            !rules.Groups.Select(g => g.Id).SequenceEqual([10000u, 20000u, 30000u, 40000u, 50000u, 60000u]))
            throw new InvalidDataException("Unexpected divine blessing source boundaries.");
        foreach (var group in rules.Groups)
        {
            for (var level = 0; level < group.Levels.Length; level++)
            {
                if (group.Levels[level].Id != group.Id + (uint)(level + 1))
                    throw new InvalidDataException($"Non-contiguous divine blessing tier at {group.Id}/{level + 1}.");
            }
        }
        return rules;
    }

    internal static int Index(uint groupId) => Array.FindIndex(Rules.Groups, g => g.Id == groupId);
    internal static bool IsSealBroken(ulong mask, uint level) => level is >= 1 and <= MaxGroupLevel && ((mask >> checked((int)level - 1)) & 1UL) != 0;
    internal static ulong SetSealBroken(ulong mask, uint level) => level is >= 1 and <= MaxGroupLevel
        ? mask | (1UL << checked((int)level - 1))
        : throw new InvalidDataException($"Divine blessing break-seal level out of range: {level}.");
    internal static bool IsRebirthRequest(ExecuteGrowthActionRequest request) =>
        (uint)request.Action == RebirthAction && request.GroupId != 0;

    private sealed record Member(HeroSummary Hero, uint[] Grids, EquipmentInstance[] Gear, SoulBoneInstance[] Bones)
    {
        // FormationRumtime.GodCheck_* checks every piece on each of the six main seats.
        internal bool Meets(Tier tier)
        {
            var need = tier.Condition[1];
            return tier.Condition[0] switch
            {
                2 => Hero.BreakthroughLevel >= need,
                3 => Hero.DestinyLevel >= need,
                4 => Hero.AwakeningLevel >= need,
                5 => Gear.Length == 4 && Gear.All(e => e.Level >= need),
                6 => Gear.Length == 4 && Gear.All(e => e.RefineLevel >= need),
                7 => Bones.Length == 2 && Bones.All(b => b.Level >= need),
                8 => Bones.Length == 2 && Bones.All(b => b.RefineLevel >= need),
                9 => Grids.Length >= tier.Condition[2] && Grids.All(level => level >= need),
                10 => Gear.Length == 4 && Gear.All(e => e.StarLevel >= need),
                11 => Gear.Length == 4 && Gear.All(e => e.JewelLevel >= need),
                _ => throw new InvalidDataException($"Unknown divine blessing condition at {tier.Id}.")
            };
        }
    }

    private static Member?[] Roster(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners)
    {
        var main = world.Formation.Baseline.Formations.Single().MainHeroInstanceIds;
        var heroes = world.Heroes.SelectMany(h => h.BaselineChunk.Heroes).Where(h => main.Contains(h.HeroInstanceId))
            .ToDictionary(h => h.HeroInstanceId);
        var grids = partners.States.Where(p => main.Contains(p.HeroInstanceId)).ToDictionary(p => p.HeroInstanceId,
            p => p.SoulGrids.Select(g => g.Level).ToArray());
        var gear = world.Equipment.SelectMany(b => b.BaselineChunk.Equipment).ToLookup(e => e.OwnerHeroInstanceId);
        var bones = world.SoulBones.SelectMany(b => b.BaselineChunk.SoulBones).ToLookup(b => b.OwnerHeroInstanceId);
        return main.Select(id => id == 0 ? null : new Member(heroes[id], grids[id], [.. gear[id]], [.. bones[id]])).ToArray();
    }

    // Only the last continuously qualified paid level applies, never the sum of the previous levels.
    // A tier explicitly bypassed via 40738 break-seal stays qualified regardless of roster shifts.
    private static uint Effective(Group group, uint paid, ulong breakSealMask, Member?[] main, uint playerLevel)
    {
        if (playerLevel < Rules.OpenLevel) return 0;
        uint active = 0;
        while (active < paid && (IsSealBroken(breakSealMask, active + 1) || main.All(m => m != null && m.Meets(group.Levels[active])))) active++;
        return active;
    }

    private static bool HasCosts(Cost[] costs, ulong coins, ulong stones, ulong solid, ulong breakSeals, ulong extraBreakSeals)
    {
        ulong needCoins = 0, needStones = 0, needSolid = 0, needBreakSeals = extraBreakSeals;
        foreach (var cost in costs)
        {
            switch (cost.ItemId)
            {
                case 0: needCoins = checked(needCoins + cost.Quantity); break;
                case 40399: needStones = checked(needStones + cost.Quantity); break;
                case 40400: needSolid = checked(needSolid + cost.Quantity); break;
                case BreakSealItemId: needBreakSeals = checked(needBreakSeals + cost.Quantity); break;
                default: throw new InvalidDataException($"Unknown divine blessing cost item {cost.ItemId}.");
            }
        }
        return coins >= needCoins && stones >= needStones && solid >= needSolid && breakSeals >= needBreakSeals;
    }

    private static bool CanUpgradeGroup(Group group, uint paid, ulong breakSealMask, Member?[] main, uint playerLevel, bool growthReady,
        ulong coins, ulong stones, ulong solid, ulong breakSeals, out bool nextConditionSatisfied, out bool canUpgradeWithBreakSeal)
    {
        nextConditionSatisfied = false;
        canUpgradeWithBreakSeal = false;
        if (playerLevel < Rules.OpenLevel || paid >= group.Levels.Length) return false;
        var priorEffective = Effective(group, paid, breakSealMask, main, playerLevel) == paid;
        nextConditionSatisfied = priorEffective && main.All(m => m != null && m.Meets(group.Levels[paid]));
        if (!growthReady || !priorEffective) return false;
        var tier = group.Levels[paid];
        if (nextConditionSatisfied)
            return HasCosts(tier.Costs, coins, stones, solid, breakSeals, 0);
        canUpgradeWithBreakSeal = HasCosts(tier.Costs, coins, stones, solid, breakSeals, paid + 1);
        return canUpgradeWithBreakSeal;
    }

    internal static RefundSummary ComputeRebirthRefund(int groupIndex, uint paidLevel, ulong breakSealMask)
    {
        var group = Rules.Groups[groupIndex];
        ulong coins = 0, stones = 0, solid = 0, breakSeals = 0;
        for (uint lv = 1; lv <= paidLevel; lv++)
        {
            foreach (var cost in group.Levels[lv - 1].Costs)
            {
                switch (cost.ItemId)
                {
                    case 0: coins = checked(coins + cost.Quantity); break;
                    case 40399: stones = checked(stones + cost.Quantity); break;
                    case 40400: solid = checked(solid + cost.Quantity); break;
                    case BreakSealItemId: breakSeals = checked(breakSeals + cost.Quantity); break;
                    default: throw new InvalidDataException($"Unknown divine blessing cost item {cost.ItemId}.");
                }
            }
            if (IsSealBroken(breakSealMask, lv))
                breakSeals = checked(breakSeals + lv);
        }
        return new(coins, stones, solid, breakSeals);
    }

    internal static IReadOnlyDictionary<string, decimal> Attributes(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners)
    {
        var saved = ReadState(world);
        return saved == null ? new Dictionary<string, decimal>() : Attributes(Roster(world, partners), saved.Value.Levels, saved.Value.BreakSealMasks, world.Profile.Baseline.Role.Level);
    }

    private static IReadOnlyDictionary<string, decimal> Attributes(Member?[] main, uint[] paid, ulong[] breakSealMasks, uint level)
    {
        var result = new Dictionary<string, decimal>();
        for (var i = 0; i < Rules.Groups.Length; i++)
        {
            var group = Rules.Groups[i];
            var active = Effective(group, paid[i], breakSealMasks[i], main, level);
            if (active == 0) continue;
            foreach (var pair in group.Levels[active - 1].Attributes)
                result[pair.Key] = result.GetValueOrDefault(pair.Key) + pair.Value;
        }
        return result;
    }

    internal static void ValidateRequest(ExecuteGrowthActionRequest request)
    {
        var i = Index(request.GroupId);
        if (i < 0 || !Rules.Groups[i].Levels.Any(t => t.Id == request.DefinitionId) ||
            request.Quantity is not (0 or BreakSealItemId))
            throw new CommandRejectedException(ResultCode.BadPayload, "神佑系别、目标档位或破印标记不在发布表中。");
    }

    internal static void ValidateRebirthRequest(ExecuteGrowthActionRequest request)
    {
        var i = Index(request.GroupId);
        if (i < 0 || request.DefinitionId != 0 || request.Quantity != 0)
            throw new CommandRejectedException(ResultCode.BadPayload, "神佑重生只接受有效六系编号，不可附带目标档位或数量。");
    }

    internal static void Upgrade(AccountRecord account, EnterWorldResponse world, ExecuteGrowthActionRequest request,
        Action<uint, ulong> debit, Action<uint, ulong> spend, bool preserveLegacySource = false)
    {
        var level = world.Profile.Baseline.Role.Level;
        if (level < Rules.OpenLevel) throw new CommandRejectedException(ResultCode.RequestConflict, "25 级开放神佑。");
        var i = Index(request.GroupId);
        var group = Rules.Groups[i];
        using var clean = new MemoryStream();
        var saved = ReadState(world, clean);
        var paid = saved?.Levels ?? new uint[Rules.Groups.Length]; // No marker before the first paid level.
        var masks = saved?.BreakSealMasks ?? new ulong[Rules.Groups.Length];
        if (paid[i] == group.Levels.Length || group.Levels[paid[i]].Id != request.DefinitionId)
            throw new CommandRejectedException(ResultCode.RequestConflict, "神佑进度已改变，请重新确认目标档位。");
        var main = Roster(world, GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState));
        if (Effective(group, paid[i], masks[i], main, level) != paid[i])
            throw new CommandRejectedException(ResultCode.RequestConflict, "前置神佑档位尚未生效，请先恢复六名主力条件。");

        var targetLevel = paid[i] + 1;
        var conditionMet = main.All(m => m != null && m.Meets(group.Levels[paid[i]]));
        var useBreakSeal = request.Quantity == BreakSealItemId;
        if (!useBreakSeal && !conditionMet)
            throw new CommandRejectedException(ResultCode.RequestConflict, "六名主力未全部满足本档及前置条件。");
        if (useBreakSeal && conditionMet)
            throw new CommandRejectedException(ResultCode.RequestConflict, "六名主力已满足本档条件，无需消耗神佑破印符。");

        foreach (var cost in group.Levels[paid[i]].Costs)
        {
            if (cost.ItemId == 0) debit(2, cost.Quantity); // Source reward type 52: bound soul coins in wallet 2.
            else spend(cost.ItemId, cost.Quantity);
        }
        if (useBreakSeal)
        {
            spend(BreakSealItemId, targetLevel);
            masks[i] = SetSealBroken(masks[i], targetLevel);
        }
        paid[i]++;
        var sourceId = preserveLegacySource && !useBreakSeal && masks.All(m => m == 0) &&
            paid.Select((n, idx) => n <= LegacyLimits[idx]).All(ok => ok)
            ? LegacySource : Source;
        Write(world, clean, paid, masks, sourceId);
    }

    internal static void Rebirth(AccountRecord account, EnterWorldResponse world, ExecuteGrowthActionRequest request,
        Action<uint, ulong> debit, Action<uint, ulong> credit, Action<uint, ulong> grantItem)
    {
        var level = world.Profile.Baseline.Role.Level;
        if (level < Rules.OpenLevel) throw new CommandRejectedException(ResultCode.RequestConflict, "25 级开放神佑。");
        var i = Index(request.GroupId);
        using var clean = new MemoryStream();
        var saved = ReadState(world, clean);
        if (saved is null || saved.Value.Levels[i] == 0)
            throw new CommandRejectedException(ResultCode.RequestConflict, "该神佑系别尚未激活升级，无需重生。");
        var paid = saved.Value.Levels;
        var masks = saved.Value.BreakSealMasks;
        var refund = ComputeRebirthRefund(i, paid[i], masks[i]);
        if (RebirthDiamondCost > 0)
            debit(3, RebirthDiamondCost);
        if (refund.Coins > 0) credit(2, refund.Coins);
        if (refund.Stones > 0) grantItem(40399, refund.Stones);
        if (refund.Solid > 0) grantItem(40400, refund.Solid);
        if (refund.BreakSeals > 0) grantItem(BreakSealItemId, refund.BreakSeals);
        paid[i] = 0;
        masks[i] = 0;
        Write(world, clean, paid, masks, Source);
    }
}
