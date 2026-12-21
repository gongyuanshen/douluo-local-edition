using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Catalog.V1;

namespace LocalEdition.Server;

internal static class EliteChapterExtension
{
    internal const string Version = "elite-chapters-85-128-v1";
    internal const string Sha256 = "2DE718613F9B8AC49C0AB75C7E7806A21A9DA7FB6818255502854915D9FB1D1A";
    internal const uint FirstChapterId = 12085;
    internal const uint LastChapterId = 12128;
    internal const uint FirstStageId = 108501;
    internal const uint LastStageId = 112804;
    internal const uint FirstFoeId = 500353;
    internal const uint LastFoeId = 500484;
    private static readonly JsonElement Source = Load();

    internal static bool IsChapter(uint id) => id is >= FirstChapterId and <= LastChapterId;
    internal static bool IsStage(uint id) => id / 100 is >= 1085 and <= 1128 && id % 100 is >= 1 and <= 4;
    internal static bool IsFoe(uint id) => id is >= FirstFoeId and <= LastFoeId;
    internal static string SourceSha(uint stageId) => IsStage(stageId) ? Sha256 : EliteDungeonCatalog.ManifestSha256;
    internal static string FoeSourceSha(uint foeId) => IsFoe(foeId) ? Sha256 : FoeInvasionBattleCatalog.SourceSha256;
    internal static bool IsAcceptedEliteSource(string? sha) => sha == EliteDungeonCatalog.ManifestSha256 || sha == Sha256;
    internal static bool IsAcceptedFoeSource(string? sha) => sha == FoeInvasionBattleCatalog.SourceSha256 || sha == Sha256;

    private static JsonElement Load()
    {
        using var source = typeof(EliteChapterExtension).Assembly.GetManifestResourceStream("EliteChapters.extension.json")
            ?? throw new InvalidDataException("Missing embedded elite chapter 85–128 rules.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)) != Sha256)
            throw new InvalidDataException("Elite chapter 85–128 source hash mismatch.");
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.GetProperty("schema").GetString() != Version ||
            root.GetProperty("chapters").GetArrayLength() != 44 ||
            root.GetProperty("stages").GetArrayLength() != 176 ||
            root.GetProperty("rewardPreviews").GetArrayLength() != 352 ||
            root.GetProperty("encounters").GetArrayLength() != 176 ||
            root.GetProperty("drops").GetArrayLength() != 176 ||
            root.GetProperty("starBoxes").GetArrayLength() != 132 ||
            root.GetProperty("mapBoxes").GetArrayLength() != 44 ||
            root.GetProperty("foes").GetArrayLength() != 132)
            throw new InvalidDataException("Elite chapter 85–128 source is incomplete.");
        return root.Clone();
    }

    internal static JsonElement.ArrayEnumerator Rows(string name) => Source.GetProperty(name).EnumerateArray();

    internal static void AppendTo(ClientGameCatalog game)
    {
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
            if (stage.DailyLimit != 5)
                throw new InvalidDataException($"Elite extension stage {stage.StageId} daily limit must remain 5.");
            stage.PreviewStart = checked(previewBase + stage.PreviewStart);
            game.Stages.Add(stage);
        }
        foreach (var row in Rows("rewardPreviews"))
            game.RewardPreviews.Add(ClientRewardPreview.Parser.ParseJson(row.GetRawText()));
    }
}
