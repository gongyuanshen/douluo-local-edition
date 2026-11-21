using System.Text.Json;

namespace LocalEdition.Server;

public sealed record SoulCoreBattleHistoryInput(string OperationKey,string RecordSha256);
public sealed record SoulCoreBattleRoleInputs(string Version,HiddenWeaponAccountState? HiddenWeapons,
    ulong? NextHeroInstanceId,ulong? NextEquipmentInstanceId,ulong? NextSoulBoneInstanceId,ulong? NextSoulToolInstanceId,
    Dictionary<ulong,EquipmentInvestment>? EquipmentInvestments,Dictionary<ulong,ulong>? EquipmentPaidCursors,
    Dictionary<ulong,SoulBoneInvestment>? SoulBoneInvestments,Dictionary<ulong,SoulToolInvestment>? SoulToolInvestments,
    Dictionary<ulong,TrainingInvestment>? TrainingInvestments,Dictionary<ulong,PromotionInvestment>? PromotionInvestments,
    SoulCoreBattleHistoryInput[] History)
{
    public const string CurrentVersion="soul-core-battle-role-inputs-v1";
    internal static SoulCoreBattleRoleInputs Capture(SaveData data,AccountRecord account)
    {
        var value=new SoulCoreBattleRoleInputs(CurrentVersion,account.HiddenWeaponState,account.NextHeroInstanceId,
            account.NextEquipmentInstanceId,account.NextSoulBoneInstanceId,account.NextSoulToolInstanceId,account.EquipmentInvestments,
            account.EquipmentPaidCursors,account.SoulBoneInvestments,account.SoulToolInvestments,account.TrainingInvestments,
            account.PromotionInvestments,data.Operations.Where(x=>Related(account.AccountId,x.Key,x.Value))
                .Select(x=>new SoulCoreBattleHistoryInput(x.Key,FormationReceiptPolicy.RecordHash(x.Value))).ToArray());
        // Freeze the actual mutable investment objects before executing this battle.
        return JsonSerializer.Deserialize<SoulCoreBattleRoleInputs>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    }
    internal HistorySelection Restore(AccountRecord account,SaveData history,string battleKey)
    {
        var selection=new HistorySelection(this,history,account.AccountId,battleKey);
        account.HiddenWeaponState=HiddenWeapons;account.NextHeroInstanceId=NextHeroInstanceId;account.NextEquipmentInstanceId=NextEquipmentInstanceId;
        account.NextSoulBoneInstanceId=NextSoulBoneInstanceId;account.NextSoulToolInstanceId=NextSoulToolInstanceId;
        account.EquipmentInvestments=EquipmentInvestments;account.EquipmentPaidCursors=EquipmentPaidCursors;
        account.SoulBoneInvestments=SoulBoneInvestments;account.SoulToolInvestments=SoulToolInvestments;
        account.TrainingInvestments=TrainingInvestments;account.PromotionInvestments=PromotionInvestments;
        return selection;
    }
    internal sealed class HistorySelection
    {
        private readonly IReadOnlySet<string> keys;
        internal EquipmentService.PaidHistoryScope? EquipmentHistoryScope { get; }
        private HistorySelection(IReadOnlySet<string> operationKeys,EquipmentService.PaidHistoryScope? equipmentHistoryScope)
        {keys=operationKeys;EquipmentHistoryScope=equipmentHistoryScope;}
        // Forbidden receipts already protect the complete original BeforeAccount.
        // Select its real ledger prefix without creating replacement receipts,
        // changing the frozen account, or authorizing any reconstructed history.
        internal static HistorySelection BeforeCompleteSnapshot(SaveData history,AccountRecord before,string operationKey,OperationRecord operation,EquipmentService.PaidHistoryScope? equipmentHistoryScope=null)
        {
            if(!operationKey.StartsWith(before.AccountId+"/",StringComparison.Ordinal)||
                !history.Operations.TryGetValue(operationKey,out var actual)||!ReferenceEquals(actual,operation))
                throw new InvalidDataException("Historical full-account snapshot has no exact original operation boundary.");
            var audit=history.FormationReceiptAudit??throw new InvalidDataException("Historical full-account snapshot has no authenticated receipt order.");
            if(!audit.CurrentReceipts.Any(row=>row.OperationKey==operationKey))
                throw new InvalidDataException("Historical full-account boundary differs from its authenticated operation.");
            var prefix=history.Operations.TakeWhile(row=>row.Key!=operationKey).ToArray();
            var authenticatedKeys=audit.CurrentReceipts.Select(row=>row.OperationKey).ToHashSet(StringComparer.Ordinal);
            if(!prefix.Where(row=>authenticatedKeys.Contains(row.Key)).Select(row=>row.Key).SequenceEqual(
                audit.CurrentReceipts.TakeWhile(row=>row.OperationKey!=operationKey).Select(row=>row.OperationKey)) ||
                audit.LegacyReceipts.Where(row=>row.AccountId==before.AccountId && row.Command is 82 or 83 or 85)
                    .Any(row=>!prefix.Any(prior=>prior.Key==row.OperationKey)))
                throw new InvalidDataException("Historical paid receipt prefix differs from its authenticated commit order.");
            return new(prefix
                .Where(row=>Related(before.AccountId,row.Key,row.Value)).Select(row=>row.Key).ToHashSet(StringComparer.Ordinal),equipmentHistoryScope);
        }
        internal HistorySelection(SoulCoreBattleRoleInputs value,SaveData history,ulong accountId,string battleKey)
        {
        if(value.Version!=CurrentVersion||value.History is null||value.History.Select(x=>x.OperationKey).Distinct(StringComparer.Ordinal).Count()!=value.History.Length)
            throw new InvalidDataException("Core battle lacks its exact versioned role investment/history inputs.");
        foreach(var row in value.History)
            if(!history.Operations.TryGetValue(row.OperationKey,out var operation)||!Related(accountId,row.OperationKey,operation)||FormationReceiptPolicy.RecordHash(operation)!=row.RecordSha256)
                throw new InvalidDataException("Core battle original paid history was removed, relabeled or changed.");
        var expected=history.Operations.TakeWhile(x=>x.Key!=battleKey).Where(x=>Related(accountId,x.Key,x.Value))
            .Select(x=>new SoulCoreBattleHistoryInput(x.Key,FormationReceiptPolicy.RecordHash(x.Value))).ToArray();
        if(!value.History.SequenceEqual(expected))throw new InvalidDataException("Core battle history inputs do not exactly cover the original account's complete preceding paid receipts.");
            keys=value.History.Select(x=>x.OperationKey).ToHashSet(StringComparer.Ordinal);
        }
        internal bool Contains(string key)=>keys.Contains(key);
    }
    private static bool Related(ulong accountId,string key,OperationRecord operation)=>key.StartsWith(accountId+"/",StringComparison.Ordinal)&&
        (operation.ReceiptFormat==EquipmentService.PaidHistoryFormat||SoulToolService.IsReceiptFormat(operation.ReceiptFormat));
}
