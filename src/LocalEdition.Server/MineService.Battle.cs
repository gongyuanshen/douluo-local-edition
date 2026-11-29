using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Mine.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;
namespace LocalEdition.Server;
public sealed partial class MineService
{
 private SeaTrialBattleEvidence Play(SaveData history,AccountRecord account,EnterWorldResponse world,ExecuteMineCommandRequest request,DateTimeOffset now,uint formationId,SeaTrialBattleEvidence? frozen,SoulCoreBattleRoleInputs.HistorySelection? roleHistory,bool useHomeEquipmentIndex)
 {
  // Only the live CommitPublished battle holds the owning store and has not written equipment history.
  var players=useHomeEquipmentIndex
   ?_battle.PrepareCurrentBattlePlayersWithEquipmentKeys(history,account,world,now,_battle.ReadHomeBattleEquipmentKeys([account.AccountId])[account.AccountId])
   :_battle.PrepareCurrentBattlePlayers(history,account,world,now,roleHistory);
  var cursor=0;
  int Draw(int upper)
  {
   if(frozen is null){var value=_draw(upper);if(value<0||value>=upper)throw new InvalidDataException("Mine battle entropy is out of bounds.");return value;}
   if(cursor>=frozen.RandomDraws.Count||frozen.RandomDraws[cursor].UpperBound!=upper)throw new InvalidDataException("Mine frozen RNG order/bound differs.");return frozen.RandomDraws[cursor++].Value;
  }
  Span<byte> bytes=stackalloc byte[26];BinaryPrimitives.WriteUInt64LittleEndian(bytes,account.AccountId);BinaryPrimitives.WriteUInt16LittleEndian(bytes[8..],142);request.OperationId.Span.CopyTo(bytes[10..]);var id=BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(bytes));
  if(id==0)throw new InvalidDataException("Mine operation produced a zero battle identity.");
  // Original app/global/GlobaVar.lua:530, FT_SMKD_BATTLE=20; not the Arena8 context.
  var run=DungeonBattleSimulation.Simulate(id,new BattleScenario(formationId,MineCatalog.RuleVersion){BattleType=20},players.Concat(_enemies.Enemies(formationId)).ToArray(),Draw);
  var evidence=new SeaTrialBattleEvidence(id,formationId,run.Script.ToByteArray(),run.Actors,run.Draws,run.Impacts,run.AttributeDraws,run.RandomDraws,run.Targets,run.Effects,run.FinalHealthByPosition.OrderBy(x=>x.Key).ToDictionary(x=>x.Key,x=>x.Value));
  if(frozen is not null&&(cursor!=frozen.RandomDraws.Count||!Bytes(frozen).SequenceEqual(Bytes(evidence))))throw new InvalidDataException("Mine source actors,skills,script,damage,effects or actual health differs from frozen execution.");return evidence;
 }
 private static BattleResult Envelope(SeaTrialBattleEvidence? evidence,MineCommandCommit commit)
 {
  if(evidence is null)return new(){StateOps=commit.ToByteString()};
  using var output=new MemoryStream();using(var gzip=new GZipStream(output,CompressionLevel.Optimal,true))gzip.Write(evidence.Script);
  var script=BattleFrozenScript.Parser.ParseFrom(evidence.Script);
  return new(){BattleId=evidence.BattleId,Compression=BattleScriptCompression.Gzip,FrozenScript=ByteString.CopyFrom(output.ToArray()),FrozenScriptUncompressedSize=checked((uint)evidence.Script.Length),FrozenScriptSha256=ByteString.CopyFrom(SHA256.HashData(evidence.Script)),StateOps=commit.ToByteString(),
   Settlement=new(){Completion=script.Completion,Rounds=script.Rounds,SkipAllowed=true,Damage=script.Events.Last().Completed.TotalFriendDamage,Rewards={commit.Rewards.Select(x=>new BattleSettlementReward{RewardType=x.RewardType,DefinitionId=x.DefinitionId,Quantity=x.Quantity})}}};
 }
}
