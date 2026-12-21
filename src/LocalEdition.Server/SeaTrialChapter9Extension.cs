using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Resource.V1;

namespace LocalEdition.Server;

public sealed record SeaTrialChapter9StageSpec(
    uint StageId,
    uint ChapterId,
    uint ChapterOrder,
    uint StageOrder,
    uint? PreviousStageId,
    uint TemplateStageId,
    uint SourceFormationId,
    string DisplayName,
    string Dialog,
    bool HasStageDescription,
    uint HpNumerator,
    uint HpDenominator,
    uint AtkNumerator,
    uint AtkDenominator,
    uint DefNumerator,
    uint DefDenominator,
    bool RemoveStunImmunity,
    bool ImmuneAllNegativeEffects,
    string EnvironmentRule,
    IReadOnlyList<string> Objectives,
    IReadOnlyList<ResourceRewardSummary> Targets);

public static class SeaTrialChapter9Extension
{
    public const string Schema = "sea-trial-chapter9-v1";
    public const string LocalRuleVersion = "local-sea-trial-chapter9-v1";
    public const string Sha256 = "57235584DC1433A35B5E86270256BC5A419E66D07EDA3967A93185F98435682E";
    public const uint ChapterId = 17010;
    public const uint PreviousChapterId = 17008;
    public const uint Stage1EnvironmentSourceDefId = 400171;
    public const ulong Stage5DamageCap = 500_000_000uL;

    public static IReadOnlyList<uint> StageIds { get; } = [601001u, 601002u, 601003u, 601004u, 601005u, 601006u, 601007u];
    public static IReadOnlyList<SeaTrialChapter9StageSpec> Specs { get; } = Load();

    public static bool IsChapter(uint chapterId) => chapterId == ChapterId;
    public static bool IsStage(uint stageId) => stageId is >= 601001 and <= 601007;
    public static uint? PreviousChapter(uint chapterId) => chapterId switch
    {
        17001 => null,
        >= 17002 and <= 17008 => chapterId - 1,
        ChapterId => PreviousChapterId,
        _ => throw new InvalidDataException("Unknown SeaTrial chapter ID: " + chapterId)
    };

    public static IReadOnlyList<BattleCombatant> ScaleEnemies(SeaTrialChapter9StageSpec spec, IReadOnlyList<BattleCombatant> templateEnemies)
    {
        if (templateEnemies.Count != 6)
            throw new InvalidDataException($"SeaTrial chapter 9 stage {spec.StageId} template must have 6 enemies.");
        var result = new BattleCombatant[templateEnemies.Count];
        for (var i = 0; i < templateEnemies.Count; i++)
        {
            var source = templateEnemies[i];
            var hero = source.Hero.Clone();
            hero.Health = ScaleCeil(hero.Health, spec.HpNumerator, spec.HpDenominator);
            hero.Attack = ScaleCeil(hero.Attack, spec.AtkNumerator, spec.AtkDenominator);
            hero.PhysicalDefense = ScaleCeil(hero.PhysicalDefense, spec.DefNumerator, spec.DefDenominator);
            hero.MagicDefense = ScaleCeil(hero.MagicDefense, spec.DefNumerator, spec.DefDenominator);
            var immunities = spec.RemoveStunImmunity
                ? source.EffectImmunities.Where(effect => effect != BattleEffectType.Stun).ToArray()
                : source.EffectImmunities.ToArray();
            result[i] = source with { Hero = hero, EffectImmunities = immunities };
        }
        return result;
    }

    public static uint EvaluateStarMask(uint stageId, uint rounds, int aliveCount, int deathCount,
        ulong totalFriendHp, ulong totalFriendMaxHp, uint maxEnemyStunnedRounds)
    {
        if (totalFriendMaxHp == 0)
            throw new InvalidDataException("SeaTrial star evaluation requires positive friend max HP.");
        return stageId switch
        {
            601001 => 1u | (rounds <= 5 ? 2u : 0u) | ((UInt128)totalFriendHp * 100u > (UInt128)totalFriendMaxHp * 80u ? 4u : 0u),
            601002 => 1u | (rounds <= 3 ? 2u : 0u) | ((UInt128)totalFriendHp * 100u >= (UInt128)totalFriendMaxHp * 80u ? 4u : 0u),
            601003 => 1u | (aliveCount == 1 ? 2u : 0u) | (maxEnemyStunnedRounds >= 3 ? 4u : 0u),
            601004 => 1u | (aliveCount == 2 ? 2u : 0u) | (rounds <= 5 ? 4u : 0u),
            601005 => 1u | (aliveCount == 3 ? 2u : 0u) | (rounds <= 5 ? 4u : 0u),
            601006 => 1u | (deathCount == 0 ? 2u : 0u) | (rounds <= 5 ? 4u : 0u),
            601007 => 1u | (aliveCount == 4 ? 2u : 0u) | (rounds <= 3 ? 4u : 0u),
            _ => throw new InvalidDataException("Not a SeaTrial chapter 9 stage: " + stageId)
        };
    }

    private static ulong ScaleCeil(ulong value, uint numerator, uint denominator)
    {
        if (denominator == 0 || numerator == 0)
            throw new InvalidDataException("SeaTrial chapter 9 scaling ratio must be positive.");
        return checked((ulong)(((UInt128)value * numerator + denominator - 1u) / denominator));
    }

    private static IReadOnlyList<SeaTrialChapter9StageSpec> Load()
    {
        using var stream = typeof(SeaTrialChapter9Extension).Assembly.GetManifestResourceStream("SeaTrialChapter9.source.json")
            ?? throw new InvalidDataException("Missing embedded SeaTrial chapter 9 rules.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Sha256)
            throw new InvalidDataException("SeaTrial chapter 9 source SHA-256 mismatch.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != Schema ||
            root.GetProperty("localRuleVersion").GetString() != LocalRuleVersion ||
            root.GetProperty("chapter").GetProperty("chapterId").GetUInt32() != ChapterId)
            throw new InvalidDataException("SeaTrial chapter 9 schema or chapter identity invalid.");
        var specs = root.GetProperty("stages").EnumerateArray().Select(row => new SeaTrialChapter9StageSpec(
            StageId: row.GetProperty("stageId").GetUInt32(),
            ChapterId: row.GetProperty("chapterId").GetUInt32(),
            ChapterOrder: row.GetProperty("chapterOrder").GetUInt32(),
            StageOrder: row.GetProperty("stageOrder").GetUInt32(),
            PreviousStageId: row.GetProperty("previousStageId").ValueKind == JsonValueKind.Null ? null : row.GetProperty("previousStageId").GetUInt32(),
            TemplateStageId: row.GetProperty("templateStageId").GetUInt32(),
            SourceFormationId: row.GetProperty("sourceFormationId").GetUInt32(),
            DisplayName: row.GetProperty("displayName").GetString()!,
            Dialog: row.GetProperty("dialog").GetString()!,
            HasStageDescription: row.GetProperty("hasStageDescription").GetBoolean(),
            HpNumerator: row.GetProperty("hpNumerator").GetUInt32(),
            HpDenominator: row.GetProperty("hpDenominator").GetUInt32(),
            AtkNumerator: row.GetProperty("atkNumerator").GetUInt32(),
            AtkDenominator: row.GetProperty("atkDenominator").GetUInt32(),
            DefNumerator: row.GetProperty("defNumerator").GetUInt32(),
            DefDenominator: row.GetProperty("defDenominator").GetUInt32(),
            RemoveStunImmunity: row.GetProperty("removeStunImmunity").GetBoolean(),
            ImmuneAllNegativeEffects: row.GetProperty("immuneAllNegativeEffects").GetBoolean(),
            EnvironmentRule: row.GetProperty("environmentRule").GetString()!,
            Objectives: row.GetProperty("objectives").EnumerateArray().Select(item => item.GetString()!).ToArray(),
            Targets: row.GetProperty("targets").EnumerateArray().Select(item => new ResourceRewardSummary
            {
                RewardType = item.GetProperty("sourceRewardType").GetUInt32() == 51 ? 95 : item.GetProperty("sourceRewardType").GetUInt32(),
                DefinitionId = item.GetProperty("definitionId").GetUInt32(),
                Quantity = item.GetProperty("quantity").GetUInt64()
            }).ToArray())).ToArray();

        if (!specs.Select(item => item.StageId).SequenceEqual(StageIds) ||
            specs.Any(item => item.ChapterId != ChapterId || item.ChapterOrder != 9 || item.Targets.Count != 3 || item.Objectives.Count != 3))
            throw new InvalidDataException("SeaTrial chapter 9 stage closure is incomplete.");
        return specs;
    }
}
