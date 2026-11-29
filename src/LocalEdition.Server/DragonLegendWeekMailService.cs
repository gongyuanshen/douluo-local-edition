using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Mail.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class DragonLegendWeekMailService(LocalStore store, TimeProvider clock)
{
    public const string Version = "DL-week-mail-v1";
    public const string SourceSha256 = "B0EA593D4CF5B08DC1CFE6A6F504C404A7AE6289E57174B5EE2E03A8454EF805";
    private const string ContractSha256 = "870906CB39998943D6F95C532417209A72A1D9AEC310621E24D95229387BAB19";
    private const string MailTitle = "龙神传说周榜奖励";
    private static readonly (int LastRank, uint Points)[] Tiers =
    [
        (1, 5000), (2, 4700), (3, 4400), (5, 4100), (10, 3800), (20, 3500), (35, 3200),
        (55, 2900), (80, 2600), (110, 2300), (145, 2000), (185, 1700), (235, 1400), (300, 1100)
    ];
    private readonly object settlements = new();

    public static (uint Points, ulong Gold)? AwardFor(int rank)
    {
        if (rank < 1 || rank > Tiers[^1].LastRank) return null;
        var points = Tiers.First(row => row.LastRank >= rank).Points;
        return (points, checked((ulong)points * 1000));
    }

    internal static void Activate(SaveData data, string beforeSaveSha256, DateTimeOffset now)
    {
        var week = DragonLegendService.BusinessWeek(now);
        data.DragonLegendWeekMail = new()
        {
            Version = Version, SourceSha256 = SourceSha256, ContractSha256 = ContractSha256, BeforeSaveSha256 = beforeSaveSha256,
            ActivatedAtMs = now.ToUnixTimeMilliseconds(), ObservedAtMs = now.ToUnixTimeMilliseconds(),
            FirstWeek = week, NextWeek = week, Signature = ""
        };
        Seal(data, data.DragonLegendWeekMail);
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
        var state = data.DragonLegendWeekMail!;
        var sources = ReadProtectedBattles(data);
        var current = DragonLegendService.BusinessWeek(now);
        var at = now.ToUnixTimeMilliseconds();
        while (state.NextWeek < current)
        {
            var result = Rebuild(state.NextWeek, at, sources);
            foreach (var row in result.Awards)
            {
                var account = WorldService.RequireAccount(data, row.Rank.AccountId);
                var world = WorldService.ReadSavedWorld(account);
                var mail = MailEntry.Parser.ParseFrom(row.Mail);
                if (world.Mailbox.Baseline.Mails.Any(item => item.MailId == mail.MailId))
                    throw new InvalidDataException($"DragonLegend week mail ID collision for account {account.AccountId}, week {WeekText(result.Week)}.");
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
        if (data.DragonLegendWeekMail is { } state && DragonLegendService.BusinessWeek(now) < state.NextWeek)
            throw new InvalidDataException("DragonLegend match clock is behind an already settled week.");
    }

    private static bool IsDue(SaveData data, DateTimeOffset now)
    {
        if (data.DragonLegendWeekMail is not { } state) return false;
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.ObservedAtMs || at < data.DragonLegend!.ObservedAtMs)
            throw new InvalidDataException("DragonLegend week mail clock moved behind a durable observation.");
        return state.NextWeek < DragonLegendService.BusinessWeek(now);
    }

    public static bool IsWeekMail(SaveData data, ulong account, MailEntry mail) =>
        !CrossDragonLegendService.IsCrossWeekMail(data, account, mail) && IsLocalWeekMailCandidate(data, account, mail);

    internal static bool IsLocalWeekMailCandidate(SaveData data, ulong account, MailEntry mail) =>
        Candidate(mail) || data.DragonLegendWeekMail is { } state && AwardMail(state, account, mail.MailId) is not null;

    public static void RequireMail(SaveData data, ulong account, MailEntry mail)
    {
        var state = data.DragonLegendWeekMail ?? throw new InvalidDataException("DragonLegend week mail has no signed activation.");
        RequireSignature(data, state);
        VerifyMail(account, mail, AwardMail(state, account, mail.MailId));
    }

    internal static Action<ulong, MailEntry> CreateMailVerifier(SaveData data) =>
        MailService.IndexedVerifier<(ulong, ulong), byte[]>(
            () => data.DragonLegendWeekMail?.Settlements.SelectMany(row => row.Awards)
                .ToLookup(row => (row.Rank.AccountId, MailEntry.Parser.ParseFrom(row.Mail).MailId), row => row.Mail),
            (owner, mail) => (owner, mail.MailId), Candidate,
            () => RequireSignature(data, data.DragonLegendWeekMail ?? throw new InvalidDataException("DragonLegend week mail has no signed activation.")),
            VerifyMail);

    private static void VerifyMail(ulong account, MailEntry mail, byte[]? source)
    {
        if (source is null || !Immutable(mail).AsSpan().SequenceEqual(source))
            throw new InvalidDataException("DragonLegend week mail differs from its exact signed owner or attachments.");
    }

    public static void ValidateState(SaveData data)
    {
        var state = data.DragonLegendWeekMail;
        if (data.Accounts.Any(account => account.DragonLegendWeekMailRuleVersion !=
            (state is not null && account.World is not null ? Version : null)))
            throw new InvalidDataException("DragonLegend week mail activation and account markers disagree.");
        if (state is null) return;
        RequireSignature(data, state);
        if (data.DragonLegend is null || data.DragonLegendShopActivation is not { } shop ||
            state.ActivatedAtMs <= 0 || state.ActivatedAtMs < shop.AtMs || state.ObservedAtMs < state.ActivatedAtMs ||
            !Hex(state.BeforeSaveSha256) || state.FirstWeek != DragonLegendService.BusinessWeek(DateTimeOffset.FromUnixTimeMilliseconds(state.ActivatedAtMs)))
            throw new InvalidDataException("DragonLegend week mail has no exact activation week.");

        Dictionary<(ulong Account, ulong MailId), byte[]> expected = [];
        var week = state.FirstWeek;
        var observed = state.ActivatedAtMs;
        foreach (var settled in state.Settlements)
        {
            if (settled.Week != week || settled.CutoffMs != WeekStart(week.AddDays(7)) ||
                settled.CommittedAtMs < settled.CutoffMs || settled.CommittedAtMs < observed ||
                settled.Awards.Length > 300 || settled.Awards.Select(row => row.Rank.AccountId).Distinct().Count() != settled.Awards.Length ||
                !settled.Battles.Select(row => row.Sequence).SequenceEqual(settled.Battles.Select(row => row.Sequence).Distinct().Order()) ||
                settled.Battles.Any(row => row.AtMs < WeekStart(week) || row.AtMs >= settled.CutoffMs || !Hex(row.RecordSha256)))
                throw new InvalidDataException("DragonLegend week mail settlement lost its contiguous period or protected source order.");
            for (var index = 0; index < settled.Awards.Length; index++)
            {
                var row = settled.Awards[index];
                var mail = BuildMail(week, row.Rank, settled.CutoffMs);
                if (row.Rank.AccountId == 0 || row.Rank.Rank != index + 1 || row.Rank.Honor == 0 ||
                    !row.Mail.AsSpan().SequenceEqual(mail.ToByteArray()))
                    throw new InvalidDataException("DragonLegend week mail signed rank or attachments differ from the source table.");
                expected.Add((row.Rank.AccountId, mail.MailId), row.Mail);
            }
            observed = settled.CommittedAtMs;
            week = week.AddDays(7);
        }
        if (state.NextWeek != week || state.ObservedAtMs != observed)
            throw new InvalidDataException("DragonLegend week mail cursor disagrees with its complete protected period history.");

        ILookup<(ulong Owner, ulong MailId), CrossDragonLegendMirrorReceipt>? crossMails = null;
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        foreach (var mail in WorldService.ReadSavedWorld(account).Mailbox.Baseline.Mails)
        {
            if (expected.Remove((account.AccountId, mail.MailId), out var source))
            {
                if (!Immutable(mail).AsSpan().SequenceEqual(source))
                    throw new InvalidDataException("DragonLegend week mail actual mailbox bytes differ from signed attachments.");
            }
            else if (Candidate(mail) && !(crossMails ??= CrossDragonLegendService.IndexWeekMailSources(data)).Contains((account.AccountId, mail.MailId)))
                throw new InvalidDataException("DragonLegend week mail has an unexpected mailbox entry or recipient.");
        }
        if (expected.Count != 0) throw new InvalidDataException("DragonLegend week mail is missing an actual settled mailbox entry.");
    }

    public static void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal static void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data);
        if (data.DragonLegendWeekMail is not { } state || state.Settlements.Count == 0) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var sources = ReadProtectedBattles(data);
        foreach (var settled in state.Settlements)
        {
            var rebuilt = Rebuild(settled.Week, settled.CommittedAtMs, sources);
            if (!JsonSerializer.SerializeToUtf8Bytes(rebuilt).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(settled)))
                throw new InvalidDataException($"DragonLegend week mail ranks and attachments do not reconstruct from signed battle facts for {WeekText(settled.Week)}.");
        }
    }

    private static DragonLegendWeekMailSettlement Rebuild(DateOnly week, long at,
        (DragonLegendWeekMailBattle Source, DragonLegendBattleFact Battle)[] sources)
    {
        var from = WeekStart(week);
        var cutoff = WeekStart(week.AddDays(7));
        var matches = sources.Where(row => row.Battle.AtMs >= from && row.Battle.AtMs < cutoff).ToArray();
        var tallies = matches.SelectMany(row => row.Battle.First.Concat(row.Battle.Second))
            .Where(row => row.Bot is null)
            .GroupBy(row => row.Fighter.AccountId)
            .Select(group => (group.Key, group.Aggregate(0u, (sum, row) => checked(sum + row.Award))));
        var (ranked, _) = DragonLegendRankRules.Rank(tallies, 0);
        return new(week, cutoff, at, matches.Select(row => row.Source).ToArray(),
            ranked.Select(row => new DragonLegendWeekMailAward(row, BuildMail(week, row, cutoff).ToByteArray())).ToArray());
    }

    private static (DragonLegendWeekMailBattle Source, DragonLegendBattleFact Battle)[] ReadProtectedBattles(SaveData data)
    {
        var audit = data.FormationReceiptAudit ?? throw new InvalidDataException("DragonLegend week mail requires the actual signed receipt registry.");
        var result = new List<(DragonLegendWeekMailBattle, DragonLegendBattleFact)>();
        foreach (var entry in audit.CurrentReceipts)
        {
            if (!data.Operations.TryGetValue(entry.OperationKey, out var operation))
                throw new InvalidDataException("DragonLegend week mail source is missing a protected operation.");
            if (operation.DragonLegendReceipt is not { Battle: { } battle } receipt) continue;
            if (entry.AccountId != receipt.AccountId || entry.Command != 203 || operation.ReceiptFormat != DragonLegendService.Version ||
                operation.CommittedAtMs != battle.AtMs || receipt.AtMs != battle.AtMs || receipt.Sequence != battle.Sequence ||
                FormationReceiptPolicy.RecordHash(operation) != entry.RecordSha256)
                throw new InvalidDataException("DragonLegend week mail source battle lacks its exact signed operation identity.");
            result.Add((new(entry.OperationKey, entry.RecordSha256, battle.Sequence, battle.AtMs), battle));
        }
        return result.ToArray();
    }

    private static MailEntry BuildMail(DateOnly week, DragonLegendRankEntry rank, long cutoff)
    {
        var award = AwardFor(rank.Rank) ?? throw new InvalidDataException("DragonLegend week mail has no source reward band.");
        var mail = new MailEntry
        {
            MailId = MailId(week, rank.AccountId), Category = MailCategory.System, Title = MailTitle,
            Content = FormattableString.Invariant($"龙神传说 {WeekText(week)} 周荣誉榜第 {rank.Rank} 名，荣誉 {rank.Honor}。"),
            CreatedAtMs = checked((ulong)cutoff), ExpiresAtMs = BeastService.PermanentRankMailExpiryMs
        };
        mail.Attachments.Add(new MailAttachment { RewardType = 72, DefinitionId = 50019, Quantity = award.Points });
        mail.Attachments.Add(new MailAttachment { RewardType = 52, DefinitionId = 50001, Quantity = award.Gold });
        return mail;
    }

    private static ulong MailId(DateOnly week, ulong account)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{Version}/{SourceSha256}/{WeekText(week)}/{account}")));
        var id = BinaryPrimitives.ReadUInt64BigEndian(bytes) & (ulong)long.MaxValue;
        return id != 0 ? id : throw new InvalidDataException("DragonLegend week mail deterministic identity is zero.");
    }

    private static byte[]? AwardMail(DragonLegendWeekMailWorldState state, ulong account, ulong mailId) =>
        state.Settlements.SelectMany(row => row.Awards).Where(row => row.Rank.AccountId == account)
            .Select(row => row.Mail).SingleOrDefault(bytes => MailEntry.Parser.ParseFrom(bytes).MailId == mailId);

    private static bool Candidate(MailEntry mail) => mail.Title == MailTitle || mail.Attachments.Any(row => row.RewardType == 72);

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

    private static byte[] Sign(SaveData data, DragonLegendWeekMailWorldState state) => HMACSHA256.HashData(
        (data.FormationReceiptAuthority ?? throw new InvalidDataException("DragonLegend week mail requires the independent save authority.")).SigningKey,
        JsonSerializer.SerializeToUtf8Bytes(state with { Signature = "" }));

    private static void Seal(SaveData data, DragonLegendWeekMailWorldState state) =>
        state.Signature = Convert.ToHexString(Sign(data, state));

    private static void RequireSignature(SaveData data, DragonLegendWeekMailWorldState state)
    {
        if (state.Version != Version || state.ContractSha256 != ContractSha256 || state.SourceSha256 != SourceSha256 ||
            !Hex(state.Signature) || !CryptographicOperations.FixedTimeEquals(Sign(data, state), Convert.FromHexString(state.Signature)))
            throw new InvalidDataException("DragonLegend week mail signed domain differs from its source.");
    }
}
