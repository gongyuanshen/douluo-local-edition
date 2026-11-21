using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Task.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record TaskRewardRule(uint RewardType, uint DefinitionId, ulong Quantity);
public sealed record TaskRewardTier(uint Level, IReadOnlyList<TaskRewardRule> Rewards);
public sealed record TaskRule(TaskDefinition Definition, IReadOnlyList<TaskRewardTier> RewardTiers)
{
    public IReadOnlyList<TaskRewardRule> RewardsAt(uint level) =>
        RewardTiers.Where(tier => tier.Level <= level).MaxBy(tier => tier.Level)?.Rewards
        ?? throw new InvalidDataException($"Task {Definition.DefinitionId} has no source reward tier for frozen level {level}.");
    public bool Eligible(uint level) => level >= Definition.OpenLevel &&
        (Definition.CloseLevel == 0 || level < Definition.CloseLevel);
}

public sealed class TaskCatalog
{
    public const string ForbiddenVersion = "banxia-daily-tasks-v13-forbidden-challenge";
    public const string DungeonVersion = "banxia-daily-tasks-v12-guild-dungeon";
    public const string GuildVersion = "banxia-daily-tasks-v11-guild-flip";
    public const string FriendVersion = "banxia-daily-tasks-v10-friend-energy";
    public const string Version = "banxia-daily-tasks-v9";
    public const string PatrolVersion = "banxia-daily-tasks-v8";
    public const string PatrolManifestSha256 = "02F33562F817E3AB3E07776404233157998775884A6E32DDD542AC424BCE953C";
    public const string ArenaVersion = "banxia-daily-tasks-v7";
    public const string ArenaManifestSha256 = "7624534024DA260E7FC2F8FC4DBC4169D7C4CEE825DACD96053D9F2044048052";
    public const string MidasVersion = "banxia-daily-tasks-v6";
    public const string MidasManifestSha256 = "5159F2A3065305CD4544D4A095AC86F3A3CEF0DAF83FE77D481F451167819470";
    public const string ManifestSha256 = "D661FB08496AAA2E4D3B6012A7E3826EB44CB2191465C738284684F23AC9906B";
    public const string MemoryVersion = "banxia-daily-tasks-v5";
    public const string MemoryManifestSha256 = "D0AB24BFA4D7B4FD4326086E765DEAEDAF02CD04C594AF49D0EB1D9F68B178E0";
    public const string CombatVersion = "banxia-daily-tasks-v4";
    public const string CombatManifestSha256 = "EBF6C35B5C7C2603F25DC8923E065E22A88EB3BE636B4858D8E9DD7A40C32BF2";
    public const string GrowthVersion = "banxia-daily-tasks-v3";
    public const string GrowthManifestSha256 = "ACC5B8EFC7E62DC53AE11985948897EA40514730A90583E9ADB1A065242B3D7A";
    public const string PreviousVersion = "banxia-daily-tasks-v2";
    public const string PreviousManifestSha256 = "6CB684E8F15D7D7B88AE939B38AD116C47E2D94F0598346AA038608B6F14BFE5";
    public const string LegacyVersion = "banxia-daily-tasks-v1";
    public const string LegacyManifestSha256 = "7112108AD3C1226021908AED1915C1D0AD857082F11002B9208E607A65A08B4F";
    public IReadOnlyDictionary<uint, TaskRule> Rules { get; }
    private readonly IReadOnlyList<string> _counterKeys;

    public TaskCatalog(string catalogRoot) : this(catalogRoot, DailyTaskService.ForbiddenCounterVersion) { }

    internal TaskCatalog(string catalogRoot, string counterVersion)
    {
        _counterKeys=DailyTaskService.KeysForVersion(counterVersion);
        var (directory,expectedHash)=counterVersion switch
        {
            DailyTaskService.ForbiddenCounterVersion => ("banxia-task-shenyu-events",ManifestSha256),
            DailyTaskService.DungeonCounterVersion => ("banxia-task-shenyu-events",ManifestSha256),
            DailyTaskService.GuildCounterVersion => ("banxia-task-shenyu-events",ManifestSha256),
            DailyTaskService.FriendCounterVersion => ("banxia-task-shenyu-events",ManifestSha256),
            DailyTaskService.CounterVersion => ("banxia-task-shenyu-events",ManifestSha256),
            DailyTaskService.PatrolCounterVersion => ("banxia-task-patrol-events",PatrolManifestSha256),
            DailyTaskService.ArenaCounterVersion => ("banxia-task-arena-events",ArenaManifestSha256),
            DailyTaskService.MidasCounterVersion => ("banxia-task-midas-events",MidasManifestSha256),
            DailyTaskService.MemoryCounterVersion => ("banxia-task-memory-events",MemoryManifestSha256),
            DailyTaskService.CombatCounterVersion => ("banxia-task-combat-events",CombatManifestSha256),
            DailyTaskService.GrowthCounterVersion => ("banxia-task-growth-events",GrowthManifestSha256),
            DailyTaskService.PreviousCounterVersion => ("banxia-task-events",PreviousManifestSha256),
            _ => throw new InvalidDataException("Task projection has no explicit frozen source for its counter version.")
        };
        var root = Path.Combine(Path.GetFullPath(catalogRoot), directory);
        using var manifest = JsonDocument.Parse(ReadVerified(root, "manifest.json", expectedHash));
        var outputs = manifest.RootElement.GetProperty("outputs");
        using var rules = JsonDocument.Parse(ReadVerified(root, "TaskRules.json", outputs.GetProperty("TaskRules.json").GetString()!));
        ReadVerified(root, "source-audit.json", outputs.GetProperty("source-audit.json").GetString()!);
        Rules = rules.RootElement.GetProperty("definitions").EnumerateArray().Select(row =>
        {
            var fields = row.EnumerateObject().Where(property => property.Name != "rewardTiers")
                .ToDictionary(property => property.Name, property => property.Value);
            var definition = JsonParser.Default.Parse<TaskDefinition>(JsonSerializer.Serialize(fields));
            var tiers = row.GetProperty("rewardTiers").EnumerateArray().Select(tier => new TaskRewardTier(
                tier.GetProperty("level").GetUInt32(), tier.GetProperty("rewards").EnumerateArray().Select(reward =>
                    new TaskRewardRule(reward.GetProperty("rewardType").GetUInt32(), reward.GetProperty("definitionId").GetUInt32(),
                        reward.GetProperty("quantity").GetUInt64())).ToArray())).ToArray();
            return new TaskRule(definition, tiers);
        }).ToDictionary(rule => rule.Definition.DefinitionId);
    }

    public static bool Published(TaskRule rule) => rule.Definition.GroupType == 2 ||
        rule.Definition.GroupType == 1 && DailyTaskService.ForbiddenCounterKeys.Contains(rule.Definition.CounterKey);

    public IEnumerable<TaskRule> Daily(uint level) => Rules.Values.Where(rule =>
        rule.Definition.GroupType == 1 && Published(rule) && _counterKeys.Contains(rule.Definition.CounterKey) && rule.Eligible(level));

    public ulong Score(DailyTaskState state) => state.ClaimedDefinitionIds.Select(id => Rules[id])
        .Where(rule => rule.Definition.GroupType == 1).SelectMany(rule => rule.RewardsAt(state.LevelAtReset))
        .Where(reward => reward.RewardType == 6).Aggregate(0uL, (sum, reward) => checked(sum + reward.Quantity));

    // Source consistency is checked at the task-domain boundary; LocalStore only checks basic shape.
    public void ValidateState(DailyTaskState state)
    {
        DailyTaskService.ValidateState(state);
        foreach (var id in state.ClaimedDefinitionIds)
        {
            if (!Rules.TryGetValue(id, out var rule) || !Published(rule) || !(rule.Definition.GroupType==2 || rule.Definition.GroupType==1 && _counterKeys.Contains(rule.Definition.CounterKey)) || !rule.Eligible(state.LevelAtReset) ||
                rule.Definition.GroupType == 1 && !DailyTaskService.KeysForVersion(state.CounterRuleVersion).Contains(rule.Definition.CounterKey))
                throw new InvalidDataException($"Claimed task {id} is not published for frozen level {state.LevelAtReset}.");
            if (rule.Definition.GroupType == 1 && state.Counters[rule.Definition.CounterKey] < rule.Definition.Target)
                throw new InvalidDataException($"Claimed task {id} has less real progress than its source target.");
        }
        var score = Score(state);
        if (state.ClaimedDefinitionIds.Any(id => Rules[id].Definition.GroupType == 2 && Rules[id].Definition.Target > score))
            throw new InvalidDataException("A claimed score box exceeds the score earned from claimed daily tasks.");
    }

    public static void ValidateOperationSource(OperationRecord operation, ushort? command = null)
    {
        if (command == (ushort)DLHH.Protocol.Boot.V1.CommandId.ClaimTaskReward)
        {
            if (operation.TaskRuleVersion is null || operation.TaskSourceSha256 is null)
                throw new InvalidDataException("A native task claim requires its complete published rules source.");
            var claim = ClaimTaskRewardResponse.Parser.ParseFrom(operation.Response);
            if ((claim.DefinitionId == 20) != (operation.TaskRuleVersion == ForbiddenVersion) ||
                claim.DefinitionId == 20 && (operation.TaskSourceSha256 != ManifestSha256 || claim.Grant is null ||
                    claim.Grant.Rewards.Count != 1 || claim.Grant.Rewards[0].RewardType != 4 || claim.Grant.Rewards[0].Quantity != 1 ||
                    claim.Grant.Rewards[0].DefinitionId is not (40038 or 40039 or 40040)))
                throw new InvalidDataException("Task20 requires the exact published Forbidden challenge source and original equipment chest reward.");
            if (claim.DefinitionId == 100 && (operation.TaskRuleVersion != FriendVersion || operation.TaskSourceSha256 != ManifestSha256))
                throw new InvalidDataException("Task100 requires the explicit approved real-friend-gift source.");
            if (claim.DefinitionId == 230 && (operation.TaskRuleVersion != GuildVersion || operation.TaskSourceSha256 != ManifestSha256))
                throw new InvalidDataException("Task230 requires the explicit real guild Deal and promotion83 reward source.");
            if (claim.DefinitionId == 240 && (operation.TaskRuleVersion != DungeonVersion || operation.TaskSourceSha256 != ManifestSha256 ||
                claim.Grant is null || claim.Grant.Rewards.Count != 1 || claim.Grant.Rewards[0].RewardType != 83 ||
                claim.Grant.Rewards[0].DefinitionId != 0 || claim.Grant.Rewards[0].Quantity != 80))
                throw new InvalidDataException("Task240 requires the exact real guild dungeon source and original80 promotion83 reward.");
            if (claim.DefinitionId is 40 or 190 && !IsCombatSource(operation) || claim.DefinitionId==200 &&
                !IsMemorySource(operation) || claim.DefinitionId==220 &&
                !IsMidasSource(operation) || claim.DefinitionId==30 &&
                !((operation.TaskRuleVersion == Version && operation.TaskSourceSha256 == ManifestSha256) ||
                 (operation.TaskRuleVersion == PatrolVersion && operation.TaskSourceSha256 == PatrolManifestSha256) ||
                 (operation.TaskRuleVersion == ArenaVersion && operation.TaskSourceSha256 == ArenaManifestSha256)) ||
                claim.DefinitionId is 170 or 171 or 180 or 181 && !((operation.TaskRuleVersion == Version && operation.TaskSourceSha256 == ManifestSha256)||(operation.TaskRuleVersion == PatrolVersion && operation.TaskSourceSha256 == PatrolManifestSha256)) ||
                claim.DefinitionId==210 && (operation.TaskRuleVersion != Version || operation.TaskSourceSha256 != ManifestSha256))
                throw new InvalidDataException("Combat/memory task claims require their historically published exact rules source.");
        }
        if (operation.TaskRuleVersion is null && operation.TaskSourceSha256 is null) return;
        if (!(operation.TaskRuleVersion == ForbiddenVersion && operation.TaskSourceSha256 == ManifestSha256 && command == (ushort)DLHH.Protocol.Boot.V1.CommandId.ClaimTaskReward) &&
            !(operation.TaskRuleVersion == DungeonVersion && operation.TaskSourceSha256 == ManifestSha256) &&
            !(operation.TaskRuleVersion == GuildVersion && operation.TaskSourceSha256 == ManifestSha256) &&
            !(operation.TaskRuleVersion == FriendVersion && operation.TaskSourceSha256 == ManifestSha256) &&
            !(operation.TaskRuleVersion == Version && operation.TaskSourceSha256 == ManifestSha256) &&
            !(operation.TaskRuleVersion == PatrolVersion && operation.TaskSourceSha256 == PatrolManifestSha256) &&
            !(operation.TaskRuleVersion == ArenaVersion && operation.TaskSourceSha256 == ArenaManifestSha256) &&
            !(operation.TaskRuleVersion == MidasVersion && operation.TaskSourceSha256 == MidasManifestSha256) &&
            !(operation.TaskRuleVersion == MemoryVersion && operation.TaskSourceSha256 == MemoryManifestSha256) &&
            !(operation.TaskRuleVersion == CombatVersion && operation.TaskSourceSha256 == CombatManifestSha256) &&
            !(operation.TaskRuleVersion == GrowthVersion && operation.TaskSourceSha256 == GrowthManifestSha256) &&
            !(operation.TaskRuleVersion == PreviousVersion && operation.TaskSourceSha256 == PreviousManifestSha256) &&
            !(operation.TaskRuleVersion == LegacyVersion && operation.TaskSourceSha256 == LegacyManifestSha256))
            throw new InvalidDataException("Task operation has an unknown or incomplete rules source.");
    }

    public static bool IsCombatSource(OperationRecord operation)=>
        IsMemorySource(operation) ||
        operation.TaskRuleVersion==CombatVersion && operation.TaskSourceSha256==CombatManifestSha256;

    public static bool IsArenaSource(OperationRecord operation)=>
        operation.TaskRuleVersion==Version && operation.TaskSourceSha256==ManifestSha256 ||
        operation.TaskRuleVersion==PatrolVersion && operation.TaskSourceSha256==PatrolManifestSha256 ||
        operation.TaskRuleVersion==ArenaVersion && operation.TaskSourceSha256==ArenaManifestSha256;

    public static bool IsMidasSource(OperationRecord operation)=>
        IsArenaSource(operation) ||
        operation.TaskRuleVersion==MidasVersion && operation.TaskSourceSha256==MidasManifestSha256;

    public static bool IsMemorySource(OperationRecord operation)=>
        IsMidasSource(operation) ||
        operation.TaskRuleVersion==MemoryVersion && operation.TaskSourceSha256==MemoryManifestSha256;

    private static byte[] ReadVerified(string root, string name, string expected)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Task catalog {name} does not match its explicitly selected frozen source.");
        return bytes;
    }
}
