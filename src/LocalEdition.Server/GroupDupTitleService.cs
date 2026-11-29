using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.GroupDup.V1;

namespace LocalEdition.Server;

public sealed record GroupDupTitleDefinition(uint Id, string Name, uint Quality, uint MinimumScore, uint MaximumRank,
    uint DamageAddPpm, uint DamageReducePpm);

public static class GroupDupTitleRules
{
    public const uint UnlimitedRank = 999_999_999;
    private static readonly GroupDupTitleDefinition[] Rows =
    [
        new(1, "统领诸神", 7, 12000, 3, 150000, 150000),
        new(2, "睥睨众生", 6, 10000, 10, 120000, 120000),
        new(3, "万魂修罗", 5, 8000, 20, 100000, 100000),
        new(4, "下级神祗", 4, 5000, UnlimitedRank, 80000, 80000),
        new(5, "勇闯神界", 3, 2000, UnlimitedRank, 50000, 50000),
        new(6, "小有名气", 2, 500, UnlimitedRank, 30000, 30000),
        new(7, "默默无闻", 1, 0, UnlimitedRank, 0, 0)
    ];

    public static GroupDupTitleDefinition Resolve(ulong score, uint rank)
    {
        if ((score == 0) != (rank == 0) || rank > UnlimitedRank)
            throw new InvalidDataException("GroupDup title requires the exact current positive score and rank.");
        return Rows.First(row => score >= row.MinimumScore && rank <= row.MaximumRank);
    }

    internal static IEnumerable<GroupDupTitle> Project() => Rows.Select(row => new GroupDupTitle
    {
        DefinitionId = row.Id, Name = row.Name, Quality = row.Quality, MinimumScore = row.MinimumScore,
        MaximumRank = row.MaximumRank, PvpDamageAdd = row.DamageAddPpm / 1_000_000d, PvpDamageSub = row.DamageReducePpm / 1_000_000d
    });
}

public static class GroupDupTitleService
{
    public const string Version = "GD-title-pvp-v1";
    private const string ContractSha256 = "62C6E90A394313A0A4A1E2858EE33B478A66891E0A6218202E984DD2E93979D8";
    private const string SourceSha256 = "2DFD829607C3AD2168A675320235F01BDB1F3E3281189DC4A8CE79B24023FFF9";

    internal static void Activate(SaveData data, string beforeSaveSha256, long at)
    {
        var group = data.GroupDup!;
        var dragon = data.DragonLegend!;
        var receipts = data.FormationReceiptAudit!.CurrentReceipts;
        var stamp = new GroupDupTitleActivation(Version, ContractSha256, SourceSha256, beforeSaveSha256, at,
            receipts.Length, FormationReceiptPolicy.RegistryHash(receipts), new(group.Sequence, GroupDupService.DomainHash(group)),
            new(dragon.Sequence, DragonLegendService.DomainHash(dragon)), "");
        data.GroupDupTitleActivation = stamp with { Signature = Convert.ToHexString(Sign(data, stamp)) };
    }

    internal static (GroupDupTitleBattleContext? Context, Dictionary<ulong, GroupDupFighterTitle>? Fighters) Capture(
        SaveData data, GroupDupTitleDomainHead beforeDragon, DateTimeOffset now, IEnumerable<ulong> owners)
    {
        if (data.GroupDupTitleActivation is not { } active) return (null, null);
        var group = data.GroupDup!;
        if (now.ToUnixTimeMilliseconds() < active.AtMs || now.ToUnixTimeMilliseconds() < group.ObservedAtMs)
            throw new InvalidDataException("DragonLegend match predates the GroupDup title activation or its signed score observation.");
        var receipts = data.FormationReceiptAudit!.CurrentReceipts;
        var week = GroupDupService.BusinessWeek(now);
        var context = new GroupDupTitleBattleContext(Version, week, receipts.Length, FormationReceiptPolicy.RegistryHash(receipts),
            new(group.Sequence, GroupDupService.DomainHash(group)), beforeDragon);
        var ranked = GroupDupService.CurrentRanks(data, group, now);
        return (context, owners.ToDictionary(id => id, id => Freeze(ranked, week, id)));
    }

    public static void ValidateState(SaveData data)
    {
        var active = data.GroupDupTitleActivation;
        if (data.Accounts.Any(account => account.GroupDupTitleRuleVersion !=
                (active is not null && account.World is not null ? Version : null)))
            throw new InvalidDataException("GroupDup title activation and real account rule markers disagree.");
        if (active is null)
        {
            if (data.DragonLegend?.Battles.Values.Any(battle => HasTitleFacts(battle)) == true)
                throw new InvalidDataException("DragonLegend has GroupDup title facts without activation.");
            return;
        }
        if (data.GroupDup is not { } group || data.DragonLegend is not { } dragon ||
            data.DragonLegendTitleActivation is not { } dragonTitles || data.FormationReceiptAudit is not { } audit ||
            active.Version != Version || active.SourceSha256 != SourceSha256 || active.ContractSha256 != ContractSha256 ||
            active.AtMs < group.ActivatedAtMs || active.AtMs < dragonTitles.AtMs || !Hex(active.BeforeSaveSha256) ||
            !Hex(active.Signature) || active.BeforeReceiptCount < 0 || active.BeforeReceiptCount > audit.CurrentReceipts.Length ||
            !CryptographicOperations.FixedTimeEquals(Sign(data, active), Convert.FromHexString(active.Signature)))
            throw new InvalidDataException("GroupDup title activation has no exact signed parent or source rules.");
        var prefix = audit.CurrentReceipts[..active.BeforeReceiptCount];
        var (beforeGroup, beforeDragon) = Heads(data, prefix);
        if (active.BeforeReceiptSha256 != FormationReceiptPolicy.RegistryHash(prefix) ||
            active.BeforeGroup != beforeGroup || active.BeforeDragon != beforeDragon)
            throw new InvalidDataException("GroupDup title activation is detached from either signed source head.");
        foreach (var battle in dragon.Battles.Values)
        {
            var shouldExist = battle.Sequence > active.BeforeDragon.Sequence;
            if (shouldExist != (battle.GroupTitleContext is not null) ||
                battle.First.Concat(battle.Second).Any(role => (role.Fighter.GroupTitle is not null) != (shouldExist && role.Bot is null)))
                throw new InvalidDataException($"DragonLegend match {battle.Id} has incomplete or preactivation GroupDup title facts.");
        }
    }

    public static void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal static void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);
        if (data.GroupDupTitleActivation is not { } active) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var receipts = data.FormationReceiptAudit!.CurrentReceipts;
        var (groupHead, dragonHead) = Heads(data, []);
        var groupAt = data.GroupDup!.ActivatedAtMs;
        var scores = new Dictionary<DateOnly, Dictionary<ulong, ulong>>();
        for (var index = 0; index < receipts.Length; index++)
        {
            var entry = receipts[index];
            var operation = data.Operations[entry.OperationKey];
            if (operation.GroupDupReceipt is { } group)
            {
                groupHead = new(group.Sequence, group.AfterDomainSha256);
                groupAt = group.AtMs;
                if (group.Battle is { } bytes)
                {
                    var week = Week(group.AtMs);
                    if (!scores.TryGetValue(week, out var byAccount)) scores.Add(week, byAccount = []);
                    foreach (var row in GroupDupWeekMailService.ProtectedBattleScores(entry, operation, group, bytes))
                        byAccount[row.AccountId] = checked(byAccount.GetValueOrDefault(row.AccountId) + row.Score);
                }
            }
            if (operation.GroupDupCrossSettlement is { } cs)
            {
                groupHead = new(cs.HomeSequence, cs.AfterDomainSha256);
                groupAt = cs.AtMs;
                var week = Week(cs.AtMs);
                if (!scores.TryGetValue(week, out var byAccount)) scores.Add(week, byAccount = []);
                var personal = GroupDupSettlement.Parser.ParseFrom(cs.Personal.Settlement);
                byAccount[entry.AccountId] = checked(byAccount.GetValueOrDefault(entry.AccountId) + personal.Score);
            }
            if (DragonLegendService.HasCrossPersonalReceipt(operation))
            {
                var fact = operation.CrossDragonLegendMirror!;
                if (fact.HomeSequence != dragonHead.Sequence + 1 || fact.BeforeDomainSha256 != dragonHead.Sha256)
                    throw new InvalidDataException($"CrossDragonLegend title source prefix differs at {entry.OperationKey}.");
                dragonHead = new(fact.HomeSequence, fact.AfterDomainSha256!);
            }
            if (operation.DragonLegendReceipt is not { } dragon) continue;
            if (dragon.Battle is { } battle)
            {
                if (index < active.BeforeReceiptCount)
                {
                    if (HasTitleFacts(battle))
                        throw new InvalidDataException($"DragonLegend match {battle.Id} borrowed future GroupDup title facts.");
                }
                else
                {
                    var week = Week(battle.AtMs);
                    var expected = new GroupDupTitleBattleContext(Version, week, index, FormationReceiptPolicy.RegistryHash(receipts[..index]),
                        groupHead, dragonHead);
                    if (battle.GroupTitleContext != expected || dragon.BeforeDomainSha256 != dragonHead.Sha256 ||
                        battle.AtMs < active.AtMs || battle.AtMs < groupAt)
                        throw new InvalidDataException($"DragonLegend match {battle.Id} lacks its exact global GroupDup and Dragon prefixes.");
                    var ranked = scores.TryGetValue(week, out var byAccount)
                        ? GroupDupRankRules.Order(byAccount.Select(row => new GroupDupRankEntry(row.Key, row.Value))) : [];
                    if (battle.First.Concat(battle.Second).Where(role => role.Bot is null)
                            .Any(role => role.Fighter.GroupTitle != Freeze(ranked, week, role.Fighter.AccountId)))
                        throw new InvalidDataException($"DragonLegend match {battle.Id} GroupDup title differs from its signed pre-match score and rank.");
                }
            }
            dragonHead = new(dragon.Sequence, dragon.AfterDomainSha256);
        }
    }

    private static (GroupDupTitleDomainHead Group, GroupDupTitleDomainHead Dragon) Heads(SaveData data, LegacyFormationReceipt[] prefix)
    {
        var group = data.GroupDup!;
        var dragon = data.DragonLegend!;
        GroupDupTitleDomainHead groupHead = new(0, GroupDupService.InitialDomainHash(group));
        GroupDupTitleDomainHead dragonHead = new(0, DragonLegendService.DomainHash(DragonLegendService.NewState(dragon.BeforeActivationSha256, dragon.ActivatedAtMs)));
        foreach (var entry in prefix)
        {
            var operation = data.Operations[entry.OperationKey];
            if (operation.GroupDupReceipt is { } g) groupHead = new(g.Sequence, g.AfterDomainSha256);
            if (operation.GroupDupCrossSettlement is { } gc) groupHead = new(gc.HomeSequence, gc.AfterDomainSha256);
            if (operation.DragonLegendReceipt is { } d) dragonHead = new(d.Sequence, d.AfterDomainSha256);
            if (DragonLegendService.HasCrossPersonalReceipt(operation) && operation.CrossDragonLegendMirror is { } dc)
                dragonHead = new(dc.HomeSequence, dc.AfterDomainSha256!);
        }
        return (groupHead, dragonHead);
    }

    private static GroupDupFighterTitle Freeze(GroupDupRankEntry[] ranked, DateOnly week, ulong id)
    {
        var rank = GroupDupRankRules.RankOf(ranked, id);
        var score = rank == 0 ? 0UL : ranked[rank - 1].Score;
        var title = GroupDupTitleRules.Resolve(score, rank);
        return new(Version, week, id, score, rank, title.Id, title.DamageAddPpm, title.DamageReducePpm);
    }

    private static bool HasTitleFacts(DragonLegendBattleFact battle) => battle.GroupTitleContext is not null ||
        battle.First.Concat(battle.Second).Any(role => role.Fighter.GroupTitle is not null);
    private static DateOnly Week(long at) => GroupDupService.BusinessWeek(DateTimeOffset.FromUnixTimeMilliseconds(at));
    private static bool Hex(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    private static byte[] Sign(SaveData data, GroupDupTitleActivation stamp) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("GroupDup title activation requires the paired authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(stamp with { Signature = "" }));
}
