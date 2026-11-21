using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildTimedShopService
{
    private static object RewardJson(ResourceRewardSummary row)=>new { reward_type=row.RewardType,definition_id=row.DefinitionId,quantity=row.Quantity };
    public GuildFeatureJsonResponse View(SaveData data,ulong id,GuildExpectation expected)
    {
        var account=WorldService.RequireAccount(data,id);var now=clock.GetUtcNow();Gate(data,account,WorldService.ReadSavedWorld(account),expected,now.ToUnixTimeMilliseconds());
        var state=Require(data);var window=Window(now);
        var offers=Select(state,expected.GuildId,window.Sequence).Select(draw=>GuildTimedShopCatalog.Shared.Offers[draw.SourceId]).OrderBy(row=>row.Sort).ThenBy(row=>row.Id).Select(row=>new
        {
            offer_id=RuntimeId(window.Sequence,row.Id),tab_no=2,sort_weight=row.Sort,minimum_guild_level=row.GuildLevel,minimum_player_level=38,
            contribution_cost=0,daily_limit=0,total_limit=0,group=row.Group,random_weight=row.Weight,global_limit=row.PublicLimit,personal_limit=row.PersonalLimit,
            global_remaining=checked(row.PublicLimit-state.PublicCounts.GetValueOrDefault(CountKey(expected.GuildId,window.Sequence,row.Id))),
            personal_remaining=checked(row.PersonalLimit-state.PersonalCounts.GetValueOrDefault(CountKey(id,window.Sequence,row.Id))),
            rebate="",player_costs=new[]{RewardJson(row.Cost)},rewards=new[]{RewardJson(row.Reward)}
        }).ToArray();
        return GuildProtocol.Bind(new GuildFeatureJsonResponse { JsonPayload=ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
        {
            window_start=window.StartSeconds,next_refresh_at=window.NextSeconds,offers,
            replacement_boundary="GTS-window-v1：每组原权重抽一行；全宗共享、账号同窗限购跨换宗保持；当前报价仅当前窗口可买。"
        })) },expected);
    }
    private ByteString Mutation(SaveData data,ulong id,GuildExpectation expected,bool replayed)
    {
        using var body=JsonDocument.Parse(new GuildService(store,clock,catalogRoot).EconomyFeatureView(data,id,expected).JsonPayload.Memory);
        return ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version=Require(data).NextSequence-1,idempotency_replayed=replayed,
            guild=body.RootElement.GetProperty("guild").Clone(),membership=body.RootElement.GetProperty("membership").Clone(),rewards=Array.Empty<object>()
        }));
    }
}
