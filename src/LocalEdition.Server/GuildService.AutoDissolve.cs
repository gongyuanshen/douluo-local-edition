using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildService
{
    public const string AutoDissolveVersion = GuildAutoDissolveMigration.Version;
    public const long AutoDissolveGraceMs = 7 * Day;

    private static GuildWorldState WithoutAutoDissolveReceipts(GuildWorldState state) => new()
    {
        Version = state.Version,
        ActivatedAtMs = state.ActivatedAtMs,
        ActivationBeforeSha256 = state.ActivationBeforeSha256,
        ObservedAtMs = state.ObservedAtMs,
        NextGuildId = state.NextGuildId,
        NextSequence = state.NextSequence,
        Guilds = state.Guilds,
        Accounts = state.Accounts,
        MembershipHistory = state.MembershipHistory,
        AutoDissolveReceipts = null
    };

    private static byte[] StateBytes(GuildWorldState state) => JsonSerializer.SerializeToUtf8Bytes(WithoutAutoDissolveReceipts(state));

    private static GuildWorldState ParseStateBytes(byte[] bytes) =>
        JsonSerializer.Deserialize<GuildWorldState>(bytes) ?? throw new InvalidDataException("Guild state snapshot is null.");

    private static string StateHash(GuildWorldState state) => Hash(StateBytes(state));

    internal static string SignAutoDissolve(SaveData data, GuildAutoDissolveReceipt receipt)
    {
        var authority = data.FormationReceiptAuthority ?? throw new InvalidDataException("Guild auto-dissolve requires independently loaded receipt authority.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt with { Signature = "" });
        return Convert.ToHexString(HMACSHA256.HashData(authority.SigningKey, payload));
    }

    public static long? ReconstructUnqualifiedSinceMs(GuildWorldState state, GuildRecord guild)
    {
        if (guild.DisbandedAtMs is not null) return null;
        var events = new List<(long AtMs, int Delta)>();
        foreach (var period in state.MembershipHistory)
        {
            if (period.GuildId != guild.GuildId) continue;
            events.Add((period.JoinedAtMs, 1));
            if (period.LeftAtMs is { } leftAtMs) events.Add((leftAtMs, -1));
        }
        var count = 0;
        long? unqualifiedSince = null;
        foreach (var group in events.GroupBy(row => row.AtMs).OrderBy(group => group.Key))
        {
            count = checked(count + group.Sum(row => row.Delta));
            if (count >= 3) unqualifiedSince = null;
            else unqualifiedSince ??= group.Key;
        }
        if (count != guild.Members.Count)
            throw new InvalidDataException("Guild membership history net count disagrees with live guild roster.");
        return unqualifiedSince;
    }

    internal static uint LevelAtPrefix(SaveData data, ulong guildId, ulong economyBound, ulong researchBound, ulong dungeonBound, ulong warBound)
    {
        if (economyBound == 0)
        {
            if (data.GuildEconomy is not null || researchBound != 0 || dungeonBound != 0 || warBound != 0)
                throw new InvalidDataException("Guild auto-dissolve prefix omitted an activated economy/research/dungeon/war ledger.");
            return 1;
        }
        if (data.GuildEconomy is not { } economy || economyBound > economy.NextSequence)
            throw new InvalidDataException("Guild auto-dissolve economy prefix is outside actual economy history.");
        if (researchBound != 0)
        {
            if (data.GuildResearch is not { } research || researchBound > research.NextSequence)
                throw new InvalidDataException("Guild auto-dissolve research prefix is outside actual research history.");
            if ((dungeonBound == 0) != (data.GuildDungeon is null) || data.GuildDungeon is { } dungeon && dungeonBound > dungeon.NextSequence)
                throw new InvalidDataException("Guild auto-dissolve dungeon prefix disagrees with actual dungeon history.");
            if ((warBound == 0) != (data.GuildWar is null) || data.GuildWar is { } war && warBound > war.NextSequence)
                throw new InvalidDataException("Guild auto-dissolve war prefix disagrees with actual war history.");
            var spent = data.Operations.Values.Select(op => op.GuildResearchReceipt).OfType<GuildResearchReceipt>()
                .Where(row => row.Expected.GuildId == guildId && row.Sequence < researchBound)
                .Aggregate(0UL, (sum, row) => checked(sum + row.FundsBefore - row.FundsAfter));
            return ResearchProgressAt(data, guildId, economyBound, spent, researchBound, dungeonBound, warBound).Rule.Level;
        }
        if (data.GuildResearch is not null || dungeonBound != 0 || warBound != 0)
            throw new InvalidDataException("Guild auto-dissolve omitted activated research/dungeon/war prefixes.");
        var experience = economy.Accounts.Values.SelectMany(account => account.Hands.Values)
            .Where(hand => hand.Membership.GuildId == guildId && hand.Id < economyBound)
            .Aggregate(0UL, (sum, hand) => checked(sum + hand.Experience));
        foreach (var rule in economyBaseRules.Value.BaseRules.Levels)
        {
            if (rule.Level == 10) return rule.Level;
            if (experience < rule.MaximumExperience) return rule.Level;
            experience -= rule.MaximumExperience;
        }
        throw new InvalidDataException("The original guild level table has no terminal level10.");
    }

    private static bool IsWarLocked(SaveData data, ulong guildId, long atMs) =>
        data.GuildWar is { } war && war.Events.Values.Any(ev => ev.Signups.ContainsKey(guildId) && ev.SettlesAtMs > atMs);

    public static (long UnqualifiedSinceMs, long DueAtMs)? EvaluateAutoDissolveWindow(
        SaveData data, GuildWorldState state, GuildRecord guild, GuildAutoDissolveActivation activation, long atMs)
    {
        if (guild.DisbandedAtMs is not null || guild.Members.Count >= 3) return null;
        if (EconomyLevel(data, guild.GuildId).Level >= 2) return null;
        if (IsWarLocked(data, guild.GuildId, atMs)) return null;
        var unqualifiedSince = ReconstructUnqualifiedSinceMs(state, guild);
        if (unqualifiedSince is null) return null;
        var effectiveAnchor = Math.Max(unqualifiedSince.Value, activation.AtMs);
        return (unqualifiedSince.Value, checked(effectiveAnchor + AutoDissolveGraceMs));
    }

    public static bool HasDueAutoDissolve(SaveData data, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.GuildAutoDissolve is not { } activation || data.Guilds is not { } state)
            return false;
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs < activation.AtMs) return false;
        foreach (var guild in state.Guilds.Values)
        {
            if (EvaluateAutoDissolveWindow(data, state, guild, activation, nowMs) is { } window && nowMs >= window.DueAtMs)
                return true;
        }
        return false;
    }

    internal static ulong[] ApplyAutoDissolveState(GuildWorldState state, ulong guildId, long atMs, ulong sequence)
    {
        if (!state.Guilds.TryGetValue(guildId, out var guild) || guild.DisbandedAtMs is not null)
            throw new InvalidDataException("Auto-dissolve target must be a live active guild.");
        var departedIds = guild.Members.Keys.Order().ToArray();
        if (departedIds.Length is 0 or >= 3)
            throw new InvalidDataException("Auto-dissolve requires an active guild with fewer than three members.");
        foreach (var memberId in departedIds)
            Depart(state, guild, memberId, atMs, voluntary: false);
        guild.Applications.Clear();
        guild.DisbandedAtMs = atMs;
        state.ObservedAtMs = atMs;
        state.NextSequence = checked(sequence + 1);
        return departedIds;
    }

    public bool SettleDue(SaveData data, DateTimeOffset now)
    {
        if (data.FormationReceiptAudit?.GuildAutoDissolve is not { } activation || data.Guilds is not { } state)
            return false;
        var atMs = now.ToUnixTimeMilliseconds();
        var due = state.Guilds.Values
            .Select(guild => (Guild: guild, Window: EvaluateAutoDissolveWindow(data, state, guild, activation, atMs)))
            .Where(row => row.Window is { } window && atMs >= window.DueAtMs)
            .OrderBy(row => row.Window!.Value.DueAtMs)
            .ThenBy(row => row.Guild.GuildId)
            .ToArray();
        if (due.Length == 0) return false;
        var ledgerAtMs = Math.Max(activation.AtMs, state.ObservedAtMs);
        if (data.GuildEconomy is { } economy) ledgerAtMs = Math.Max(ledgerAtMs, economy.ObservedAtMs);
        if (data.GuildResearch is { } research) ledgerAtMs = Math.Max(ledgerAtMs, research.ObservedAtMs);
        if (data.GuildDungeon is { } dungeon) ledgerAtMs = Math.Max(ledgerAtMs, dungeon.ObservedAtMs);
        if (data.GuildWar is { } war) ledgerAtMs = Math.Max(ledgerAtMs, war.ObservedAtMs);
        DurableClockBehindException.ThrowIfBehind("Guild auto-dissolve ledger", atMs, ledgerAtMs);

        foreach (var item in due)
        {
            var guild = item.Guild;
            if (guild.DisbandedAtMs is not null) continue;
            var window = EvaluateAutoDissolveWindow(data, state, guild, activation, atMs);
            if (window is null || atMs < window.Value.DueAtMs) continue;
            GuildWarService.RequireUnlocked(data, guild.GuildId, atMs);

            foreach (var memberId in guild.Members.Keys)
            {
                var memberAccount = Account(data, memberId);
                var memberWorld = World(memberAccount);
                var memberAtMs = Math.Max(memberWorld.Ready.ServerTimeMs, memberAccount.ObservedWorldInteractionAtMs.GetValueOrDefault());
                if (memberAtMs > long.MaxValue)
                    throw new InvalidDataException($"Guild auto-dissolve member {memberId} has a durable world timestamp outside the signed UTC millisecond range.");
                DurableClockBehindException.ThrowIfBehind($"Guild auto-dissolve member {memberId}", atMs, (long)memberAtMs);
            }

            var sequence = state.NextSequence;
            var createdAtMs = guild.CreatedAtMs;
            var economyBound = data.GuildEconomy?.NextSequence ?? 0;
            var researchBound = data.GuildResearch?.NextSequence ?? 0;
            var dungeonBound = data.GuildDungeon?.NextSequence ?? 0;
            var warBound = data.GuildWar?.NextSequence ?? 0;
            var beforeBytes = StateBytes(state);
            var beforeHash = Hash(beforeBytes);
            var departedIds = ApplyAutoDissolveState(state, guild.GuildId, atMs, sequence);
            var afterBytes = StateBytes(state);
            var afterHash = Hash(afterBytes);

            foreach (var memberId in departedIds)
            {
                var memberAccount = Account(data, memberId);
                var memberWorld = World(memberAccount);
                if (data.GuildResearch is not null)
                    memberWorld = RefreshResearchWorld(data, memberAccount, memberWorld, atMs);
                memberWorld.Guild.Snapshot = Entry(data, memberId);
                memberAccount.World = memberWorld.ToByteArray();
            }

            var unsigned = new GuildAutoDissolveReceipt(
                AutoDissolveVersion,
                sequence,
                guild.GuildId,
                createdAtMs,
                window.Value.UnqualifiedSinceMs,
                window.Value.DueAtMs,
                atMs,
                economyBound,
                researchBound,
                dungeonBound,
                warBound,
                departedIds,
                beforeBytes,
                afterBytes,
                beforeHash,
                afterHash,
                "");
            var signed = unsigned with { Signature = SignAutoDissolve(data, unsigned) };
            state.AutoDissolveReceipts ??= [];
            state.AutoDissolveReceipts.Add(signed);
        }
        return true;
    }

    public bool SettleNow()
    {
        // Run the due check and settlement against one store version and one UTC observation.
        lock (store.SyncGate)
        {
            var now = clock.GetUtcNow();
            if (!store.ReadActivityProjection(data => HasDueAutoDissolve(data, now))) return false;
            return store.Commit(data => SettleDue(data, now));
        }
    }

    public static ulong OrganizationSequenceBefore(SaveData data, long atMs)
    {
        var userMax = data.Operations.Values
            .Select(row => row.GuildReceipt)
            .OfType<GuildReceipt>()
            .Where(row => row.AtMs < atMs)
            .Select(row => row.Sequence)
            .DefaultIfEmpty(0UL)
            .Max();
        var systemMax = (data.Guilds?.AutoDissolveReceipts ?? [])
            .Where(row => row.AtMs < atMs)
            .Select(row => row.Sequence)
            .DefaultIfEmpty(0UL)
            .Max();
        return checked(Math.Max(userMax, systemMax) + 1);
    }

    public static bool HasLaterOrganizationObservation(SaveData data, ulong guildNextSequence, long atMs) =>
        data.Operations.Values.Select(row => row.GuildReceipt).OfType<GuildReceipt>()
            .Any(row => row.Sequence < guildNextSequence && row.AtMs > atMs) ||
        (data.Guilds?.AutoDissolveReceipts ?? [])
            .Any(row => row.Sequence < guildNextSequence && row.AtMs > atMs);
}
