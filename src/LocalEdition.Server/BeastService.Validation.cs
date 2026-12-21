using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class BeastService
{
    public static void ValidateShape(SaveData data)
    {
        if (data.Beasts is null)
        {
            if (data.Accounts.Any(account => account.BeastDay is not null || account.BeastAutoSettings is not null || account.World is not null &&
                EnterWorldResponse.Parser.ParseFrom(account.World).Wallet.Baseline.Currencies.Any(row => row.CurrencyId == 9)))
                throw new InvalidDataException("Beast account state or attempts exist without the shared activation.");
            return;
        }
        var state = data.Beasts;
        if (state.RuleVersion != BeastCatalog.Version || state.SourceSha256 != BeastCatalog.ManifestSha256 ||
            state.StateVersion is 0 or > long.MaxValue || state.NextInvasionId == 0 || state.NextRankSequence == 0 ||
            state.Invasions is null || state.Days is null)
            throw new InvalidDataException("Beast shared source, version or persisted cursors are invalid.");
        var roles = data.Accounts.Where(account => account.World is not null).Select(account => account.AccountId).ToHashSet();
        foreach (var account in data.Accounts)
        {
            if (account.World is null)
            {
                if (account.BeastDay is not null || account.BeastAutoSettings is not null) throw new InvalidDataException("A roleless account has beast participation state.");
                continue;
            }
            if (account.BeastAutoSettings is { } autoSettings &&
                (autoSettings.Strength is not { Length: 3 } || autoSettings.Strength.Any(value => value is not (0 or 1))))
                throw new InvalidDataException($"Account {account.AccountId} has invalid beast auto-kill settings.");
            var day = account.BeastDay;
            if (day is null || day.RuleVersion != BeastCatalog.Version || day.SourceSha256 != BeastCatalog.ManifestSha256 ||
                !ValidDay(day.BusinessDay) || day.ClaimedMeritIds is null || day.ShopDailyPurchases is null || day.ShopLifetimePurchases is null ||
                !(day.ShopDailyPurchases.Keys.Order().SequenceEqual(Enumerable.Range(1,11).Select(id=>(uint)id)) || day.ShopDailyPurchases.Keys.Order().SequenceEqual(Enumerable.Range(1,12).Select(id=>(uint)id))) ||
                !day.ShopLifetimePurchases.Keys.Order().SequenceEqual(day.ShopDailyPurchases.Keys.Order()) ||
                day.ShopDailyPurchases.Any(pair => pair.Value > day.ShopLifetimePurchases[pair.Key]) ||
                day.ShopLifetimePurchases.Values.Any(value => value > int.MaxValue))
                throw new InvalidDataException($"Account {account.AccountId} has invalid beast daily claims or source shop counters.");
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            if (world.Wallet.Baseline.Currencies.Count(value => value.CurrencyId == 9) != 1 ||
                Currency(world, 9) > int.MaxValue || Currency(world, 60) > long.MaxValue)
                throw new InvalidDataException("Activated beast balances do not fit the original native token/war-merit DTO.");
        }
        foreach (var (id, invasion) in state.Invasions)
            if (invasion is null || id == 0 || id != invasion.InvasionId || id >= state.NextInvasionId ||
                !roles.Contains(invasion.OwnerAccountId) || invasion.DefinitionId == 0 || invasion.MonsterLevel is < 35 or > 180 ||
                invasion.CurrentHp is null || invasion.CurrentHp.Length != 6 || invasion.CreatedAtMs <= 0 ||
                invasion.ExpiresAtMs <= invasion.CreatedAtMs || invasion.LastAttackerAccountId != 0 && !roles.Contains(invasion.LastAttackerAccountId))
                throw new InvalidDataException("A beast invasion has invalid ownership, source level or six persisted HP cursors.");
        foreach (var (key, day) in state.Days)
        {
            if (day is null || key != day.BusinessDay || !ValidDay(key) || day.Participants is null || day.AwardMailIds is null ||
                !day.Settled && day.AwardMailIds.Count != 0 || day.AwardMailIds.Keys.Any(id => !day.Participants.ContainsKey(id)) ||
                day.AwardMailIds.Values.Any(ids => ids is null || ids.Length is < 1 or > 2 || ids.Any(id => id == 0) || ids.Distinct().Count() != ids.Length))
                throw new InvalidDataException("A beast ranking day has invalid settlement or award evidence.");
            foreach (var (id, participant) in day.Participants)
                if (participant is null || participant.AccountId != id || !roles.Contains(id) || participant.FrozenPlayerLevel is < 35 or > 180 ||
                    participant.Merit > long.MaxValue || participant.Damage > long.MaxValue ||
                    participant.MeritReachedSequence == 0 || participant.MeritReachedSequence >= state.NextRankSequence ||
                    participant.DamageReachedSequence == 0 || participant.DamageReachedSequence >= state.NextRankSequence)
                    throw new InvalidDataException("A beast ranking participant has invalid real-account identity, score or tie sequence.");
        }
    }

    public static void ValidateSourceState(SaveData data, BeastCatalog catalog)
    {
        if (data.Beasts is null) return;
        foreach (var invasion in data.Beasts.Invasions.Values)
        {
            if (!catalog.Invasions.TryGetValue(invasion.DefinitionId, out var definition) || invasion.MonsterLevel < definition.MinimumPlayerLevel ||
                invasion.ExpiresAtMs - invasion.CreatedAtMs != checked((long)catalog.LifetimeSeconds(definition.Quality) * 1000))
                throw new InvalidDataException("Persisted beast definition, discovery level or source lifetime is invalid.");
            var maximum = catalog.CreateEnemies(invasion.DefinitionId, invasion.MonsterLevel);
            if (invasion.CurrentHp.Where((hp, index) => hp > maximum[index].Hero.Health).Any() ||
                invasion.CurrentHp.Aggregate(0uL, (sum, hp) => checked(sum + hp)) > long.MaxValue)
                throw new InvalidDataException("Persisted beast HP exceeds its source formation at the frozen level.");
        }
        foreach (var account in data.Accounts.Where(value => value.World is not null))
        {
            var state = account.BeastDay!;
            var participant = data.Beasts.Days.GetValueOrDefault(state.BusinessDay)?.Participants.GetValueOrDefault(account.AccountId);
            foreach (var id in state.ClaimedMeritIds)
                if (participant is null || !catalog.MeritRewards.Any(rule => rule.DefinitionId == id && rule.Conditions[catalog.MeritTier(participant.FrozenPlayerLevel)] > 0 &&
                    participant.Merit >= rule.Conditions[catalog.MeritTier(participant.FrozenPlayerLevel)]))
                    throw new InvalidDataException("A committed beast merit claim lacks sufficient actual frozen-day participation.");
            foreach (var offer in catalog.PublishedShopOffers.Values.Where(offer=>state.ShopDailyPurchases.ContainsKey(offer.DefinitionId)))
                if (offer.DailyLimit != 0 && state.ShopDailyPurchases[offer.DefinitionId] > offer.DailyLimit ||
                    offer.TotalLimit != 0 && state.ShopLifetimePurchases[offer.DefinitionId] > offer.TotalLimit)
                    throw new InvalidDataException("Persisted beast-shop counters exceed a source limit.");
        }
    }

    public static void ValidateOperationSource(OperationRecord operation)
    {
        if (operation.BeastRuleVersion is null && operation.BeastSourceSha256 is null && operation.ReceiptFormat is not(BeastCatalog.Version or CoreContextReceiptFormat)) return;
        if (operation.BeastRuleVersion != BeastCatalog.Version || operation.BeastSourceSha256 != BeastCatalog.ManifestSha256 ||
            operation.ReceiptFormat is not(BeastCatalog.Version or CoreContextReceiptFormat))
            throw new InvalidDataException("Beast operation has an incomplete or unknown source pair.");
        try
        {
            var receipt = JsonSerializer.Deserialize<BeastOperationReceipt>(operation.Response)
                ?? throw new InvalidDataException("Beast operation receipt is null.");
            if (receipt.Version != BeastCatalog.Version || receipt.SourceSha256 != BeastCatalog.ManifestSha256 ||
                receipt.Request is not { Length: > 0 } || receipt.Response is not { Length: > 0 } || Hash(receipt.Request) != operation.RequestSha256)
                throw new InvalidDataException("Beast receipt lost its original request, response or source metadata.");
            ValidateCoreFormat(operation,receipt);
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
            if (request.Feature != "large-pve" || request.OperationId.Length != 16)
                throw new InvalidDataException("Beast receipt is not an original large-pve action request.");
            var payload = JsonSerializer.Deserialize<BeastActionPayload>(request.PayloadJson.Span, PayloadJson)
                ?? throw new InvalidDataException("Beast receipt action payload is null.");
            ValidatePayload(request.Action, payload);
            var response = ExecuteFeatureActionResponse.Parser.ParseFrom(receipt.Response);
            using var json = JsonDocument.Parse(response.ResultJson.Memory);
            var body = json.RootElement;
            if (response.Grant is null || body.GetProperty("action").GetString() != request.Action ||
                body.GetProperty("nonce").GetString() != Convert.ToHexString(request.OperationId.Span) ||
                body.GetProperty("attack_type").GetInt32() != payload.attack_type || body.TryGetProperty("replayed", out _) ||
                body.GetProperty("auto_used_token_items").GetInt32() != 0 || body.GetProperty("diamond_cost").GetInt32() != 0 ||
                body.GetProperty("large_pve").GetProperty("policy_id").GetString() != BeastCatalog.Version ||
                response.Grant.VipExperience != 0 || response.Grant.VipLevel != 0 || response.Grant.GrantedEquipment.Count != 0 || response.Grant.EquipmentUpserts.Count != 0)
                throw new InvalidDataException("Beast action receipt has inconsistent original identity or unsupported grants.");
            var displayed = body.GetProperty("rewards").EnumerateArray().Select(row =>
                (row.GetProperty("reward_type").GetUInt32(), row.GetProperty("definition_id").GetUInt32(), row.GetProperty("quantity").GetUInt64())).ToArray();
            if (!displayed.SequenceEqual(response.Grant.Rewards.Select(row => (row.RewardType, row.DefinitionId, row.Quantity))))
                throw new InvalidDataException("Beast displayed rewards do not match the actual committed acquisition grant.");
            if (request.Action != "beast-attack")
            {
                if (receipt.BeforeHp is not null || receipt.AfterHp is not null || receipt.Actors is not null || receipt.Draws is not null ||
                    receipt.Impacts is not null || receipt.Effects is not null || body.GetProperty("battle_result_base64").GetString() != "" ||
                    body.GetProperty("damage").GetUInt64() != 0 || body.GetProperty("merit").GetUInt64() != 0 ||
                    body.GetProperty("war_merit").GetUInt64() != 0 || body.GetProperty("attack_cost").GetUInt64() != 0)
                    throw new InvalidDataException("A nonbattle beast receipt contains invented combat evidence.");
                return;
            }
            ValidateBattleReceipt(receipt, body, operation.CommittedAtMs);
        }
        catch (Exception error) when (error is JsonException or InvalidProtocolBufferException or CommandRejectedException or KeyNotFoundException or FormatException)
        { throw new InvalidDataException("Committed beast receipt has malformed source data, payload or frozen battle protocol.", error); }
    }

    public static void ValidateCommitted(OperationRecord operation, ByteString operationId, ushort command)
    {
        ValidateOperationSource(operation);
        if (command != 259 || operation.BeastRuleVersion is null)
            throw new InvalidDataException("Beast receipt is attached to the wrong command or has no source metadata.");
        var receipt = JsonSerializer.Deserialize<BeastOperationReceipt>(operation.Response)!;
        if (ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request).OperationId != operationId)
            throw new InvalidDataException("Beast receipt operation ID differs from its ledger key.");
    }

    private static void ValidateBattleReceipt(BeastOperationReceipt receipt, JsonElement body, long committedAtMs)
    {
        if (receipt.BeforeHp is not { Length: 6 } || receipt.AfterHp is not { Length: 6 } || receipt.Actors is null ||
            receipt.Draws is null || receipt.Impacts is null || receipt.Effects is null || receipt.Actors.Count is < 7 or > 13 ||
            !receipt.Actors.Where(actor => actor.Position is >= 7 and <= 12).Select(actor => actor.Position).Order().SequenceEqual(new uint[] {7,8,9,10,11,12}) ||
            receipt.Draws.Any(value => value.UpperBound <= 0 || value.Value < 0 || value.Value >= value.UpperBound))
            throw new InvalidDataException("Beast battle lacks six HP cursors, complete real actors or valid random draws.");
        TitleEffects.ValidateActors(receipt.TitleBefore,receipt.Actors);
        var hp = receipt.BeforeHp.ToArray();
        foreach (var impact in receipt.Impacts.Where(value => value.TargetActorId is >= 7 and <= 12))
        {
            if (impact.TargetActorId > 12 || impact.HpBefore != hp[impact.TargetActorId - 7] || impact.HpLoss > impact.HpBefore ||
                impact.HpAfter != impact.HpBefore - impact.HpLoss)
                throw new InvalidDataException("Beast actual-damage audit does not follow the six persisted HP cursors.");
            hp[impact.TargetActorId - 7] = impact.HpAfter;
        }
        var damage = receipt.Impacts.Where(value => value.TargetActorId is >= 7 and <= 12).Aggregate(0uL, (sum, impact) => checked(sum + impact.HpLoss));
        if (!hp.SequenceEqual(receipt.AfterHp) || body.GetProperty("damage").GetUInt64() != damage ||
            body.GetProperty("defeated").GetBoolean() != hp.All(value => value == 0))
            throw new InvalidDataException("Beast actual damage, defeat result and saved HP cursors disagree.");
        var battle = BattleResult.Parser.ParseFrom(Convert.FromBase64String(body.GetProperty("battle_result_base64").GetString()!));
        var health = JsonSerializer.Deserialize<BeastBattleHealthCommit>(battle.StateOps.Span)
            ?? throw new InvalidDataException("Beast battle state commit is null.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(receipt.Request);
        var payload = JsonSerializer.Deserialize<BeastActionPayload>(request.PayloadJson.Span, PayloadJson)!;
        var protagonist = receipt.Actors.Single(actor => actor.Position <= 6 &&
            DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(actor.HeroSnapshot).HeroInstanceId == 1);
        var breakthrough = DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(protagonist.HeroSnapshot).BreakthroughLevel;
        foreach (var weapon in receipt.Actors.Where(actor => actor.HiddenWeapon is not null))
            HiddenWeaponBattleCatalog.ValidateFrozen(weapon, (breakthrough + 1m) * (payload.attack_type == 2 ? 2.5m : 1m));
        var invasionId = ulong.Parse(payload.invasion_id, CultureInfo.InvariantCulture);
        var invasion = body.GetProperty("large_pve").GetProperty("beast").GetProperty("invasions").EnumerateArray()
            .SingleOrDefault(value => ulong.Parse(value.GetProperty("id").GetString()!, CultureInfo.InvariantCulture) == invasionId);
        if (health.RuleVersion != BeastCatalog.Version || health.SourceSha256 != BeastCatalog.ManifestSha256 ||
            health.BeforeHp is null || !health.BeforeHp.SequenceEqual(receipt.BeforeHp) || health.AfterHp is null ||
            !health.AfterHp.SequenceEqual(receipt.AfterHp) || health.Damage != damage || invasion.ValueKind == JsonValueKind.Undefined ||
            health.DefinitionId != invasion.GetProperty("definition_id").GetUInt32() || health.MonsterLevel != invasion.GetProperty("monster_level").GetUInt32())
            throw new InvalidDataException("Beast real state commit source, definition, discovery level or HP differs from its actual battle trace.");
        foreach (var actor in receipt.Actors.Where(value => value.Position is >= 7 and <= 12))
        {
            var hero = DLHH.Protocol.Formation.V1.HeroSummary.Parser.ParseFrom(actor.HeroSnapshot);
            if (hero.Level != health.MonsterLevel || actor.InitialCurrentHp != receipt.BeforeHp[actor.Position - 7] || actor.InitialCurrentHp > hero.Health)
                throw new InvalidDataException("Beast enemy actor snapshot differs from its frozen discovery level and actual initial HP.");
        }
        var at = DateTimeOffset.FromUnixTimeMilliseconds(committedAtMs);
        var cost = payload.attack_type == 1 || HalfCost(at) ? 1uL : 2uL;
        var expectedMerit = checked(Math.Min(2000uL, damage / 1000) * (DoubleMerit(at) ? 2uL : 1uL));
        if (body.GetProperty("attack_cost").GetUInt64() != cost || body.GetProperty("war_merit").GetUInt64() != cost * 50 ||
            body.GetProperty("merit").GetUInt64() != expectedMerit)
            throw new InvalidDataException("Beast committed attempt cost, actual-damage merit or time-window multiplier differs from its approved source policy.");
        if (battle.Compression != BattleScriptCompression.Gzip || battle.Settlement is null || battle.Settlement.Damage != damage ||
            body.GetProperty("script_signature").GetString() != Convert.ToHexString(battle.FrozenScriptSha256.Span))
            throw new InvalidDataException("Beast frozen battle settlement or SHA is inconsistent.");
        using var source = new MemoryStream(battle.FrozenScript.ToByteArray());
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var bytes = new MemoryStream(); gzip.CopyTo(bytes);
        var raw = bytes.ToArray(); var script = BattleFrozenScript.Parser.ParseFrom(raw);
        if(receipt.SoulCoreBefore is not null)DungeonService.ValidateCoreActors(receipt.SoulCoreBefore,receipt.Actors!,script);
        if (raw.Length != battle.FrozenScriptUncompressedSize || !SHA256.HashData(raw).AsSpan().SequenceEqual(battle.FrozenScriptSha256.Span) ||
            script.BattleId != battle.BattleId || script.Events.Count == 0 || script.Events[0].Started is not { BattleType: 7 } ||
            script.Events[0].Started.StageId != invasion.GetProperty("formation_id").GetUInt32() ||
            script.Rounds != battle.Settlement.Rounds || script.Completion != battle.Settlement.Completion)
            throw new InvalidDataException("Beast gzip script does not match its battle identity, type, settlement or checksum.");
    }

    private static bool ValidDay(string value) => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
