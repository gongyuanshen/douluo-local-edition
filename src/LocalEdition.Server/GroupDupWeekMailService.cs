using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.GroupDup.V1;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class GroupDupWeekMailService(LocalStore store, TimeProvider clock)
{
    public const string Version = "GD-week-mail-v1";
    public const string SourceSha256 = "FD4AA63C7B4F5A30B79BE20754F8830FE3765A1059F44B404E5E1283833868A2";
    private const string ContractSha256 = "F5B40B6AA069508A2842258268CF77B22831739597637C14F38E81AA422FACDA";
    private const string MailTitle = "共战神界周榜奖励";
    private static readonly (uint LastRank, uint DefinitionId, uint Quantity)[] Tiers =
    [
        (1, 40538, 6), (2, 40538, 5), (3, 40538, 4), (5, 40538, 3),
        (10, 40538, 2), (20, 40537, 5), (30, 40537, 4), (50, 40537, 3)
    ];
    private readonly object settlements = new();

    public static (uint DefinitionId, uint Quantity)? AwardFor(uint rank)
    {
        if (rank == 0 || rank > Tiers[^1].LastRank) return null;
        var row = Tiers.First(tier => tier.LastRank >= rank);
        return (row.DefinitionId, row.Quantity);
    }

    public static IEnumerable<GroupDupRankReward> ProjectRankRewards()
    {
        uint start = 1;
        foreach (var (lastRank, definitionId, quantity) in Tiers)
        {
            var band = new GroupDupRankReward { StartRank = start, EndRank = lastRank };
            band.Rewards.Add(new GroupDupReward
            {
                RewardType = 4,
                DefinitionId = definitionId,
                Quantity = quantity
            });
            yield return band;
            start = lastRank + 1;
        }
    }

    internal static void Activate(SaveData data, string beforeSaveSha256, DateTimeOffset now)
    {
        var week = GroupDupService.BusinessWeek(now);
        data.GroupDupWeekMail = new()
        {
            Version = Version, SourceSha256 = SourceSha256, ContractSha256 = ContractSha256, BeforeSaveSha256 = beforeSaveSha256,
            ActivatedAtMs = now.ToUnixTimeMilliseconds(), ObservedAtMs = now.ToUnixTimeMilliseconds(),
            FirstWeek = week, NextWeek = week, Signature = ""
        };
        Seal(data, data.GroupDupWeekMail);
    }

    public void SettleNow()
    {
        lock (settlements)
        {
            if (!store.ReadSettlementDecision(data => IsDue(data, clock.GetUtcNow()))) return;
            store.Commit(data => { SettleDue(data, clock.GetUtcNow()); return true; });
        }
    }

    public static void SettleDue(SaveData data, DateTimeOffset now)
    {
        if (!IsDue(data, now)) return;
        FormationReceiptPolicy.RequireCurrent(data);
        var state = data.GroupDupWeekMail!;
        var current = GroupDupService.BusinessWeek(now);
        var at = now.ToUnixTimeMilliseconds();
        var sources = ReadProtectedBattles(data);
        while (state.NextWeek < current)
        {
            var result = Rebuild(state.NextWeek, at, sources);
            foreach (var row in result.Awards)
            {
                var account = WorldService.RequireAccount(data, row.AccountId);
                var world = WorldService.ReadSavedWorld(account);
                var mail = MailEntry.Parser.ParseFrom(row.Mail);
                if (world.Mailbox.Baseline.Mails.Any(item => item.MailId == mail.MailId))
                    throw new InvalidDataException($"GroupDup week mail ID collision for account {account.AccountId}, week {WeekText(result.Week)}.");
                world.Mailbox.Baseline.Mails.Add(mail);
                MailService.ValidateMailbox(world.Mailbox);
                account.World = world.ToByteArray();
            }
            state.Settlements.Add(result);
            state.NextWeek = state.NextWeek.AddDays(7);
        }
        state.ObservedAtMs = at;
        Seal(data, state);
    }

    internal static void RequireUnsettledBattleWeek(SaveData data, DateTimeOffset now)
    {
        if (data.GroupDupWeekMail is { } state && GroupDupService.BusinessWeek(now) < state.NextWeek)
            throw new InvalidDataException("GroupDup battle clock is behind an already settled week.");
    }

    private static bool IsDue(SaveData data, DateTimeOffset now)
    {
        if (data.GroupDupWeekMail is not { } state) return false;
        var at = now.ToUnixTimeMilliseconds();
        DurableClockBehindException.ThrowIfBehind("GroupDup week mail", at, Math.Max(state.ObservedAtMs, data.GroupDup!.ObservedAtMs));
        return state.NextWeek < GroupDupService.BusinessWeek(now);
    }

    public static bool IsWeekMail(SaveData data, MailEntry mail) =>
        mail.Title == MailTitle || data.GroupDupWeekMail is { } state && AwardMail(state, mail.MailId) is not null;

    public static void RequireMail(SaveData data, ulong account, MailEntry mail)
    {
        var state = data.GroupDupWeekMail ?? throw new InvalidDataException("GroupDup week mail has no signed activation.");
        RequireSignature(data, state);
        VerifyMail(account, mail, AwardMail(state, mail.MailId));
    }

    internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data) =>
        MailService.IndexedVerifier<ulong, GroupDupWeekMailAward>(
            () => data.GroupDupWeekMail?.Settlements.SelectMany(row => row.Awards)
                .ToLookup(row => MailEntry.Parser.ParseFrom(row.Mail).MailId),
            (_, mail) => mail.MailId, mail => mail.Title == MailTitle,
            () => RequireSignature(data, data.GroupDupWeekMail ?? throw new InvalidDataException("GroupDup week mail has no signed activation.")),
            VerifyMail);

    private static void VerifyMail(ulong account, MailEntry mail, GroupDupWeekMailAward? source)
    {
        if (source is null || source.AccountId != account || !Immutable(mail).AsSpan().SequenceEqual(source.Mail))
            throw new InvalidDataException("GroupDup week mail differs from its exact signed owner or attachment.");
    }

    public static void ValidateState(SaveData data)
    {
        var state = data.GroupDupWeekMail;
        if (data.Accounts.Any(account => account.GroupDupWeekMailRuleVersion !=
            (state is not null && account.World is not null ? Version : null)))
            throw new InvalidDataException("GroupDup week mail activation and account markers disagree.");
        if (state is null) return;
        RequireSignature(data, state);
        if (data.GroupDup is not { } group || state.ActivatedAtMs < group.ActivatedAtMs ||
            state.ActivatedAtMs <= 0 || state.ObservedAtMs < state.ActivatedAtMs || !Hex(state.BeforeSaveSha256) ||
            state.FirstWeek != GroupDupService.BusinessWeek(DateTimeOffset.FromUnixTimeMilliseconds(state.ActivatedAtMs)))
            throw new InvalidDataException("GroupDup week mail has no exact activation week.");

        Dictionary<(ulong Account, ulong MailId), byte[]> expected = [];
        HashSet<ulong> protectedIds = [];
        var week = state.FirstWeek;
        var observed = state.ActivatedAtMs;
        foreach (var settled in state.Settlements)
        {
            if (settled.Week != week || settled.CutoffMs != WeekStart(week.AddDays(7)) ||
                settled.CommittedAtMs < settled.CutoffMs || settled.CommittedAtMs < observed ||
                settled.Awards.Length > 50 || settled.Awards.Select(row => row.AccountId).Distinct().Count() != settled.Awards.Length ||
                !settled.Battles.Select(row => row.Sequence).SequenceEqual(settled.Battles.Select(row => row.Sequence).Distinct().Order()) ||
                settled.Battles.Any(row => row.AtMs < WeekStart(week) || row.AtMs >= settled.CutoffMs || !Hex(row.RecordSha256)))
                throw new InvalidDataException("GroupDup week mail settlement lost its contiguous period or protected source order.");
            for (var index = 0; index < settled.Awards.Length; index++)
            {
                var row = settled.Awards[index];
                var mail = BuildMail(week, row.AccountId, row.Score, checked((uint)index + 1), settled.CutoffMs);
                if (row.AccountId == 0 || row.Rank != index + 1 || row.Score == 0 || !row.Mail.AsSpan().SequenceEqual(mail.ToByteArray()) ||
                    !protectedIds.Add(mail.MailId))
                    throw new InvalidDataException("GroupDup week mail signed rank or attachment differs from the source table.");
                expected.Add((row.AccountId, mail.MailId), row.Mail);
            }
            observed = settled.CommittedAtMs;
            week = week.AddDays(7);
        }
        if (state.NextWeek != week || state.ObservedAtMs != observed)
            throw new InvalidDataException("GroupDup week mail cursor disagrees with its complete protected period history.");

        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
        {
            if (expected.Remove((account.AccountId, mail.MailId), out var source))
            {
                if (!Immutable(mail).AsSpan().SequenceEqual(source))
                    throw new InvalidDataException("GroupDup week mail actual mailbox bytes differ from signed attachment.");
            }
            else if (mail.Title == MailTitle || protectedIds.Contains(mail.MailId))
                throw new InvalidDataException("GroupDup week mail has an unexpected mailbox entry or recipient.");
        }
        if (expected.Count != 0) throw new InvalidDataException("GroupDup week mail is missing an actual settled mailbox entry.");
    }

    public static void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal static void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);
        if (data.GroupDupWeekMail is not { } state || state.Settlements.Count == 0) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var sources = ReadProtectedBattles(data);
        foreach (var settled in state.Settlements)
        {
            var rebuilt = Rebuild(settled.Week, settled.CommittedAtMs, sources);
            if (!JsonSerializer.SerializeToUtf8Bytes(rebuilt).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(settled)))
                throw new InvalidDataException($"GroupDup week mail ranks and attachment do not reconstruct from signed battle facts for {WeekText(settled.Week)}.");
        }
    }

    private static GroupDupWeekMailSettlement Rebuild(DateOnly week, long at,
        (GroupDupWeekMailBattle Source, GroupDupRankEntry[] Scores)[] sources)
    {
        var from = WeekStart(week);
        var cutoff = WeekStart(week.AddDays(7));
        var battles = sources.Where(row => row.Source.AtMs >= from && row.Source.AtMs < cutoff).ToArray();
        var tallies = battles.SelectMany(row => row.Scores).GroupBy(row => row.AccountId)
            .Select(group => new GroupDupRankEntry(group.Key, group.Aggregate(0UL, (sum, row) => checked(sum + row.Score))));
        var (ranked, _) = GroupDupRankRules.Rank(tallies, 0);
        return new(week, cutoff, at, battles.Select(row => row.Source).ToArray(), ranked.Select((row, index) =>
        {
            var rank = checked((uint)index + 1);
            return new GroupDupWeekMailAward(row.AccountId, row.Score, rank, BuildMail(week, row.AccountId, row.Score, rank, cutoff).ToByteArray());
        }).ToArray());
    }

    private static (GroupDupWeekMailBattle Source, GroupDupRankEntry[] Scores)[] ReadProtectedBattles(SaveData data)
    {
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("GroupDup week mail requires the actual signed receipt registry.");
        var result = new List<(GroupDupWeekMailBattle, GroupDupRankEntry[])>();
        foreach (var entry in audit.CurrentReceipts)
        {
            if (!data.Operations.TryGetValue(entry.OperationKey, out var operation))
                throw new InvalidDataException("GroupDup week mail source is missing a protected operation.");
            if (operation.GroupDupReceipt is { Battle: { } bytes } receipt)
                result.Add((new(entry.OperationKey, entry.RecordSha256, receipt.Sequence, receipt.AtMs),
                    ProtectedBattleScores(entry, operation, receipt, bytes)));
            else if (operation.GroupDupCrossSettlement is { } cs)
            {
                var personal = GroupDupSettlement.Parser.ParseFrom(cs.Personal.Settlement);
                result.Add((new(entry.OperationKey, entry.RecordSha256, cs.HomeSequence, cs.AtMs),
                    [new GroupDupRankEntry(entry.AccountId, personal.Score)]));
            }
        }
        return result.ToArray();
    }

    internal static GroupDupRankEntry[] ProtectedBattleScores(LegacyFormationReceipt entry, OperationRecord operation,
        GroupDupReceipt receipt, byte[] bytes)
    {
        var battle = GroupDupService.ParseBattle(bytes);
        var request = ExecuteGroupDupActionRequest.Parser.ParseFrom(receipt.Request);
        var group = request.Action == "battle-room";
        if (entry.AccountId != receipt.AccountId || entry.Command != 221 || operation.ReceiptFormat != GroupDupCatalog.Version ||
            entry.OperationKey != GroupDupService.Key(receipt.AccountId, request.OperationId) || request.OperationId.Length != 16 ||
            operation.CommittedAtMs != battle.CreatedAtMs || receipt.AtMs != battle.CreatedAtMs || receipt.Sequence != battle.BattleId ||
            request.Action is not ("battle-room" or "battle-single") || receipt.Participants.Count != (group ? 2 : 1) ||
            !group && request.StageId != battle.StageId || !receipt.Participants.ContainsKey(receipt.AccountId) ||
            !battle.Owners.Select(owner => owner.AccountId).ToHashSet().SetEquals(receipt.Participants.Keys) ||
            FormationReceiptPolicy.RecordHash(operation) != entry.RecordSha256)
            throw new InvalidDataException("GroupDup score source battle lacks its exact signed operation identity.");
        return receipt.Participants.Select(row =>
        {
            var personal = GroupDupSettlement.Parser.ParseFrom(row.Value.Settlement);
            if (personal.PlayerId != row.Key || personal.StageId != battle.StageId || personal.Group != group ||
                personal.ClaimedAtMs != checked((ulong)receipt.AtMs) ||
                row.Value.AfterScore != checked(row.Value.BeforeScore + personal.Score) ||
                !battle.Won && personal.Score != 0)
                throw new InvalidDataException("GroupDup score source disagrees with its signed participant settlement.");
            return new GroupDupRankEntry(row.Key, personal.Score);
        }).ToArray();
    }

    private static MailEntry BuildMail(DateOnly week, ulong account, ulong score, uint rank, long cutoff)
    {
        var award = AwardFor(rank) ?? throw new InvalidDataException("GroupDup week mail has no source reward band.");
        var mail = new MailEntry
        {
            MailId = MailId(week, account), Category = MailCategory.System, Title = MailTitle,
            Content = FormattableString.Invariant($"共战神界 {WeekText(week)} 周积分榜第 {rank} 名，积分 {score}。"),
            CreatedAtMs = checked((ulong)cutoff), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(new MailAttachment { RewardType = 4, DefinitionId = award.DefinitionId, Quantity = award.Quantity });
        return mail;
    }

    private static ulong MailId(DateOnly week, ulong account)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{SourceSha256}/{WeekText(week)}/{account}")));
        var id = BinaryPrimitives.ReadUInt64BigEndian(bytes) & (ulong)long.MaxValue;
        return id != 0 ? id : throw new InvalidDataException("GroupDup week mail deterministic identity is zero.");
    }

    private static GroupDupWeekMailAward? AwardMail(GroupDupWeekMailWorldState state, ulong mailId) =>
        state.Settlements.SelectMany(row => row.Awards).SingleOrDefault(row => MailEntry.Parser.ParseFrom(row.Mail).MailId == mailId);

    private static byte[] Immutable(MailEntry mail)
    {
        var source = mail.Clone();
        source.Read = false;
        source.Claimed = false;
        return source.ToByteArray();
    }

    private static string WeekText(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static long WeekStart(DateOnly week) =>
        new DateTimeOffset(week.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    private static byte[] Sign(SaveData data, GroupDupWeekMailWorldState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("GroupDup week mail requires the independent save authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));

    private static void Seal(SaveData data, GroupDupWeekMailWorldState state) =>
        state.Signature = Convert.ToHexString(Sign(data, state));

    private static void RequireSignature(SaveData data, GroupDupWeekMailWorldState state)
    {
        if (state.Version != Version || state.ContractSha256 != ContractSha256 || state.SourceSha256 != SourceSha256 ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("GroupDup week mail signed domain differs from its source.");
    }
}
