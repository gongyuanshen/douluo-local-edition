using System.Globalization;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Dungeon.V1;

namespace LocalEdition.Server;

public sealed partial class DungeonService
{
    public void ValidateMemorySourceReceipts(SaveData data)
    {
        foreach(var (key,operation) in data.Operations)
        {
            var commandText=key.Split('/')[1];
            if(operation.P3cHomeCrossReceipt is not null || commandText is "cross.peakarena" or "cross.hegemony")
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                P3cMultiZoneHost.ValidateHomeCrossOperation(data,key,operation,0);
                continue;
            }
            var isCrossMirror=CrossFoundationService.IsMirrorReceipt(operation) ||
                commandText==CrossFoundationService.MirrorNamespacePrefix+CrossDragonLegendService.MirrorFeature;
            if(isCrossMirror)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                CrossFoundationService.ValidateCrossMirrorOperation(operation,key,0);
            }
            if(operation.CrossFieldFightEvent is not null || operation.ReceiptFormat==CrossFieldFightService.CrossEventFormat ||
                commandText==CrossFieldFightService.CrossEventNamespace && !isCrossMirror)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(isCrossMirror || commandText!=CrossFieldFightService.CrossEventNamespace ||
                    operation.ReceiptFormat!=CrossFieldFightService.CrossEventFormat)
                    throw new InvalidDataException("Cross field-fight namespace and exact terminal format disagree.");
                CrossFieldFightService.ValidateHomeOperation(operation,key,0);
                continue;
            }
            if(operation.GodKingReceipt is not null || ArenaService.IsGodKingReceipt(operation))
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                ArenaService.ValidateGodKingOperation(key,operation); continue;
            }
            if(ArenaService.IsRulerReceipt(operation))
            { ArenaService.ValidateRulerOperation(key,operation); continue; }
            if(commandText.StartsWith("admin.",StringComparison.Ordinal))
            { MemoryDungeonCatalog.ValidateOperationSource(operation); continue; }
            if(commandText is MineService.WeeklyNamespace or ForbiddenService.PatrolSystemNamespace or ForbiddenService.SweepStepNamespace)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(commandText==MineService.WeeklyNamespace) MineService.ValidateWeeklyReceipt(key,operation);
                else
                {
                    if(commandText==ForbiddenService.PatrolSystemNamespace &&
                        (operation.ReceiptFormat!=ForbiddenService.PatrolEventFormat || operation.ForbiddenPatrolEvent is not{} patrol ||
                         key!=ForbiddenService.PatrolEventOperationKey(patrol.Identity)) ||
                       commandText==ForbiddenService.SweepStepNamespace &&
                        (operation.ReceiptFormat!=ForbiddenService.SweepStepFormat || operation.ForbiddenSweepStep is not{} step ||
                         operation.ForbiddenReceipt is not{} receipt || key!=ForbiddenService.SweepStepKey(receipt.AccountId,step)))
                        throw new InvalidDataException("Memory receipt dispatch found a conflicting system namespace or source receipt key.");
                    ForbiddenService.ValidateOperationSource(operation,0);
                }
                continue;
            }
            if(commandText==ArenaService.PeakRoadEventNamespace || ArenaService.IsPeakRoadEvent(operation))
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                ArenaService.ValidatePeakRoadOperation(key,operation,0);
                continue;
            }
            if(commandText==SourceMineService.EventNamespace || operation.ReceiptFormat==SourceMineService.EventFormat || operation.SourceMineEvent is not null)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(commandText!=SourceMineService.EventNamespace || operation.ReceiptFormat!=SourceMineService.EventFormat || operation.SourceMineEvent is null)
                    throw new InvalidDataException("Memory receipt dispatch found a conflicting source-mine event namespace or format.");
                SourceMineService.ValidateOperation(operation,key,0);
                continue;
            }
            if(commandText==ZeroPurchaseService.EventNamespace || operation.ReceiptFormat==ZeroPurchaseService.EventFormat || operation.ZeroPurchaseEvent is not null)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(commandText!=ZeroPurchaseService.EventNamespace || operation.ReceiptFormat!=ZeroPurchaseService.EventFormat || operation.ZeroPurchaseEvent is null)
                    throw new InvalidDataException("Memory receipt dispatch found a conflicting zero-purchase system namespace or source format.");
                ZeroPurchaseService.ValidateOperation(operation,key,0);
                continue;
            }
            if(commandText==TemporaryVipService.EventNamespace || TemporaryVipService.IsReceipt(operation))
            {
                var vipCommand = commandText==TemporaryVipService.EventNamespace ? (ushort)0 : ushort.Parse(commandText);
                MemoryDungeonCatalog.ValidateOperationSource(operation, vipCommand);
                TemporaryVipService.ValidateOperation(operation,key,vipCommand);
                continue;
            }
            if(commandText==FieldFightService.EventNamespace || operation.ReceiptFormat==FieldFightService.EventFormat || operation.FieldFightEvent is not null)
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(commandText!=FieldFightService.EventNamespace || operation.ReceiptFormat!=FieldFightService.EventFormat || operation.FieldFightEvent is null)
                    throw new InvalidDataException("Memory receipt dispatch found a conflicting field-fight event namespace or source format.");
                FieldFightService.ValidateOperation(operation,key,0);
                continue;
            }
            if(commandText==TianMaRacingRules.SettleEventNamespace || TianMaRacingService.IsSettleEventReceipt(operation))
            {
                MemoryDungeonCatalog.ValidateOperationSource(operation,0);
                if(commandText!=TianMaRacingRules.SettleEventNamespace || operation.ReceiptFormat!=TianMaRacingRules.SettleEventVersion || operation.TianMaRacingSettleEvent is null)
                    throw new InvalidDataException("Memory receipt dispatch found a conflicting TianMa settlement namespace or source format.");
                var tianMaOwner = ulong.Parse(key.AsSpan(0, key.IndexOf('/')), CultureInfo.InvariantCulture);
                TianMaRacingService.ValidateOperation(operation,key,tianMaOwner,0);
                continue;
            }
            if(isCrossMirror) continue;
            var command=ushort.Parse(commandText,CultureInfo.InvariantCulture);
            if(SeaTrialService.IsReceipt(operation))
            {
                SeaTrialService.ValidateOperationSource(operation,key,command);
                continue;
            }
            if(SeaTrialTeamService.IsLeaderReceipt(operation))
            {
                SeaTrialTeamService.ValidateHomeOperation(operation,key,command);
                continue;
            }
            if (DailyDungeonService.IsReceipt(operation)) continue;
            if(operation.MemoryRuleVersion is null && !MemoryDungeonCatalog.HasMemoryPayload(operation,command)) continue;
            MemoryDungeonCatalog.ValidateOperationSource(operation,command);
            if(command==33)
            {
                var saved=JsonSerializer.Deserialize<SavedDungeonBattle>(operation.Response)
                    ?? throw new InvalidDataException("Memory battle receipt is null.");
                var response=BattleResult.Parser.ParseFrom(saved.Response);
                var commit=DungeonBattleCommit.Parser.ParseFrom(response.StateOps);
                ValidateFormationAudit(saved);
                ValidateBanxiaAudit(saved,saved.StageId!.Value,response,commit);
                ValidateMemoryBattle(saved,response,commit,operation);
            }
            else if(command==117)
            {
                var saved=JsonSerializer.Deserialize<SavedDungeonTransaction>(operation.Response)
                    ?? throw new InvalidDataException("Memory sweep receipt is null.");
                var response=AdvanceDungeonSweepResponse.Parser.ParseFrom(saved.Response);
                if(response.Commit is null || response.Commit.StageType!=4 || response.SealedTotal!=1 || response.ProcessedTotal!=1 || response.AppliedTotal!=1 || response.Runs.Count!=1)
                    throw new InvalidDataException("Memory sweep source requires exactly one actual committed run.");
                var stage=_catalog.GetStage(response.Runs[0].StageId);
                if(stage.StageType!=4 || stage.ChapterId!=response.Commit.ChapterId)
                    throw new InvalidDataException("Memory sweep stage/chapter differs from the full source.");
                var audit=_catalog.Memory.ReadAudit(operation,stage.StageId,true,AdvanceDungeonSweepRequest.Parser.ParseFrom(saved.Request).AutoSell);
                var rewards=NormalDropCatalog.Summaries(audit.NetRewards);
                if(!response.Commit.Rewards.SequenceEqual(rewards) || !response.Runs[0].Rewards.SequenceEqual(rewards) || !response.CumulativeRewards.SequenceEqual(rewards))
                    throw new InvalidDataException("Memory sweep actual rewards differ from the independent source intervals.");
            }
        }
    }

    private void ValidateMemoryBattle(SavedDungeonBattle saved,BattleResult response,DungeonBattleCommit commit,OperationRecord operation)
    {
        var stage=_catalog.GetStage(saved.StageId!.Value);
        if(saved.RuleVersion!=MemoryDungeonCatalog.Version || saved.SourceHash!=MemoryDungeonCatalog.ManifestSha256 || stage.StageType!=4 ||
            saved.ChapterId!=stage.ChapterId || commit.StageType!=4 || saved.MultiwaveAudit is null ||
            operation.BeastDiscovery is not null || saved.BeastDiscoveryRuleVersion is not null || commit.DiscoveredLargePveInvasionJson.Length!=0)
            throw new InvalidDataException("Memory battle has conflicting execution/source/stage or extra discovery metadata.");
        MemoryMultiwaveReplay.Validate(saved,_catalog.Memory.Enemies(stage.StageId));
        var audit=_catalog.Memory.ReadAudit(operation,stage.StageId,response.Settlement.Completion==BattleCompletionReason.Victory,false);
        if(!commit.Rewards.SequenceEqual(NormalDropCatalog.Summaries(audit.NetRewards)))
            throw new InvalidDataException("Memory battle rewards differ from the final-victory source intervals.");
        var first=commit.FirstWin?stage.FirstWinRewards.Select(row=>new DungeonRewardSummary{RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=row.Quantity}):[];
        if(!commit.FirstWinRewards.SequenceEqual(first) || !response.Settlement.Rewards.Select(row=>new DungeonRewardSummary{RewardType=row.RewardType,DefinitionId=row.DefinitionId,Quantity=row.Quantity}).SequenceEqual(commit.FirstWinRewards.Concat(commit.Rewards)))
            throw new InvalidDataException("Memory first-win or settlement reward list differs from its complete source.");
        var won=response.Settlement.Completion==BattleCompletionReason.Victory;
        var initial=DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(saved.Protagonist).Level;
        if(commit.BaseExperience!=(won?checked((ulong)initial*10*(stage.StaminaCost/5)):0) ||
            commit.BaseSoulCoins!=(won?checked(((54uL*initial+325)/10)*10*(stage.StaminaCost/5)):0) || !won && commit.FirstWin)
            throw new InvalidDataException("Memory base rewards differ from the source story-dungeon preview formula.");
    }
}
