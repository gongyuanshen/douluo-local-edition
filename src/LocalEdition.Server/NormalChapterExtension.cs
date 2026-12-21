using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dungeon.V1;

namespace LocalEdition.Server;

internal static class NormalChapterExtension
{
    internal const string Version = "normal-chapters-175-200-v1";
    internal const string Sha256 = "04309A259826D64DAD6528F38E03A46EB7299C3D4ECEC5A32DBC551F680AD9CE";
    private static readonly JsonElement Source = Load();

    internal static bool IsChapter(uint id) => id is >= 11175 and <= 11200;
    internal static bool IsStage(uint id) => id / 100 is >= 175 and <= 200 && id % 100 is >= 1 and <= 10;
    internal static string DropSource(uint stageId) => IsStage(stageId) ? Sha256 : NormalDropCatalog.ManifestSha256;
    internal static string DropSource(AdvanceDungeonSweepResponse response) =>
        response.Runs.Any(run => IsStage(run.StageId)) ? Sha256 : NormalDropCatalog.ManifestSha256;

    private static JsonElement Load()
    {
        using var source = typeof(NormalChapterExtension).Assembly.GetManifestResourceStream("NormalChapters.extension.json")
            ?? throw new InvalidDataException("Missing embedded normal chapter 175–200 rules.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Sha256)
            throw new InvalidDataException("Normal chapter 175–200 source hash mismatch.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != Version ||
            root.GetProperty("chapters").GetArrayLength() != 26 || root.GetProperty("stages").GetArrayLength() != 260 ||
            root.GetProperty("rewardPreviews").GetArrayLength() != 468 || root.GetProperty("monsters").GetArrayLength() != 24 ||
            root.GetProperty("encounters").GetArrayLength() != 260 || root.GetProperty("normalDrops").GetArrayLength() != 260 ||
            root.GetProperty("starBoxes").GetArrayLength() != 78 || root.GetProperty("mapBoxes").GetArrayLength() != 78)
            throw new InvalidDataException("Normal chapter 175–200 source is incomplete.");
        return root.Clone();
    }

    internal static JsonElement.ArrayEnumerator Rows(string name) => Source.GetProperty(name).EnumerateArray();

    internal static void AppendTo(ClientGameCatalog game)
    {
        // Offsets in the sidecar count only the appended rows. Do not shift old chapter or preview ranges.
        var stageBase = checked((uint)game.Stages.Count);
        var previewBase = checked((uint)game.RewardPreviews.Count);
        foreach (var row in Rows("chapters"))
        {
            var chapter = ClientChapterDefinition.Parser.ParseJson(row.GetRawText());
            chapter.StageStart = checked(stageBase + chapter.StageStart);
            game.Chapters.Add(chapter);
        }
        foreach (var row in Rows("stages"))
        {
            var stage = ClientStageDefinition.Parser.ParseJson(row.GetRawText());
            stage.PreviewStart = checked(previewBase + stage.PreviewStart);
            game.Stages.Add(stage);
        }
        foreach (var row in Rows("rewardPreviews"))
            game.RewardPreviews.Add(ClientRewardPreview.Parser.ParseJson(row.GetRawText()));
    }
}
