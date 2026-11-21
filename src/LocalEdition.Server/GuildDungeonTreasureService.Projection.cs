using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class GuildDungeonTreasureService
{
    private static object RewardJson(ResourceRewardSummary row)=>new { reward_type=row.RewardType,definition_id=row.DefinitionId,quantity=row.Quantity };
    private static object TierJson(GuildDungeonTreasureTier row)=>new { reward_type=row.Reward.RewardType,definition_id=row.Reward.DefinitionId,quantity=row.Reward.Quantity,inventory=row.Inventory };
    public static object[] Pools(GuildDungeonCatalog source,uint chapter)=>Enumerable.Range(1,4).Select(group=>(object)new { group,rewards=source.TreasurePool(chapter,(uint)group).Select(TierJson).ToArray() }).ToArray();
    public static object[] Openings(SaveData data,ulong guild,string day,uint chapter)
    {
        if(data.GuildDungeonTreasure is null)return [];
        return data.Operations.Values.Where(IsReceipt).Select(operation=>operation.GuildDungeonTreasureReceipt!)
            .Where(row=>row.Expected.GuildId==guild && row.BusinessDay==day && row.Chapter==chapter).OrderBy(row=>row.Group).ThenBy(row=>row.Position)
            .Select(row=>
            {
                var reward=GuildFeatureActionResponse.Parser.ParseFrom(row.Response).Grant.Rewards.Single();
                return (object)new { group=row.Group,position=row.Position,player_id=row.AccountId.ToString(CultureInfo.InvariantCulture),
                    player_name=WorldService.ReadSavedWorld(WorldService.RequireAccount(data,row.AccountId)).Profile.Baseline.Role.Name,
                    reward=new { reward_type=reward.RewardType,definition_id=reward.DefinitionId,quantity=reward.Quantity,inventory=new uint[]{1,2,5,10,30}[checked((int)row.Draw.Tier-1)] },opened_at=row.AtMs/1000 };
            }).ToArray();
    }
    private ByteString Mutation(SaveData data,ulong id,GuildExpectation expected,bool replayed,GuildDungeonTreasureReceipt receipt,IEnumerable<ResourceRewardSummary> rows)
    {
        using var body=JsonDocument.Parse(new GuildService(store,clock,catalogRoot).EconomyFeatureView(data,id,expected).JsonPayload.Memory);
        return ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(new
        {
            version=Require(data).NextSequence-1,idempotency_replayed=replayed,checkpoint_id=receipt.Chapter,group=receipt.Group,position=receipt.Position,
            guild=body.RootElement.GetProperty("guild").Clone(),membership=body.RootElement.GetProperty("membership").Clone(),rewards=rows.Select(RewardJson).ToArray()
        }));
    }
}
