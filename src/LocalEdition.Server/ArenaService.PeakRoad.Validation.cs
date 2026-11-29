using Dlhh.FeatureView.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public void ValidatePeakRoadSourceReceipts(SaveData data) => ValidatePeakRoadSourceReceipts(data, null);

    internal void ValidatePeakRoadSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        PeakRoadMigration.Validate(data);
        if (data.PeakRoad is not { } activation) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        _rewards.Validate(PeakRules.Achievements.Values.SelectMany(rows => rows)
            .Concat(PeakRules.RankRewards.SelectMany(row => row.Grants)).Concat(PeakBattleRewards(true)).Concat(PeakBattleRewards(false)));
        var states = new Dictionary<string, PeakRoadPeriodState>(StringComparer.Ordinal);
        var closed = new HashSet<string>(StringComparer.Ordinal);
        var lastAt = activation.AtMs;
        var entries = data.FormationReceiptAudit!.CurrentReceipts;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            var operation = data.Operations[entry.OperationKey];
            if (!IsPeakRoadReceipt(operation)) continue;
            ValidatePeakRoadOperation(entry.OperationKey, operation, entry.Command);
            var fact = operation.PeakRoadReceipt!;
            var now = DateTimeOffset.FromUnixTimeMilliseconds(fact.AtMs);
            if (index < activation.PriorCount || fact.AtMs < lastAt)
                throw new InvalidDataException("PeakRoad receipt is before activation or the last true receipt.");
            lastAt = fact.AtMs;
            if (fact.Opening is { } open)
            {
                if (fact.Owner != PeakRoadMigration.Owner(data) || open.Period != PeakRoadRules.Active(now) || open.PriorCount != index ||
                    open.PriorSha256 != FormationReceiptPolicy.RegistryHash(entries[..index]) || !states.TryAdd(fact.Period, new(open)))
                    throw new InvalidDataException("PeakRoad opening is not the exact signed period and ledger prefix.");
                ValidatePeakOpening(data, open);
                continue;
            }
            if (fact.Closing is { } close)
            {
                if (fact.Owner != PeakRoadMigration.Owner(data) || !states.TryGetValue(fact.Period, out var settled) || !closed.Add(fact.Period) ||
                    !PeakBytes(BuildPeakClosure(settled, now, index, FormationReceiptPolicy.RegistryHash(entries[..index]))).SequenceEqual(PeakBytes(close)))
                    throw new InvalidDataException("PeakRoad original closed rankings or deterministic protected mail did not reproduce.");
                continue;
            }
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.Request);
            var quote = PeakRequest(request);
            if (fact.Achievement is { } achievement)
            {
                var owner = Copy(Account(data, fact.Owner));
                owner.World = achievement.BeforeWorld.ToArray();
                var world = World(owner);
                if (world.Ready.ServerTimeMs != (ulong)fact.AtMs || world.Profile.Baseline.Role.Level < PeakRoadRules.OpenLevel ||
                    world.Profile.Baseline.Role.PlayerId != fact.Owner)
                    throw new InvalidDataException("PeakRoad achievement world identity, role qualification or timestamp differs.");
                var active = PeakRoadRules.Active(now);
                var current = active is null ? null : states.GetValueOrDefault(active.Id);
                var rebuilt = PeakClaim(data, owner, world, current, quote.Threshold, now, index);
                if (!PeakBytes(rebuilt.Fact).SequenceEqual(PeakBytes(achievement)) || !rebuilt.Response.ToByteArray().SequenceEqual(operation.Response))
                    throw new InvalidDataException("PeakRoad achieved bounty, permanent source awards or resulting assets did not reproduce.");
                continue;
            }
            if (closed.Contains(fact.Period) || PeakRoadRules.Active(now)?.Id != fact.Period ||
                !states.TryGetValue(fact.Period, out var state) || !state.Players.TryGetValue(fact.Owner, out var player))
                throw new InvalidDataException("PeakRoad receipt has no true role in its frozen opening.");
            if (fact.Challenge is { } challenge)
                ValidatePeakBattle(data, entry.OperationKey, operation, fact, state, request, challenge, now, index);
            else
            {
                var purchase = fact.Purchase!;
                var owner = Copy(Account(data, fact.Owner));
                owner.World = purchase.BeforeWorld.ToArray();
                var world = World(owner);
                if (world.Ready.ServerTimeMs != (ulong)fact.AtMs || world.Profile.Baseline.Role.PlayerId != fact.Owner)
                    throw new InvalidDataException("PeakRoad frozen paid world identity or resource timestamp differs.");
                var replay = PeakBuy(data, owner, world, state, player, quote, now, index);
                if (!PeakBytes(replay.Purchase).SequenceEqual(PeakBytes(purchase)) || !replay.Response.ToByteArray().SequenceEqual(operation.Response))
                    throw new InvalidDataException("PeakRoad wallet debit, purchase quote, price ladder or source projection did not reproduce.");
            }
        }
        ValidatePeakMailboxes(data);
    }

    private static void ValidatePeakOpening(SaveData data, PeakRoadOpening open)
    {
        var arena = data.Arena!;
        if (open.NextOrdinaryRank is < 5001 || open.NextOrdinaryRank > arena.NextRank ||
            open.NextOrdinaryBattle is 0 || open.NextOrdinaryBattle > arena.NextBattleSequence ||
            !open.Roles.Select(role => role.Id).SequenceEqual(open.Roles.Select(role => role.Id).Distinct().Order()))
            throw new InvalidDataException("PeakRoad frozen ordinary Arena cursor or real participant order differs.");
        var ranks = data.Accounts.Where(account => account.Arena?.InitialRank < open.NextOrdinaryRank)
            .ToDictionary(account => account.AccountId, account => account.Arena!.InitialRank);
        var ordinary = data.Operations.Values.Where(record => record.ArenaReceipt is not null)
            .SelectMany(record => record.ArenaReceipt!.Battles.Select(battle => (Receipt: record.ArenaReceipt!, Battle: battle)))
            .Where(row => row.Battle.Sequence < open.NextOrdinaryBattle).OrderBy(row => row.Battle.Sequence);
        foreach (var (receipt, battle) in ordinary)
        {
            if (receipt.AtMs > open.ObservedAtMs || ranks[receipt.AccountId] != battle.Rank.Before)
                throw new InvalidDataException("PeakRoad opening ordinary rank predecessor is not its actual signed battle sequence.");
            if (battle.Rank.After == battle.Rank.Before) continue;
            ranks[receipt.AccountId] = battle.Rank.After;
            if (!receipt.Target!.Robot) ranks[receipt.Target.Identity] = battle.Rank.Before;
        }
        foreach (var role in open.Roles)
        {
            var account = Account(data, role.Id);
            if (account.World is null || role.Level is < PeakRoadRules.OpenLevel or > 180 || role.Vip > 20 ||
                role.Name.Length == 0 || role.Model == 0 || role.Power == 0 ||
                role.ArenaRank != (ranks.TryGetValue(role.Id, out var actual) ? actual : null))
                throw new InvalidDataException("PeakRoad opening includes a synthetic or wrong-rank participant.");
        }
    }

    private void ValidatePeakBattle(SaveData data, string key, OperationRecord operation, PeakRoadReceipt fact, PeakRoadPeriodState state,
        ExecuteFeatureActionRequest request, PeakRoadChallenge challenge, DateTimeOffset now, int sourcePrefix)
    {
        if (!state.Players.TryGetValue(challenge.Target, out var target) || challenge.Target == fact.Owner ||
            challenge.RecordId != PeakRecordId(fact.Owner, request.OperationId))
            throw new InvalidDataException("PeakRoad frozen actual battle target or unique loss record differs.");
        var attacker = RestorePeak(data, key, fact.Owner, challenge.AttackerBefore, out var attackHistory);
        var defender = RestorePeak(data, key, challenge.Target, challenge.DefenderBefore, out var defenseHistory);
        var world = World(attacker);
        var opponent = World(defender);
        if (world.Ready.ServerTimeMs != (ulong)fact.AtMs || opponent.Ready.ServerTimeMs > (ulong)fact.AtMs)
            throw new InvalidDataException("PeakRoad battle source worlds are not at the accepted clock.");
        var cursor = 0;
        int Draw(int upper)
        {
            if (cursor >= challenge.Draws.Length || challenge.Draws[cursor].UpperBound != upper)
                throw new InvalidDataException("PeakRoad frozen random bounds or order differ from the actual engine.");
            return challenge.Draws[cursor++].Value;
        }
        var run = PlayPeak(data, attacker, world, defender, opponent, now, request.OperationId, Draw, attackHistory, defenseHistory);
        var won = run.Script.Completion == BattleCompletionReason.Victory;
        if (cursor != challenge.Draws.Length || run.Script.BattleId != ulong.Parse(challenge.BattleId, System.Globalization.CultureInfo.InvariantCulture) ||
            Hash(PeakBytes(run.Actors)) != challenge.ActorSha256 || won != challenge.Won)
            throw new InvalidDataException("PeakRoad frozen actual fighters, RNG or outcome differ on source replay.");
        var rewards = PeakBattleRewards(won);
        var grant = _rewards.Grant(attacker, world, now, rewards);
        ApplyPeakChallenge(state, fact.Owner, challenge, now);
        var response = PeakBattleReply(data, fact.Owner, world, state, target.Role, challenge, run, rewards, grant, now, sourcePrefix);
        if (!response.ToByteArray().SequenceEqual(operation.Response) || Hash(world.ToByteArray()) != challenge.WorldAfterSha256 ||
            Hash(attacker.PartnerState!) != challenge.PartnersAfterSha256)
            throw new InvalidDataException("PeakRoad actual frozen script, resource grant or original result did not reproduce.");
    }

    private static AccountRecord RestorePeak(SaveData data, string key, ulong owner, PeakRoadFighterInput input,
        out SoulCoreBattleRoleInputs.HistorySelection history)
    {
        var account = Copy(Account(data, owner));
        account.World = input.World.ToArray();
        account.PartnerState = input.Partners.ToArray();
        account.HeartMethods = input.Heart;
        account.SoulCore = input.Core;
        account.Titles = input.Titles;
        account.DressState = input.Dress;
        history = GodCopy(input.Inputs).Restore(account, data, key);
        return account;
    }
}
