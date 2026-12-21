using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulTool.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulToolService
{
    public const string OneKeyFeature = "soul-tool-onekey-v1";
    public const uint DefaultOneKeyMaxMaterialQuality = 6; // Below gold (< 7): purple(4)/orange(5)/red(6).
    private const ulong OneKeyMaxKnapsackSum = 200_000;
    private const int OneKeyMaxKnapsackItems = 200;

    private readonly record struct OneKeyCandidate(ulong Id, uint DefinitionId, uint Quality, ulong Exp);

    private readonly record struct OneKeyQuery(bool IsPick, ulong TargetInstanceId, uint AddLevel, uint MaxMaterialQuality);

    private sealed record OneKeyOptionProjection(
        uint add_level,
        uint target_level,
        uint resulting_level,
        ulong resulting_experience,
        ulong gained_experience,
        ulong soul_coin_cost,
        bool affordable,
        bool target_maxed,
        uint granted_extra_attribute_count,
        int material_count,
        uint first_material_definition_id,
        string[] material_instance_ids,
        bool exact);

    // Command 258 is read-only. Every strengthen debit still executes via native command 83 (StrengthenSoulTool).
    public GetFeatureViewResponse OneKeyView(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var query = ParseOneKeyView(request, wire);
        var data = store.Read();
        FormationReceiptPolicy.RequireCurrent(data);
        var (_, world, _, _, _) = heroes.ReadRole(data, accountId);

        var target = Owned(world, query.TargetInstanceId);
        if (target.StrengthenLevel >= SoulToolSourceCatalog.MaxLevel)
            throw Reject(ResultCode.SoulToolMaxed, "魂器已经强化到顶级。");

        var targetDef = Catalog.Definition(target.SoulToolDefinitionId);
        var worn = world.SoulTools.SelectMany(b => b.Placements).Select(p => p.SoulToolInstanceId).ToHashSet();
        var eligible = world.SoulTools.SelectMany(b => b.BaselineChunk.SoulTools)
            .Where(item => item.SoulToolInstanceId != target.SoulToolInstanceId && !worn.Contains(item.SoulToolInstanceId))
            .Select(item =>
            {
                var def = Catalog.Definition(item.SoulToolDefinitionId);
                return new OneKeyCandidate(item.SoulToolInstanceId, item.SoulToolDefinitionId, def.Quality, Catalog.MaterialExperience(item));
            })
            .Where(item => item.Quality <= query.MaxMaterialQuality && item.Exp > 0)
            .OrderBy(item => item.Exp)
            .ThenBy(item => item.Quality)
            .ThenBy(item => item.Id)
            .ToArray();

        var coins = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 2).Balance;
        var totalEligibleExp = eligible.Aggregate(0uL, (sum, item) => checked(sum + item.Exp));
        var totalEligibleCost = checked(totalEligibleExp * 1000);
        var curTotal = checked(Catalog.CumulativeExperience(targetDef.Quality, target.StrengthenLevel) + target.StrengthenExperience);
        var maxTotal = checked(curTotal + totalEligibleExp);
        var maxReachLevel = target.StrengthenLevel;
        for (var level = target.StrengthenLevel + 1; level <= SoulToolSourceCatalog.MaxLevel; level++)
        {
            if (Catalog.CumulativeExperience(targetDef.Quality, level) <= maxTotal)
                maxReachLevel = level;
            else
                break;
        }
        var maxAddLevel = maxReachLevel - target.StrengthenLevel;

        OneKeyOptionProjection BuildOption(uint addLevel, OneKeyCandidate[] chosen)
        {
            var gained = chosen.Aggregate(0uL, (sum, item) => checked(sum + item.Exp));
            var cost = checked(gained * 1000);
            var simLevel = target.StrengthenLevel;
            var simExp = checked(target.StrengthenExperience + gained);
            while (simLevel < SoulToolSourceCatalog.MaxLevel &&
                   simExp >= Catalog.RequiredExperience(targetDef.Quality, simLevel + 1))
            {
                simExp -= Catalog.RequiredExperience(targetDef.Quality, simLevel + 1);
                simLevel++;
            }
            var expectedTarget = checked(target.StrengthenLevel + addLevel);
            return new OneKeyOptionProjection(
                add_level: addLevel,
                target_level: expectedTarget,
                resulting_level: simLevel,
                resulting_experience: simExp,
                gained_experience: gained,
                soul_coin_cost: cost,
                affordable: coins >= cost,
                target_maxed: simLevel == SoulToolSourceCatalog.MaxLevel,
                granted_extra_attribute_count: simLevel / 5 - target.StrengthenLevel / 5,
                material_count: chosen.Length,
                first_material_definition_id: chosen[0].DefinitionId,
                material_instance_ids: chosen.Select(x => x.Id.ToString(CultureInfo.InvariantCulture)).ToArray(),
                exact: simLevel == expectedTarget);
        }

        if (query.IsPick)
        {
            if (checked(target.StrengthenLevel + query.AddLevel) > SoulToolSourceCatalog.MaxLevel)
                throw Reject(ResultCode.BadPayload, $"目标增幅 +{query.AddLevel} 超过魂器最高强化等级 {SoulToolSourceCatalog.MaxLevel}。");
            var picked = PickExactSubset(targetDef.Quality, target.StrengthenLevel, target.StrengthenExperience, query.AddLevel, eligible)
                ?? throw Reject(ResultCode.SoulToolMaterialInvalid, $"当前可消耗魂器无法精确强化 +{query.AddLevel} 级。");
            return OneKeyJson(new
            {
                feature = OneKeyFeature,
                view = "pick",
                target_instance_id = target.SoulToolInstanceId.ToString(CultureInfo.InvariantCulture),
                target_definition_id = target.SoulToolDefinitionId,
                target_quality = targetDef.Quality,
                current_level = target.StrengthenLevel,
                current_experience = target.StrengthenExperience,
                max_level = SoulToolSourceCatalog.MaxLevel,
                max_material_quality = query.MaxMaterialQuality,
                soul_coin_balance = coins,
                option = BuildOption(query.AddLevel, picked)
            });
        }

        var options = new List<OneKeyOptionProjection>((int)maxAddLevel);
        for (uint add = 1; add <= maxAddLevel; add++)
        {
            var picked = PickExactSubset(targetDef.Quality, target.StrengthenLevel, target.StrengthenExperience, add, eligible);
            if (picked is not null)
                options.Add(BuildOption(add, picked));
        }

        OneKeyOptionProjection? fallbackConsumeAll = eligible.Length > 0 && maxAddLevel == 0
            ? BuildOption(0, eligible)
            : null;

        uint defaultAddLevel = 0;
        if (options.Count > 0)
        {
            var highestAffordable = options.LastOrDefault(opt => opt.affordable);
            defaultAddLevel = highestAffordable is not null ? highestAffordable.add_level : options[^1].add_level;
        }

        return OneKeyJson(new
        {
            feature = OneKeyFeature,
            view = "plan",
            target_instance_id = target.SoulToolInstanceId.ToString(CultureInfo.InvariantCulture),
            target_definition_id = target.SoulToolDefinitionId,
            target_quality = targetDef.Quality,
            current_level = target.StrengthenLevel,
            current_experience = target.StrengthenExperience,
            max_level = SoulToolSourceCatalog.MaxLevel,
            max_material_quality = query.MaxMaterialQuality,
            soul_coin_balance = coins,
            eligible_count = eligible.Length,
            eligible_total_experience = totalEligibleExp,
            eligible_total_cost = totalEligibleCost,
            max_add_level = maxAddLevel,
            default_add_level = defaultAddLevel,
            options,
            fallback_consume_all = fallbackConsumeAll
        });
    }

    private static OneKeyQuery ParseOneKeyView(GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new GetFeatureViewRequest { Feature = OneKeyFeature, View = request.View };
        if (request.Feature != OneKeyFeature ||
            (!wire.IsEmpty && !wire.SequenceEqual(canonical.ToByteArray())) || !request.Equals(canonical))
            throw Reject(ResultCode.BadPayload, "魂器一键强化预览需要规范的特性键与视图参数。");

        var parts = request.View.Split('/');
        if (parts.Length is 2 or 4 && parts[0] == "plan")
        {
            var targetId = ParseCanonicalPositiveUInt64(parts[1], "魂器实例号");
            var maxQuality = DefaultOneKeyMaxMaterialQuality;
            if (parts.Length == 4)
            {
                if (parts[2] != "maxq")
                    throw Reject(ResultCode.BadPayload, "魂器一键强化预览仅支持 plan/<实例号>[/maxq/<4..8>]。");
                maxQuality = ParseCanonicalQuality(parts[3]);
            }
            return new OneKeyQuery(IsPick: false, targetId, AddLevel: 0, maxQuality);
        }

        if (parts.Length is 3 or 5 && parts[0] == "pick")
        {
            var targetId = ParseCanonicalPositiveUInt64(parts[1], "魂器实例号");
            var addLevel = ParseCanonicalAddLevel(parts[2]);
            var maxQuality = DefaultOneKeyMaxMaterialQuality;
            if (parts.Length == 5)
            {
                if (parts[3] != "maxq")
                    throw Reject(ResultCode.BadPayload, "魂器一键强化选材仅支持 pick/<实例号>/<+N>[/maxq/<4..8>]。");
                maxQuality = ParseCanonicalQuality(parts[4]);
            }
            return new OneKeyQuery(IsPick: true, targetId, addLevel, maxQuality);
        }

        throw Reject(ResultCode.BadPayload, "未知魂器一键强化视图，应为 plan/<实例号>[/maxq/<4..8>] 或 pick/<实例号>/<+N>[/maxq/<4..8>]。");
    }

    private static ulong ParseCanonicalPositiveUInt64(string text, string label)
    {
        if (!ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value == 0 || text != value.ToString(CultureInfo.InvariantCulture))
            throw Reject(ResultCode.BadPayload, $"无效的{label}。");
        return value;
    }

    private static uint ParseCanonicalAddLevel(string text)
    {
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value is 0 or > SoulToolSourceCatalog.MaxLevel || text != value.ToString(CultureInfo.InvariantCulture))
            throw Reject(ResultCode.BadPayload, $"目标增幅等级必须在 1..{SoulToolSourceCatalog.MaxLevel} 之间。");
        return value;
    }

    private static uint ParseCanonicalQuality(string text)
    {
        if (!uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value is < 4 or > 8 || text != value.ToString(CultureInfo.InvariantCulture))
            throw Reject(ResultCode.BadPayload, "可消耗材料最高品质必须在 4..8 之间。");
        return value;
    }

    private static OneKeyCandidate[]? PickExactSubset(
        uint targetQuality, uint currentLevel, ulong currentExperience, uint addLevel, OneKeyCandidate[] eligible)
    {
        if (addLevel == 0 || currentLevel >= SoulToolSourceCatalog.MaxLevel) return null;
        var targetLevel = checked(currentLevel + addLevel);
        if (targetLevel > SoulToolSourceCatalog.MaxLevel) return null;

        var curTotal = checked(Catalog.CumulativeExperience(targetQuality, currentLevel) + currentExperience);
        var targetTotal = Catalog.CumulativeExperience(targetQuality, targetLevel);
        if (targetTotal <= curTotal) return null;
        var need = targetTotal - curTotal;
        ulong? limit = targetLevel < SoulToolSourceCatalog.MaxLevel
            ? checked(Catalog.CumulativeExperience(targetQuality, targetLevel + 1) - curTotal)
            : null;

        var candidates = limit.HasValue
            ? eligible.Where(item => item.Exp < limit.Value).ToArray()
            : eligible;
        if (candidates.Length == 0) return null;

        // 1) Greedy ascending + largest-first reverse trim to minimize wasted experience and soul coins.
        ulong greedySum = 0;
        var greedy = new List<OneKeyCandidate>();
        foreach (var item in candidates)
        {
            greedy.Add(item);
            greedySum = checked(greedySum + item.Exp);
            if (greedySum >= need) break;
        }

        if (greedySum >= need && (!limit.HasValue || greedySum < limit.Value))
        {
            var excess = greedySum - need;
            for (var i = greedy.Count - 1; i >= 0 && excess > 0; i--)
            {
                if (greedy[i].Exp <= excess)
                {
                    excess -= greedy[i].Exp;
                    greedy.RemoveAt(i);
                }
            }
            return greedy.ToArray();
        }

        // 2) Greedy overshot limit: bounded 0-1 knapsack DP finding the minimal sum in [need, limit - 1].
        if (!limit.HasValue) return null;
        var maxSum = limit.Value - 1;
        if (maxSum < need) return null;

        ulong gcd = 0;
        foreach (var item in candidates)
            gcd = gcd == 0 ? item.Exp : GreatestCommonDivisor(gcd, item.Exp);
        if (gcd == 0) return null;

        var scaledNeed = (need + gcd - 1) / gcd;
        var scaledMax = maxSum / gcd;
        if (scaledMax < scaledNeed || scaledMax > OneKeyMaxKnapsackSum) return null;

        var dpItems = new List<OneKeyCandidate>(Math.Min(candidates.Length, OneKeyMaxKnapsackItems));
        foreach (var group in candidates.GroupBy(item => item.Exp))
        {
            var scaledExp = group.Key / gcd;
            if (scaledExp == 0 || scaledExp > scaledMax) continue;
            var cap = (int)Math.Min((ulong)int.MaxValue, scaledMax / scaledExp);
            var taken = 0;
            foreach (var item in group)
            {
                if (taken >= cap || dpItems.Count >= OneKeyMaxKnapsackItems) break;
                dpItems.Add(item);
                taken++;
            }
            if (dpItems.Count >= OneKeyMaxKnapsackItems) break;
        }

        var tableSize = checked((int)scaledMax + 1);
        var reachable = new bool[tableSize];
        var prevSum = new int[tableSize];
        var prevItem = new int[tableSize];
        reachable[0] = true;
        var currentHigh = 0;
        for (var i = 0; i < dpItems.Count; i++)
        {
            var weight = checked((int)(dpItems[i].Exp / gcd));
            var nextHigh = Math.Min(tableSize - 1, currentHigh + weight);
            for (var s = nextHigh; s >= weight; s--)
            {
                if (!reachable[s] && reachable[s - weight])
                {
                    reachable[s] = true;
                    prevSum[s] = s - weight;
                    prevItem[s] = i;
                }
            }
            currentHigh = nextHigh;
        }

        var best = -1;
        for (var s = checked((int)scaledNeed); s < tableSize; s++)
        {
            if (reachable[s])
            {
                best = s;
                break;
            }
        }
        if (best < 0) return null;

        var picked = new List<OneKeyCandidate>();
        for (var s = best; s > 0; s = prevSum[s])
            picked.Add(dpItems[prevItem[s]]);
        if (picked.Count == 0) return null;

        picked.Sort((a, b) =>
        {
            var cmp = a.Exp.CompareTo(b.Exp);
            if (cmp != 0) return cmp;
            cmp = a.Quality.CompareTo(b.Quality);
            return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
        });
        return picked.ToArray();
    }

    private static ulong GreatestCommonDivisor(ulong a, ulong b)
    {
        while (b != 0)
        {
            var r = a % b;
            a = b;
            b = r;
        }
        return a;
    }

    private static GetFeatureViewResponse OneKeyJson(object value) =>
        new() { ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(value)) };
}
