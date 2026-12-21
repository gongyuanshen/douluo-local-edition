using DLHH.Protocol.Mine.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class MineService
{
 public ListMineRankingsResponse Rankings(ulong accountId,ListMineRankingsRequest request)
 {
  if(request.Kind is<MineRankingKind.Bronze or>MineRankingKind.Gold||!request.Equals(new ListMineRankingsRequest{Kind=request.Kind}))throw Reject("矿洞排行榜需要明确分组，不能携带额外请求字段。",DLHH.Protocol.Boot.V1.ResultCode.BadPayload);
  var capture=_store.CommitPublished(accountId,data=>
  {
   FormationReceiptPolicy.RequireCurrent(data);var now=_clock.GetUtcNow();SettleDueInTransaction(data,now);var viewer=WorldService.RequireAccount(data,accountId);var world=WorldService.ReadSavedWorld(viewer);
   if(viewer.Mine is null||world.Profile.Baseline.Role.Level<45)throw Reject("矿洞需要已启用且45级的真实角色。");
   var week=viewer.Mine.WeekId;var points=MineRankingPolicy.Order(data.Accounts.Where(x=>x.Mine is not null).Select(Point),week,(uint)request.Kind);
   var response=new ListMineRankingsResponse{Kind=request.Kind,WeekId=week};
   for(var index=0;index<points.Length;index++)
   {
    var p=points[index];var a=WorldService.RequireAccount(data,p.AccountId);var w=WorldService.ReadSavedWorld(a);var role=w.Profile.Baseline.Role;
    var hero=w.Heroes.SelectMany(x=>x.BaselineChunk.Heroes).Single(x=>x.HeroInstanceId==1);var appearance=_grants.Growth.PartnerBattle.Appearance(hero.HeroDefinitionId,hero.BreakthroughLevel,hero.AscensionLevel);
    var row=new MineRankingEntry{Rank=checked((uint)index+1),PlayerId=p.AccountId,PlayerName=role.Name,AvatarId=role.AvatarId,Level=role.Level,Quality=appearance.DisplayQuality,Floor=p.Floor};
    var award=MineRankingPolicy.Award(Catalog,index+1);if(award is not null)row.Rewards.Add(award.BandRewards[(int)request.Kind].Select(Reward));
    RankingTitleProtocol.Bind(row,TitleService.RankingTitleId(data,a,now));
    response.Entries.Add(row);if(p.AccountId==accountId)response.Mine=row.Clone();
   }
   return (Response:response,At:now);
  },(data,result,stamp)=>
  {
   var response=ListMineRankingsResponse.Parser.ParseFrom(MinePublicationProtocol.Stamp(result.Response,WorldService.RequireAccount(data,accountId).Mine!,stamp,result.At));
   return _publicationTitles.Value.PublishMine(data,accountId,response,143,stamp,result.At);
  });return ListMineRankingsResponse.Parser.ParseFrom(capture.Payload.Span);
 }
 internal void RefreshWorld(SaveData data,AccountRecord account,DLHH.Protocol.World.V1.EnterWorldResponse world,DateTimeOffset now,bool currentClock=false)
  =>RefreshWorld(data,account,world,now,WorldPublicationPolicy.ForAccount(data,account.AccountId),currentClock);
 internal void RefreshWorld(SaveData data,AccountRecord account,DLHH.Protocol.World.V1.EnterWorldResponse world,DateTimeOffset now,WorldPublicationStamp stamp,bool currentClock=false)
 {
  if(stamp!=WorldPublicationPolicy.ForAccount(data,account.AccountId))throw new InvalidDataException("Mine capture requires the supplied actual store publication stamp.");
  var actual=account.Mine??throw new InvalidDataException("Activated Mine role state is absent.");
  var timing=currentClock?MineTitleTiming.CaptureCurrentInTransaction(data,account,now)
   :MineTitleTiming.CaptureInTransaction(data,account,actual.Meters.Values.Min(x=>x.SettledAtMs),now.ToUnixTimeMilliseconds());
  var projected=Copy(actual);Settle(projected,now,timing);
  ProjectCurrent(new MineCommandCommit{Mode=projected.ActiveMap==MineMapKind.Normal?MineMode.Normal:MineMode.High},projected,world,timing);
  world.Mine.Baseline=MineBaseline.Parser.ParseFrom(MinePublicationProtocol.Stamp(world.Mine.Baseline,projected,stamp,now));
 }
}

public sealed class MineSettlementWorker(WorldService worlds,ILogger<MineSettlementWorker> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken token)
 {
  ZoneSettlement.TickWorlds(logger,nameof(MineSettlementWorker),worlds,zone=>zone.Mine.SettleNow());using var timer=new PeriodicTimer(TimeSpan.FromSeconds(1));
  while(await timer.WaitForNextTickAsync(token))ZoneSettlement.TickWorlds(logger,nameof(MineSettlementWorker),worlds,zone=>zone.Mine.SettleNow());
 }
}
