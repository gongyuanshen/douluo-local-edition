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
    internal static SoulCoreBattleRoleInputs Capture(SaveData data,AccountRecord account) =>
        Capture(account,data.Operations.Where(row=>Related(account.AccountId,row.Key,row.Value)));

    private static SoulCoreBattleRoleInputs Capture(AccountRecord account,IEnumerable<KeyValuePair<string,OperationRecord>> operations)
    {
        var value=new SoulCoreBattleRoleInputs(CurrentVersion,account.HiddenWeaponState,account.NextHeroInstanceId,
            account.NextEquipmentInstanceId,account.NextSoulBoneInstanceId,account.NextSoulToolInstanceId,account.EquipmentInvestments,
            account.EquipmentPaidCursors,account.SoulBoneInvestments,account.SoulToolInvestments,account.TrainingInvestments,
            account.PromotionInvestments,operations
                .Select(x=>new SoulCoreBattleHistoryInput(x.Key,FormationReceiptPolicy.RecordHash(x.Value))).ToArray());
        // Freeze the actual mutable investment objects before executing this battle.
        return JsonSerializer.Deserialize<SoulCoreBattleRoleInputs>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    }

    // A command-local index, used only before a known action can change any relevant receipt, or on an unmodified detached read.
    // Preserve the source's interleaving of equipment and soul tools; sorting/grouping by subsystem would change the signed history.
    internal sealed class BeforeCurrentAction(SaveData source)
    {
        private readonly ILookup<string,KeyValuePair<string,OperationRecord>> byOwner=source.Operations
            .Where(row=>IsBattleInput(row.Value)).Select(row=>(Row:row,OwnerEnd:row.Key.IndexOf('/')))
            .Where(row=>row.OwnerEnd>=0).ToLookup(row=>row.Row.Key[..row.OwnerEnd],row=>row.Row,StringComparer.Ordinal);
        internal IReadOnlyList<string> EquipmentKeys(ulong owner)=>byOwner[owner.ToString()]
            .Where(row=>row.Value.ReceiptFormat==EquipmentService.PaidHistoryFormat).Select(row=>row.Key).ToArray();
        internal SoulCoreBattleRoleInputs Capture(AccountRecord account)=>SoulCoreBattleRoleInputs.Capture(account,byOwner[account.AccountId.ToString()]);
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
        private readonly string[] orderedEquipmentKeys;
        internal ReadOnlySpan<string> OrderedEquipmentKeys=>orderedEquipmentKeys;
        internal EquipmentService.PaidHistoryScope? EquipmentHistoryScope { get; }
        private HistorySelection(KeyValuePair<string,OperationRecord>[] selected,EquipmentService.PaidHistoryScope? equipmentHistoryScope)
        {
            keys=selected.Select(row=>row.Key).ToHashSet(StringComparer.Ordinal);
            orderedEquipmentKeys=selected.Where(row=>row.Value.ReceiptFormat==EquipmentService.PaidHistoryFormat).Select(row=>row.Key).ToArray();
            EquipmentHistoryScope=equipmentHistoryScope;
        }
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
                .Where(row=>Related(before.AccountId,row.Key,row.Value)).ToArray(),equipmentHistoryScope);
        }
        internal HistorySelection(SoulCoreBattleRoleInputs value,SaveData history,ulong accountId,string battleKey)
        {
            if (value.Version != CurrentVersion || value.History is null)
                throw new InvalidDataException("Core battle lacks its exact versioned role investment/history inputs.");
            var prefix = history.Operations.TakeWhile(x => x.Key != battleKey).Where(x => Related(accountId, x.Key, x.Value));
            var expected = prefix.Select(x => new SoulCoreBattleHistoryInput(x.Key, FormationReceiptPolicy.RecordHash(x.Value)));
            if (!value.History.SequenceEqual(expected))
                throw new InvalidDataException("Core battle history inputs do not exactly cover the original account's complete preceding paid receipts.");
            keys = value.History.Select(row=>row.OperationKey).ToHashSet(StringComparer.Ordinal);
            orderedEquipmentKeys = value.History.Where(row=>history.Operations[row.OperationKey].ReceiptFormat==EquipmentService.PaidHistoryFormat)
                .Select(row=>row.OperationKey).ToArray();
        }
        internal bool Contains(string key)=>keys.Contains(key);
    }
    private static bool Related(ulong accountId,string key,OperationRecord operation)=>key.StartsWith(accountId+"/",StringComparison.Ordinal)&&IsBattleInput(operation);
    private static bool IsBattleInput(OperationRecord operation)=>
        operation.ReceiptFormat==EquipmentService.PaidHistoryFormat||SoulToolService.IsReceiptFormat(operation.ReceiptFormat);
}
