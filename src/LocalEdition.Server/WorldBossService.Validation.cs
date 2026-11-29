using System.Text.Json;
using DLHH.Protocol.Battle.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.World.V1;
using Dlhh.FeatureView.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class WorldBossService
{
    private static bool Same<T>(T left, T right) => JsonSerializer.SerializeToUtf8Bytes(left).AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(right));

    public static void ValidateShape(SaveData data)
    {
        if (data.WorldBosses is not { } state)
        {
            if (data.Operations.Values.Any(x => x.ReceiptFormat == ReceiptFormat)) throw new InvalidDataException("World-Boss receipts exist without explicit activation.");
            return;
        }
        if (state.RuleVersion != WorldBossCatalog.Version || state.SourceSha256 != WorldBossCatalog.ManifestSha256 ||
            state.ActivatedAtMs < 0 || state.ObservedAtMs < state.ActivatedAtMs || state.ActivationBeforeSha256.Length != 64 || !state.ActivationBeforeSha256.All(char.IsAsciiHexDigit) ||
            state.StateVersion == 0 || state.NextSequence == 0 || state.Periods is null)
            throw new InvalidDataException("World-Boss domain has invalid source or activation cursors.");
        foreach (var (id, period) in state.Periods)
        {
            var opens = DateTimeOffset.FromUnixTimeMilliseconds(period.OpensAtMs).ToOffset(TimeSpan.FromHours(8));
            if (id != period.Id || id != opens.ToString("yyyy-MM-dd") || opens.DayOfWeek is not (DayOfWeek.Wednesday or DayOfWeek.Friday) ||
                opens.Hour != 12 || opens.Minute != 0 || opens.Second != 0 || period.ClosesAtMs - period.OpensAtMs != 8 * 3600000 ||
                period.Level != checked(period.KillCount + 1) || period.CurrentHp is not { Length: 1 } || period.CurrentHp[0] > checked(40000UL * period.Level) ||
                period.Participants is null || period.Reports is null || period.MailAwards is null || !period.Settled && (period.MailAwards.Count != 0 || period.ClosesAtMs<=state.ObservedAtMs))
                throw new InvalidDataException("World-Boss period has invalid source timing, shared HP or settlement.");
            foreach (var (accountId, p) in period.Participants)
                if (p.AccountId != accountId || p.Faction is < 1 or > 4 || !data.Accounts.Any(x => x.AccountId == accountId && x.World is not null) ||
                    p.HonorClaims is null || p.KillClaims is null || p.MaximumDamage > p.Damage || p.Honor > p.Damage / 1000 ||
                    p.Honor > long.MaxValue || p.Damage > long.MaxValue || p.HonorReachedSequence >= state.NextSequence || p.DamageReachedSequence >= state.NextSequence ||
                    p.Attacks == 0 && (p.Honor != 0 || p.Damage != 0 || p.MaximumDamage != 0 || p.HonorClaims.Count != 0 || p.KillClaims.Count != 0))
                    throw new InvalidDataException("World-Boss participant identity, score, claims or sequence is invalid.");
        }
    }

    public static void ValidateOperation(string key, OperationRecord operation)
    {
        var r = JsonSerializer.Deserialize<WorldBossOperationReceipt>(operation.Response) ?? throw new InvalidDataException("Missing world-Boss receipt.");
        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(r.Request); var payload = Parse(request);
        if (operation.ReceiptFormat != ReceiptFormat || r.Version != WorldBossCatalog.Version || r.SourceSha256 != WorldBossCatalog.ManifestSha256 ||
            operation.CommittedAtMs != r.AtMs || request.Feature != "large-pve" || !IsAction(request.Action) || request.OperationId.Length != 16 ||
            key != $"{r.AccountId}/259/{Convert.ToHexString(request.OperationId.Span)}" || operation.RequestSha256 != FormationReceiptPolicy.Hash(r.Request) ||
            r.PlayerLevel<65 || r.CurrenciesBefore is null || r.ItemsBefore is null || r.Before.Id != r.PeriodId || r.After.Id != r.PeriodId || r.After.LastOperationKey != key || r.RewardDraws is null)
            throw new InvalidDataException("World-Boss receipt lost its exact source, request or actor identity.");
        var response = ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response);
        using var json = JsonDocument.Parse(response.ResultJson.Memory); var body = json.RootElement;
        if (body.GetProperty("action").GetString() != request.Action || body.GetProperty("nonce").GetString() != Convert.ToHexString(request.OperationId.Span) ||
            body.TryGetProperty("replayed", out _) || response.Grant is null ||
            !body.GetProperty("rewards").EnumerateArray().Select(x => (x.GetProperty("reward_type").GetUInt32(), x.GetProperty("definition_id").GetUInt32(), x.GetProperty("quantity").GetUInt64()))
                .SequenceEqual(response.Grant.Rewards.Select(x => (x.RewardType,x.DefinitionId,x.Quantity))))
            throw new InvalidDataException("World-Boss receipt display differs from its actual grant or nonce.");
        if (request.Action == "world-attack")
        {
            if (r.Actors is null || r.BattleDraws is null || r.RewardDraws.Count is < 2 or > 3 ||
                body.GetProperty("battle_result_base64").GetString() is not { Length: > 0 })
                throw new InvalidDataException("World-Boss attack lacks actual frozen battle inputs.");
            var battle = BattleResult.Parser.ParseFrom(Convert.FromBase64String(body.GetProperty("battle_result_base64").GetString()!));
            var health = JsonSerializer.Deserialize<WorldBossBattleHealthCommit>(battle.StateOps.Span) ?? throw new InvalidDataException("Missing world-Boss HP commit.");
            if (health.RuleVersion != WorldBossCatalog.Version || health.SourceSha256 != WorldBossCatalog.ManifestSha256 ||
                health.MonsterLevel != r.Before.Level || health.Faction != r.Before.Participants[r.AccountId].Faction ||
                !health.BeforeHp.SequenceEqual(r.Before.CurrentHp) || !health.AfterHp.SequenceEqual(r.After.CurrentHp) ||
                health.Damage != health.BeforeHp[0] - health.AfterHp[0] || battle.Settlement.Damage != health.Damage ||
                body.GetProperty("damage").GetUInt64() != health.Damage || body.GetProperty("honor").GetUInt64() != health.Damage / 1000 ||
                body.GetProperty("attack_cost").GetInt32() != 1 || body.GetProperty("defeated").GetBoolean() != (health.AfterHp[0] == 0) ||
                body.GetProperty("script_signature").GetString() != Convert.ToHexString(battle.FrozenScriptSha256.Span))
                throw new InvalidDataException("World-Boss HP, faction, real damage or settlement differs from its frozen request.");
            if(r.TitleBefore is not null)TitleEffects.ValidateActors(r.TitleBefore, r.Actors);
            if (r.SoulCoreBefore is not null) DungeonService.ValidateCoreActors(r.SoulCoreBefore,r.Actors);
            else if(r.Actors.Any(x=>x.SoulCoreBase is not null))throw new InvalidDataException("World-Boss Core actor lacks its protected input context.");
            if(r.TitleBefore is null&&r.Actors.Any(x=>x.Title is not null))throw new InvalidDataException("World-Boss title actor lacks its protected input context.");
            foreach (var actor in r.Actors) { HiddenWeaponBattleCatalog.ValidateFrozen(actor); DivineWingBattleProfile.ValidateFrozen(actor); SoulWeaponBattleProfile.ValidateFrozen(actor); DressBattleProfile.ValidateFrozen(actor); }
        }
        else if (r.Actors is not null || r.BattleDraws is not null || r.SoulCoreBefore is not null || r.TitleBefore is not null || r.RewardDraws.Count != 0 ||
            body.GetProperty("battle_result_base64").GetString() != "" || body.GetProperty("damage").GetUInt64() != 0 || body.GetProperty("honor").GetUInt64() != 0)
            throw new InvalidDataException("Nonbattle world-Boss receipt contains invented battle evidence.");
    }

    public static void ValidateHistory(SaveData data)
    {
        ValidateShape(data);
        if (data.WorldBosses is not { } state) return;
        var records = data.Operations.Where(x => x.Value.ReceiptFormat == ReceiptFormat).ToArray();
        foreach (var (_, operation) in records)
        {
            var receipt = JsonSerializer.Deserialize<WorldBossOperationReceipt>(operation.Response)
                ?? throw new InvalidDataException("Missing world-Boss receipt.");
            if (!state.Periods.ContainsKey(receipt.PeriodId))
                throw new InvalidDataException("World-Boss receipt references a missing period; restore the complete saved state without rebuilding progress.");
        }
        foreach (var period in state.Periods.Values)
        {
            var history = records.Select(x => (x.Key, Receipt: JsonSerializer.Deserialize<WorldBossOperationReceipt>(x.Value.Response)!))
                .Where(x => x.Receipt.PeriodId == period.Id).ToArray();
            WorldBossPeriod? previous = null;
            foreach (var (key, receipt) in history)
            {
                ValidateOperation(key,data.Operations[key]);
                if (previous is not null && !SameActionState(previous,receipt.Before)) throw new InvalidDataException("World-Boss frozen action history is discontinuous.");
                if (previous is null && (receipt.Before.LastOperationKey is not null || receipt.Before.Participants.Count != 0 || receipt.Before.KillCount != 0))
                    throw new InvalidDataException("First world-Boss action has fabricated prior participation.");
                previous = receipt.After;
            }
            if (previous is null)
            {
                if (period.LastOperationKey is not null || period.Participants.Count != 0 || period.KillCount != 0 || period.Reports.Count != 0 || period.CurrentHp[0]!=40000 || period.RespawnsAtMs!=0)
                    throw new InvalidDataException("World-Boss progress has no protected real action receipts.");
            }
            else if (!SameActionState(previous,period)) throw new InvalidDataException("World-Boss saved state differs from its last protected operation.");
            foreach (var award in period.MailAwards)
            {
                var world = WorldService.ReadSavedWorld(WorldService.RequireAccount(data,award.AccountId));
                var mail = world.Mailbox.Baseline.Mails.SingleOrDefault(x => x.MailId == award.MailId);
                if (mail is null || mail.CreatedAtMs != (ulong)period.ClosesAtMs || mail.ExpiresAtMs != BeastService.PermanentRankMailExpiryMs ||
                    !mail.Attachments.Select(x => (x.RewardType,x.DefinitionId,x.Quantity)).SequenceEqual(award.Rewards.Select(x => (x.RewardType,MailDefinitionId(x),x.Quantity))))
                    throw new InvalidDataException("World-Boss settlement mailbox differs from its exact award anchor.");
            }
            if (period.MailAwards.Select(x => (x.AccountId,x.Kind)).Distinct().Count() != period.MailAwards.Count)
                throw new InvalidDataException("Duplicate world-Boss settlement mail anchors.");
        }
    }

    private static bool SameActionState(WorldBossPeriod left, WorldBossPeriod right)
    {
        var a = Copy(left); var b = Copy(right);
        a.Settled = b.Settled = false; a.MailAwards = []; b.MailAwards = [];
        if (a.CurrentHp[0] == 0 && b.CurrentHp[0] == checked(40000UL*b.Level) && a.RespawnsAtMs == b.RespawnsAtMs && a.Level == b.Level)
            a.CurrentHp = b.CurrentHp.ToArray();
        return Same(a,b);
    }

    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateHistory(data);
        foreach (var (key, record) in data.Operations.Where(x => x.Value.ReceiptFormat == ReceiptFormat))
        {
            var r = JsonSerializer.Deserialize<WorldBossOperationReceipt>(record.Response)!;
            var request = ExecuteFeatureActionRequest.Parser.ParseFrom(r.Request);
            ValidateTransition(key,r);
            if (request.Action != "world-attack") continue;
            var response = ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response);
            using var json = JsonDocument.Parse(response.ResultJson.Memory);
            var frozen = BattleResult.Parser.ParseFrom(Convert.FromBase64String(json.RootElement.GetProperty("battle_result_base64").GetString()!));
            var index = 0;
            int Sample(int upper)
            {
                if (index >= r.BattleDraws!.Count || r.BattleDraws[index].UpperBound != upper) throw new InvalidDataException("World-Boss RNG replay tape diverged.");
                return r.BattleDraws[index++].Value;
            }
            var replay = WorldBossBattleSimulation.Run(frozen.BattleId,Catalog,r.Before.Level,r.Before.CurrentHp,
                r.Actors!.Where(x => x.Position <= 6 || x.Position == 13).Select(RestoreActor).ToArray(),r.Before.Participants[r.AccountId].Faction,Sample);
            if (index != r.BattleDraws!.Count || !replay.Result.Equals(frozen) || !Same(replay.Run.Actors,r.Actors))
                throw new InvalidDataException("World-Boss frozen actual script or actor inputs fail deterministic replay: " + key);
        }
        foreach (var period in data.WorldBosses?.Periods.Values.AsEnumerable() ?? Enumerable.Empty<WorldBossPeriod>())
        {
            var expected = Copy(period); expected.Settled = false; expected.MailAwards = [];
            if (!period.Settled) continue;
            var scratch = new SaveData { SchemaVersion = data.SchemaVersion, NextAccountId = data.NextAccountId, TicketSigningKey = data.TicketSigningKey,
                Accounts = Copy(data.Accounts), Operations = [] , WorldBosses = NewWorld(0,new string('0',64)) };
            foreach (var account in scratch.Accounts.Where(x => x.World is not null))
            { var world = WorldService.ReadSavedWorld(account); foreach (var award in period.MailAwards.Where(x => x.AccountId == account.AccountId))
                    world.Mailbox.Baseline.Mails.Remove(world.Mailbox.Baseline.Mails.Single(x => x.MailId == award.MailId)); account.World = world.ToByteArray(); }
            scratch.WorldBosses.Periods.Add(expected.Id,expected);
            SettleDue(scratch, DateTimeOffset.FromUnixTimeMilliseconds(period.ClosesAtMs), Catalog, currentClock: false);
            if (!expected.MailAwards.Select(x => (x.AccountId,x.Kind,x.Rank,Rewards:JsonSerializer.Serialize(x.Rewards)))
                .SequenceEqual(period.MailAwards.Select(x => (x.AccountId,x.Kind,x.Rank,Rewards:JsonSerializer.Serialize(x.Rewards)))))
                throw new InvalidDataException("World-Boss exact rank/progress source rewards differ from its settlement anchors.");
        }
    }

    private void ValidateTransition(string key,WorldBossOperationReceipt r)
    {
        var request=ExecuteFeatureActionRequest.Parser.ParseFrom(r.Request);var payload=Parse(request);
        var expected=Copy(r.Before);var grants=new List<DLHH.Protocol.Resource.V1.ResourceRewardSummary>();
        var response=ExecuteFeatureActionResponse.Parser.ParseFrom(r.Response);
        using var json=JsonDocument.Parse(response.ResultJson.Memory);var body=json.RootElement;
        var at=DateTimeOffset.FromUnixTimeMilliseconds(r.AtMs);
        if(request.Action!="settle-world-rank"&&(r.AtMs<expected.OpensAtMs||r.AtMs>=expected.ClosesAtMs||expected.Settled))throw new InvalidDataException("World-Boss receipt occurred outside its active period.");
        ulong cost=0;
        if(request.Action=="select-faction")expected.Participants.Add(r.AccountId,new(){AccountId=r.AccountId,Faction=(uint)payload.faction});
        else if(request.Action=="settle-world-rank")
        {if(!expected.Settled)throw new InvalidDataException("World-Boss settlement claim precedes actual period end.");}
        else
        {
            var p=expected.Participants[r.AccountId];
            if(request.Action=="buy-world-times")
            {for(uint i=0;i<payload.count;i++)cost=checked(cost+Catalog.PurchasePrice(p.BoughtTimes+i));p.BoughtTimes=checked(p.BoughtTimes+(uint)payload.count);if(p.BoughtTimes>Catalog.MaximumBuyTimes(r.VipLevel))throw new InvalidDataException("World-Boss purchase exceeded its frozen source VIP allowance.");}
            else if(request.Action is "claim-world-kill" or "claim-world-honor")
            {
                var kill=request.Action=="claim-world-kill";var rules=kill?Catalog.KillRewards:Catalog.HonorRewards;var claims=kill?p.KillClaims:p.HonorClaims;
                foreach(var id in payload.definition_ids)
                {var rule=rules.Single(x=>x.DefinitionId==id);if(p.Attacks==0||(kill?expected.KillCount:p.Honor)<rule.Condition||!claims.Add(id))throw new InvalidDataException("World-Boss claim lacks actual unclaimed participation.");grants.AddRange(rule.Rewards.Select(x=>x.Clone()));}
            }
            else
            {
                var damage=body.GetProperty("damage").GetUInt64();var beforeHp=expected.CurrentHp[0];
                if(beforeHp==0||r.AtMs<expected.RespawnsAtMs||damage>beforeHp||p.Attacks>=MaximumAttempts(expected,p,at))throw new InvalidDataException("World-Boss attack exceeded live HP or source attempts.");
                expected.CurrentHp=[beforeHp-damage];p.Attacks=checked(p.Attacks+1);var honor=damage/1000;
                p.Honor=checked(p.Honor+honor);p.Damage=checked(p.Damage+damage);
                var after=r.After.Participants[r.AccountId];
                var priorMax=r.Before.Participants.Values.SelectMany(x=>new[]{x.HonorReachedSequence,x.DamageReachedSequence}).DefaultIfEmpty().Max();
                if(honor>0){if(after.HonorReachedSequence<=priorMax)throw new InvalidDataException("World-Boss honor tie sequence did not advance.");p.HonorReachedSequence=after.HonorReachedSequence;}
                if(damage>p.MaximumDamage){if(after.DamageReachedSequence<=priorMax||honor>0&&after.DamageReachedSequence<=p.HonorReachedSequence)throw new InvalidDataException("World-Boss damage tie sequence did not advance.");p.MaximumDamage=damage;p.DamageReachedSequence=after.DamageReachedSequence;}
                var drawIndex=0;
                int Sample(string kind,int upper)
                {if(drawIndex>=r.RewardDraws.Count)throw new InvalidDataException("World-Boss reward RNG tape missing.");var sample=r.RewardDraws[drawIndex++];if(sample.Kind!=kind||sample.Upper!=upper||sample.Value<0||sample.Value>=upper)throw new InvalidDataException("World-Boss reward RNG tape has wrong range/order.");return sample.Value;}
                var merit=Sample("war-merit",10000);var warMerit=merit<8000?50UL:merit<9500?100UL:200UL;
                grants.Add(Reward(60,0,warMerit));if(body.GetProperty("war_merit").GetUInt64()!=warMerit)throw new InvalidDataException("World-Boss random war-merit differs from its actual draw.");
                if(Sample("lucky-diamonds",10000)<1000)grants.Add(Reward(95,0,5UL*expected.Level));
                if(expected.Reports.Count==0)expected.Reports.Add(new(expected.Level,r.AccountId,"first-attack",r.AtMs,[],damage,honor,warMerit));
                if(expected.CurrentHp[0]==0)
                {
                    var material=Catalog.LastHitMaterials[Sample("last-hit-material",Catalog.LastHitMaterials.Count)].Clone();material.Quantity=checked(material.Quantity*expected.Level);grants.Add(material);
                    expected.Reports.Add(new(expected.Level,r.AccountId,"last-hit",r.AtMs,[material.Clone()],damage,honor,warMerit));expected.KillCount=checked(expected.KillCount+1);expected.Level=checked(expected.Level+1);expected.RespawnsAtMs=checked(r.AtMs+10000);
                }
                if(drawIndex!=r.RewardDraws.Count)throw new InvalidDataException("World-Boss reward RNG has unused samples.");
            }
        }
        var currencies=new Dictionary<uint,ulong>(r.CurrenciesBefore);var items=new Dictionary<uint,ulong>(r.ItemsBefore);
        if(cost>0)currencies[3]=checked(currencies[3]-cost);
        foreach(var item in grants)
        {if(item.RewardType==4)items[item.DefinitionId]=checked(items.GetValueOrDefault(item.DefinitionId)+item.Quantity);
         else{var currency=item.RewardType switch{52=>2u,95=>3u,60=>60u,_=>throw new InvalidDataException("World-Boss source reward has unsupported financial identity.")};currencies[currency]=checked(currencies.GetValueOrDefault(currency)+item.Quantity);}}
        if(!currencies.OrderBy(x=>x.Key).Select(x=>(x.Key,x.Value)).SequenceEqual(response.CurrencyBalances.OrderBy(x=>x.CurrencyId).Select(x=>(x.CurrencyId,x.Balance)))||!items.OrderBy(x=>x.Key).Select(x=>(x.Key,x.Value)).SequenceEqual(response.ItemStacks.OrderBy(x=>x.ItemId).Select(x=>(x.ItemId,x.Quantity))))throw new InvalidDataException("World-Boss exact source debits/grants differ from the actual committed absolute wallet/inventory.");
        expected.LastOperationKey=key;
        if(!Same(expected,r.After)||cost!=body.GetProperty("diamond_cost").GetUInt64()||!grants.SequenceEqual(response.Grant.Rewards))
            throw new InvalidDataException("World-Boss source cost, exact grants or complete state transition differs from its actual request.");
    }

    internal static BattleCombatant RestoreActor(DungeonBattleActorSnapshot a)
    {
        if (a.RageProfile is null || a.HitBonusPartsPerMillion is null || a.FusionIdentityId is null || a.SuperCombinedActivation is null ||
            a.EquipmentPassiveSkillIds is null || a.SoulBonePassives is null || a.EffectImmunities is null)
            throw new InvalidDataException("World-Boss frozen actor lacks exact battle inputs.");
        DungeonBattleSimulation.ValidateLateSnapshot(a);
        return new(HeroSummary.Parser.ParseFrom(a.HeroSnapshot),a.Position,a.Faction,a.ModelId,a.DisplayQuality,a.PhysicalDamage,a.Skills,
            a.InitialRage,a.RoundRage,a.RageProfile,a.HitBonusPartsPerMillion.Value,a.FusionIdentityId.Value,a.Boss)
        { SuperCombinedActivation=a.SuperCombinedActivation.Value,EquipmentPassiveSkillIds=a.EquipmentPassiveSkillIds,EquipmentResonance=a.EquipmentResonance,
            SoulBonePassives=a.SoulBonePassives,InitialCurrentHp=a.InitialCurrentHp,EffectImmunities=a.EffectImmunities,NormalActionCycle=a.NormalActionCycle??[],
            HiddenWeapon=a.HiddenWeapon,SoulCoreBase=a.SoulCoreBase,Title=a.Title,NightMarketBuffs=a.NightMarketBuffs,DivineWing=a.DivineWing,SoulWeapon=a.SoulWeapon,Dress=a.Dress };
    }
}
