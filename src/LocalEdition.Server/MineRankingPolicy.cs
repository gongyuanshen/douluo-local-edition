using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
namespace LocalEdition.Server;
public sealed record MineRankPoint(ulong AccountId,uint WeekId,uint Band,uint Floor,long ReachedAtMs);
public static class MineRankingPolicy
{
 public const string Version="mine-week-first-source-match-v1";
 // Explicit user approval call_7f5851730a614a709d988f14d2b2ad15/index0.
 public static MineRankReward? Award(MineCatalog catalog,int rank)
 {
  if(rank<1)throw new ArgumentOutOfRangeException(nameof(rank));
  return catalog.RankRewards.OrderBy(x=>x.SourceOrder).FirstOrDefault(x=>rank>=x.StartRank&&rank<=x.EndRank);
 }
 public static MineRankPoint[] Order(IEnumerable<MineRankPoint> rows,uint week,uint band)=>rows.Where(x=>x.WeekId==week&&x.Band==band&&x.Floor>0).OrderByDescending(x=>x.Floor).ThenBy(x=>x.ReachedAtMs).ThenBy(x=>x.AccountId).ToArray();
 public static DateTimeOffset WeekStart(uint week)
 {
  var result=new DateTimeOffset((int)week/10000,(int)week/100%100,(int)week%100,0,0,0,TimeSpan.FromHours(8));
  if(result.DayOfWeek!=DayOfWeek.Monday)throw new InvalidDataException("Mine business week is not a Monday.");return result;
 }
 public static ulong MailId(uint week,uint band,ulong account)
 {
  // Stable identity within the original positive signed client ID range; collisions are rejected, never overwritten.
  var bytes=SHA256.HashData(Encoding.UTF8.GetBytes($"{Version}/{MineStorage.SourceSha256}/{week}/{band}/{account}"));
  var id=BinaryPrimitives.ReadUInt64BigEndian(bytes)&long.MaxValue;
  if(id==0)throw new InvalidDataException("Mine deterministic mail identity is zero.");return id;
 }
}
