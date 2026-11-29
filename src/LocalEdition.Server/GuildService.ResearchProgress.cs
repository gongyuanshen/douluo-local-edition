using DLHH.Protocol.Guild.V1;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    public static (GuildLevelRule Rule, ulong Experience) ResearchProgressAt(SaveData data, ulong guildId,
        ulong economyBound, ulong spent, ulong researchSequenceBound, ulong dungeonBound, ulong warBound,bool includePendingPublication=false) =>
        ResearchProgress(data,guildId,economyBound,spent,researchSequenceBound,dungeonBound,warBound,null,includePendingPublication);

    internal static (GuildLevelRule Rule, ulong Experience) ResearchProgress(SaveData data, ulong guildId,
        ulong economyBound, ulong spent, ulong researchSequenceBound, ulong dungeonBound, ulong warBound,
        ResearchHistory? history, bool includePendingPublication=false)
    {
        if(warBound!=0)return ResearchProgressWithWar(data,guildId,economyBound,spent,researchSequenceBound,dungeonBound,warBound,history,includePendingPublication);
        var rules = economyBaseRules.Value.BaseRules.Levels;
        var maximum = rules.Aggregate(0uL,(sum,row) => checked(sum + row.MaximumExperience));
        var income = ResearchHands(data,guildId,history).Where(hand => hand.Id < economyBound)
            .Select(hand => (Economy: hand.Id, Dungeon: hand.DungeonSequenceBound ?? 0, Experience: hand.Experience))
            .Concat(DungeonIncomeAt(data,guildId,economyBound,researchSequenceBound,dungeonBound,history)
                .Select(receipt => (Economy: receipt.EconomyNextSequence, Dungeon: receipt.Sequence, Experience: receipt.Experience)))
            .OrderBy(row => row.Economy).ThenBy(row => row.Dungeon);
        var debits = (history?.Debits[guildId] ?? data.Operations.Values.Where(GuildResearchService.IsReceipt)
            .Select(operation => operation.GuildResearchReceipt!).Where(receipt => receipt.Expected.GuildId == guildId))
            .Where(receipt => receipt.Sequence < researchSequenceBound)
            .OrderBy(receipt => receipt.EconomyNextSequence).ThenBy(receipt => receipt.DungeonSequenceBound ?? 0).ThenBy(receipt => receipt.Sequence).ToArray();
        var debitIndex = 0; var paidBeforeHand = 0uL; var earned = 0uL; var discarded = 0uL;
        foreach (var row in income)
        {
            while (debitIndex < debits.Length && (debits[debitIndex].EconomyNextSequence < row.Economy ||
                debits[debitIndex].EconomyNextSequence == row.Economy && (debits[debitIndex].DungeonSequenceBound ?? 0) <= row.Dungeon))
            {
                var receipt = debits[debitIndex++];
                paidBeforeHand = checked(paidBeforeHand + receipt.FundsBefore - receipt.FundsAfter);
            }
            earned = checked(earned + row.Experience);
            var net = checked(earned - paidBeforeHand);
            if (net > maximum) discarded = Math.Max(discarded,net - maximum);
        }
        // Only actual income creates overflow; a later research debit never recovers discarded XP.
        var experience = checked(earned - spent - discarded);
        foreach (var rule in rules)
        {
            if (rule.Level == 10) return (rule.Clone(),Math.Min(experience,rule.MaximumExperience));
            if (experience < rule.MaximumExperience) return (rule.Clone(),experience);
            experience -= rule.MaximumExperience;
        }
        throw new InvalidDataException("The original guild level table has no terminal level10.");
    }

    private static (GuildLevelRule Rule,ulong Experience) ResearchProgressWithWar(SaveData data,ulong guildId,
        ulong economyBound,ulong spent,ulong researchBound,ulong dungeonBound,ulong warBound,ResearchHistory? history,bool includePendingPublication)
    {
        if(data.GuildWar is null || warBound>data.GuildWar.NextSequence)
            throw new InvalidDataException("War XP requires its exact explicitly activated ledger prefix.");
        var audit=data.FormationReceiptAudit??throw new InvalidDataException("War XP requires protected global receipt chronology.");
        var order=history?.AppendOrder??ResearchAppendOrder(data,audit);
        var hands=ResearchHands(data,guildId,history).Where(hand=>hand.Id<economyBound).ToDictionary(hand=>hand.Id,hand=>hand.Experience);
        var dungeons=DungeonIncomeAt(data,guildId,economyBound,researchBound,dungeonBound,history).ToDictionary(receipt=>receipt.Sequence,receipt=>receipt.Experience);
        var wars=WarIncomeAt(data,guildId,economyBound,researchBound,dungeonBound,warBound,history).ToDictionary(receipt=>receipt.Sequence,receipt=>receipt.Experience);
        var events=new List<(int Order,ulong Income,ulong Debit)>();var pending=0;
        foreach(var operation in history?.IncomeOperations??(IEnumerable<OperationRecord>)data.Operations.Values)
        {
            ulong income=0,debit=0;
            if(IsResearchDeal(operation.GuildEconomyReceipt))income=hands.GetValueOrDefault(operation.GuildEconomyReceipt!.Sequence);
            else if(operation.GuildDungeonReceipt is {} dungeon)income=dungeons.GetValueOrDefault(dungeon.Sequence);
            else if(operation.GuildWarReceipt is {} war)income=wars.GetValueOrDefault(war.Sequence);
            else if(operation.GuildResearchReceipt is {} research && research.Expected.GuildId==guildId && research.Sequence<researchBound)
                debit=checked(research.FundsBefore-research.FundsAfter);
            if(income==0 && debit==0)continue;
            if(!order.TryGetValue(operation,out var index))
            {
                // A live235/176 publishes its post-income entry before filling Response and appending its audit row.
                if(!includePendingPublication || operation.Response.Length!=0 || operation.GuildDungeonReceipt is null && operation.GuildWarReceipt is null || ++pending!=1)
                    throw new InvalidDataException("Persisted XP income/spend has no protected global append position.");
                index=audit.CurrentReceipts.Length;
            }
            events.Add((index,income,debit));
        }
        var rules=economyBaseRules.Value.BaseRules.Levels;var maximum=rules.Aggregate(0UL,(sum,row)=>checked(sum+row.MaximumExperience));
        ulong earned=0,paid=0,discarded=0;
        foreach(var row in events.OrderBy(row=>row.Order))
        {
            paid=checked(paid+row.Debit);
            if(row.Income==0)continue;
            earned=checked(earned+row.Income);var net=checked(earned-paid);
            if(net>maximum)discarded=Math.Max(discarded,net-maximum);
        }
        var experience=checked(earned-spent-discarded);
        foreach(var rule in rules)
        {
            if(rule.Level==10)return(rule.Clone(),Math.Min(experience,rule.MaximumExperience));
            if(experience<rule.MaximumExperience)return(rule.Clone(),experience);
            experience-=rule.MaximumExperience;
        }
        throw new InvalidDataException("The original guild level table has no terminal level10.");
    }

    private static bool IsResearchDeal(GuildEconomyReceipt? receipt) =>
        receipt is { Command:146, Action:(uint)GuildFlipAction.Deal };

    private static Dictionary<OperationRecord,int> ResearchAppendOrder(SaveData data,FormationReceiptAudit audit) =>
        audit.CurrentReceipts.Select((row,index)=>(Record:data.Operations[row.OperationKey],Index:index))
            .ToDictionary(row=>row.Record,row=>row.Index);

    internal static IEnumerable<GuildFlipHand> ResearchHands(SaveData data,ulong guildId,ResearchHistory? history) =>
        history?.Hands[guildId] ?? data.GuildEconomy!.Accounts.Values.SelectMany(account=>account.Hands.Values)
            .Where(hand=>hand.Membership.GuildId==guildId);

    internal static IEnumerable<GuildDungeonReceipt> DungeonIncomeAt(SaveData data,ulong guildId,
        ulong economyBound,ulong researchBound,ulong dungeonBound,ResearchHistory? history=null) =>
        (history?.Dungeons[guildId] ?? data.Operations.Values.Select(operation=>operation.GuildDungeonReceipt)
            .OfType<GuildDungeonReceipt>().Where(receipt=>receipt.Expected.GuildId==guildId))
        .Where(receipt=>receipt.Sequence<dungeonBound && receipt.EconomyNextSequence<=economyBound &&
            receipt.ResearchNextSequence<=researchBound && receipt.Experience!=0);

    internal static IEnumerable<GuildWarExperienceIncome> WarIncomeAt(SaveData data,ulong guildId,
        ulong economyBound,ulong researchBound,ulong dungeonBound,ulong warBound,ResearchHistory? history) =>
        (history is null ? GuildWarService.IncomeAt(data,guildId,warBound) : history.Wars[guildId].Where(receipt=>receipt.Sequence<warBound))
        .Where(receipt=>receipt.EconomyNextSequence<=economyBound && receipt.ResearchNextSequence<=researchBound &&
            receipt.DungeonNextSequence<=dungeonBound);

    // Reuse only while the receipt graph is unchanged (cold audit or one read-only projection).
    internal sealed class ResearchHistory
    {
        internal ILookup<ulong,GuildFlipHand> Hands { get; }
        internal ILookup<ulong,GuildDungeonReceipt> Dungeons { get; }
        internal ILookup<ulong,GuildResearchReceipt> Debits { get; }
        internal ILookup<ulong,GuildWarExperienceIncome> Wars { get; }
        internal IEnumerable<OperationRecord> IncomeOperations { get; }
        private readonly Lazy<Dictionary<OperationRecord,int>> _appendOrder;
        internal Dictionary<OperationRecord,int> AppendOrder => _appendOrder.Value;

        internal ResearchHistory(SaveData data)
        {
            Hands=data.GuildEconomy!.Accounts.Values.SelectMany(account=>account.Hands.Values).ToLookup(hand=>hand.Membership.GuildId);
            var source=data.Operations.Values.Where(operation=>IsResearchDeal(operation.GuildEconomyReceipt) ||
                operation.GuildDungeonReceipt is not null || GuildWarService.IsReceipt(operation) || GuildResearchService.IsReceipt(operation)).ToArray();
            IncomeOperations=source;
            Dungeons=source.Select(operation=>operation.GuildDungeonReceipt).OfType<GuildDungeonReceipt>().ToLookup(receipt=>receipt.Expected.GuildId);
            Debits=source.Where(GuildResearchService.IsReceipt).Select(operation=>operation.GuildResearchReceipt!)
                .ToLookup(receipt=>receipt.Expected.GuildId);
            Wars=source.Where(GuildWarService.IsReceipt).Select(operation=>operation.GuildWarReceipt!)
                .Where(receipt=>receipt.Battle is { Experience:>0 })
                .ToLookup(receipt=>receipt.Expected.GuildId,receipt=>new GuildWarExperienceIncome(receipt.Sequence,
                    receipt.EconomyNextSequence,receipt.ResearchNextSequence,receipt.DungeonNextSequence,receipt.Battle!.Experience));
            _appendOrder=new(()=>ResearchAppendOrder(data,data.FormationReceiptAudit??
                throw new InvalidDataException("War XP requires protected global receipt chronology.")));
        }
    }
}
