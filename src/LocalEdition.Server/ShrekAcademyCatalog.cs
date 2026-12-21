using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.ShrekAcademy.V1;

namespace LocalEdition.Server;

public sealed record ShrekSeasonRule(
    [property: JsonPropertyName("defineid")] uint DefineId,
    [property: JsonPropertyName("fixtime")] long FixTime,
    [property: JsonPropertyName("time")] uint TimeDays,
    [property: JsonPropertyName("enctime")] uint EncTimeDays,
    [property: JsonPropertyName("groupid")] uint GroupId);

public sealed record ShrekLevelRule(
    [property: JsonPropertyName("lv")] uint Level,
    [property: JsonPropertyName("exp")] ulong Experience,
    [property: JsonPropertyName("show")] uint Show);

public sealed record ShrekMissionRule(
    [property: JsonPropertyName("defineid")] uint DefineId,
    [property: JsonPropertyName("Describe")] string Describe,
    [property: JsonPropertyName("OrderWeight")] uint OrderWeight,
    [property: JsonPropertyName("group")] uint Group,
    [property: JsonPropertyName("MissionType")] uint MissionType,
    [property: JsonPropertyName("NextID")] uint NextId,
    [property: JsonPropertyName("exp")] ulong Experience,
    [property: JsonPropertyName("elite")] uint Elite,
    [property: JsonPropertyName("weights")] uint Weights,
    [property: JsonPropertyName("CloseLevel")] uint CloseLevel,
    [property: JsonPropertyName("LvelLimit")] uint LevelLimit,
    [property: JsonPropertyName("JumpTo")] uint[] JumpTo,
    [property: JsonPropertyName("Param1")] ulong Param1,
    [property: JsonPropertyName("Param2")] ulong Param2,
    [property: JsonPropertyName("Param3")] ulong Param3,
    [property: JsonPropertyName("BindFuncName")] string BindFuncName,
    [property: JsonPropertyName("EnumName")] string EnumName)
{
    public bool RequiresSenior => Group == 2 || Elite > 0;
    public uint RouteUiId => JumpTo is { Length: > 0 } ? JumpTo[0] : 0u;
    public uint RouteParameter => JumpTo is { Length: > 1 } ? JumpTo[1] : 0u;
}

public sealed record ShrekRewardItemRule(
    [property: JsonPropertyName("rewardtype")] uint RewardType,
    [property: JsonPropertyName("num")] ulong Quantity,
    [property: JsonPropertyName("defineid")] uint DefinitionId);

public sealed record ShrekRewardEntryRule(
    [property: JsonPropertyName("groupId")] uint GroupId,
    [property: JsonPropertyName("track")] uint Track,
    [property: JsonPropertyName("level")] uint Level,
    [property: JsonPropertyName("rewards")] ShrekRewardItemRule[] Rewards);

public sealed record ShrekBuyLevelTierRule(
    [property: JsonPropertyName("buytype")] uint BuyType,
    [property: JsonPropertyName("buylevel")] uint BuyLevel,
    [property: JsonPropertyName("cost")] ulong OriginalCost,
    [property: JsonPropertyName("discount")] string Discount,
    [property: JsonPropertyName("spend")] ulong Spend);

public sealed record ShrekCreditShopPriceRule(
    [property: JsonPropertyName("enctype")] uint EncType,
    [property: JsonPropertyName("num")] ulong Quantity,
    [property: JsonPropertyName("id")] uint Id);

public sealed record ShrekCreditShopItemRule(
    [property: JsonPropertyName("wights")] uint Weight,
    [property: JsonPropertyName("enctype")] uint EncType,
    [property: JsonPropertyName("num")] ulong Quantity,
    [property: JsonPropertyName("id")] uint Id);

public sealed record ShrekCreditShopRule(
    [property: JsonPropertyName("defineid")] uint DefineId,
    [property: JsonPropertyName("price")] ShrekCreditShopPriceRule Price,
    [property: JsonPropertyName("item")] ShrekCreditShopItemRule Item);

public sealed record ShrekSeniorOptionPolicy(
    [property: JsonPropertyName("optionId")] uint OptionId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("bonusLevels")] uint BonusLevels,
    [property: JsonPropertyName("voucherCost")] ulong VoucherCost,
    [property: JsonPropertyName("diamondFallbackCost")] ulong DiamondFallbackCost,
    [property: JsonPropertyName("directGiftCredits")] ulong DirectGiftCredits,
    [property: JsonPropertyName("displayItemIds")] uint[] DisplayItemIds);

public sealed record ShrekSeniorActivationPolicy(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("options")] ShrekSeniorOptionPolicy[] Options);

public sealed record ShrekLevelPurchasePolicy(
    [property: JsonPropertyName("allowFullSeason")] bool AllowFullSeason,
    [property: JsonPropertyName("hh6SprintWindowSecondsBeforeEnd")] long Hh6SprintWindowSecondsBeforeEnd,
    [property: JsonPropertyName("diamondCostsByBundle")] Dictionary<string, ulong> DiamondCostsByBundle,
    [property: JsonPropertyName("registerInSevenDayRebateSpending")] bool RegisterInSevenDayRebateSpending);

public sealed record ShrekSeasonRotationPolicy(
    [property: JsonPropertyName("epochUtcPlus8")] string EpochUtcPlus8,
    [property: JsonPropertyName("activeDaysDefault")] uint ActiveDaysDefault,
    [property: JsonPropertyName("displayOnlyDaysDefault")] uint DisplayOnlyDaysDefault,
    [property: JsonPropertyName("loopTemplates")] bool LoopTemplates);

public sealed record ShrekCreditShopPolicy(
    [property: JsonPropertyName("currencyRewardType")] uint CurrencyRewardType,
    [property: JsonPropertyName("creditItemId")] uint CreditItemId,
    [property: JsonPropertyName("dailyFreeRefreshes")] uint DailyFreeRefreshes,
    [property: JsonPropertyName("maxRefreshesPerDay")] uint MaxRefreshesPerDay,
    [property: JsonPropertyName("refreshDiamondCost")] ulong RefreshDiamondCost,
    [property: JsonPropertyName("slotCount")] uint SlotCount);

public sealed record ShrekAcademyExecutionPolicy(
    [property: JsonPropertyName("schemaVersion")] int SchemaVersion,
    [property: JsonPropertyName("policyVersion")] string PolicyVersion,
    [property: JsonPropertyName("cashPurchaseAllowed")] bool CashPurchaseAllowed,
    [property: JsonPropertyName("seniorPassActivation")] ShrekSeniorActivationPolicy SeniorPassActivation,
    [property: JsonPropertyName("levelPurchase")] ShrekLevelPurchasePolicy LevelPurchase,
    [property: JsonPropertyName("seasonRotation")] ShrekSeasonRotationPolicy SeasonRotation,
    [property: JsonPropertyName("creditShop")] ShrekCreditShopPolicy CreditShop);

public sealed record ShrekSeasonWindow(
    uint WindowId,
    uint SemesterNumber,
    uint TemplateIndex,
    ShrekSeasonRule Template,
    DateTimeOffset StartsAt,
    DateTimeOffset ActionEndsAt,
    DateTimeOffset DisplayEndsAt,
    bool IsActionPeriod,
    bool IsDisplayPeriod)
{
    public ulong StartsAtMs => checked((ulong)StartsAt.ToUnixTimeMilliseconds());
    public ulong ActionEndsAtMs => checked((ulong)ActionEndsAt.ToUnixTimeMilliseconds());
    public ulong DisplayEndsAtMs => checked((ulong)DisplayEndsAt.ToUnixTimeMilliseconds());

    public uint WeekIndex(DateTimeOffset now)
    {
        var elapsedTicks = now.ToUnixTimeMilliseconds() - StartsAt.ToUnixTimeMilliseconds();
        if (elapsedTicks <= 0) return 0;
        return checked((uint)(elapsedTicks / (7L * 86_400_000L)));
    }
}

public sealed class ShrekAcademyCatalog
{
    public const string RuleVersion = "shrek-academy-v1";
    public const string PolicyVersion = "shrek-academy-local-nocash-v1";
    public const uint ActivityDefinitionId = 18u;
    public const ulong ActivityId = 8000000000000018UL;
    public const uint CreditCurrencyId = 94u;
    public const uint CreditItemId = 50036u;
    public const uint RouteId = 94u;
    public const uint MaxLevel = 150u;
    public const uint MaxRewardGroupId = 4u;
    public const long SprintWindowSecondsDefault = 172_800L;

    public const string ExpectedSourceSha256 = "A2EEB31D774E16E003094A6D8C6058BE852FF9FE774CBC1378DF762F5CE6C4E3";
    public const string ExpectedPolicySha256 = "88AF209D394A3D5D5BD618D1D3AC5B3794B590878B4BF53F0DAB13F8F8E7442D";

    private static readonly TimeSpan BusinessOffset = TimeSpan.FromHours(8);
    private static readonly JsonSerializerOptions ReadJson = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };
    private static readonly Lazy<ShrekAcademyCatalog> Instance = new(() => new ShrekAcademyCatalog(policyOverride: null));

    public static ShrekAcademyCatalog Shared => Instance.Value;

    public string SourceSha256 { get; }
    public string PolicySha256 { get; }
    public ShrekAcademyExecutionPolicy Policy { get; }
    public DateTimeOffset RotationEpoch { get; }
    public IReadOnlyList<ShrekSeasonRule> Seasons { get; }
    public IReadOnlyList<ShrekLevelRule> Levels { get; }
    public IReadOnlyList<ShrekMissionRule> Missions { get; }
    public IReadOnlyDictionary<uint, ShrekMissionRule> MissionsById { get; }
    public IReadOnlyList<ShrekMissionRule> SeasonMissions { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<ShrekMissionRule>> DailyMissionsByEnum { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<ShrekMissionRule>> WeeklyMissionsByEnum { get; }
    public IReadOnlyDictionary<string, IReadOnlyList<ShrekMissionRule>> SeasonMissionsByEnum { get; }
    public IReadOnlySet<string> TrackedEnumNames { get; }
    public IReadOnlyDictionary<string, uint[]> RewardGroupIcons { get; }
    public IReadOnlyList<ShrekRewardEntryRule> Rewards { get; }
    public IReadOnlyDictionary<(uint GroupId, uint Track, uint Level), ShrekRewardItemRule[]> RewardsByKey { get; }
    public int TotalRewardItemCount { get; }
    public IReadOnlyList<ShrekBuyLevelTierRule> BuyLevelTiers { get; }
    public IReadOnlyDictionary<uint, ShrekBuyLevelTierRule> BuyLevelTiersByType { get; }
    public IReadOnlyList<ShrekCreditShopRule> CreditShopItems { get; }
    public IReadOnlyDictionary<uint, ShrekCreditShopRule> CreditShopById { get; }
    public IReadOnlyList<ShrekSeniorOptionPolicy> SeniorOptions { get; }
    public IReadOnlyDictionary<uint, ShrekSeniorOptionPolicy> SeniorOptionsById { get; }

    private readonly long[] _seasonActionDays;
    private readonly long[] _seasonDisplayDays;
    private readonly long[] _seasonTotalDays;
    private readonly long _fullCycleDays;
    private readonly string[] _orderedDailyEnums;
    private readonly string[] _orderedWeeklyEnums;

    internal ShrekAcademyCatalog(ShrekAcademyExecutionPolicy? policyOverride)
    {
        var sourceBytes = ReadEmbedded("ShrekAcademy.source.json");
        SourceSha256 = Convert.ToHexString(SHA256.HashData(sourceBytes));
        if (SourceSha256 != ExpectedSourceSha256)
            throw new InvalidDataException($"ShrekAcademy.source.json SHA256 mismatch: expected {ExpectedSourceSha256}, got {SourceSha256}.");

        var policyBytes = ReadEmbedded("ShrekAcademy.policy.json");
        PolicySha256 = Convert.ToHexString(SHA256.HashData(policyBytes));
        if (PolicySha256 != ExpectedPolicySha256)
            throw new InvalidDataException($"ShrekAcademy.policy.json SHA256 mismatch: expected {ExpectedPolicySha256}, got {PolicySha256}.");

        var sourceDoc = JsonSerializer.Deserialize<SourceDocument>(sourceBytes, ReadJson)
            ?? throw new InvalidDataException("ShrekAcademy.source.json is malformed.");
        var policyDoc = policyOverride ?? (JsonSerializer.Deserialize<ShrekAcademyExecutionPolicy>(policyBytes, ReadJson)
            ?? throw new InvalidDataException("ShrekAcademy.policy.json is malformed."));

        ValidateSourceDocument(sourceDoc);
        ValidatePolicyDocument(policyDoc);

        Policy = policyDoc;
        RotationEpoch = DateTimeOffset.Parse(policyDoc.SeasonRotation.EpochUtcPlus8, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        Seasons = sourceDoc.Seasons!.OrderBy(s => s.DefineId).ToArray();
        Levels = sourceDoc.Levels!.OrderBy(l => l.Level).ToArray();
        Missions = sourceDoc.Missions!.OrderBy(m => m.OrderWeight).ThenBy(m => m.DefineId).ToArray();
        MissionsById = Missions.ToDictionary(m => m.DefineId);
        SeasonMissions = Missions.Where(m => m.Group == 3).OrderBy(m => m.OrderWeight).ThenBy(m => m.DefineId).ToArray();

        DailyMissionsByEnum = Missions
            .Where(m => m.Group == 1)
            .GroupBy(m => m.EnumName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ShrekMissionRule>)g.OrderBy(m => m.OrderWeight).ThenBy(m => m.DefineId).ToArray(),
                StringComparer.Ordinal);
        _orderedDailyEnums = DailyMissionsByEnum
            .OrderBy(kv => kv.Value[0].OrderWeight)
            .ThenBy(kv => kv.Value[0].DefineId)
            .Select(kv => kv.Key)
            .ToArray();

        WeeklyMissionsByEnum = Missions
            .Where(m => m.Group == 2)
            .GroupBy(m => m.EnumName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ShrekMissionRule>)g.OrderBy(m => m.OrderWeight).ThenBy(m => m.DefineId).ToArray(),
                StringComparer.Ordinal);
        _orderedWeeklyEnums = WeeklyMissionsByEnum
            .OrderBy(kv => kv.Value[0].OrderWeight)
            .ThenBy(kv => kv.Value[0].DefineId)
            .Select(kv => kv.Key)
            .ToArray();

        SeasonMissionsByEnum = SeasonMissions
            .GroupBy(m => m.EnumName, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ShrekMissionRule>)g.OrderBy(m => m.OrderWeight).ThenBy(m => m.DefineId).ToArray(),
                StringComparer.Ordinal);
        TrackedEnumNames = Missions.Select(m => m.EnumName).ToHashSet(StringComparer.Ordinal);

        RewardGroupIcons = new Dictionary<string, uint[]>(sourceDoc.RewardGroupIcons!, StringComparer.Ordinal);
        Rewards = sourceDoc.Rewards!.ToArray();
        var rewardMap = new Dictionary<(uint, uint, uint), ShrekRewardItemRule[]>();
        var totalItems = 0;
        foreach (var entry in Rewards)
        {
            if (entry.GroupId is < 1 or > MaxRewardGroupId || entry.Track is not (1 or 2) || entry.Level is < 1 or > MaxLevel)
                throw new InvalidDataException($"Shrek reward entry ({entry.GroupId},{entry.Track},{entry.Level}) out of bounds.");
            if (entry.Rewards is null || entry.Rewards.Length == 0)
                throw new InvalidDataException($"Shrek reward entry ({entry.GroupId},{entry.Track},{entry.Level}) has empty rewards.");
            foreach (var item in entry.Rewards)
            {
                if (item.Quantity == 0 || item.RewardType is not (4 or 51 or 52 or 58 or 61 or 94))
                    throw new InvalidDataException($"Shrek reward item ({item.RewardType},{item.DefinitionId},{item.Quantity}) unsupported.");
                if (item.RewardType == 4 && item.DefinitionId == 0)
                    throw new InvalidDataException("Shrek item reward requires non-zero definition ID.");
                totalItems++;
            }
            if (!rewardMap.TryAdd((entry.GroupId, entry.Track, entry.Level), entry.Rewards))
                throw new InvalidDataException($"Duplicate Shrek reward key ({entry.GroupId},{entry.Track},{entry.Level}).");
        }
        if (totalItems != 786)
            throw new InvalidDataException($"ShrekAcademy expected 786 reward items across 778 entries, got {totalItems}.");
        RewardsByKey = rewardMap;
        TotalRewardItemCount = totalItems;

        BuyLevelTiers = sourceDoc.BuyLevelTiers!.OrderBy(t => t.BuyType).ToArray();
        BuyLevelTiersByType = BuyLevelTiers.ToDictionary(t => t.BuyType);

        CreditShopItems = sourceDoc.CreditShop!.OrderBy(s => s.DefineId).ToArray();
        CreditShopById = CreditShopItems.ToDictionary(s => s.DefineId);

        SeniorOptions = policyDoc.SeniorPassActivation.Options.OrderBy(o => o.OptionId).ToArray();
        SeniorOptionsById = SeniorOptions.ToDictionary(o => o.OptionId);

        _seasonActionDays = new long[Seasons.Count];
        _seasonDisplayDays = new long[Seasons.Count];
        _seasonTotalDays = new long[Seasons.Count];
        long totalCycle = 0;
        for (var i = 0; i < Seasons.Count; i++)
        {
            var s = Seasons[i];
            var actionDays = s.TimeDays > 0 ? s.TimeDays : policyDoc.SeasonRotation.ActiveDaysDefault;
            var displayDays = Math.Max(s.EncTimeDays, policyDoc.SeasonRotation.DisplayOnlyDaysDefault);
            _seasonActionDays[i] = actionDays;
            _seasonDisplayDays[i] = displayDays;
            _seasonTotalDays[i] = actionDays + displayDays;
            totalCycle += _seasonTotalDays[i];
        }
        _fullCycleDays = totalCycle;
    }

    public ShrekAcademyCatalog WithPolicy(ShrekAcademyExecutionPolicy policyOverride) => new(policyOverride);

    public ShrekSeasonWindow ResolveWindow(DateTimeOffset now)
    {
        var elapsedTicks = now.UtcTicks - RotationEpoch.UtcTicks;
        var daysSinceEpoch = FloorDiv(elapsedTicks, TimeSpan.TicksPerDay);
        var cycleNumber = FloorDiv(daysSinceEpoch, _fullCycleDays);
        var dayInCycle = daysSinceEpoch - cycleNumber * _fullCycleDays;

        var cursor = 0L;
        var idx = 0;
        for (var i = 0; i < Seasons.Count; i++)
        {
            var next = cursor + _seasonTotalDays[i];
            if (dayInCycle < next)
            {
                idx = i;
                break;
            }
            cursor = next;
        }

        var seasonStartDayOffset = cycleNumber * _fullCycleDays + cursor;
        var startsAt = RotationEpoch.AddDays(seasonStartDayOffset);
        var actionEndsAt = startsAt.AddDays(_seasonActionDays[idx]);
        var displayEndsAt = actionEndsAt.AddDays(_seasonDisplayDays[idx]);

        var startsLocal = startsAt.ToOffset(BusinessOffset);
        var windowId = checked((uint)(startsLocal.Year * 10000 + startsLocal.Month * 100 + startsLocal.Day));
        var semesterNumber = cycleNumber >= 0
            ? checked((uint)(cycleNumber * Seasons.Count + idx + 1))
            : Seasons[idx].DefineId;

        var isAction = now >= startsAt && now < actionEndsAt;
        var isDisplay = now >= actionEndsAt && now < displayEndsAt;
        return new ShrekSeasonWindow(
            windowId,
            semesterNumber,
            checked((uint)idx),
            Seasons[idx],
            startsAt,
            actionEndsAt,
            displayEndsAt,
            isAction,
            isDisplay);
    }

    public bool IsLevelPurchaseOpen(ShrekSeasonWindow window, DateTimeOffset now)
    {
        if (!window.IsActionPeriod) return false;
        if (Policy.LevelPurchase.AllowFullSeason) return true;
        var sprintSeconds = Policy.LevelPurchase.Hh6SprintWindowSecondsBeforeEnd;
        var remainingSeconds = (window.ActionEndsAt - now).TotalSeconds;
        return remainingSeconds > 0 && remainingSeconds <= sprintSeconds;
    }

    public (uint Level, ulong CurrentLevelStart, ulong NextLevelExperience) ComputeLevel(ulong experience)
    {
        uint level = 0;
        ulong currentStart = 0;
        ulong nextTarget = Levels[0].Experience;
        for (var i = 0; i < Levels.Count; i++)
        {
            var row = Levels[i];
            if (experience >= row.Experience)
            {
                level = row.Level;
                currentStart = row.Experience;
                nextTarget = i + 1 < Levels.Count ? Levels[i + 1].Experience : row.Experience;
            }
            else
            {
                nextTarget = row.Experience;
                break;
            }
        }
        return (level, currentStart, nextTarget);
    }

    public ulong ExperienceForLevel(uint level)
    {
        if (level == 0) return 0;
        if (level >= MaxLevel) return Levels[^1].Experience;
        return Levels[checked((int)level - 1)].Experience;
    }

    public ShrekRewardItemRule[] GetLevelRewards(uint groupId, uint track, uint level) =>
        RewardsByKey.TryGetValue((groupId, track, level), out var items) ? items : [];

    public IReadOnlyList<ShrekMissionRule> SelectDailyMissions(uint windowId, string businessDay)
    {
        var selected = new List<ShrekMissionRule>(_orderedDailyEnums.Length);
        foreach (var enumName in _orderedDailyEnums)
        {
            var pool = DailyMissionsByEnum[enumName];
            selected.Add(PickDeterministic(pool, $"daily:{windowId}:{businessDay}:{enumName}"));
        }
        return selected;
    }

    public IReadOnlyList<ShrekMissionRule> SelectWeeklyMissions(uint windowId, uint weekIndex)
    {
        var selected = new List<ShrekMissionRule>(_orderedWeeklyEnums.Length);
        foreach (var enumName in _orderedWeeklyEnums)
        {
            var pool = WeeklyMissionsByEnum[enumName];
            selected.Add(PickDeterministic(pool, $"weekly:{windowId}:{weekIndex}:{enumName}"));
        }
        return selected;
    }

    public IReadOnlyList<ShrekCreditShopRule> DrawShopOffers(string seed)
    {
        var slotCount = checked((int)Policy.CreditShop.SlotCount);
        var remaining = CreditShopItems.ToList();
        var drawn = new List<ShrekCreditShopRule>(slotCount);
        for (var slot = 0; slot < slotCount; slot++)
        {
            var totalWeight = remaining.Aggregate(0UL, (acc, x) => checked(acc + x.Item.Weight));
            var roll = DeterministicRoll($"{seed}:slot:{slot}", totalWeight);
            ulong cursor = 0;
            var pickedIndex = remaining.Count - 1;
            for (var i = 0; i < remaining.Count; i++)
            {
                cursor += remaining[i].Item.Weight;
                if (roll < cursor)
                {
                    pickedIndex = i;
                    break;
                }
            }
            drawn.Add(remaining[pickedIndex]);
            remaining.RemoveAt(pickedIndex);
        }
        return drawn;
    }

    public static string BusinessDay(DateTimeOffset now) =>
        now.ToOffset(BusinessOffset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static bool IsExecutableRoute(uint routeUiId) => routeUiId != 0;

    public static ShrekReward ToWireReward(ShrekRewardItemRule item) =>
        ToWireReward(item.RewardType, item.DefinitionId, item.Quantity);

    public static ShrekReward ToWireReward(uint rewardType, uint definitionId, ulong quantity) => rewardType switch
    {
        // Diamonds (51/95) -> Currency(2), DefinitionId=3 (4.2 client maps (2,3) -> legacy 95).
        51 or 95 => new ShrekReward { RewardType = 2, DefinitionId = 3, Quantity = quantity },
        // Soul coins (52) -> Currency(2), DefinitionId=2 (4.2 client maps (2,2) -> legacy 52).
        52 => new ShrekReward { RewardType = 2, DefinitionId = 2, Quantity = quantity },
        // Shrek Credits (94 / item 50036) -> Currency(2), DefinitionId=94 (4.2 client maps (2,94) -> legacy 94).
        94 => new ShrekReward { RewardType = 2, DefinitionId = 94, Quantity = quantity },
        // Special currencies 58 (50003) / 61 (50004): non-zero DefinitionId avoids 4.2 ToLegacyReward null drop.
        58 => new ShrekReward { RewardType = 58, DefinitionId = 58, Quantity = quantity },
        61 => new ShrekReward { RewardType = 61, DefinitionId = 61, Quantity = quantity },
        // Bag items (4): preserve exact ItemId.
        4 => new ShrekReward { RewardType = 4, DefinitionId = definitionId, Quantity = quantity },
        _ => throw new InvalidDataException($"Unsupported Shrek reward type {rewardType}.")
    };

    public static DLHH.Protocol.Resource.V1.ResourceRewardSummary ToAcquisitionReward(ShrekRewardItemRule item) => item.RewardType switch
    {
        51 or 95 => new() { RewardType = 95, DefinitionId = 0, Quantity = item.Quantity },
        52 => new() { RewardType = 52, DefinitionId = 0, Quantity = item.Quantity },
        58 => new() { RewardType = 58, DefinitionId = 0, Quantity = item.Quantity },
        61 => new() { RewardType = 61, DefinitionId = 0, Quantity = item.Quantity },
        94 => new() { RewardType = 94, DefinitionId = 0, Quantity = item.Quantity },
        4 => new() { RewardType = 4, DefinitionId = item.DefinitionId, Quantity = item.Quantity },
        _ => throw new InvalidDataException($"Unsupported Shrek acquisition reward type {item.RewardType}.")
    };

    private static ShrekMissionRule PickDeterministic(IReadOnlyList<ShrekMissionRule> pool, string seed)
    {
        if (pool.Count == 1) return pool[0];
        var totalWeight = pool.Aggregate(0UL, (acc, m) => checked(acc + Math.Max(1u, m.Weights)));
        var roll = DeterministicRoll(seed, totalWeight);
        ulong cursor = 0;
        for (var i = 0; i < pool.Count; i++)
        {
            cursor += Math.Max(1u, pool[i].Weights);
            if (roll < cursor) return pool[i];
        }
        return pool[^1];
    }

    private static ulong DeterministicRoll(string seed, ulong modulus)
    {
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(seed));
        var value = BitConverter.ToUInt64(digest, 0);
        return value % modulus;
    }

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        var r = a % b;
        if (r != 0 && (r < 0) != (b < 0)) q--;
        return q;
    }

    private static byte[] ReadEmbedded(string logicalName)
    {
        using var stream = typeof(ShrekAcademyCatalog).Assembly.GetManifestResourceStream(logicalName)
            ?? throw new InvalidDataException($"Missing embedded resource {logicalName}.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static void ValidateSourceDocument(SourceDocument doc)
    {
        if (doc.SchemaVersion != 1 || doc.RuleVersion != RuleVersion ||
            doc.ActivityDefinitionId != ActivityDefinitionId ||
            doc.CreditCurrencyRewardType != CreditCurrencyId ||
            doc.CreditItemId != CreditItemId ||
            doc.RouteId != RouteId ||
            !doc.CashChannelsStripped)
            throw new InvalidDataException("ShrekAcademy.source.json header or zero-cash invariant failed.");

        if (doc.Seasons is not { Length: 53 } ||
            doc.Levels is not { Length: 150 } ||
            doc.Missions is not { Length: 113 } ||
            doc.Rewards is not { Length: 778 } ||
            doc.BuyLevelTiers is not { Length: 3 } ||
            doc.CreditShop is not { Length: 12 } ||
            doc.RewardGroupIcons is null || doc.RewardGroupIcons.Count < 8)
            throw new InvalidDataException("ShrekAcademy.source.json table counts violated.");

        if (doc.Seasons.Select(s => s.DefineId).Distinct().Count() != 53 ||
            doc.Seasons.Any(s => s.TimeDays is < 30 or > 35 || s.EncTimeDays == 0 || s.GroupId is < 1 or > MaxRewardGroupId))
            throw new InvalidDataException("ShrekAcademy.source.json seasons table violated.");

        ulong prevExp = 0;
        for (var i = 0; i < 150; i++)
        {
            var row = doc.Levels[i];
            if (row.Level != (uint)(i + 1) || row.Experience <= prevExp || row.Show > 2)
                throw new InvalidDataException($"ShrekAcademy.source.json level row {i + 1} violated.");
            prevExp = row.Experience;
        }

        if (doc.Missions.Select(m => m.DefineId).Distinct().Count() != 113 ||
            doc.Missions.Any(m => m.Group is < 1 or > 3 || m.Param1 == 0 || m.Experience == 0 ||
                string.IsNullOrWhiteSpace(m.EnumName) || string.IsNullOrWhiteSpace(m.Describe)))
            throw new InvalidDataException("ShrekAcademy.source.json missions table violated.");

        var buyTypes = doc.BuyLevelTiers.Select(t => (t.BuyType, t.BuyLevel, t.Spend)).OrderBy(x => x.BuyType).ToArray();
        if (!buyTypes.SequenceEqual([(1u, 1u, 100UL), (2u, 10u, 800UL), (3u, 30u, 2100UL)]))
            throw new InvalidDataException("ShrekAcademy.source.json buy-level tiers differ from 1/10/30 @ 100/800/2100.");

        if (doc.CreditShop.Select(s => s.DefineId).Distinct().Count() != 12 ||
            doc.CreditShop.Any(s => s.Price is null || s.Item is null || s.Price.EncType != CreditCurrencyId || s.Price.Quantity == 0 ||
                s.Item.EncType != 4 || s.Item.Id == 0 || s.Item.Quantity == 0 || s.Item.Weight == 0))
            throw new InvalidDataException("ShrekAcademy.source.json credit shop table violated.");
    }

    private static void ValidatePolicyDocument(ShrekAcademyExecutionPolicy policy)
    {
        if (policy.SchemaVersion != 1 || policy.PolicyVersion != PolicyVersion || policy.CashPurchaseAllowed)
            throw new InvalidDataException("ShrekAcademy execution policy must enforce zero-cash rule (cashPurchaseAllowed=false).");

        if (policy.SeniorPassActivation is null ||
            policy.SeniorPassActivation.Mode != "local_voucher_or_diamond_no_cash" ||
            policy.SeniorPassActivation.Options is not { Length: 2 } options ||
            options.Select(o => o.OptionId).Order().SequenceEqual([1u, 2u]) == false ||
            options.Any(o => o.VoucherCost == 0 || o.DiamondFallbackCost == 0 || string.IsNullOrWhiteSpace(o.Name)))
            throw new InvalidDataException("ShrekAcademy senior pass no-cash policy options violated.");

        if (policy.LevelPurchase is null ||
            policy.LevelPurchase.Hh6SprintWindowSecondsBeforeEnd != SprintWindowSecondsDefault ||
            policy.LevelPurchase.DiamondCostsByBundle is null ||
            policy.LevelPurchase.DiamondCostsByBundle.GetValueOrDefault("1") != 100UL ||
            policy.LevelPurchase.DiamondCostsByBundle.GetValueOrDefault("10") != 800UL ||
            policy.LevelPurchase.DiamondCostsByBundle.GetValueOrDefault("30") != 2100UL)
            throw new InvalidDataException("ShrekAcademy level purchase policy violated.");

        if (policy.SeasonRotation is null || !policy.SeasonRotation.LoopTemplates ||
            policy.SeasonRotation.DisplayOnlyDaysDefault < 1 ||
            !DateTimeOffset.TryParse(policy.SeasonRotation.EpochUtcPlus8, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _))
            throw new InvalidDataException("ShrekAcademy season rotation policy violated.");

        if (policy.CreditShop is null ||
            policy.CreditShop.CurrencyRewardType != CreditCurrencyId ||
            policy.CreditShop.CreditItemId != CreditItemId ||
            policy.CreditShop.SlotCount != 6 ||
            policy.CreditShop.MaxRefreshesPerDay == 0 ||
            policy.CreditShop.RefreshDiamondCost == 0)
            throw new InvalidDataException("ShrekAcademy credit shop policy violated.");
    }

    private sealed class SourceDocument
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
        [JsonPropertyName("ruleVersion")] public string? RuleVersion { get; set; }
        [JsonPropertyName("activityDefinitionId")] public uint ActivityDefinitionId { get; set; }
        [JsonPropertyName("creditCurrencyRewardType")] public uint CreditCurrencyRewardType { get; set; }
        [JsonPropertyName("creditItemId")] public uint CreditItemId { get; set; }
        [JsonPropertyName("routeId")] public uint RouteId { get; set; }
        [JsonPropertyName("cashChannelsStripped")] public bool CashChannelsStripped { get; set; }
        [JsonPropertyName("seasons")] public ShrekSeasonRule[]? Seasons { get; set; }
        [JsonPropertyName("levels")] public ShrekLevelRule[]? Levels { get; set; }
        [JsonPropertyName("missions")] public ShrekMissionRule[]? Missions { get; set; }
        [JsonPropertyName("rewardGroupIcons")] public Dictionary<string, uint[]>? RewardGroupIcons { get; set; }
        [JsonPropertyName("rewards")] public ShrekRewardEntryRule[]? Rewards { get; set; }
        [JsonPropertyName("buyLevelTiers")] public ShrekBuyLevelTierRule[]? BuyLevelTiers { get; set; }
        [JsonPropertyName("creditShop")] public ShrekCreditShopRule[]? CreditShop { get; set; }
    }
}
