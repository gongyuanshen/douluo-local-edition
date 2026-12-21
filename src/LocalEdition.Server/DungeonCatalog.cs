using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;

namespace LocalEdition.Server;

public sealed class DungeonCatalog
{
    public const string MapBoxVersion = "banxia-map-boxes-v1";
    public const string MapBoxManifestSha256 = "F0EDAA245D71D6602C35B9D71EC6A30856AF5242B2CF6CEF69E4A9116389A35D";
    public string CatalogRoot { get; }
    public BanxiaResourceCatalog Resources { get; }
    public NormalDropCatalog NormalDrops { get; }
    public DungeonEnemyCatalog Enemies { get; }
    public EliteDungeonCatalog Elite { get; }
    public MemoryDungeonCatalog Memory { get; }
    public ClientGameCatalog Game { get; }
    public ClientChapterDefinition Chapter { get; }
    public IReadOnlyList<ClientStageDefinition> Stages { get; }
    public PlayerExperienceCatalog Experience { get; }
    public IReadOnlyList<DungeonBoxRule> StarBoxes { get; }
    public IReadOnlyList<ClientChapterDefinition> Chapters { get; }
    public IReadOnlyList<ClientChapterDefinition> PlayableChapters { get; }
    public IReadOnlyList<ClientStageDefinition> NormalStages { get; }
    public IReadOnlyList<DungeonBoxRule> MapBoxes { get; }
    private readonly Dictionary<uint, DungeonBoxRule[]> _starBoxes;
    private readonly Dictionary<uint, DungeonBoxRule[]> _mapBoxes;
    private readonly Dictionary<uint, (ulong Stamina, ulong Energy)> _levelBonuses;
    private readonly Dictionary<uint, ClientChapterDefinition> _chapters;
    private readonly Dictionary<uint, ClientStageDefinition[]> _chapterStages;
    private readonly Dictionary<uint, ClientStageDefinition> _stages;
    private readonly Dictionary<uint, uint?> _previousStage;

    public DungeonCatalog(string catalogRoot)
    {
        CatalogRoot = Path.GetFullPath(catalogRoot);
        Resources = new BanxiaResourceCatalog(CatalogRoot);
        NormalDrops = new NormalDropCatalog(CatalogRoot);
        Enemies = new DungeonEnemyCatalog(CatalogRoot);
        Elite = new EliteDungeonCatalog(CatalogRoot, Enemies);
        Memory = new MemoryDungeonCatalog(CatalogRoot, Enemies, Elite);
        var game = Game = ClientGameCatalog.Parser.ParseFrom(Resources.ReadCatalog("GameCatalog.bytes"));
        NormalChapterExtension.AppendTo(game);
        EliteChapterExtension.AppendTo(game);
        Chapter = game.Chapters.Single(chapter => chapter.ChapterId == 11001);
        _chapters = game.Chapters.Where(chapter => chapter.ChapterType == 1).Concat(Elite.Chapters).Concat(Memory.Chapters).ToDictionary(chapter => chapter.ChapterId);
        PlayableChapters = _chapters.Values.OrderBy(chapter => chapter.ChapterType).ThenBy(chapter => chapter.DisplayOrder).ToArray();
        Chapters = PlayableChapters.Where(chapter => chapter.ChapterType == 1).ToArray();
        _chapterStages = _chapters.Values.ToDictionary(chapter => chapter.ChapterId,
            chapter => chapter.ChapterType switch
            {
                1 => game.Stages.Where(stage => stage.ChapterId == chapter.ChapterId && stage.StageType == 1).ToArray(),
                2 => Elite.Stages.Where(stage => stage.ChapterId == chapter.ChapterId).ToArray(),
                4 => Memory.Stages.Where(stage => stage.ChapterId == chapter.ChapterId).ToArray(),
                _ => throw new InvalidDataException("Playable dungeon chapter has an unsupported source type.")
            });
        var ordered = PlayableChapters
            .SelectMany(chapter => _chapterStages[chapter.ChapterId]).ToArray();
        _stages = ordered.ToDictionary(stage => stage.StageId);
        NormalStages = ordered.Where(stage => stage.StageType == 1).ToArray();
        _previousStage = ordered.Where(stage => stage.StageType != 4).GroupBy(stage => stage.StageType).SelectMany(group => group.Select((stage, index) => (stage.StageId, Previous: index == 0 ? (uint?)null : group.ElementAt(index - 1).StageId)))
            .ToDictionary(row => row.StageId, row => row.Previous);
        foreach (var chapter in Memory.Chapters)
        {
            uint? previous = chapter.ParentChapterId == 0 ? null : _chapterStages[chapter.ParentChapterId][^1].StageId;
            foreach (var stage in _chapterStages[chapter.ChapterId])
            {
                _previousStage.Add(stage.StageId, previous);
                previous = stage.StageId;
            }
        }
        Stages = _chapterStages[Chapter.ChapterId];
        Experience = PlayerExperienceCatalog.Parser.ParseFrom(Resources.ReadCatalog("PlayerExperienceCatalog.bytes"));
        using var levels = JsonDocument.Parse(ReadVerified(catalogRoot, "player-levelup-catalog.json",
            "EEF4AE8BF8B66594355126C345627B1EF4DF8F37B8A69EC5F9654A5744BC6292"));
        _levelBonuses = levels.RootElement.GetProperty("levels").EnumerateArray().ToDictionary(
            row => row.GetProperty("level").GetUInt32(),
            row => (row.GetProperty("staminaIncrease").GetUInt64(), row.GetProperty("energyIncrease").GetUInt64()));
        using var boxes = JsonDocument.Parse(Resources.ReadCatalog("DungeonStarBoxes.json"));
        _starBoxes = boxes.RootElement.EnumerateArray().Concat(NormalChapterExtension.Rows("starBoxes")).Select(row => new DungeonBoxRule
        {
            Kind = DungeonBoxKind.ChapterStar,
            ChapterId = row.GetProperty("chapter_id").GetUInt32(),
            Tier = row.GetProperty("tier").GetUInt32(),
            RequiredStars = row.GetProperty("required_stars").GetUInt32(),
            Rewards = { row.GetProperty("rewards").EnumerateArray().Select(reward => new DungeonRewardSummary
            {
                RewardType = reward.GetProperty("reward_type").GetUInt32(),
                DefinitionId = reward.GetProperty("definition_id").GetUInt32(),
                Quantity = reward.GetProperty("quantity").GetUInt64()
            }) }
        }).GroupBy(box => box.ChapterId).ToDictionary(group => group.Key, group => group.ToArray());
        StarBoxes = _starBoxes[Chapter.ChapterId];
        foreach (var group in Elite.StarBoxes.GroupBy(box => box.ChapterId)) _starBoxes.Add(group.Key, group.ToArray());
        foreach (var chapter in Memory.Chapters) _starBoxes.Add(chapter.ChapterId, []);
        var mapRoot = Path.Combine(CatalogRoot, "banxia-map-boxes");
        using var mapManifest = JsonDocument.Parse(ReadVerified(mapRoot, "manifest.json", MapBoxManifestSha256));
        using var mapRows = JsonDocument.Parse(ReadVerified(mapRoot, "MapBoxes.json",
            mapManifest.RootElement.GetProperty("outputs").GetProperty("MapBoxes.json").GetString()!.ToUpperInvariant()));
        MapBoxes = mapRows.RootElement.EnumerateArray().Concat(NormalChapterExtension.Rows("mapBoxes")).Select(row => new DungeonBoxRule
        {
            Kind = DungeonBoxKind.Checkpoint,
            ChapterId = row.GetProperty("chapter_id").GetUInt32(),
            StageId = row.GetProperty("stage_id").GetUInt32(),
            Rewards = { row.GetProperty("rewards").EnumerateArray().Select(reward => new DungeonRewardSummary
            {
                RewardType = reward.GetProperty("reward_type").GetUInt32(),
                DefinitionId = reward.GetProperty("definition_id").GetUInt32(),
                Quantity = reward.GetProperty("quantity").GetUInt64()
            }) }
        }).ToArray();
        _mapBoxes = PlayableChapters.ToDictionary(chapter => chapter.ChapterId,
            chapter => MapBoxes.Concat(Elite.MapBoxes).Concat(Memory.MapBoxes).Where(box => box.ChapterId == chapter.ChapterId).ToArray());
        if (Chapters.Count != 200 || NormalStages.Count != 1985 || PreviousStage(17501) != 17410 ||
            Chapters.Where(row => NormalChapterExtension.IsChapter(row.ChapterId)).Any(row =>
                _chapterStages[row.ChapterId].Length != 10 || _mapBoxes[row.ChapterId].Length != 3 || _starBoxes[row.ChapterId].Length != 3) ||
            Elite.Chapters.Count != 128 || Elite.Stages.Count != 512 || PreviousStage(108501) != 108404 ||
            Elite.Chapters.Where(row => EliteChapterExtension.IsChapter(row.ChapterId)).Any(row =>
                _chapterStages[row.ChapterId].Length != 4 || _mapBoxes[row.ChapterId].Length != 1 || _starBoxes[row.ChapterId].Length != 3))
            throw new InvalidDataException("Normal chapters 175–200 or Elite chapters 85–128 are disconnected or missing stages or boxes.");
    }

    public (ulong Stamina, ulong Energy) LevelBonus(uint level) => _levelBonuses[level];
    public ClientChapterDefinition GetChapter(uint chapterId) => _chapters[chapterId];
    public IReadOnlyList<ClientStageDefinition> StagesForChapter(uint chapterId) => _chapterStages[chapterId];
    public ClientStageDefinition GetStage(uint stageId) => _stages[stageId];
    public bool ContainsChapter(uint chapterId) => _chapters.ContainsKey(chapterId);
    public bool ContainsStage(uint stageId) => _stages.ContainsKey(stageId);
    public uint? PreviousStage(uint stageId) => _previousStage[stageId];
    public IReadOnlyList<DungeonBoxRule> StarBoxesForChapter(uint chapterId) => _starBoxes[chapterId];
    public IReadOnlyList<DungeonBoxRule> MapBoxesForChapter(uint chapterId) => _mapBoxes[chapterId];

    public static void ValidateMapBoxOperationSource(OperationRecord operation)
    {
        if (operation.MapBoxRuleVersion is null && operation.MapBoxSourceSha256 is null) return;
        if (operation.MapBoxRuleVersion == NormalChapterExtension.Version && operation.MapBoxSourceSha256 == NormalChapterExtension.Sha256) return;
        if (operation.MapBoxRuleVersion != MapBoxVersion || operation.MapBoxSourceSha256 != MapBoxManifestSha256)
            throw new InvalidDataException("Map-box operation has an unknown or incomplete source receipt.");
    }

    private static byte[] ReadVerified(string root, string name, string expectedSha256)
    {
        var bytes = File.ReadAllBytes(Path.Combine(root, name));
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(expectedSha256, StringComparison.Ordinal))
            throw new InvalidDataException($"Dungeon catalog {name} does not match the verified source.");
        return bytes;
    }
}
