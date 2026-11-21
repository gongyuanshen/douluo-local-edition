using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonChapterRewardService
{
    private static object RewardJson(ResourceRewardSummary row)=>new { reward_type=row.RewardType,definition_id=row.DefinitionId,quantity=row.Quantity };
    public GuildFeatureJsonResponse View(SaveData data,ulong id,GuildExpectation expected,GuildFeatureViewRequest request)
    {
        if(request.Kind!=GuildFeatureViewKind.DungeonRewards || request.TargetId!=0 || GuildProtocol.Read(request)!=expected ||
            !request.Equals(GuildProtocol.Bind(new GuildFeatureViewRequest { Kind=GuildFeatureViewKind.DungeonRewards },expected)))
            throw Reject(ResultCode.BadPayload,"Chapter233 requires exact View3,target0 and captured membership.");
        var account=WorldService.RequireAccount(data,id);Gate(data,account,WorldService.ReadSavedWorld(account),expected,clock.GetUtcNow().ToUnixTimeMilliseconds());
        if(GuildService.EconomyLevel(data,expected.GuildId).Level<2)throw Reject((ResultCode)29,"Chapter reward requires actual guild level2.");
        var completed=CompletedChapters(data,expected.GuildId,data.GuildDungeon!.NextSequence,data.GuildEconomy!.NextSequence,data.GuildResearch!.NextSequence);
        var dayKey=GuildDungeonService.Day(clock.GetUtcNow());var day=data.GuildDungeon.Guilds.GetValueOrDefault(expected.GuildId)?.Days.GetValueOrDefault(dayKey);
        var dungeon=new GuildDungeonService(store,clock,catalogRoot);
        return GuildProtocol.Bind(new GuildFeatureJsonResponse { JsonPayload=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
        {
            finished_order=completed.DefaultIfEmpty(0u).Max(),
            checkpoints=catalog.Value.Chapters.Values.OrderBy(row=>row.Id).Select(row=>dungeon.Checkpoint(data,id,expected.GuildId,dayKey,day,row,completed).Value).ToArray()
        })) },expected);
    }
    private ByteString Mutation(SaveData data,ulong id,GuildExpectation expected,bool replayed,uint chapter,IEnumerable<ResourceRewardSummary> rows)
    {
        using var body=JsonDocument.Parse(new GuildService(store,clock,catalogRoot).EconomyFeatureView(data,id,expected).JsonPayload.Memory);
        return ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version=Require(data).NextSequence-1,idempotency_replayed=replayed,
            checkpoint_id=chapter,
            reward_claimed=true,guild=body.RootElement.GetProperty("guild").Clone(),membership=body.RootElement.GetProperty("membership").Clone(),rewards=rows.Select(RewardJson).ToArray()
        }));
    }
}
