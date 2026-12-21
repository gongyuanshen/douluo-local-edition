using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Numerics;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Stage.V1;
using DLHH.Protocol.World.V1;

namespace LocalEdition.Server;

public readonly record struct WeekTargetScoreResult(ulong Score, uint ArtifactId, string ArtifactName);

public sealed class WeekTargetScoreCalculator
{
    private sealed record StageChapterIndex(FrozenSet<uint> NormalChapterIds, FrozenSet<uint> EliteChapterIds);

    private static readonly ConcurrentDictionary<string, StageChapterIndex> ChapterCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly WeekTargetCatalog _catalog;
    private readonly StageChapterIndex _chapters;
    private readonly HiddenWeaponSourceCatalog _hiddenWeapons;

    public WeekTargetScoreCalculator(WeekTargetCatalog catalog, string catalogRoot)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogRoot);
        _catalog = catalog;
        _chapters = GetChapterIndex(catalogRoot);
        _hiddenWeapons = new HiddenWeaponSourceCatalog();
    }

    public WeekTargetScoreResult Calculate(EnterWorldResponse world, GetPartnerDevelopmentStateResponse? partners, uint typeId) =>
        typeId switch
        {
            1u => new WeekTargetScoreResult(CalculateEquipmentScore(world), 0u, string.Empty),
            2u => CalculateHiddenWeaponScore(world),
            3u => new WeekTargetScoreResult(CalculateSoulBoneScore(world), 0u, string.Empty),
            4u => new WeekTargetScoreResult(CalculateLeadScore(world, partners), 0u, string.Empty),
            5u => new WeekTargetScoreResult(CalculateNormalStarScore(world), 0u, string.Empty),
            6u => new WeekTargetScoreResult(CalculateEliteStarScore(world), 0u, string.Empty),
            7u => new WeekTargetScoreResult(CalculateForbiddenStarScore(world), 0u, string.Empty),
            _ => throw new InvalidDataException($"Unknown WeekTarget theme type {typeId}.")
        };

    public ulong CalculateEquipmentScore(EnterWorldResponse world)
    {
        var deployed = DeployedHeroIds(world);
        if (deployed.Count == 0) return 0UL;
        ulong best = 0UL;
        foreach (var block in world.Equipment)
        {
            if (block.BaselineChunk is null) continue;
            foreach (var item in block.BaselineChunk.Equipment)
            {
                if (!deployed.Contains(item.OwnerHeroInstanceId)) continue;
                var w = _catalog.ScoreWeightForQuality(item.Quality);
                var strengthen = item.Level > 1u ? (ulong)(item.Level - 1u) : 0UL;
                var refine = (ulong)item.RefineLevel;
                var risingStar = (ulong)item.StarLevel;
                var quench = checked((ulong)item.JewelLevel * 6UL + item.QuenchLevel + item.GodQuenchLevel);
                var score = checked(
                    strengthen * w.Strengthen +
                    refine * w.Refine +
                    risingStar * w.RisingStar +
                    quench * w.Cuilian);
                if (score > best) best = score;
            }
        }
        return best;
    }

    public WeekTargetScoreResult CalculateHiddenWeaponScore(EnterWorldResponse world)
    {
        var mainSlots = MainFormationSlots(world);
        var byInstanceId = new Dictionary<ulong, HiddenWeaponInstance>();
        var equippedIds = new HashSet<ulong>();

        foreach (var block in world.HiddenWeapons)
        {
            if (block.BaselineChunk is not null)
            {
                foreach (var hw in block.BaselineChunk.HiddenWeapons)
                    byInstanceId[hw.HiddenWeaponInstanceId] = hw;
            }
            foreach (var loadout in block.Loadouts)
            {
                if (loadout.HiddenWeaponInstanceId == 0) continue;
                if (loadout.Mode == HiddenWeaponLoadoutMode.Battle)
                {
                    equippedIds.Add(loadout.HiddenWeaponInstanceId);
                }
                else if (loadout.Mode == HiddenWeaponLoadoutMode.Guard &&
                         loadout.Position >= 1u &&
                         loadout.Position <= mainSlots.Count &&
                         mainSlots[(int)loadout.Position - 1] != 0)
                {
                    equippedIds.Add(loadout.HiddenWeaponInstanceId);
                }
            }
        }

        if (equippedIds.Count == 0)
            return new WeekTargetScoreResult(0UL, 0u, string.Empty);

        var hasBest = false;
        ulong bestScore = 0UL;
        uint bestArtifactId = 0u;
        string bestArtifactName = string.Empty;
        ulong bestInstanceId = ulong.MaxValue;

        foreach (var instanceId in equippedIds)
        {
            if (!byInstanceId.TryGetValue(instanceId, out var item)) continue;
            var effectiveId = HiddenWeaponSourceCatalog.EffectiveId(item.HiddenWeaponDefinitionId, item.Stage);
            var def = _hiddenWeapons.Definition(effectiveId);
            var w = _catalog.ScoreWeightForQuality(def.Quality);
            var strengthen = (ulong)item.Level;
            var advance = (ulong)item.Stage;
            var talent = item.Level == 0u ? 0UL : (ulong)_hiddenWeapons.Level(def.UpgradePath, item.Level).MasteryLevel;
            const ulong awakening = 0UL;
            var score = checked(
                strengthen * w.ArtifactStrengthen +
                advance * w.ArtifactAdvance +
                talent * w.ArtifactTalent +
                awakening * w.ArtifactAwakening);

            var better = !hasBest ||
                         score > bestScore ||
                         (score == bestScore && (effectiveId > bestArtifactId ||
                                                 (effectiveId == bestArtifactId && instanceId < bestInstanceId)));
            if (better)
            {
                hasBest = true;
                bestScore = score;
                bestArtifactId = effectiveId;
                bestArtifactName = def.Name;
                bestInstanceId = instanceId;
            }
        }

        return hasBest
            ? new WeekTargetScoreResult(bestScore, bestArtifactId, bestArtifactName)
            : new WeekTargetScoreResult(0UL, 0u, string.Empty);
    }

    public ulong CalculateSoulBoneScore(EnterWorldResponse world)
    {
        var deployed = DeployedHeroIds(world);
        if (deployed.Count == 0) return 0UL;
        ulong best = 0UL;
        foreach (var block in world.SoulBones)
        {
            if (block.BaselineChunk is null) continue;
            foreach (var bone in block.BaselineChunk.SoulBones)
            {
                if (!deployed.Contains(bone.OwnerHeroInstanceId)) continue;
                var w = _catalog.ScoreWeightForQuality(bone.Quality);
                var strengthen = bone.Level > 1u ? (ulong)(bone.Level - 1u) : 0UL;
                var refine = (ulong)bone.RefineLevel;
                var spirit = (ulong)bone.SpiritLevel;
                var score = checked(
                    strengthen * w.GodBoneStrengthen +
                    refine * w.GodBoneRefine +
                    spirit * w.GodBoneSpirit);
                if (score > best) best = score;
            }
        }
        return best;
    }

    public ulong CalculateLeadScore(EnterWorldResponse world, GetPartnerDevelopmentStateResponse? partners)
    {
        var protagonist = world.Heroes
            .Where(b => b.BaselineChunk is not null)
            .SelectMany(b => b.BaselineChunk.Heroes)
            .SingleOrDefault(h => h.HeroInstanceId == 1UL);
        if (protagonist is null) return 0UL;

        var partnerState = partners?.States.SingleOrDefault(s => s.HeroInstanceId == 1UL);
        var w = _catalog.ScoreWeightForQuality(1u);
        var shenmai = (ulong)(world.Divinity?.Baseline?.LitNodeCount ?? 0u);
        var tupo = (ulong)protagonist.BreakthroughLevel;
        var shenci = protagonist.DestinyLevel > 1u ? (ulong)(protagonist.DestinyLevel - 1u) : 0UL;
        var hunge = partnerState is null
            ? 0UL
            : partnerState.SoulGrids.Aggregate(0UL, (sum, grid) => checked(sum + grid.Level));
        var tianqi = (ulong)protagonist.AwakeningLevel;

        return checked(
            shenmai * w.LeadShenmai +
            tupo * w.LeadBreakthrough +
            shenci * w.LeadDestiny +
            hunge * w.LeadSoulGrid +
            tianqi * w.LeadAwakening);
    }

    public ulong CalculateNormalStarScore(EnterWorldResponse world) =>
        SumStageStars(world, _chapters.NormalChapterIds);

    public ulong CalculateEliteStarScore(EnterWorldResponse world) =>
        SumStageStars(world, _chapters.EliteChapterIds);

    public static ulong CalculateForbiddenStarScore(EnterWorldResponse world)
    {
        var baseline = world.ForbiddenLand?.Baseline;
        if (baseline is null) return 0UL;
        if (baseline.TotalStars > 0u) return baseline.TotalStars;
        return baseline.Progress.Aggregate(0UL, (sum, row) => checked(sum + row.MaximumStars));
    }

    private static ulong SumStageStars(EnterWorldResponse world, FrozenSet<uint> chapterIds)
    {
        ulong total = 0UL;
        foreach (var block in world.StageProgress)
        {
            if (block.BaselineChunk is null) continue;
            foreach (var chapter in block.BaselineChunk.Chapters)
            {
                if (!chapterIds.Contains(chapter.ChapterId)) continue;
                total = checked(total + ChapterStars(chapter));
            }
        }
        return total;
    }

    private static uint ChapterStars(ChapterStageProgress chapter) =>
        chapter.Checkpoints.Aggregate(0u, (sum, row) => checked(sum + (uint)BitOperations.PopCount(row.PassedStarMask)));

    private static IReadOnlyList<ulong> MainFormationSlots(EnterWorldResponse world)
    {
        var formation = world.Formation?.Baseline?.Formations.FirstOrDefault();
        return formation is null ? [] : formation.MainHeroInstanceIds;
    }

    private static HashSet<ulong> DeployedHeroIds(EnterWorldResponse world)
    {
        var set = new HashSet<ulong>();
        foreach (var id in MainFormationSlots(world))
        {
            if (id != 0) set.Add(id);
        }
        if (set.Count == 0) set.Add(1UL);
        return set;
    }

    private static StageChapterIndex GetChapterIndex(string catalogRoot)
    {
        var fullRoot = Path.GetFullPath(catalogRoot);
        return ChapterCache.GetOrAdd(fullRoot, static root =>
        {
            var dungeonCatalog = new DungeonCatalog(root);
            var normal = dungeonCatalog.PlayableChapters.Where(c => c.ChapterType == 1).Select(c => c.ChapterId).ToFrozenSet();
            var elite = dungeonCatalog.PlayableChapters.Where(c => c.ChapterType == 2).Select(c => c.ChapterId).ToFrozenSet();
            return new StageChapterIndex(normal, elite);
        });
    }
}
