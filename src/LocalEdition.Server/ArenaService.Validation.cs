using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Shop.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        if (operation.ArenaRuleVersion is null && operation.ArenaSourceSha256 is null && operation.ArenaReceipt is null && operation.ReceiptFormat is not(ArenaCatalog.Version or CoreContextReceiptFormat))
        {
            if (command is 61 or 62 or 71)
                throw new InvalidDataException("A native arena write lacks its complete published source receipt.");
            return;
        }
        var r = operation.ArenaReceipt;
        if (operation.ArenaRuleVersion != ArenaCatalog.Version || operation.ArenaSourceSha256 != ArenaCatalog.ManifestSha256 || operation.ReceiptFormat is not(ArenaCatalog.Version or CoreContextReceiptFormat) || r is null ||
            command is not (61 or 62 or 71) || r.Command != command || r.AtMs != operation.CommittedAtMs || r.RankSequenceBefore == 0 || r.AccountId == 0 || r.BeforeAccount.AccountId != r.AccountId || r.AfterAccount.AccountId != r.AccountId ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            (command is 61 or 62 ? !TaskCatalog.IsArenaSource(operation) : (operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null)) ||
            Hash(r.Request) != operation.RequestSha256 || !r.Response.SequenceEqual(operation.Response) || !r.AfterWorld.SequenceEqual(r.AfterAccount.World!) || !r.AfterPartnerState.SequenceEqual(r.AfterAccount.PartnerState!))
            throw new InvalidDataException("Arena transaction lacks its exact command/account/source/request/response and full before/after receipt closure.");
        ValidateCoreFormat(operation);
        var op = command switch
        {
            61 => StartArenaBattleRequest.Parser.ParseFrom(r.Request).OperationId,
            62 => RunArenaSeriesRequest.Parser.ParseFrom(r.Request).OperationId,
            _ => PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(r.Request).OperationId
        };
        if (op.Length != 16 || r.BeforeAccount.Arena is null || r.AfterAccount.Arena is null || (command == 71 ? r.PurchaseSequence == 0 : r.PurchaseSequence != 0) || r.RandomDraws is null || r.Battles is null || r.RandomDraws.GroupBy(x => (x.Run, x.Kind)).Any(g => g.Count() != 1) ||
            r.RandomDraws.Any(d => d.UpperBound <= 0 || d.Value < 0 || d.Value >= d.UpperBound) || command == 71 && (r.Battles.Length != 0 || r.Target is not null || r.EnergyItems != 0 || r.FestivalWindowId is not null) ||
            command != 71 && (r.Battles.Length == 0 || r.Battles[0].Sequence != r.RankSequenceBefore || r.Target is null || r.TargetRank == 0 || r.Target.Robot && (r.BeforeTarget is not null || r.Target.Identity is < 1 or > 5000) ||
                !r.Target.Robot && (r.BeforeTarget is null || r.BeforeTarget.AccountId != r.Target.Identity || r.BeforeTarget.World is null || r.BeforeTarget.Arena is null)))
            throw new InvalidDataException("Arena receipt contains an invalid target, repeated reward draw, absent actual battle or operation identity.");
        if (r.FestivalWindowId is { } fwid)
            _ = FestivalActivityService.RequireWindowTableAt(fwid, r.AtMs, 2002u);
        else if (r.RandomDraws.Any(d => d.Kind.StartsWith("festival-2002-", StringComparison.Ordinal)))
            throw new InvalidDataException("Pre-F06 arena receipt cannot carry SpecialReward (2002) draws.");
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        RequireCurrent(data);FormationReceiptPolicy.Validate(data, startupAudit);
        foreach (var pair in data.Operations.Where(p => p.Value.ArenaReceipt is not null))
        {
            var parts = pair.Key.Split('/');
            var r = pair.Value.ArenaReceipt!;
            ValidateOperationSource(pair.Value, ushort.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
            if (ulong.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture) != r.AccountId)
                throw new InvalidDataException("Arena ledger account differs from the actual source receipt.");
            if (parts[2] != Convert.ToHexString((r.Command == 61 ? StartArenaBattleRequest.Parser.ParseFrom(r.Request).OperationId : r.Command == 62 ? RunArenaSeriesRequest.Parser.ParseFrom(r.Request).OperationId : PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(r.Request).OperationId).Span))
                throw new InvalidDataException("Arena ledger operation differs from the original request identity.");
            ValidateSource(data, r, startupAudit);
        }
        ValidatePurchaseHistory(data, _clock.GetUtcNow().ToUnixTimeMilliseconds());
        var board = Enumerable.Range(1, 5000).ToDictionary(i => (uint)i, i => new ArenaSeat(true, (ulong)i));
        foreach (var account in data.Accounts.Where(a => a.Arena is not null).OrderBy(a => a.Arena!.InitialRank))
            board.Add(account.Arena!.InitialRank, new(false, account.AccountId));
        var entries = data.Operations.Values.Where(o => o.ArenaReceipt is not null).SelectMany(o => o.ArenaReceipt!.Battles.Select(b => (Receipt: o.ArenaReceipt, Battle: b))).OrderBy(x => x.Battle.Sequence).ToArray();
        var highest = data.Accounts.Where(a => a.Arena is not null).ToDictionary(a => a.AccountId, a => a.Arena!.InitialRank);
        var lastBattle = highest.Keys.ToDictionary(id => id, _ => 0L);
        ulong sequence = 1;
        var lastAt = data.Arena!.ActivatedAtMs;
        var purchases = data.Operations.Values.Where(o => o.ArenaReceipt?.Command == 71).Select(o => o.ArenaReceipt!).ToArray();
        var purchasesByBoundary = purchases.ToLookup(row => row.RankSequenceBefore);
        var boundaries = entries.Where(e => e.Battle.Run == e.Receipt!.Battles.Length).Select(e => e.Battle.Sequence + 1).Append(1uL).ToHashSet();
        if (purchases.Any(p => !boundaries.Contains(p.RankSequenceBefore) || p.AtMs < data.Arena.ActivatedAtMs || p.AtMs > data.Arena.ObservedAtMs))
            throw new InvalidDataException("Arena purchase rank eligibility does not refer to a committed whole-request battle boundary.");
        foreach (var entry in entries)
        {
            var r = entry.Receipt!;
            var b = entry.Battle;
            var change = b.Rank;
            ValidatePurchases(sequence, r.AtMs);
            if (r.AtMs < lastAt || r.AtMs > data.Arena.ObservedAtMs)
                throw new InvalidDataException("Arena battle timestamps are discontinuous with authoritative commit order.");
            if (b.Sequence != sequence++ || change.Sequence != b.Sequence || !board.TryGetValue(change.Before, out var self) || self != new ArenaSeat(false, r.AccountId) || change.HighestBefore != highest[r.AccountId] ||
                b.Run == 1 && (r.BeforeAccount.Arena!.LastBattleAtMs != lastBattle[r.AccountId] || r.BeforeAccount.Arena.EnrolledAtMs != Account(data, r.AccountId).Arena!.EnrolledAtMs || r.BeforeAccount.Arena.InitialRank != Account(data, r.AccountId).Arena!.InitialRank))
                throw new InvalidDataException("Arena source battle sequence or actual rank ownership is discontinuous.");
            var target = board.Single(p => p.Value == r.Target).Key;
            if (b.Run == 1 && (target != r.TargetRank || !r.Target!.Robot && (r.BeforeTarget!.Arena!.Rank != target || r.BeforeTarget.Arena.HighestRank != highest[r.Target.Identity])))
                throw new InvalidDataException("Arena frozen target rank/highest record differs from the actual persisted opponent history.");
            if (change.After != change.Before)
            {
                if (change.After != target || target >= change.Before)
                    throw new InvalidDataException("Arena committed rank swap is not the frozen actual better opponent.");
                board[change.Before] = r.Target!;
                board[target] = self;
            }
            highest[r.AccountId] = change.HighestAfter;
            lastBattle[r.AccountId] = r.AtMs;
            lastAt = r.AtMs;
        }
        ValidatePurchases(sequence, data.Arena.ObservedAtMs);
        if (sequence != data.Arena!.NextBattleSequence || !Same(board.OrderBy(p => p.Key).ToArray(), data.Arena.Ranks.OrderBy(p => p.Key).ToArray()))
            throw new InvalidDataException("Current arena ranks do not reproduce from actual source battles and real enrolments.");
        foreach (var account in data.Accounts.Where(a => a.Arena is not null))
            if (account.Arena!.HighestRank != highest[account.AccountId] || account.Arena.LastBattleAtMs != lastBattle[account.AccountId])
                throw new InvalidDataException("Arena current highest-rank or cooldown has no matching actual battle history.");
        void ValidatePurchases(ulong cursor, long beforeNextBattle)
        {
            foreach (var p in purchasesByBoundary[cursor])
            {
                var enrol = p.BeforeAccount.Arena!;
                var actual = Account(data, p.AccountId).Arena!;
                if (!board.TryGetValue(enrol.Rank, out var seat) || seat != new ArenaSeat(false, p.AccountId) || enrol.HighestRank != highest[p.AccountId] ||
                    enrol.LastBattleAtMs != lastBattle[p.AccountId] || enrol.InitialRank != actual.InitialRank || enrol.EnrolledAtMs != actual.EnrolledAtMs ||
                    p.AtMs < enrol.EnrolledAtMs || p.AtMs < lastAt || p.AtMs > beforeNextBattle)
                    throw new InvalidDataException("Arena purchase highest/current rank or chronology cannot be reproduced from actual persisted source battles.");
            }
        }
        var freezeBoard = Enumerable.Range(1, 5000).ToDictionary(i => (uint)i, i => new ArenaSeat(true, (ulong)i));
        foreach (var account in data.Accounts.Where(a => a.Arena is not null))
            freezeBoard.Add(account.Arena!.InitialRank, new(false, account.AccountId));
        var historicalIndex = 0;
        foreach (var settled in data.Arena.Settlements)
        {
            while (historicalIndex < entries.Length && entries[historicalIndex].Receipt!.AtMs < settled.CutoffMs)
            {
                var entry = entries[historicalIndex++];
                var change = entry.Battle.Rank;
                if (change.Before != change.After)
                {
                    var self = freezeBoard[change.Before];
                    freezeBoard[change.Before] = entry.Receipt!.Target!;
                    freezeBoard[change.After] = self;
                }
            }
            var qualified = freezeBoard.Where(p => p.Key <= 1000 && !p.Value.Robot && Account(data, p.Value.Identity).Arena!.EnrolledAtMs < settled.CutoffMs)
                .OrderBy(p => p.Key).Select(p => (Id: p.Value.Identity, Rank: p.Key)).ToArray();
            if (!qualified.SequenceEqual(settled.Awards.Select(a => (Id: a.AccountId, Rank: a.Rank))))
                throw new InvalidDataException("Arena daily awards omit, add or mis-rank actual real accounts frozen before20:00.");
            foreach (var award in settled.Awards)
            {
                var source = _catalog.RankRewards.Single(r => award.Rank >= r.StartRank && award.Rank <= r.EndRank);
                var mail = World(Account(data, award.AccountId)).Mailbox.Baseline.Mails.Single(m => m.MailId == award.MailId);
                var expected = source.Rewards.Select(r => new DLHH.Protocol.Mail.V1.MailAttachment { RewardType = r.RewardType, DefinitionId = r.RewardType switch { 59 => 50006u, 52 => 50001u, _ => r.DefinitionId }, Quantity = r.Quantity }).ToArray();
                if (!mail.Attachments.SequenceEqual(expected) || mail.Action != DLHH.Protocol.Mail.V1.MailAction.Arena || mail.Category != DLHH.Protocol.Mail.V1.MailCategory.Battle)
                    throw new InvalidDataException("Arena daily mail no longer preserves its actual arena identity and all three source rewards for the frozen rank.");
            }
        }
    }
    private void ValidateSource(SaveData historyData, ArenaReceipt r, FormationReceiptPolicy.StartupAudit? startupAudit = null)
    {
        var account = Copy(r.BeforeAccount);
        var world = World(account);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);
        var historyKey=Key(r.AccountId,r.Command,r.Command==61?StartArenaBattleRequest.Parser.ParseFrom(r.Request).OperationId:r.Command==62?RunArenaSeriesRequest.Parser.ParseFrom(r.Request).OperationId:PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(r.Request).OperationId);
        var playerHistory=r.RoleInputs?.GetValueOrDefault(r.AccountId)?.Restore(account,historyData,historyKey);

        if (r.Command == 71)
        {
            var request = PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(r.Request);
            var p = _catalog.Products[request.ProductId];
            if (world.Profile.Baseline.Role.Level < p.MinimumPlayerLevel || p.Condition != 0 && account.Arena!.HighestRank > p.Condition)
                throw new InvalidDataException("Arena paid shop source did not meet its historical level/rank eligibility.");
            RecruitService.Settle(world.Shop.Baseline, now);
            var counter = world.Shop.Baseline.Purchases.SingleOrDefault(c => c.OfferId == p.OfferId);
            var daily = checked((counter?.Purchased ?? 0) + request.Quantity);
            var total = checked((counter?.TotalPurchased ?? 0) + request.Quantity);
            if (request.Quantity == 0 || p.DailyLimit != 0 && daily > p.DailyLimit || p.TotalLimit != 0 && total > p.TotalLimit)
                throw new InvalidDataException("Arena source receipt bypassed the shared quote limit.");
            foreach (var cost in p.Costs)
            {
                var quantity = checked(cost.Quantity * request.Quantity);
                if (cost.RewardType == 4)
                {
                    if (Items(world, cost.DefinitionId) < quantity)
                        throw new InvalidDataException("Arena source second material was not paid.");
                    SpendItem(world, cost.DefinitionId, quantity);
                }
                else
                {
                    var c = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == cost.RewardType);
                    if (c.Balance < quantity)
                        throw new InvalidDataException("Arena source reputation cost was not paid.");
                    c.Balance -= quantity;
                }
            }
            var grant = _rewards.Grant(account, world, now, [new ResourceRewardSummary { RewardType = p.Reward.RewardType, DefinitionId = p.Reward.DefinitionId, Quantity = checked(p.Reward.Quantity * request.Quantity) }]);
            if (counter is null)
            {
                counter = new ShopPurchaseState { OfferId = p.OfferId };
                world.Shop.Baseline.Purchases.Add(counter);
            }
            counter.Purchased = daily;
            counter.TotalPurchased = total;
            account.Arena!.LastPurchaseSequence = r.PurchaseSequence;
            var expected = new PurchaseArenaPrestigeItemResponse { Purchase = PurchaseState(world, p, now), Grant = grant, SoulBoneUpserts = { grant.SoulBoneUpserts.Select(s => s.Clone()) } };
            if (!expected.ToByteArray().SequenceEqual(r.Response))
                throw new InvalidDataException("Arena purchase response differs from the source cost, actual grant instances or shared limit transition.");
            account.World = world.ToByteArray();
            ValidateAfter(r, account);
            return;
        }
        // Restore assigns mutable fields; the signed defender snapshot must remain untouched.
        var defender = r.Target!.Robot ? null : Copy(r.BeforeTarget!);
        var defenderHistory = defender is not null && r.RoleInputs is { } inputs
            ? inputs[defender.AccountId].Restore(defender, historyData, historyKey)
            : null;
        var maximum = r.Command == 61 ? 1u : RunArenaSeriesRequest.Parser.ParseFrom(r.Request).Count;
        var auto = r.Command == 62 && RunArenaSeriesRequest.Parser.ParseFrom(r.Request).AutoUseEnergyItem;
        if (maximum is < 1 or > 99 || r.Battles.Length > maximum || world.Profile.Baseline.Role.Level < 10 || r.Command == 62 && world.Profile.Baseline.Role.Level < 40 && world.Profile.Baseline.VipLevel < 4 ||
            account.Arena!.LastBattleAtMs != 0 && r.AtMs - account.Arena.LastBattleAtMs < 500 || !account.Arena.Candidates.TryGetValue(r.TargetRank, out var candidate) || candidate != r.Target || r.TargetRank <= 10 && account.Arena.Rank > 20)
            throw new InvalidDataException("Arena source request violated its actual unlock, frozen target, count or cooldown.");
        var op = r.Command == 61 ? StartArenaBattleRequest.Parser.ParseFrom(r.Request).OperationId : RunArenaSeriesRequest.Parser.ParseFrom(r.Request).OperationId;
        if (r.Command == 61)
        {
            var request = StartArenaBattleRequest.Parser.ParseFrom(r.Request);
            if (request.TargetRank != r.TargetRank || request.TargetRobot != r.Target!.Robot || request.TargetPlayerId != r.Target.Identity)
                throw new InvalidDataException("Arena source single target differs from the actual request.");
        }
        if (r.Command == 62 && RunArenaSeriesRequest.Parser.ParseFrom(r.Request).TargetRank != r.TargetRank)
            throw new InvalidDataException("Arena source series target rank differs from the original request.");
        var expectedCommit = new ArenaCommit { RankBefore = account.Arena.Rank };
        var festivalTable = r.FestivalWindowId is { } fwid ? FestivalActivityService.RequireWindowTableAt(fwid, r.AtMs, 2002u) : null;
        var touchedExtensionItems = new HashSet<uint>();
        var targetRank = r.TargetRank;
        uint energyItems = 0;
        DungeonBattleRun? first = null;
        var used = new HashSet<(uint, string)>();
        foreach (var b in r.Battles)
        {
            if (b.Run != expectedCommit.SeriesResults.Count + 1 || b.BattleId != BattleIdentity(r.AccountId, r.Command, op, b.Run))
                throw new InvalidDataException("Arena source battle run identity is not continuous.");
            var energy = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 8);
            if (energy.Balance < 2)
            {
                if (!auto || Items(world, 40002) == 0)
                    throw new InvalidDataException("Arena source battle was simulated without paid energy.");
                SpendItem(world, 40002, 1);
                energy.Balance = checked(energy.Balance + 10);
                energyItems++;
            }
            DailyTaskService.EnsureDayForVersion(account, world, now, DailyTaskService.ReplayCounterVersion(r.AfterAccount.DailyTasks));
            energy.Balance -= 2;
            var level = world.Profile.Baseline.Role.Level;
            var actors = Prepare(historyData, account, world, now,playerHistory,startupAudit);
            var enemyWorld = defender is null ? null : World(defender);
            var enemies = defender is null ? _catalog.NpcActors(r.Target.Identity) : Prepare(historyData, defender, enemyWorld!, now,defenderHistory,startupAudit).Select(a => a with { Position = a.HiddenWeapon is null ? checked(a.Position + 6) : 14u }).ToArray();
            var draws = new Queue<ArenaRandomDraw>(b.BattleDraws);
            var simulation = DungeonBattleSimulation.Simulate(b.BattleId, new BattleScenario(r.TargetRank, ArenaCatalog.Version) { BattleType = 8 }, actors.Concat(enemies).ToArray(), upper =>
            {
                if (!draws.TryDequeue(out var draw) || draw.Run != b.Run || draw.Kind != "battle" || draw.UpperBound != upper || draw.Value < 0 || draw.Value >= upper)
                    throw new InvalidDataException("Arena frozen battle draw interval/source is incomplete.");
                return draw.Value;
            });
            if (draws.Count != 0 || b.PlayerLevel != level || b.TargetLevel != (r.Target.Robot ? ArenaCatalog.NpcLevel(r.Target.Identity) : enemyWorld!.Profile.Baseline.Role.Level) || Hash(b.FrozenScript) != b.ScriptSha256 ||
                !simulation.Script.ToByteArray().SequenceEqual(b.FrozenScript) || !Same(simulation.Actors, b.Actors))
                throw new InvalidDataException("Arena frozen actors or actual script cannot be reproduced from both source accounts and complete source skills.");
            first ??= simulation;
            var won = simulation.Script.Completion == BattleCompletionReason.Victory;
            var before = account.Arena.Rank;
            var highest = account.Arena.HighestRank;
            if (won && targetRank < before)
            {
                account.Arena.Rank = targetRank;
                targetRank = before;
                account.Arena.HighestRank = Math.Min(highest, account.Arena.Rank);
            }
            if (b.Rank.Before != before || b.Rank.After != account.Arena.Rank || b.Rank.HighestBefore != highest || b.Rank.HighestAfter != account.Arena.HighestRank)
                throw new InvalidDataException("Arena rank transition differs from its actual victory and first-highest record.");
            var coins = checked((ulong)(500 + RewardDraw(b.Run, "base-soul-coins", 501)));
            var xp = checked((ulong)level * 10);
            var normal = new[] { new ArenaReward { RewardType = 59, Quantity = won ? 300uL : 150uL }, new ArenaReward { RewardType = 52, Quantity = coins }, new ArenaReward { RewardType = 7, Quantity = xp } };
            var grants = normal.Where(n => n.RewardType != 7).Select(ArenaCatalog.Summary).ToList();
            ArenaReward? card = null;
            if (won)
            {
                var pool = _catalog.Pool(level);
                var value = RewardDraw(b.Run, "card", pool.WeightTotal);
                var boundary = 0;
                var branch = pool.Branches.First(x => (boundary = checked(boundary + x.Weight)) > value);
                var quantity = branch.Quantity == 0 ? checked((ulong)(500 + RewardDraw(b.Run, "dynamic-card-soul-coins", 501))) : branch.Quantity;
                card = new()
                {
                    RewardType = branch.RewardType,
                    DefinitionId = branch.DefinitionId,
                    Quantity = quantity
                };
                grants.Add(ArenaCatalog.Summary(card));
            }
            var improved = checked(FirstValue(account.Arena.HighestRank) - FirstValue(highest));
            if (improved > 0)
            {
                var reward = new ArenaReward { RewardType = 95, Quantity = improved };
                grants.Add(ArenaCatalog.Summary(reward));
                expectedCommit.BreakthroughRewards.Add(reward);
            }
            var festivalRunRewards = new List<ArenaReward>();
            if (won && festivalTable is not null)
            {
                foreach (var drop in festivalTable.Drops)
                {
                    if (RewardDraw(b.Run, $"festival-2002-{drop.SourceIndex}", 10000) < drop.Odds)
                    {
                        var festReward = new ArenaReward
                        {
                            RewardType = drop.RewardType,
                            DefinitionId = drop.DefinitionId,
                            Quantity = drop.Quantity
                        };
                        grants.Add(ArenaCatalog.Summary(festReward));
                        festivalRunRewards.Add(festReward);
                        if (!_items.Contains(drop.DefinitionId))
                            touchedExtensionItems.Add(drop.DefinitionId);
                    }
                }
            }
            _rewards.Grant(account, world, now, grants);
            var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
            PlayerProgression.AddExperience(world, partners, _dungeons, _growth, xp, HeartMethodService.Context(account, now));
            account.PartnerState = partners.ToByteArray();
            ResourceRecovery.AfterMutation(world);
            DailyTaskService.Record(account, DailyTaskService.ArenaCounter, 1);
            expectedCommit.Rewards.Add(normal.Select(n => n.Clone()).Concat(festivalRunRewards.Select(n => n.Clone())));
            var row = new ArenaSeriesResult { Index = b.Run, Won = won, MaximumPlayerLevel = world.Profile.Baseline.Role.Level == 180, Rewards = { normal.Select(n => n.Clone()).Concat(festivalRunRewards.Select(n => n.Clone())) } };
            if (card is not null)
            {
                row.CardReward = card;
                if (b.Run == 1)
                    expectedCommit.CardReward = card.Clone();
            }
            expectedCommit.SeriesResults.Add(row);
        }
        if (used.Count != r.RandomDraws.Length || energyItems != r.EnergyItems || r.Battles.Length < maximum && (Currency(world, 8) >= 2 || auto && Items(world, 40002) > 0))
            throw new InvalidDataException("Arena receipt invents reward draws, energy-item debits or unperformed/omitted paid runs.");
        account.Arena.LastBattleAtMs = r.AtMs;
        if (r.FestivalWindowId is not null)
        {
            FestivalActivityService.RefreshHome(historyData, world, now, beforeOperationKey: historyKey);
            ResourceRecovery.AfterMutation(world);
        }
        account.World = world.ToByteArray();
        ReconcileBattle(expectedCommit, account, world, touchedExtensionItems);
        expectedCommit.BattleCompletion = first!.Script.Completion;
        var actual = BattleResult.Parser.ParseFrom(r.Response);
        var expectedResult = Envelope(first, expectedCommit);
        using var input = new MemoryStream(actual.FrozenScript.ToByteArray());
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        gzip.CopyTo(raw);
        if (!raw.ToArray().SequenceEqual(first.Script.ToByteArray()))
            throw new InvalidDataException("Arena native response carries a different frozen script.");
        expectedResult.FrozenScript = actual.FrozenScript;
        if (!expectedResult.ToByteArray().SequenceEqual(r.Response))
            throw new InvalidDataException("Arena native result, economic grants, current source transition or completion differs from the actual paid battles.");
        ValidateAfter(r, account);
        int RewardDraw(uint run, string kind, int upper)
        {
            var draw = r.RandomDraws.SingleOrDefault(d => d.Run == run && d.Kind == kind);
            if (draw is null || draw.UpperBound != upper || draw.Value < 0 || draw.Value >= upper || !used.Add((run, kind)))
                throw new InvalidDataException("Arena source reward draw differs from its complete approved interval.");
            return draw.Value;
        }
    }
    private static void ValidateAfter(ArenaReceipt receipt, AccountRecord expected)
    {
        if (!expected.World!.SequenceEqual(receipt.AfterWorld) || !expected.PartnerState!.SequenceEqual(receipt.AfterPartnerState) || !Same(expected, receipt.AfterAccount))
            throw new InvalidDataException("Arena before/after source state does not close over the actual costs, grant instances, experience, ownership, daily counters and rank/cooldown transition.");
    }
    private static bool Same<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));
}
