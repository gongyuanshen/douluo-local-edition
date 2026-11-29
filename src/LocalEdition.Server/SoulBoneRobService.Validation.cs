using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.SoulBone.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneRobService
{
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        _catalog.ValidateSource();FormationReceiptPolicy.Validate(data, startupAudit);
        SoulBoneRobPvpMigration.ValidateState(data);
        var victimMails = new List<SoulBoneRobPvpEvidence>();
        foreach (var (key, operation) in data.Operations.Where(pair => pair.Value.ReceiptFormat is SoulBoneRobCatalog.Version or CoreContextReceiptFormat or PvpReceiptFormat))
        {
            var parts = key.Split('/');
            ValidateCommitted(operation, ByteString.CopyFrom(Convert.FromHexString(parts[2])), ushort.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
            var receipt = JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)!;
            if (operation.ReceiptFormat == PvpReceiptFormat)
            {
                ValidatePvpSourceReceipt(data, key, receipt, operation.CommittedAtMs);
                if (receipt.Pvp is { } pvp && HasPvpVictimMailEvidence(pvp)) victimMails.Add(pvp);
            }
            else
                ValidateSourceReceipt(receipt, operation.CommittedAtMs);
        }
        var sources = victimMails.ToLookup(row => row.VictimMailId);
        var validatedAuthority = false;
        foreach (var account in data.Accounts.Where(a => a.World is not null))
        {
            var world = DLHH.Protocol.World.V1.EnterWorldResponse.Parser.ParseFrom(account.World);
            foreach (var mail in world.Mailbox.Baseline.Mails)
            {
                if (!HasPvpVictimMailAction(mail) && !(data.SoulBoneRob?.PvpActivation is not null && sources.Contains(mail.MailId))) continue;
                if (!validatedAuthority)
                {
                    FormationReceiptPolicy.RequireCurrent(data, startupAudit);
                    validatedAuthority = true;
                }
                VerifyPvpVictimMail(account.AccountId, mail, sources[mail.MailId]);
            }
        }
    }

    private void ValidateSourceReceipt(SoulBoneRobReceipt receipt, long committedAtMs)
    {
        if (receipt.Command != 48) return;
        var request = RobSoulBoneRequest.Parser.ParseFrom(receipt.Request);
        var result = RobSoulBoneResponse.Parser.ParseFrom(receipt.Response);
        var fragment = Fragment(request.FragmentItemId);
        var festivalTable = receipt.FestivalWindowId is { } fwid ? FestivalActivityService.RequireWindowTableAt(fwid, committedAtMs, 2003u) : null;
        var expectedFestivalDrops = new List<NormalDropReward>();
        if (receipt.RandomDraws.GroupBy(row => (row.Sequence, row.Kind)).Any(group => group.Count() != 1) ||
            receipt.RandomDraws.Any(row => row.Sequence > result.Runs.Count))
            throw new InvalidDataException("Soul-bone source receipt repeats or invents a random draw outside actual runs.");
        foreach (var battle in receipt.Battles)
        {
            TitleEffects.ValidateActors(receipt.TitleBefore,battle.Actors);
            var run = result.Runs[checked((int)battle.Sequence - 1)];
            var draws = receipt.RandomDraws.Where(row => row.Sequence == battle.Sequence).ToDictionary(row => row.Kind);
            var completion = BattleFrozenScript.Parser.ParseFrom(battle.FrozenScript).Completion;
            var expectedKinds = new HashSet<string> { "base-soul-coins", "card" };
            var expectedNpc = request.OpponentDefinitionId;
            if (request.Mode == SoulBoneRobMode.OneKey)
            { expectedKinds.Add("opponent"); expectedNpc = checked((uint)DrawValue("opponent", 10) + 1); }
            if (expectedNpc != battle.OpponentDefinitionId || run.SoulCoins != 500 + DrawValue("base-soul-coins", 501))
                throw new InvalidDataException("Soul-bone source NPC selection or independent base-coin draw differs from its actual result.");
            var drop = false;
            if (completion == BattleCompletionReason.Victory)
            { expectedKinds.Add("target-drop"); drop = DrawValue("target-drop", 10000) < SoulBoneRobCatalog.SuccessBasisPoints(fragment.Quality); }
            if (run.Won != drop) throw new InvalidDataException("Soul-bone target fragment outcome differs from actual victory and the exact source quality chance.");
            var pool = _catalog.Pool(battle.PlayerLevel);
            var cardValue = DrawValue("card", pool.WeightTotal); var cumulative = 0;
            var card = pool.Rows.First(row => (cumulative = checked(cumulative + row.Weight)) > cardValue);
            ulong quantity = card.Quantity;
            if (card.Quantity == 0)
            {
                expectedKinds.Add("dynamic-card-soul-coins");
                quantity = checked((ulong)(500 + DrawValue("dynamic-card-soul-coins", 501)));
            }
            if (completion == BattleCompletionReason.Victory && festivalTable is not null)
            {
                foreach (var rule in festivalTable.Drops)
                {
                    var fKind = $"festival-2003-{rule.SourceIndex}";
                    expectedKinds.Add(fKind);
                    if (DrawValue(fKind, 10000) < rule.Odds)
                        expectedFestivalDrops.Add(new NormalDropReward(rule.RewardType, rule.DefinitionId, rule.Quantity));
                }
            }
            if (run.CardReward.RewardType != card.RewardType || run.CardReward.DefinitionId != card.DefinitionId ||
                run.CardReward.Quantity != quantity || !expectedKinds.SetEquals(draws.Keys))
                throw new InvalidDataException("Soul-bone card reward differs from its complete source weighted branch, exact quantity or dynamic-coin draw.");
            var expectedActors = _catalog.CreateNpcEnemies(_dungeonCatalog.Enemies, battle.NpcLevel).ToDictionary(row => row.Position);
            foreach (var actor in battle.Actors.Where(row => row.Position is >= 7 and <= 12))
                if (!Same(expectedActors[actor.Position], RestoreBattleActor(actor)))
                    throw new InvalidDataException("Frozen soul-bone NPC actor differs from exact source attributes, model, skills or approved rage contract.");

            int DrawValue(string kind, int upper)
            {
                if (!draws.TryGetValue(kind, out var draw) || draw.UpperBound != upper || draw.Value < 0 || draw.Value >= upper)
                    throw new InvalidDataException($"Soul-bone source draw{kind} is missing or has the wrong full interval.");
                return draw.Value;
            }
        }
        if (festivalTable is not null)
        {
            var aggregated = FestivalActivityService.AggregateRewards(expectedFestivalDrops);
            if (receipt.FestivalRewards is null || !receipt.FestivalRewards.SequenceEqual(aggregated))
                throw new InvalidDataException("Soul-bone SpecialReward (2003) rewards differ from recorded CSPRNG draws.");
            var wireStacks = result.LootMutation.ItemStacks.ToDictionary(s => s.ItemId, s => s.Quantity);
            foreach (var fReward in aggregated)
                if (!wireStacks.TryGetValue(fReward.DefinitionId, out var owned) || owned < fReward.Quantity)
                    throw new InvalidDataException("Soul-bone LootMutation omitted granted SpecialReward (2003) item stack.");
        }
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.SoulBoneRobRuleVersion is null && operation.SoulBoneRobSourceSha256 is null && operation.ReceiptFormat is not(SoulBoneRobCatalog.Version or CoreContextReceiptFormat or PvpReceiptFormat)) return;
        if (operation.SoulBoneRobRuleVersion != SoulBoneRobCatalog.Version || operation.SoulBoneRobSourceSha256 != SoulBoneRobCatalog.ManifestSha256 ||
            operation.ReceiptFormat is not(SoulBoneRobCatalog.Version or CoreContextReceiptFormat or PvpReceiptFormat))
            throw new InvalidDataException("Soul-bone rob operation has an unknown source or receipt version.");
        var receipt = JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)
            ?? throw new InvalidDataException("Soul-bone rob operation receipt is absent.");
        if (operation.ReceiptFormat == PvpReceiptFormat)
        {
            if (receipt.Pvp is null)
                throw new InvalidDataException("Soul-bone PvP receipt format lacks its PvP evidence.");
        }
        else
        {
            if (receipt.Pvp is not null)
                throw new InvalidDataException("Non-PvP soul-bone receipt carries unexpected PvP evidence.");
            ValidateCoreFormat(operation,receipt);
        }
        if (receipt.RuleVersion != SoulBoneRobCatalog.Version || receipt.SourceSha256 != SoulBoneRobCatalog.ManifestSha256)
            throw new InvalidDataException("Soul-bone rob receipt lost its approved source contract.");
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ushort command)
    {
        ValidateOperationSource(operation);
        var receipt = JsonSerializer.Deserialize<SoulBoneRobReceipt>(operation.Response)!;
        if (receipt.Command != command || receipt.Request is null || receipt.Response is null ||
            receipt.RandomDraws is null || receipt.Battles is null || Hash(receipt.Request) != operation.RequestSha256 || operationId.Length != 16 ||
            receipt.RandomDraws.Any(row => row.UpperBound <= 0 || row.Value < 0 || row.Value >= row.UpperBound || row.Sequence == 0 ||
                (row.Kind is not ("opponent" or "base-soul-coins" or "target-drop" or "card" or "dynamic-card-soul-coins") &&
                 !(receipt.FestivalWindowId is not null && row.Kind is "festival-2003-1" or "festival-2003-2"))))
            throw new InvalidDataException("Soul-bone rob receipt has invalid request identity, command, hash or exact random intervals.");
        if (receipt.FestivalWindowId is { } fwid)
        {
            if (command != 48 || receipt.Battles.Length == 0 || receipt.FestivalRewards is null)
                throw new InvalidDataException("Soul-bone SpecialReward (2003) audit belongs only to completed command 48 battles.");
            _ = FestivalActivityService.RequireWindowTableAt(fwid, operation.CommittedAtMs, 2003u);
        }
        else if (receipt.FestivalRewards is not null)
        {
            throw new InvalidDataException("Pre-F06 or zero-battle soul-bone receipt cannot carry SpecialReward (2003) rewards.");
        }
        var countedBattle = command == 48 && receipt.Battles.Length != 0;
        if (countedBattle ? !TaskCatalog.IsCombatSource(operation) : operation.TaskRuleVersion is not null || operation.TaskSourceSha256 is not null)
            throw new InvalidDataException("Soul-bone receipt daily-task provenance must exactly match its actual paid completed battles.");
        if (operation.ReceiptFormat == PvpReceiptFormat)
        {
            if (command != 48)
                throw new InvalidDataException("Soul-bone PvP receipt format is valid only for command 48.");
            ValidateCommittedPvp(operation, receipt, operationId);
            return;
        }
        if (command == 49)
        {
            var request = SetSoulBoneImmunityRequest.Parser.ParseFrom(receipt.Request);
            var response = SetSoulBoneImmunityResponse.Parser.ParseFrom(receipt.Response);
            if (!request.OperationId.Equals(operationId) || request.Quantity != 1 || request.ItemId is not (40015 or 40016) ||
                receipt.Battles.Length != 0 || receipt.RandomDraws.Length != 0 || receipt.EnergyItemsUsed != 0)
                throw new InvalidDataException("Soul-bone immunity receipt differs from one actual source token.");
            ValidateMutation(response.Mutation);
            return;
        }
        if (command == 50)
        {
            var request = ClaimSoulBoneAchievementRequest.Parser.ParseFrom(receipt.Request);
            var response = ClaimSoulBoneAchievementResponse.Parser.ParseFrom(receipt.Response);
            if (!request.OperationId.Equals(operationId) || !SoulBoneRobCatalog.AchievementIds().Contains(request.AchievementDefinitionId) ||
                receipt.Battles.Length != 0 || receipt.RandomDraws.Length != 0 || receipt.EnergyItemsUsed != 0 ||
                !response.Mutation.Achievements.Single(row => row.AchievementDefinitionId == request.AchievementDefinitionId).Claimed)
                throw new InvalidDataException("Soul-bone achievement receipt lost the exact claimed source definition.");
            ValidateMutation(response.Mutation);
            return;
        }
        if (command != 48) throw new InvalidDataException("Unknown soul-bone rob committed command.");
        var rob = RobSoulBoneRequest.Parser.ParseFrom(receipt.Request);
        var result = RobSoulBoneResponse.Parser.ParseFrom(receipt.Response);
        var maximum = Maximum(rob);
        if (!rob.ActionId.Equals(operationId) || !result.ActionId.Equals(operationId) || result.Runs.Count > maximum ||
            result.ProcessedTotal != result.Runs.Count || result.AppliedTotal != result.ProcessedTotal || result.SealedTotal != result.ProcessedTotal ||
            result.ActionStatus != SoulBoneActionStatus.Sealed || receipt.Battles.Length != result.Runs.Count || result.LootMutation is null ||
            result.LootMutation.Replayed || result.LootMutation.RobState is null || result.StopReason == SoulBoneRobStopReason.Unspecified ||
            result.UsedEnergyItem != (receipt.EnergyItemsUsed > 0) || receipt.EnergyItemsUsed > result.Runs.Count ||
            result.GainedExperience != result.Runs.Aggregate(0uL, (sum, row) => checked(sum + row.Experience)) ||
            result.GainedSoulCoins != result.Runs.Aggregate(0uL, (sum, row) => checked(sum + row.SoulCoins)))
            throw new InvalidDataException("Soul-bone rob receipt lost its sealed actual-run, energy-item or earned-resource cursor.");
        for (var index = 0; index < result.Runs.Count; index++)
        {
            var run = result.Runs[index]; var battle = receipt.Battles[index];
            var script = BattleFrozenScript.Parser.ParseFrom(battle.FrozenScript);
            if (run.Sequence != index + 1 || battle.Sequence != run.Sequence || battle.OpponentDefinitionId is < 1 or > 10 ||
                battle.NpcLevel != battle.OpponentDefinitionId * 10 || battle.PlayerLevel is < 15 or > 180 ||
                Hash(battle.FrozenScript) != battle.FrozenScriptSha256 || script.BattleId == 0 || script.Rounds == 0 || !script.Events.Any(row => row.ActionStarted is not null) ||
                script.Completion is not (BattleCompletionReason.Victory or BattleCompletionReason.Defeat or BattleCompletionReason.Draw) ||
                run.Experience != battle.PlayerLevel * 10 || run.SoulCoins is < 500 or > 1000 ||
                run.FragmentQuantity != (run.Won ? 1uL : 0uL) || run.Won && script.Completion != BattleCompletionReason.Victory ||
                run.CardReward is null || run.CardReward.Quantity == 0 || battle.Actors is null || battle.Impacts is null ||
                battle.RandomDraws is null || battle.Effects is null || battle.Targets is null || battle.FinalHealthByPosition is null ||
                battle.Actors.Select(row => row.Position).Distinct().Count() != battle.Actors.Count ||
                !battle.Actors.Where(row => row.Position is >= 7 and <= 12).Select(row => row.Position).Order().SequenceEqual(new uint[] { 7, 8, 9 }))
                throw new InvalidDataException("Soul-bone rob receipt does not contain actual complete source NPC battle and reward evidence.");
            foreach (var actor in battle.Actors)
            {
                var hero = HeroSummary.Parser.ParseFrom(actor.HeroSnapshot);
                if (!battle.FinalHealthByPosition.TryGetValue(actor.Position, out var hp) || hp > hero.Health)
                    throw new InvalidDataException("Soul-bone rob actual battle HP audit is incomplete.");
                if (actor.Position <= 6 || actor.HiddenWeapon is not null) continue;
                var middle = actor.Position == 8;
                if (hero.HeroDefinitionId != (middle ? 11570u : 10001u) || hero.Health != (middle ? 120uL : 70uL) * battle.NpcLevel ||
                    hero.Attack != 128uL * battle.NpcLevel || hero.PhysicalDefense != 23uL * battle.NpcLevel ||
                    hero.MagicDefense != 23uL * battle.NpcLevel || hero.Level != battle.NpcLevel ||
                    actor.Skills.Normal.Id != (middle ? 4019u : 6001u) || actor.Skills.Ultimate.Id != (middle ? 4020u : 6101u))
                    throw new InvalidDataException("Soul-bone NPC actors do not match the approved exact source template and level scaling.");
            }
            var enemiesDead = battle.Actors.Where(row => row.Position is >= 7 and <= 12).All(row => battle.FinalHealthByPosition[row.Position] == 0);
            var playersDead = battle.Actors.Where(row => row.Position <= 6).All(row => battle.FinalHealthByPosition[row.Position] == 0);
            if (script.Completion == BattleCompletionReason.Victory && !enemiesDead ||
                script.Completion == BattleCompletionReason.Defeat && !playersDead ||
                script.Completion == BattleCompletionReason.Draw && (enemiesDead || playersDead))
                throw new InvalidDataException("Soul-bone battle completion is inconsistent with its actual final HP.");
            ValidateFrozenBattle(battle, rob);
        }
    }

    private static void ValidateMutation(SoulBoneMutation mutation)
    {
        if (mutation is null || mutation.RobState is null || mutation.Replayed ||
            !mutation.Achievements.Select(row => row.AchievementDefinitionId).Order().SequenceEqual(SoulBoneRobCatalog.AchievementIds()) ||
            mutation.SoulBoneUpserts.Select(row => row.SoulBoneInstanceId).Distinct().Count() != mutation.SoulBoneUpserts.Count ||
            mutation.ItemStacks.Select(row => row.ItemId).Distinct().Count() != mutation.ItemStacks.Count ||
            mutation.CurrencyBalances.Select(row => row.CurrencyId).Distinct().Count() != mutation.CurrencyBalances.Count)
            throw new InvalidDataException("Soul-bone rob mutation lacks complete absolute inventory, wallet or achievement identities.");
    }

    private static uint Maximum(RobSoulBoneRequest request)
    {
        if (request.FragmentItemId == 0 || request.Mode is < SoulBoneRobMode.Single or > SoulBoneRobMode.OneKey ||
            request.Mode != SoulBoneRobMode.OneKey && (request.OpponentDefinitionId is < 1 or > 10 || request.AutoUseEnergyItem) ||
            request.Mode == SoulBoneRobMode.OneKey && request.OpponentDefinitionId != 0 ||
            request.DesiredTotal != (request.Mode == SoulBoneRobMode.OneKey ? uint.MaxValue : request.Mode == SoulBoneRobMode.Five ? 5u : 1u))
            throw Reject(DLHH.Protocol.Boot.V1.ResultCode.BadPayload, "Robbery mode requires the exact native1/5/uint.MaxValue cursor and explicit source target.");
        return request.Mode == SoulBoneRobMode.OneKey ? 100u : request.Mode == SoulBoneRobMode.Five ? 5u : 1u;
    }
}
