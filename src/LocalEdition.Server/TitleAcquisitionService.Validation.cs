using System.IO.Compression;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Profile.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class TitleAcquisitionService
{
    internal static TitleAcquisitionWin? RecordBattle(SaveData data,AccountRecord account,uint stageId,uint stageType,byte[] roleBefore,bool won,long at)
    {
        if(data.FormationReceiptAudit?.TitleAcquisition is null)return null;
        var before=Copy(account.TitleAcquisition??throw new InvalidDataException("Activated acquisition role is missing progress."));
        var role=RoleSummary.Parser.ParseFrom(roleBefore);
        var after=AdvanceWin(before,role.Level,stageType,won,at);account.TitleAcquisition=after;
        return new(TitleAcquisitionCatalog.Version,TitleAcquisitionCatalog.SourceSha256,account.AccountId,at,stageId,stageType,roleBefore,won,before,Copy(after));
    }
    private static TitleAcquisitionProgress AdvanceWin(TitleAcquisitionProgress before,uint level,uint stageType,bool won,long at)
    {
        if(stageType is not(1 or 2 or 4))throw new InvalidDataException("Title acquisition battle is outside real ordinary/elite/memory sources.");
        var p=Settle(before,at);return won&&level>=40?p with{DailyWins=checked(p.DailyWins+1),WeeklyWins=checked(p.WeeklyWins+1),TotalWins=checked(p.TotalWins+1),TrialPoints=checked(p.TrialPoints+10)}:p;
    }
    public static void ValidateReceipt(string key,OperationRecord record)
    {
        var r=record.TitleAcquisitionReceipt??throw new InvalidDataException("Title acquisition receipt evidence is absent.");
        var request=ExecuteFeatureActionRequest.Parser.ParseFrom(r.Request);var p=Parse(request);
        if(record.ReceiptFormat!=ReceiptFormat||r.Version!=ReceiptFormat||r.SourceSha256!=TitleAcquisitionCatalog.SourceSha256||r.AccountId==0||r.AtMs<=0||r.AtMs!=record.CommittedAtMs||
            key!=$"{r.AccountId}/259/{Convert.ToHexString(request.OperationId.Span)}"||record.RequestSha256!=FormationReceiptPolicy.Hash(r.Request)||!record.Response.SequenceEqual(r.Response)||
            r.Publication.AccountId!=r.AccountId||r.Publication.CommitSequence==0||!WorldPublicationPolicy.IsActivationId(r.Publication.ActivationId))throw new InvalidDataException("Title acquisition receipt identity,source,clock or publication differs.");
        var world=EnterWorldResponse.Parser.ParseFrom(r.WorldBefore);
        if(world.Profile.Baseline.Role.PlayerId!=r.AccountId||world.Ready.ServerTimeMs!=(ulong)r.AtMs)throw new InvalidDataException("Title acquisition receipt belongs to another role or timestamp.");
        var (after,item)=Apply(r.Before,world.Profile.Baseline.Role.Level,request.Action,p.Target,p.Period,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs));
        if(item!=r.GrantedItem||!Bytes(after).SequenceEqual(Bytes(r.After)))throw new InvalidDataException("Title source actual debit,quota or closed-package grant differs from its approved rule.");
        var stack=world.Inventory.Baseline.Items.SingleOrDefault(x=>x.ItemId==item);
        if(stack is null){stack=new ItemStack{ItemId=item};world.Inventory.Baseline.Items.Add(stack);}stack.Quantity=checked(stack.Quantity+1);ResourceRecovery.AfterMutation(world);
        if(!world.ToByteArray().SequenceEqual(r.WorldAfter))throw new InvalidDataException("Title source receipt changed unrelated world data or omitted its actual item.");
        if(r.InventoryDefinitionIds.Length==0||r.InventoryDefinitionIds.Distinct().Count()!=r.InventoryDefinitionIds.Length||!r.InventoryDefinitionIds.Contains(item))throw new InvalidDataException("Title source inventory projection registry is invalid.");
        var quantities=world.Inventory.Baseline.Items.ToDictionary(x=>x.ItemId,x=>x.Quantity);
        var grant=new ResourceGrantCommit{Rewards={new ResourceRewardSummary{RewardType=4,DefinitionId=item,Quantity=1}}};
        grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x=>new ResourceCurrencyBalanceSet{CurrencyId=x.CurrencyId,Balance=x.Balance}));
        grant.ItemStacks.Add(r.InventoryDefinitionIds.Select(id=>new ItemStack{ItemId=id,Quantity=quantities.GetValueOrDefault(id)}));
        var expected=new ExecuteFeatureActionResponse{Grant=grant,ResultJson=Result(r.AccountId,request.Action,p.Target,false,world,after,DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs))};Absolute(expected,world);
        if(!expected.ToByteArray().SequenceEqual(r.Response))throw new InvalidDataException("Title source stored response differs from real frozen balances,grant or source state.");
    }
    private static void ValidateWin(string key,OperationRecord record)
    {
        var r=record.TitleAcquisitionWin??throw new InvalidDataException("Title source battle evidence is missing.");
        if(r.Version!=TitleAcquisitionCatalog.Version||r.SourceSha256!=TitleAcquisitionCatalog.SourceSha256||r.AtMs<=0||r.AtMs!=record.CommittedAtMs||r.AccountId==0||
            !key.StartsWith(r.AccountId+"/33/",StringComparison.Ordinal))throw new InvalidDataException("Title acquisition win identity or source differs.");
        var role=RoleSummary.Parser.ParseFrom(r.RoleBefore);var battle=JsonSerializer.Deserialize<SavedDungeonBattle>(record.Response)??throw new InvalidDataException("Title acquisition battle source receipt is absent.");
        var result=BattleResult.Parser.ParseFrom(battle.Response);var commit=DLHH.Protocol.Dungeon.V1.DungeonBattleCommit.Parser.ParseFrom(result.StateOps);
        var hero=HeroSummary.Parser.ParseFrom(battle.Protagonist);
        using var compressed=new MemoryStream(result.FrozenScript.ToByteArray());using var gzip=new GZipStream(compressed,CompressionMode.Decompress);using var decoded=new MemoryStream();gzip.CopyTo(decoded);var scriptBytes=decoded.ToArray();
        if(result.FrozenScriptUncompressedSize!=scriptBytes.Length||!result.FrozenScriptSha256.Span.SequenceEqual(System.Security.Cryptography.SHA256.HashData(scriptBytes)))throw new InvalidDataException("Title source frozen battle script integrity differs.");
        var script=BattleFrozenScript.Parser.ParseFrom(scriptBytes);var started=script.Events.First().Started;
        if(started is null||started.StageId!=r.StageId||started.BattleType!=r.StageType||
            (battle.StageId is{} explicitStage?explicitStage!=started.StageId:battle.RuleVersion!="personal-pve-101-v3"||started.StageId!=101))throw new InvalidDataException("Title source stage differs from its actual frozen script or explicit source rule.");
        if(role.PlayerId!=r.AccountId||role.Level!=hero.Level||commit.StageType!=r.StageType||r.Won!=(result.Settlement.Completion==BattleCompletionReason.Victory)||
            !Bytes(AdvanceWin(r.Before,role.Level,r.StageType,r.Won,r.AtMs)).SequenceEqual(Bytes(r.After)))throw new InvalidDataException("Title source win differs from actual pre-battle role,stage,settlement or one-time progress.");
    }
    public static void ValidateState(SaveData data)
    {
        var activation=data.FormationReceiptAudit?.TitleAcquisition;
        if(activation is null)
        {
            if(data.Accounts.Any(x=>x.TitleAcquisition is not null)||data.Operations.Values.Any(x=>x.TitleAcquisitionReceipt is not null||x.TitleAcquisitionWin is not null||x.ReceiptFormat==ReceiptFormat))throw new InvalidDataException("Title acquisition data exists without explicit paired policy activation.");
            return;
        }
        TitleAcquisitionMigration.ValidateActivation(activation);
        var audit=data.FormationReceiptAudit!;
        if(activation.ExistingReceiptCount>audit.CurrentReceipts.Length)throw new InvalidDataException("Title source activation predecessor registry was removed.");
        foreach(var id in activation.ExistingRoleIds)if(!data.Accounts.Any(x=>x.AccountId==id&&x.World is not null))throw new InvalidDataException("An activated title-source role was removed.");
        foreach(var account in data.Accounts)
        {
            if(account.World is null){if(account.TitleAcquisition is not null)throw new InvalidDataException("Title source progress has no actual role.");continue;}
            var prior=Initial(activation.AtMs);
            foreach(var entry in audit.CurrentReceipts.Skip(activation.ExistingReceiptCount).Where(x=>x.AccountId==account.AccountId))
            {
                var record=data.Operations[entry.OperationKey];TitleAcquisitionProgress? before=null;TitleAcquisitionProgress? after=null;
                if(record.TitleAcquisitionWin is{} win){ValidateWin(entry.OperationKey,record);before=win.Before;after=win.After;}
                else if(record.TitleAcquisitionReceipt is{} receipt){ValidateReceipt(entry.OperationKey,record);before=receipt.Before;after=receipt.After;}
                else if(entry.Command==33&&!SeaTrialService.IsReceipt(record)&&!SeaTrialTeamService.IsLeaderReceipt(record)&&!DailyDungeonService.IsReceipt(record))throw new InvalidDataException("A newly audited personal PvE battle lacks its title-source event.");
                if(before is null)continue;
                if(!Bytes(prior).SequenceEqual(Bytes(before)))throw new InvalidDataException("Title source progress predecessor differs from signed actual history.");prior=after!;
            }
            if(!Bytes(prior).SequenceEqual(Bytes(account.TitleAcquisition)))throw new InvalidDataException("Title source current credit,points or quotas differ from signed actual history.");
        }
        foreach(var row in data.Operations.Where(x=>x.Value.TitleAcquisitionWin is not null||x.Value.TitleAcquisitionReceipt is not null))
            if(!audit.CurrentReceipts.Skip(activation.ExistingReceiptCount).Any(x=>x.OperationKey==row.Key))throw new InvalidDataException("Title source receipt exists before or outside explicit activation.");
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);var registered=new InventoryCatalog(catalogRoot).Items.Definitions.Select(x=>x.DefinitionId).ToHashSet();var dungeons=new DungeonCatalog(catalogRoot);
        foreach(var row in data.Operations)
        {
            if(row.Value.TitleAcquisitionReceipt is{} r)
            {
                ValidateReceipt(row.Key,row.Value);rewards.Value.Validate([new ResourceRewardSummary{RewardType=4,DefinitionId=r.GrantedItem,Quantity=1}]);
                if(r.InventoryDefinitionIds.Any(x=>!registered.Contains(x)))throw new InvalidDataException("Title source receipt projects an unregistered inventory definition.");
            }
            if(row.Value.TitleAcquisitionWin is{} win)
            {
                var actual=dungeons.GetStage(win.StageId);
                if(actual.StageType!=win.StageType)throw new InvalidDataException("Title source battle type differs from actual registered stage.");
                NormalDropCatalog.ValidateOperationSource(row.Value);EliteDungeonCatalog.ValidateOperationSource(row.Value,33);MemoryDungeonCatalog.ValidateOperationSource(row.Value,33);
            }
        }
    }
}
