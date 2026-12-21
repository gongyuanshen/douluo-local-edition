using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Dungeon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SeaTrialService
{
    public const string CoreContextReceiptFormat="personal-sea-trial-core-context-v1";
    internal static bool IsReceipt(OperationRecord operation)=>operation.ReceiptFormat is SeaTrialCatalog.Version or CoreContextReceiptFormat;
    private static (AccountRecord Account,EnterWorldResponse World) Read(SaveData data,ulong id)
    {
        FormationReceiptPolicy.RequireCurrent(data);
        var account=WorldService.RequireAccount(data,id);
        if(data.SeaTrialRuleVersion!=SeaTrialCatalog.Version||account.SeaTrial is null)
            throw Reject(ResultCode.ActivityUnavailable,"海神试炼尚未显式备份启用，不会在登录时推算历史进度。");
        return(account,WorldService.ReadSavedWorld(account));
    }
    public static void ValidateShape(SaveData data)
    {
        if(data.SeaTrialRuleVersion is null)
        {
            if(data.Accounts.Any(row=>row.SeaTrial is not null)||data.Operations.Values.Any(row=>row.SeaTrialReceipt is not null||IsReceipt(row)||SeaTrialTeamService.IsHomeReceipt(row)))
                throw new InvalidDataException("Trial state/receipts exist without explicit policy activation.");
            return;
        }
        if(data.SeaTrialRuleVersion!=SeaTrialCatalog.Version)throw new InvalidDataException("Unknown trial activation version.");
        foreach(var account in data.Accounts)
        {
            if(account.World is null)
            {
                if(account.SeaTrial is not null)throw new InvalidDataException("A roleless account has trial progress.");
                continue;
            }
            var state=account.SeaTrial;
            if(state is null||state.Version!=SeaTrialCatalog.Version||state.SourceSha256!=SeaTrialCatalog.ManifestSha256||state.ActivatedAtMs<=0||
                state.PurchasedProducts is null||state.ClaimedAchievements is null||state.PurchasedProducts.Distinct().Count()!=state.PurchasedProducts.Count||
                state.PurchasedProducts.Any(id=>id is <1 or >22)||!state.ClaimedAchievements.SequenceEqual(Enumerable.Range(30001,state.ClaimedAchievements.Count).Select(id=>(uint)id))||state.ClaimedAchievements.Count>8)
                throw new InvalidDataException("Trial account source, activation or permanent purchase/claim state is invalid.");
            var world=EnterWorldResponse.Parser.ParseFrom(account.World);
            var chapters=world.StageProgress.SelectMany(row=>row.BaselineChunk.Chapters).Where(row=>IsChapter(row.ChapterId)).OrderBy(row=>row.ChapterId).ToArray();
            var stageSequence=chapters.SelectMany(row=>row.Checkpoints.Select(stage=>stage.StageId)).ToArray();
            var validBase=chapters.Length==8&&stageSequence.SequenceEqual(BaseStageIds);
            var validWithChapter9=chapters.Length==9&&stageSequence.SequenceEqual(StageIds);
            if((!validBase&&!validWithChapter9)||
                chapters.Any(row=>row.ClaimedStarThresholds.Count!=0||row.Checkpoints.Any(stage=>stage.PurchasedCount!=0||stage.PassedStarMask is not(0 or 1 or 3 or 5 or 7))))
                throw new InvalidDataException("Trial permanent stage progress was removed or changed into story/day/star progress.");
        }
        foreach(var(key,operation)in data.Operations)
        {
            if(!IsReceipt(operation)&&operation.SeaTrialReceipt is null)continue;
            _=RequireReceipt(operation,key,operation.RequestSha256,operation.SeaTrialReceipt?.Command??0);
        }
        foreach(var account in data.Accounts.Where(row=>row.World is not null&&row.SeaTrial is not null))
            ValidateProgress(data,account,EnterWorldResponse.Parser.ParseFrom(account.World));
    }
    private static SeaTrialReceipt RequireReceipt(OperationRecord operation,string key,string expectedHash,ushort command)
    {
        var row=operation.SeaTrialReceipt;
        if(!IsReceipt(operation)||row is null||row.Version!=SeaTrialCatalog.Version||row.SourceSha256!=SeaTrialCatalog.ManifestSha256||
            row.Command!=command||command is not(33 or 67 or 193 or 237)||key.Split('/') is not[var account,var action,var op]||account!=row.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture)||action!=command.ToString(System.Globalization.CultureInfo.InvariantCulture)||
            row.AtMs!=operation.CommittedAtMs||row.AtMs<=0||row.Before is null||row.After is null||!operation.Response.SequenceEqual(row.Response))
            throw new InvalidDataException("Trial receipt source, owner, command, actual input or response identity is invalid.");
        if(operation.ReceiptFormat==CoreContextReceiptFormat)
        {
            if(row.CoreBefore is null)throw new InvalidDataException("Trial Core receipt lost the actual battle-time Core context.");
            SoulCoreService.ValidateContextHeader(SoulCoreService.CombatContext(row.CoreBefore)!);
        }
        else if(row.CoreBefore is not null)throw new InvalidDataException("Legacy Trial receipt cannot carry Core context.");
        Google.Protobuf.IMessage request;
        if(command==33)
        {
            if(row.RoleInputs is null||row.RoleInputs.Version!=SoulCoreBattleRoleInputs.CurrentVersion||row.Battle is null||row.PreBattleName is null||row.PreBattlePower is null||row.DailyBefore is not null||row.DailyAfter is not null)
                throw new InvalidDataException("Trial battle lost its complete actual actors/history/power/name identity.");
            var battleRequest=StartDungeonBattleRequest.Parser.ParseFrom(row.Request);request=battleRequest;
            if(Convert.ToHexString(battleRequest.OpId.Span)!=op||battleRequest.StageId!=row.Battle.StageId||!IsStage(battleRequest.StageId)||
                !battleRequest.Equals(new StartDungeonBattleRequest{OpId=battleRequest.OpId,StageId=battleRequest.StageId}))
                throw new InvalidDataException("Trial battle request differs from the exact actual source stage.");
        }
        else
        {
            if(row.RoleInputs is not null||row.Battle is not null||row.PreBattleName is not null||row.PreBattlePower is not null)
                throw new InvalidDataException("Trial shop/claim receipt carries battle-only metadata.");
            request=ParseMutationRequest(command,row.Request);
            if(Convert.ToHexString(MutationId(request).Span)!=op)throw new InvalidDataException("Trial mutation actual operation identity changed.");
        }
        if(RequestHash(request)!=operation.RequestSha256)
            throw new InvalidDataException("Trial receipt lost its actual policy-bound request/stage identity.");
        if(operation.RequestSha256!=expectedHash)throw Reject(ResultCode.RequestConflict,"Trial operation was already committed with different actual parameters.");
        var canonical=new OperationRecord{ReceiptFormat=operation.ReceiptFormat,RequestSha256=operation.RequestSha256,CommittedAtMs=row.AtMs,Response=row.Response,SeaTrialReceipt=row,GuildWarIncomePrefix=operation.GuildWarIncomePrefix};
        if(!Bytes(canonical).SequenceEqual(Bytes(operation)))throw new InvalidDataException("Trial operation carries unrelated source/command metadata.");
        return row;
    }
    public static void ValidateOperationSource(OperationRecord operation,string key,ushort command)=>RequireReceipt(operation,key,operation.RequestSha256,command);
    private void ValidateState(SaveData data,AccountRecord account,EnterWorldResponse world)
    {
        ValidateShape(data);
    }
    private static void ValidateProgress(SaveData data,AccountRecord account,EnterWorldResponse world)
    {
        var hasChapter9=HasChapter(world,SeaTrialChapter9Extension.ChapterId);
        var battleMasks=new Dictionary<uint,(uint Mask,int Count)>();
        var boxCounts=new Dictionary<uint,int>();
        var purchases=new List<uint>();
        var achievements=new List<uint>();
        var ownerPrefix = account.AccountId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/";
        foreach(var(opKey,operation) in data.Operations)
        {
            if(operation.SeaTrialTeamSettlement is { } teamSettlement && opKey.StartsWith(ownerPrefix, StringComparison.Ordinal))
            {
                battleMasks.TryGetValue(teamSettlement.StageId,out var curTeam);
                battleMasks[teamSettlement.StageId]=(curTeam.Mask|teamSettlement.PassedStarMask,curTeam.Count+1);
                continue;
            }
            var receipt=operation.SeaTrialReceipt;
            if(receipt is null||receipt.AccountId!=account.AccountId)continue;
            switch(receipt.Command)
            {
                case 33:
                    var stageId=receipt.Battle!.StageId;
                    var mask=BattleFrozenScript.Parser.ParseFrom(receipt.Battle.Script).PassedStarMask;
                    battleMasks.TryGetValue(stageId,out var cur);
                    battleMasks[stageId]=(cur.Mask|mask,cur.Count+1);
                    break;
                case 67:
                    var boxStage=ClaimDungeonBoxRequest.Parser.ParseFrom(receipt.Request).StageId;
                    boxCounts.TryGetValue(boxStage,out var cnt);
                    boxCounts[boxStage]=cnt+1;
                    break;
                case 193:
                    purchases.Add(DLHH.Protocol.SeaTrial.V1.PurchaseSeaTrialProductRequest.Parser.ParseFrom(receipt.Request).ProductId);
                    break;
                case 237:
                    achievements.Add(DLHH.Protocol.Task.V1.ClaimTaskRewardRequest.Parser.ParseFrom(receipt.Request).DefinitionId);
                    break;
            }
        }
        foreach(var stage in StageIds)
        {
            battleMasks.TryGetValue(stage,out var info);
            boxCounts.TryGetValue(stage,out var boxes);
            if(!hasChapter9&&SeaTrialChapter9Extension.IsStage(stage))
            {
                if(info.Count!=0||boxes!=0)throw new InvalidDataException("Trial chapter 9 receipts exist without chapter 9 stage progress.");
                continue;
            }
            var actual=Checkpoint(world,stage);
            if(actual.PassedStarMask!=info.Mask||actual.UsedCount!=info.Count||boxes>1||actual.CheckpointBoxClaimed!=(boxes==1))
                throw new InvalidDataException("Trial progress differs from its complete protected real challenge history.");
        }
        if(!account.SeaTrial!.PurchasedProducts.SequenceEqual(purchases)||!account.SeaTrial.ClaimedAchievements.SequenceEqual(achievements))
            throw new InvalidDataException("Trial permanent purchases/achievements differ from their protected actual history.");
    }
    private static void Save(SaveData data,string key,string hash,SeaTrialReceipt receipt)
    {
        var operation=new OperationRecord{ReceiptFormat=receipt.CoreBefore is null?SeaTrialCatalog.Version:CoreContextReceiptFormat,RequestSha256=hash,CommittedAtMs=receipt.AtMs,Response=receipt.Response,SeaTrialReceipt=receipt};
        data.Operations.Add(key,operation);FormationReceiptPolicy.AddCurrent(data,key,operation);
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateShape(data);
        if(data.SeaTrialRuleVersion is null)return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        foreach(var(key,operation)in data.Operations.Where(row=>IsReceipt(row.Value)))
        {
            var receipt=RequireReceipt(operation,key,operation.RequestSha256,operation.SeaTrialReceipt!.Command);
            var current=WorldService.RequireAccount(data,receipt.AccountId);
            var account=Copy(current);account.SeaTrial=Copy(receipt.Before);account.World=receipt.BeforeWorld.ToArray();account.PartnerState=receipt.BeforePartners.ToArray();
            account.HeartMethods=receipt.HeartBefore is null?null:Copy(receipt.HeartBefore);
            account.SoulCore=receipt.CoreBefore is null?null:SoulCoreService.Copy(receipt.CoreBefore);
            account.Titles=receipt.TitlesBefore;
            var world=EnterWorldResponse.Parser.ParseFrom(account.World);byte[] response;
            if(receipt.Command==33)
            {
                var history=receipt.RoleInputs!.Restore(account,data,key);
                var request=StartDungeonBattleRequest.Parser.ParseFrom(receipt.Request);
                var actual=Play(data,account,world,request,DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs),receipt.Battle,history,startupAudit:startupAudit);
                if(actual.Power!=receipt.PreBattlePower||actual.Name!=receipt.PreBattleName)throw new InvalidDataException("Trial actual pre-battle power/nickname changed.");
                response=Envelope(actual.Evidence,actual.Commit).ToByteArray();
            }
            else
            {
                account.DailyTasks=receipt.DailyBefore is null?null:Copy(receipt.DailyBefore);
                var counterVersion=receipt.Command==237?DailyTaskService.ReplayCounterVersion(receipt.DailyAfter):DailyTaskService.CounterVersion;
                response=ApplyMutation(receipt.Command,ParseMutationRequest(receipt.Command,receipt.Request),account,world,DateTimeOffset.FromUnixTimeMilliseconds(receipt.AtMs),counterVersion).ToByteArray();
                if(!Bytes(account.DailyTasks).SequenceEqual(Bytes(receipt.DailyAfter)))throw new InvalidDataException("Trial source claim changed its actual daily projection/reset.");
            }
            if(!world.ToByteArray().SequenceEqual(receipt.AfterWorld)||!account.PartnerState.SequenceEqual(receipt.AfterPartners)||
                !Bytes(account.SeaTrial).SequenceEqual(Bytes(receipt.After))||!response.SequenceEqual(receipt.Response))
                throw new InvalidDataException("Trial protected actual cost/reward/progression/source replay differs from its saved execution.");
        }
        foreach(var account in data.Accounts.Where(row=>row.World is not null&&row.SeaTrial is not null))
            ValidateState(data,account,EnterWorldResponse.Parser.ParseFrom(account.World));
    }
}
