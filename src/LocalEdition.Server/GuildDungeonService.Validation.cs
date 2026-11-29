using System.IO.Compression;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Guild.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class GuildDungeonService
{
    private static bool Same<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
    private static bool Hex(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public static void ValidateCommitted(SaveData data, string key, OperationRecord operation)
    {
        var r = operation.GuildDungeonReceipt ?? throw new InvalidDataException("Missing protected guild dungeon receipt.");
        if (operation.ReceiptFormat != Version || r.Version != Version || r.SourceSha256 != GuildDungeonCatalog.SourceSha256 ||
            r.AccountId == 0 || r.Sequence == 0 || r.Command is not (234 or 235) || r.AtMs <= 0 || r.PlayerLevel is < 38 or > 180 || r.VipLevel > 20 ||
            r.Expected is null || r.Expected.GuildId == 0 || r.Expected.MembershipGeneration == 0 || !Hex(r.BeforeStateSha256) || !Hex(r.AfterStateSha256) ||
            r.Request is null || r.Response is null || operation.CommittedAtMs != r.AtMs || operation.RequestSha256 != FormationReceiptPolicy.Hash(r.Request) ||
            !operation.Response.AsSpan().SequenceEqual(r.Response) || r.BusinessDay != Day(DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs)) ||
            data.GuildEconomy is null || data.GuildResearch is null || r.EconomyNextSequence is 0 || r.EconomyNextSequence > data.GuildEconomy.NextSequence ||
            r.ResearchNextSequence is 0 || r.ResearchNextSequence > data.GuildResearch.NextSequence ||
            !data.Accounts.Any(account => account.AccountId == r.AccountId && account.World is not null) ||
            data.Guilds is null || !data.Guilds.MembershipHistory.Any(period => period.AccountId == r.AccountId && period.GuildId == r.Expected.GuildId &&
                period.Generation == r.Expected.MembershipGeneration && period.JoinedAtMs <= r.AtMs && (period.LeftAtMs is null || period.LeftAtMs >= r.AtMs)))
            throw new InvalidDataException("Guild dungeon receipt lost exact source, membership, prefix, request/response, clock or state hash.");
        ResourceGrantCommit grant;
        ByteString op;
        if (r.Command == 235)
        {
            var request = GuildDungeonBattleRequest.Parser.ParseFrom(r.Request);
            try { Request(request, r.Expected); }
            catch (CommandRejectedException error) { throw new InvalidDataException("Committed235 request is not canonical.", error); }
            if (request.CheckpointId != r.Chapter || request.Group != r.Group || r.BeforeHp is not { Length: 6 } || r.AfterHp is not { Length: 6 } ||
                r.Actors is null || r.Draws is null || r.Actors.Count == 0 || r.Research is null)
                throw new InvalidDataException("Guild235 receipt lacks exact source group, frozen actors, research or RNG inputs.");
            var response = BattleResult.Parser.ParseFrom(r.Response);
            var commit = GuildDungeonBattleCommit.Parser.ParseFrom(response.StateOps);
            var publication = commit.Grant is null ? null : GuildResearchPublication.Read(commit.Grant);
            if (response.BattleId != r.Sequence || commit.Grant is null || commit.Replayed || commit.JsonPayload.IsEmpty || GuildProtocol.Read(commit) != r.Expected ||
                commit.Damage != r.Damage || commit.MemberContribution != checked(r.Contribution + r.KillContribution) || commit.KillContribution != r.KillContribution ||
                commit.GuildExperience != r.Experience || commit.Won != r.AfterHp.All(value => value == 0) || commit.IsLastAttack != commit.Won ||
                response.Settlement is null || response.Settlement.Damage != r.Damage || publication is null || publication.OwnerId != r.AccountId || publication.Expected != r.Expected)
                throw new InvalidDataException("Guild235 result/commit differs from the exact real damage, rewards or membership.");
            grant = commit.Grant; op = request.OpId;
        }
        else
        {
            var request = GuildFeatureActionRequest.Parser.ParseFrom(r.Request);
            if (request.Kind != GuildFeatureActionKind.BuyDungeonAttempts || request.Quantity == 0 || request.OpId.Length != 16 ||
                GuildProtocol.Read(request) != r.Expected || !request.Equals(GuildProtocol.Bind(new GuildFeatureActionRequest
                    { OpId = request.OpId, Kind = request.Kind, Quantity = request.Quantity }, r.Expected)))
                throw new InvalidDataException("Committed dungeon purchase234 is not canonical.");
            var response = GuildFeatureActionResponse.Parser.ParseFrom(r.Response);
            if (response.Grant is null || response.Replayed || response.JsonPayload.IsEmpty || GuildProtocol.Read(response) != r.Expected ||
                r.BeforeHp is not { Length: 0 } || r.AfterHp is not { Length: 0 } || r.Actors is not null || r.Draws is not null ||
                r.Core is not null || r.Title is not null || r.Research is not null || r.Chapter != 0 || r.Group != 0 ||
                r.Damage != 0 || r.Contribution != 0 || r.KillContribution != 0 || r.Experience != 0)
                throw new InvalidDataException("Purchase234 contains fabricated battle inputs or different membership.");
            grant = response.Grant; op = request.OpId;
        }
        if (key != Key(r.AccountId, r.Command, op) || grant.CurrencyBalances.Count(row => row.CurrencyId == 3) != 1 ||
            grant.CurrencyBalances.Count(row => row.CurrencyId == 57) != 1 || grant.CurrencyBalances.Single(row => row.CurrencyId == 3).Balance != r.DiamondAfter ||
            grant.CurrencyBalances.Single(row => row.CurrencyId == 57).Balance != r.ContributionAfter || grant.EquipmentUpserts.Count != 0 || grant.HeroUpserts.Count != 0 ||
            grant.SoulBoneUpserts.Count != 0 || grant.GrantedHeroes.Count != 0 || grant.GrantedEquipment.Count != 0 ||
            (r.Command == 234 ? grant.Rewards.Count != 0 : grant.Rewards.Count != 1 || grant.Rewards[0].RewardType != 57 ||
                grant.Rewards[0].DefinitionId != 0 || grant.Rewards[0].Quantity != checked(r.Contribution + r.KillContribution)))
            throw new InvalidDataException("Guild dungeon exact grant, absolute wallet or operation key differs.");
    }

    public static void ValidateState(SaveData data)
    {
        var records = data.Operations.Where(pair => IsReceipt(pair.Value)).ToArray();
        var roles = data.Accounts.Where(account => account.World is not null).ToArray();
        if (data.GuildDungeon is not { } state)
        {
            if (records.Length != 0 || roles.Any(account => account.GuildDungeonRuleVersion is not null))
                throw new InvalidDataException("Guild dungeon history/role activation has no independent domain.");
            return;
        }
        if (state.Version != Version || state.SourceSha256 != GuildDungeonCatalog.SourceSha256 || state.ActivatedAtMs <= 0 ||
            !Hex(state.ActivationBeforeSha256) || state.ObservedAtMs < state.ActivatedAtMs || state.NextSequence != checked((ulong)records.Length + 1) ||
            state.Guilds is null || state.Accounts is null || data.Guilds is null || data.GuildEconomy is null || data.GuildResearch is null ||
            roles.Any(account => account.GuildDungeonRuleVersion != Version))
            throw new InvalidDataException("Guild dungeon activation, source or independent operation sequence is invalid.");
        var previous = Hash(NewState(state.ActivatedAtMs, state.ActivationBeforeSha256)); var observed = state.ActivatedAtMs; var sequence = 1UL;
        foreach (var (key, record) in records.OrderBy(pair => pair.Value.GuildDungeonReceipt?.Sequence))
        {
            ValidateCommitted(data, key, record); var r = record.GuildDungeonReceipt!;
            if (r.Sequence != sequence++ || r.AtMs < observed || r.BeforeStateSha256 != previous)
                throw new InvalidDataException("Guild dungeon protected state hash/clock chain is discontinuous.");
            previous = r.AfterStateSha256; observed = r.AtMs;
        }
        if (previous != Hash(state) || observed != state.ObservedAtMs)
            throw new InvalidDataException("Guild dungeon current state differs from its protected final transition.");
        foreach (var account in roles)
        {
            var attacks = records.Select(pair => pair.Value.GuildDungeonReceipt!).Where(receipt => receipt.AccountId == account.AccountId && receipt.Command == 235).ToArray();
            if (account.DailyTasks is not { } tasks)
            {
                if (attacks.Length != 0) throw new InvalidDataException("An actual guild dungeon235 has no persisted daily event state.");
                continue;
            }
            if (tasks.CounterRuleVersion != DailyTaskService.CurrentCounterVersion(account) ||
                !tasks.Counters.TryGetValue(DailyTaskService.GuildDungeonCounter, out var actual) ||
                actual != checked((ulong)attacks.Count(receipt => receipt.BusinessDay == tasks.BusinessDay)))
                throw new InvalidDataException("Actual D_FacDupCount differs from same-day committed235 receipts across guild membership.");
        }
        foreach (var (id, guild) in state.Guilds)
        {
            if (!data.Guilds.Guilds.ContainsKey(id) || guild.HighestChapter is < 1 or > 90 || guild.Days is null)
                throw new InvalidDataException("Guild dungeon progress references an absent guild or chapter.");
            foreach (var (day, progress) in guild.Days)
            {
                if (!DateOnly.TryParseExact(day, "yyyy-MM-dd", out _) || progress.StartingChapter is < 1 or > 90 ||
                    progress.ActiveChapter < progress.StartingChapter || progress.ActiveChapter >= progress.StartingChapter + 3 || progress.Encounters is null)
                    throw new InvalidDataException("Guild dungeon day or three-chapter boundary is invalid.");
                foreach (var (key, encounter) in progress.Encounters)
                    if (key / 10 < progress.StartingChapter || key / 10 > progress.ActiveChapter || key % 10 is < 1 or > 4 || encounter.Hp is not { Length: 6 } ||
                        encounter.KilledAtSequence >= state.NextSequence || (encounter.KilledAtSequence != 0) != encounter.Hp.All(hp => hp == 0) ||
                        (encounter.LastAttacker == 0) != (encounter.KilledAtSequence == 0) || encounter.LastAttacker != 0 && !roles.Any(role => role.AccountId == encounter.LastAttacker))
                        throw new InvalidDataException("Guild shared HP or last-hit anchor is invalid.");
            }
        }
        foreach (var (id, days) in state.Accounts)
            if (!roles.Any(account => account.AccountId == id) || days is null || days.Any(pair => !DateOnly.TryParseExact(pair.Key, "yyyy-MM-dd", out _) || pair.Value is null || pair.Value.Purchased > 40))
                throw new InvalidDataException("Guild dungeon account-day ledger references an absent role or invalid day/purchases.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        ValidateState(data); if (data.GuildDungeon is not { } state) return;
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        var replay = NewState(state.ActivatedAtMs, state.ActivationBeforeSha256);
        GuildWarIncome.History? warPrefixes=null;
        GuildService.ResearchHistory? research=null;
        GuildDungeonResetService.History? resets=null;
        foreach (var record in data.Operations.Values.Where(IsReceipt).OrderBy(operation => operation.GuildDungeonReceipt!.Sequence))
        {
            var r = record.GuildDungeonReceipt!; var now = DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);
            if(GuildDungeonResetService.Applies(data,r.Sequence))
                (resets??=new(data)).ValidateDungeonClock(r.Sequence,r.AtMs);
            var hour = now.ToOffset(TimeSpan.FromHours(8)).Hour;
            if (hour is < 10 or >= 22 || r.BeforeStateSha256 != Hash(replay)) throw new InvalidDataException("Guild dungeon source window or before-state differs.");
            var player = PlayerDay(replay, r.AccountId, r.BusinessDay);
            if (player.Attempts != r.AttemptsBefore || player.Purchased != r.PurchasedBefore)
                throw new InvalidDataException("Guild dungeon account-day attempts/purchases were reset or detached across membership.");
            var warBound=(warPrefixes??=new(data)).Before(r.AccountId,r.Command,r.Request);
            research??=new(data);
            var spent=research.Debits[r.Expected.GuildId].Where(receipt=>receipt.Sequence<r.ResearchNextSequence)
                .Aggregate(0UL,(sum,receipt)=>checked(sum+receipt.FundsBefore-receipt.FundsAfter));
            var level=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,r.Sequence,warBound,research).Rule.Level;
            if (level < 2) throw new InvalidDataException("Guild dungeon operation precedes real source guild level2.");
            if (r.Command == 234)
            {
                var count = GuildFeatureActionRequest.Parser.ParseFrom(r.Request).Quantity;
                var maximumPurchases = catalog.Value.MaximumPurchases(r.VipLevel);
                if (player.Purchased > maximumPurchases || count > maximumPurchases - player.Purchased)
                    throw new InvalidDataException("Guild dungeon purchase exceeds the frozen source VIP limit.");
                ulong cost = 0;
                for (uint index = 0; index < count; index++) cost = checked(cost + catalog.Value.PurchasePrice(checked(player.Purchased + index)));
                if (r.DiamondBefore < cost || r.DiamondAfter != r.DiamondBefore - cost || r.ContributionAfter != r.ContributionBefore)
                    throw new InvalidDataException("Guild dungeon source purchase debit differs.");
                player.Purchased = checked(player.Purchased + count);
            }
            else
            {
                var rule = catalog.Value.Chapter(r.Chapter); var day = GuildDay(data,replay,r.Expected.GuildId,r.BusinessDay,level,r.Sequence,resets); Advance(replay, r.Expected.GuildId, day);
                var encounter = Encounter(day, r.Chapter, r.Group);
                if (r.Chapter != day.ActiveChapter || level < rule.MinimumGuildLevel || encounter.KilledAtSequence != 0 || !encounter.Hp.SequenceEqual(r.BeforeHp) ||
                    player.Attempts >= BaseAttempts(now) + player.Purchased) throw new InvalidDataException("Guild attack bypassed actual chapter, live shared HP or account-day attempts.");
                ValidateBattleSource(data, r);
                var maximum = catalog.Value.MaximumHp(r.Chapter, r.Group).Aggregate(0UL, (sum, hp) => checked(sum + hp));
                var killed = r.AfterHp.All(hp => hp == 0);
                var damage = checked(r.BeforeHp.Aggregate(0UL, (sum, hp) => checked(sum + hp)) - r.AfterHp.Aggregate(0UL, (sum, hp) => checked(sum + hp)));
                if (r.Damage != damage || r.Contribution != Contribution(rule.ContributionMin, rule.ContributionMax, damage, maximum) ||
                    r.KillContribution != (killed ? rule.LastHitContribution : 0) || r.Experience != (killed ? rule.Experience : 0) ||
                    r.DiamondAfter != r.DiamondBefore || r.ContributionAfter != checked(r.ContributionBefore + r.Contribution + r.KillContribution))
                    throw new InvalidDataException("Guild actual HP-loss contribution, once-only kill XP or real wallet differs from source rules.");
                var commit = GuildDungeonBattleCommit.Parser.ParseFrom(BattleResult.Parser.ParseFrom(r.Response).StateOps);
                var publication = GuildResearchPublication.Read(commit.Grant)!;
                var progress=GuildService.ResearchProgress(data,r.Expected.GuildId,r.EconomyNextSequence,spent,r.ResearchNextSequence,checked(r.Sequence+1),warBound,research);
                if (publication.Entry.Guild.Level != progress.Rule.Level || publication.Entry.Guild.Experience != progress.Experience ||
                    publication.Entry.Guild.MaximumExperience != progress.Rule.MaximumExperience)
                    throw new InvalidDataException("Guild235 publication does not include its exact newly committed real kill XP prefix.");
                encounter.Hp = r.AfterHp.ToArray();
                if (killed) { encounter.KilledAtSequence = r.Sequence; encounter.LastAttacker = r.AccountId; }
                player.Attempts = checked(player.Attempts + 1); player.Damage = checked(player.Damage + damage);
                Advance(replay, r.Expected.GuildId, day);
            }
            replay.NextSequence = checked(r.Sequence + 1); replay.ObservedAtMs = r.AtMs;
            if (r.AfterStateSha256 != Hash(replay)) throw new InvalidDataException("Guild dungeon source transition differs from its protected after-state.");
        }
        if (Hash(replay) != Hash(state)) throw new InvalidDataException("Guild dungeon current state cannot be rebuilt from all real protected receipts.");
    }

    private void ValidateBattleSource(SaveData data, GuildDungeonReceipt r)
    {
        GuildResearchEffects.Validate(r.Research!);
        var learned = new Dictionary<uint, uint>();
        foreach (var receipt in data.Operations.Values.Select(operation => operation.GuildResearchReceipt).OfType<GuildResearchReceipt>()
            .Where(receipt => receipt.AccountId == r.AccountId && receipt.Sequence < r.ResearchNextSequence).OrderBy(receipt => receipt.Sequence))
        {
            var request = GuildFeatureActionRequest.Parser.ParseFrom(receipt.Request);
            if (request.Kind == GuildFeatureActionKind.LearnResearch) learned[request.TargetId] = checked(learned.GetValueOrDefault(request.TargetId) + 1);
        }
        if (r.Research!.AccountId != r.AccountId || r.Research.GuildId != r.Expected.GuildId || r.Research.MembershipGeneration != r.Expected.MembershipGeneration ||
            !r.Research.LearnedLevels.OrderBy(row => row.Key).SequenceEqual(learned.OrderBy(row => row.Key)))
            throw new InvalidDataException("Guild battle research context differs from its exact actual paid learning prefix.");
        if (r.Title is not null) TitleEffects.ValidateActors(r.Title, r.Actors!);
        else if (r.Actors!.Any(actor => actor.Title is not null)) throw new InvalidDataException("Guild title actor lacks its protected input context.");
        if (r.Core is not null) DungeonService.ValidateCoreActors(r.Core, r.Actors!);
        else if (r.Actors!.Any(actor => actor.SoulCoreBase is not null)) throw new InvalidDataException("Guild Core actor lacks its protected input context.");
        foreach (var actor in r.Actors!) { HiddenWeaponBattleCatalog.ValidateFrozen(actor); DivineWingBattleProfile.ValidateFrozen(actor); SoulWeaponBattleProfile.ValidateFrozen(actor); DressBattleProfile.ValidateFrozen(actor); }
        var index = 0;
        int Sample(int upper)
        {
            if (index >= r.Draws!.Count || r.Draws[index].UpperBound != upper) throw new InvalidDataException("Guild dungeon RNG replay tape diverged.");
            return r.Draws[index++].Value;
        }
        var players = r.Actors!.Where(actor => actor.Position <= 6 || actor.Position == 13).Select(WorldBossService.RestoreActor);
        var run = DungeonBattleSimulation.Simulate(r.Sequence, new BattleScenario(r.Chapter, Version) { BattleType = 10, GuildDungeonFaction = r.Group },
            players.Concat(catalog.Value.CreateEnemies(r.Chapter, r.Group, r.BeforeHp)).ToArray(), Sample);
        var result = BattleResult.Parser.ParseFrom(r.Response); var commit = GuildDungeonBattleCommit.Parser.ParseFrom(result.StateOps);
        if (result.Compression != BattleScriptCompression.Gzip) throw new InvalidDataException("Guild battle script must use its real frozen gzip envelope.");
        using var compressed = new MemoryStream(result.FrozenScript.ToByteArray()); using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var output = new MemoryStream(); gzip.CopyTo(output); var bytes = output.ToArray();
        if (index != r.Draws!.Count || !Same(run.RandomDraws, r.Draws) || !Same(run.Actors, r.Actors) || !run.Script.ToByteArray().AsSpan().SequenceEqual(bytes) ||
            result.FrozenScriptUncompressedSize != bytes.Length || !result.FrozenScriptSha256.Span.SequenceEqual(System.Security.Cryptography.SHA256.HashData(bytes)) ||
            result.Settlement.Completion != run.Script.Completion || result.Settlement.Rounds != run.Script.Rounds || commit.BattleBackground != catalog.Value.Chapter(r.Chapter).BattleBackground ||
            !Enumerable.Range(7, 6).Select(position => run.FinalHealthByPosition.GetValueOrDefault((uint)position)).SequenceEqual(r.AfterHp) ||
            run.Impacts.Where(impact => impact.TargetActorId is >= 7 and <= 12).Aggregate(0UL, (sum, impact) => checked(sum + impact.HpLoss)) != r.Damage)
            throw new InvalidDataException("Guild dungeon source enemies, actual RNG tape, frozen script, final HP or damage fails deterministic replay.");
    }
}
