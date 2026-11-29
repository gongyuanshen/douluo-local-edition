using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    internal static bool IsPeakRoadReceipt(OperationRecord row) =>
        row.ReceiptFormat is PeakRoadReceiptFormat or PeakRoadEventFormat || row.PeakRoadReceipt is not null;
    internal static bool IsPeakRoadEvent(OperationRecord row) => row.ReceiptFormat == PeakRoadEventFormat;

    private static bool PeakRoadOpenDue(SaveData data, DateTimeOffset now)
    {
        if (data.PeakRoad is not { } activation || PeakRoadRules.Active(now) is not { } period) return false;
        DurableClockBehindException.ThrowIfBehind("PeakRoad activation", now.ToUnixTimeMilliseconds(), activation.AtMs);
        if (PeakRoadMigration.Owner(data) is not { } owner) return false;
        return !data.Operations.ContainsKey(PeakRoadMigration.EventKey(owner, period.Id, "open"));
    }

    private void OpenPeakRoad(SaveData data, DateTimeOffset now)
    {
        if (!PeakRoadOpenDue(data, now)) return;
        var owner = PeakRoadMigration.Owner(data)!.Value;
        var period = PeakRoadRules.Active(now)!;
        var at = now.ToUnixTimeMilliseconds();
        var audit = data.FormationReceiptAudit!;
        DurableClockBehindException.ThrowIfBehind("PeakRoad opening Arena", at, data.Arena!.ObservedAtMs);
        if (data.Accounts.FirstOrDefault(account => account.ObservedWorldInteractionAtMs > (ulong)at) is
            { ObservedWorldInteractionAtMs: { } observed } future)
            throw new DurableClockBehindException($"PeakRoad opening role {future.AccountId}", at, checked((long)observed));
        var roles = data.Accounts.Where(account => account.World is not null).OrderBy(account => account.AccountId)
            .Select(account => (Account: account, World: World(account))).Where(row => row.World.Profile.Baseline.Role.Level >= PeakRoadRules.OpenLevel)
            .Select(row => FreezePeakRole(data, row.Account, row.World, now)).ToArray();
        var opening = new PeakRoadOpening(period, at, audit.CurrentReceipts.Length, FormationReceiptPolicy.RegistryHash(audit.CurrentReceipts),
            data.Arena.NextRank, data.Arena.NextBattleSequence, roles);
        var raw = PeakBytes(opening);
        var key = PeakRoadMigration.EventKey(owner, period.Id, "open");
        SavePeak(data, key, Hash(raw), raw, new("open", period.Id, owner, at, raw, Opening: opening));
    }

    private PeakRoadRole FreezePeakRole(SaveData data, AccountRecord owner, EnterWorldResponse world, DateTimeOffset now)
    {
        var rank = owner.Arena?.Rank;
        if (rank is { } actualRank && (!data.Arena!.Ranks.TryGetValue(actualRank, out var seat) || seat != new ArenaSeat(false, owner.AccountId)))
            throw new InvalidDataException("PeakRoad initial bounty source is not an actual ordinary Arena seat.");
        DurableClockBehindException.ThrowIfBehind($"PeakRoad saved role {owner.AccountId}", now.ToUnixTimeMilliseconds(),
            checked((long)world.Ready.ServerTimeMs));
        var actual = PlayerForWorld(data, owner, world, rank ?? 0, false, now);
        return new(owner.AccountId, actual.Name, actual.Level, world.Profile.Baseline.VipLevel, actual.ModelId, actual.Quality, actual.AvatarId,
            0, checked((int)actual.Sex), actual.CombatPower, rank);
    }

    private static PeakRoadPeriodState? CurrentPeak(SaveData data, DateTimeOffset now)
    {
        if (PeakRoadRules.Active(now) is not { } period || PeakRoadMigration.Owner(data) is not { } owner) return null;
        var key = PeakRoadMigration.EventKey(owner, period.Id, "open");
        if (!data.Operations.TryGetValue(key, out var open)) return null;
        if (data.Operations.ContainsKey(PeakRoadMigration.EventKey(owner, period.Id, "close")))
            throw new InvalidDataException("PeakRoad activity clock moved before an already settled cutoff.");
        var state = BuildPeak(data, open.PeakRoadReceipt!.Opening!);
        if (now.ToUnixTimeMilliseconds() < state.LastAtMs) throw new InvalidDataException("PeakRoad read clock precedes a committed action.");
        return state;
    }

    private static PeakRoadPeriodState BuildPeak(SaveData data, PeakRoadOpening open, int? sourcePrefix = null)
    {
        var state = new PeakRoadPeriodState(open);
        foreach (var row in PeakEntries(data, sourcePrefix).Skip(open.PriorCount + 1).Where(row => row.Command == PeakRoadCommand))
        {
            var fact = data.Operations[row.OperationKey].PeakRoadReceipt;
            if (fact?.Period != open.Period.Id) continue;
            var accepted = DateTimeOffset.FromUnixTimeMilliseconds(fact.AtMs);
            if (fact.Challenge is { } challenge) ApplyPeakChallenge(state, fact.Owner, challenge, accepted);
            else ApplyPeakPurchase(state, fact.Owner, fact.Purchase!, accepted);
        }
        return state;
    }

    private static IEnumerable<LegacyFormationReceipt> PeakEntries(SaveData data, int? sourcePrefix)
    {
        var entries = data.FormationReceiptAudit!.CurrentReceipts;
        return sourcePrefix is { } prefix ? entries.Take(prefix) : entries;
    }

    private static PeakRoadLoss? RequirePeakLoss(PeakRoadPeriodState state, ulong victim, PeakQuote quote)
    {
        if (!quote.Revenge) return null;
        return state.Losses.SingleOrDefault(row => row.Id == quote.Record && row.Victim == victim && row.Aggressor == quote.Target && !row.Resolved)
            ?? throw Reject(ResultCode.RequestConflict, "巅峰之路复仇记录已失效或不属于本人和目标。");
    }

    private static void ApplyPeakChallenge(PeakRoadPeriodState state, ulong owner, PeakRoadChallenge fact, DateTimeOffset now)
    {
        PeakAdvance(state, now);
        var player = state.Players[owner];
        var target = state.Players[fact.Target];
        if (owner == fact.Target) throw new InvalidDataException("PeakRoad receipt attacks its own role.");
        var source = RequirePeakLoss(state, owner, new(state.Opening.Period.Id, fact.Revenge, fact.Target, fact.RevengeRecord, 0, 0));
        var expected = fact.Won ? source is null ? PeakRoadRules.Risk(target.Mobile) : Math.Min(target.Mobile, source.Lost) : 0;
        if (fact.Transferred != expected || fact.FixedAdded != (fact.Won ? PeakRoadRules.WinFixed : 0) || fact.RecordId.Length != 32 ||
            state.Losses.Any(row => row.Id == fact.RecordId))
            throw new InvalidDataException("PeakRoad receipt does not conserve actual mobile bounty or has a conflicting fixed award.");
        var accrued = PeakRoadRules.FixedAccrual(state.Opening.Period, now);
        target.HighestTotal = Math.Max(target.HighestTotal, target.Total(accrued));
        player.Times = player.Times.Spend(now, fact.Revenge);
        player.Challenges++;
        if (!fact.Won) return;
        player.Wins++;
        player.BonusFixed = checked(player.BonusFixed + fact.FixedAdded);
        player.Mobile = checked(player.Mobile + expected);
        player.HighestTotal = Math.Max(player.HighestTotal, player.Total(accrued));
        target.Mobile -= expected;
        if (source is not null)
        {
            for (var index = 0; index < state.Losses.Count; index++)
            {
                var row = state.Losses[index];
                if (row.Victim == owner && row.Aggressor == fact.Target && !row.Resolved) state.Losses[index] = row with { Resolved = true };
            }
        }
        else if (expected > 0)
            state.Losses.Add(new(fact.RecordId, owner, fact.Target, now.ToUnixTimeMilliseconds(), expected, false));
    }

    private static void ApplyPeakPurchase(PeakRoadPeriodState state, ulong owner, PeakRoadPurchase fact, DateTimeOffset now)
    {
        PeakAdvance(state, now);
        var player = state.Players[owner];
        var times = player.Times.Recover(now);
        var prior = fact.Revenge ? times.RevengeBought : times.AttackBought;
        if (prior != fact.AlreadyBought || fact.Count == 0 || fact.DiamondsBefore < fact.Price || fact.DiamondsBefore - fact.Price != fact.DiamondsAfter)
            throw new InvalidDataException("PeakRoad exact purchase does not match the existing quota or diamond debit.");
        player.Times = times.Buy(fact.Count, fact.Revenge);
    }

    private static void PeakAdvance(PeakRoadPeriodState state, DateTimeOffset now)
    {
        var at = now.ToUnixTimeMilliseconds();
        if (at < state.LastAtMs || at >= state.Opening.Period.ClosesAtMs)
            throw new InvalidDataException("PeakRoad receipt is outside its original ordered period.");
        state.LastAtMs = at;
    }

    private static void SavePeak(SaveData data, string key, string hash, byte[] response, PeakRoadReceipt fact)
    {
        var operation = new OperationRecord
        {
            ReceiptFormat = fact.Kind is "open" or "close" ? PeakRoadEventFormat : PeakRoadReceiptFormat, RequestSha256 = hash,
            Response = response, CommittedAtMs = fact.AtMs, PeakRoadReceipt = fact
        };
        data.Operations.Add(key, operation);
        FormationReceiptPolicy.AddCurrent(data, key, operation);
    }

    internal static void ValidatePeakRoadOperation(string key, OperationRecord operation, ushort command)
    {
        var fact = operation.PeakRoadReceipt;
        if (fact is null || fact.Owner == 0 || fact.AtMs != operation.CommittedAtMs || fact.AtMs <= 0 || Hash(fact.Request) != operation.RequestSha256)
            throw new InvalidDataException("PeakRoad receipt lacks its exact signed operation identity.");
        if (fact.Kind == "open")
        {
            if (command != 0 || !IsPeakRoadEvent(operation) || fact.Opening is not { } open || fact.Challenge is not null || fact.Purchase is not null || fact.Achievement is not null || fact.Closing is not null ||
                fact.Period != open.Period.Id || fact.AtMs != open.ObservedAtMs ||
                key != PeakRoadMigration.EventKey(fact.Owner, fact.Period, "open") ||
                !PeakBytes(open).SequenceEqual(fact.Request) || !fact.Request.SequenceEqual(operation.Response))
                throw new InvalidDataException("PeakRoad event differs from its original opening boundary.");
        }
        else if (fact.Kind == "close")
        {
            if (command != 0 || !IsPeakRoadEvent(operation) || fact.Closing is not { } close || fact.Opening is not null ||
                fact.Challenge is not null || fact.Purchase is not null || fact.Achievement is not null || fact.Period != close.Period.Id ||
                fact.AtMs != close.ObservedAtMs || fact.AtMs < close.Period.ClosesAtMs ||
                key != PeakRoadMigration.EventKey(fact.Owner, fact.Period, "close") ||
                !PeakBytes(close).SequenceEqual(fact.Request) || !fact.Request.SequenceEqual(operation.Response))
                throw new InvalidDataException("PeakRoad event differs from its original close and ranking mailbox evidence.");
        }
        else
        {
            if (command != PeakRoadCommand || operation.ReceiptFormat != PeakRoadReceiptFormat || fact.Opening is not null || fact.Closing is not null)
                throw new InvalidDataException("PeakRoad receipt format or command differs.");
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            var quote = PeakRequest(request);
            if (request.Action != fact.Kind || key != Key(fact.Owner, PeakRoadCommand, request.OperationId) || quote.Period != fact.Period ||
                (fact.Kind switch
                {
                    "challenge" => fact.Challenge is not { } battle || fact.Purchase is not null || fact.Achievement is not null ||
                        battle.Target != quote.Target || battle.Revenge != quote.Revenge || battle.RevengeRecord != quote.Record,
                    "buy-count" => fact.Purchase is not { } purchase || fact.Challenge is not null || fact.Achievement is not null ||
                        purchase.Revenge != quote.Revenge || purchase.AlreadyBought != quote.AlreadyBought || purchase.Count != quote.Count,
                    "claim-reward" => fact.Achievement is not { } claim || fact.Challenge is not null || fact.Purchase is not null ||
                        claim.Threshold != quote.Threshold,
                    _ => true
                }))
                throw new InvalidDataException("PeakRoad receipt differs from the exact owning action or target.");
        }
        var canonical = new OperationRecord { ReceiptFormat = operation.ReceiptFormat, RequestSha256 = operation.RequestSha256,
            Response = operation.Response, CommittedAtMs = fact.AtMs, PeakRoadReceipt = fact, GuildWarIncomePrefix = operation.GuildWarIncomePrefix };
        if (FormationReceiptPolicy.RecordHash(canonical) != FormationReceiptPolicy.RecordHash(operation))
            throw new InvalidDataException("PeakRoad receipt carries unrelated source metadata.");
    }

    private object PeakProjection(SaveData data, ulong owner, EnterWorldResponse world, PeakView route, DateTimeOffset now, PeakRoadPeriodState? state, int? sourcePrefix = null, uint claimedNow = 0)
    {
        var highest = PeakHighest(data, owner, state, now, sourcePrefix);
        var period = state?.Opening.Period;
        var at = now.ToUnixTimeMilliseconds();
        var eligible = state?.Players.ContainsKey(owner) == true;
        var fixedAccrual = period is null ? 0 : PeakRoadRules.FixedAccrual(period, now);
        var source = state?.Players.GetValueOrDefault(owner);
        var times = source?.Times.Recover(now) ?? new PeakRoadTimes(0, 0, 0, 0, 0);
        var revenge = route.Name is "my-score" or "review";
        var bought = revenge ? times.RevengeBought : times.AttackBought;
        var maximum = PeakRules.PurchaseLimit(world.Profile.Baseline.VipLevel, revenge);
        var ranked = state is null ? [] : PeakRanked(state, fixedAccrual);
        var rank = Array.FindIndex(ranked, player => player.Role.Id == owner) + 1;
        var candidates = !eligible ? [] : state!.Players.Values.Where(player => player.Role.Id != owner)
            .OrderByDescending(player => player.Total(fixedAccrual)).ThenBy(player => player.Role.Id).ToArray();
        var pageCount = (candidates.Length + 3) / 4;
        var page = pageCount == 0 ? 0 : (int)(route.Page % checked((uint)pageCount));
        var opponents = route.Name == "state" ? candidates.Skip(page * 4).Take(4).Select(player => PeakPlayer(player.Role, 0, PeakRoadRules.Risk(player.Mobile))).ToArray() : [];
        var losses = state?.Losses.Where(row => row.Victim == owner).OrderByDescending(row => row.AtMs).ThenByDescending(row => row.Id, StringComparer.Ordinal).ToArray() ?? [];
        if (route.Name == "my-score") losses = losses.Where(row => !row.Resolved).DistinctBy(row => row.Aggressor).ToArray();
        var records = route.Name is "my-score" or "review" ? losses.Select(row => new
        {
            id = row.Id, mode = PeakRoadFeature, target_id = PeakId(row.Aggressor), target_name = state!.Players[row.Aggressor].Role.Name,
            created_at = row.AtMs / 1000, outcome = "lose", mobile_bounty_change = checked(-(int)row.Lost),
            player_two = PeakPlayer(state.Players[row.Aggressor].Role, 0, 0)
        }).ToArray() : [];
        object[] lineup = [];
        object? lineupPlayer = null;
        if (route.Name == "lineup")
        {
            if (!eligible || !state!.Players.TryGetValue(route.Target, out var inspect) || route.Target == owner)
                throw Reject(ResultCode.RequestConflict, "巅峰之路阵容只允许查看本期同服真实对手。");
            var role = Account(data, route.Target);
            var actual = PlayerForWorld(data, role, World(role), 0, true, now);
            lineup = actual.Lineup.Select(row => new
            {
                position = row.Position, partner_uuid = PeakId(row.Hero.HeroInstanceId), definition_id = row.Hero.HeroDefinitionId, name = row.DisplayName,
                level = row.Hero.Level, battle_power = row.Hero.CombatPower, model_id = row.ModelId, avatar_id = row.AvatarId, color = row.Quality,
                breakthrough_level = row.Hero.BreakthroughLevel, fengshen_level = row.Hero.AscensionLevel, awakening_level = row.Hero.AwakeningLevel,
                gold_advanced = row.Hero.GoldAdvanced, is_starter = row.Hero.HeroInstanceId == 1, faction = row.Faction, occupation = row.Occupation,
                skill_ids = row.SkillIds
            }).Cast<object>().ToArray();
            lineupPlayer = PeakPlayer(inspect.Role, 0, 0);
        }
        return new
        {
            activity_state = eligible ? "active" : "closed", activity_remaining_seconds = eligible ? (period!.ClosesAtMs - at + 999) / 1000 : 0,
            server_time = now.ToUnixTimeSeconds(), mode = PeakRoadFeature, view = route.Name, phase = page, peak_road_open = true,
            season_open_time = period?.OpensAtMs / 1000 ?? 0, season_close_time = period?.ClosesAtMs / 1000 ?? 0,
            player = lineupPlayer ?? (source is null ? null : PeakPlayer(source.Role, rank, source.Total(fixedAccrual))), opponents,
            rankings = route.Name == "ranking" ? ranked.Take(200).Select((player, index) => PeakPlayer(player.Role, index + 1, player.Total(fixedAccrual))).ToArray() : [],
            rewards = route.Name == "ranking" ? PeakRules.RankRewards.Select(row => new
            {
                id = PeakId(row.First), name = row.First == row.Last ? $"第{row.First}名" : $"第{row.First}–{row.Last}名",
                condition = row.Last, grants = row.Grants.Select(PeakReward)
            }).Cast<object>().ToArray() : route.Name is "state" or "my-score" or "score-rewards" ?
                PeakAchievementRows(data, owner, highest, sourcePrefix, claimedNow) : [],
            records, lineup,
            counters = new
            {
                rank, prestige = Currency(world, 59), attack_count = times.Attacks, revenge_count = times.Revenges, buy_count = bought,
                maximum_buy_count = maximum, purchase_cost = bought < maximum ? PeakRules.Price(bought, 1, revenge) : 0,
                fixed_bounty = checked(fixedAccrual + (source?.BonusFixed ?? 0)), mobile_bounty = source?.Mobile ?? 0,
                highest_bounty = highest, hourly_fixed_bounty = PeakRoadRules.HourlyBounty,
                next_attack_recovery_at = times.NextAttackMs < period?.ClosesAtMs ? times.NextAttackMs / 1000 : 0,
                next_fixed_bounty_at = eligible ? Math.Min(period!.ClosesAtMs, period.OpensAtMs + (fixedAccrual / PeakRoadRules.HourlyBounty + 1) * PeakRoadRules.HourMs) / 1000 : 0
            }
        };
    }

    private static object PeakPlayer(PeakRoadRole role, int rank, uint bounty) => new
    {
        id = PeakId(role.Id), name = role.Name, level = role.Level, rank, battle_power = role.Power, bounty,
        model_id = role.Model, color = role.Quality, sex = role.Sex, avatar_id = role.Avatar, avatar_box_id = role.AvatarBox,
        server_id = 1, server_name = "本地区", is_robot = false
    };

    private static object PeakReward(ResourceRewardSummary row) => new { reward_type = row.RewardType, definition_id = row.DefinitionId, quantity = row.Quantity };

    private static ArenaState PublishPeakRoadEntry(SaveData data, EnterWorldResponse world, ArenaState state)
    {
        if (data.PeakRoad is null || world.Profile.Baseline.Role.Level < PeakRoadRules.OpenLevel) return state;
        using var buffer = new MemoryStream();
        state.WriteTo(buffer);
        using (var writer = new CodedOutputStream(buffer, true))
        {
            writer.WriteTag(PeakRoadEntryField, WireFormat.WireType.Varint);
            writer.WriteBool(true);
            writer.Flush();
        }
        return ArenaState.Parser.ParseFrom(buffer.ToArray());
    }
}
