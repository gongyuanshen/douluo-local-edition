using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public const string MaterialDropFeature = "normal-material-drops-v1";

    public GetFeatureViewResponse MaterialDrops(ulong accountId, GetFeatureViewRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.Feature != MaterialDropFeature ||
            !uint.TryParse(request.View, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) ||
            !_itemIds.Contains(itemId) ||
            !wire.SequenceEqual(new GetFeatureViewRequest { Feature = MaterialDropFeature, View = itemId.ToString(CultureInfo.InvariantCulture) }.ToByteArray()))
            throw new CommandRejectedException(ResultCode.BadPayload, "普通关卡查询需要有效的材料编号。");

        // ReadRole and CurrentChapter settle recovery and daily limits on a detached snapshot only.
        var (_, world) = ReadRole(_store.Read(), accountId);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(checked((long)world.Ready.ServerTimeMs));
        var stamina = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 5).Balance;
        var material = itemId == _catalog.Game.BreakthroughStoneItemId ||
            _growth.Partners.Definitions.Any(hero => hero.FragmentId == itemId) ||
            _catalog.Game.EquipmentDefinitions.Any(equipment => equipment.FragmentItemId == itemId);
        var stages = _catalog.NormalStages.Where(stage => material && _catalog.NormalDrops.DropsItem(stage.StageId, itemId)).Select(stage =>
        {
            var chapter = CurrentChapter(world, stage.ChapterId, now);
            var progress = chapter.Checkpoints.SingleOrDefault(row => row.StageId == stage.StageId);
            return new
            {
                stageId = stage.StageId, chapterId = stage.ChapterId,
                minimumLevel = Math.Max(stage.MinimumPlayerLevel, _catalog.GetChapter(stage.ChapterId).MinimumPlayerLevel),
                previous = _catalog.PreviousStage(stage.StageId), unlocked = IsUnlocked(world, stage),
                threeStars = progress?.PassedStarMask == 7, cost = stage.StaminaCost,
                remaining = progress is null ? stage.DailyLimit : checked(stage.DailyLimit - progress.UsedCount)
            };
        });
        return new GetFeatureViewResponse
        {
            ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new { itemId, stamina, stages }))
        };
    }
}
