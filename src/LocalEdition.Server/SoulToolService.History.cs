using System.Security.Cryptography;
using System.Text.Json;
using System.Globalization;
using DLHH.Protocol.SoulTool.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulToolService
{
    private sealed class PaidState(ulong instanceId,bool pristine)
    {
        public ulong InstanceId { get; }=instanceId;
        public bool Pristine { get; }=pristine;
        public int Produced { get; set; }
        public int Consumed { get; set; }
        public int Current { get; set; }
        public string[] Inputs { get; set; }=[];
    }
    public static void ValidateHistory(SaveData data) => ValidateHistory(data, null);

    internal static void ValidateHistory(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        foreach(var account in data.Accounts)
        {
            if(account.World is not null)ValidateHistory(data, account, EnterWorldResponse.Parser.ParseFrom(account.World), null, startupAudit);
            else if(account.SoulToolInvestments is not null || account.NextSoulToolInstanceId is not null)
                throw new InvalidDataException("Soul tool allocation or investment exists without an owned role.");
        }
    }
    public static void ValidateHistory(SaveData data,AccountRecord account,EnterWorldResponse world)=>ValidateHistory(data,account,world,null);
    internal static void ValidateHistory(SaveData data,AccountRecord account,EnterWorldResponse world,SoulCoreBattleRoleInputs.HistorySelection? historyKeys,
        FormationReceiptPolicy.StartupAudit? startupAudit = null)
    {
        var keys = HistoryKeys(data, account.AccountId).Where(key => historyKeys is null || historyKeys.Contains(key)).ToArray();
        // Empty legacy histories never required an activated receipt domain.
        if(keys.Length!=0)FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        ValidateHistoryBody(data, account, world, HistoryReceipts(data, account.AccountId, keys));
    }

    // Only store transactions use this; their final full ledger validation remains mandatory.
    internal static void ValidateHistoryInTransaction(SaveData data, AccountRecord account, EnterWorldResponse world,
        IEnumerable<string>? exactKeys = null)
        => ValidateHistoryBody(data, account, world, HistoryReceipts(data, account.AccountId, exactKeys));
    private static void ValidateHistoryBody(SaveData data, AccountRecord account, EnterWorldResponse world,
        IEnumerable<HistoryReceipt> receipts, Action<SoulToolFrozenReceipt>? validateSource = null)
    {
        ValidateInvestments(account,world);
        ValidateCurrentHistory(account, world, ReadPaidPrefix(data, account.AccountId, receipts, validateSource));
    }

    private static Dictionary<string,PaidState> ReadPaidPrefix(SaveData data, ulong owner, IEnumerable<HistoryReceipt> receipts,
        Action<SoulToolFrozenReceipt>? validateSource = null)
    {
        var states = new Dictionary<string,PaidState>(StringComparer.Ordinal);
        foreach(var (operation,id,command,receipt) in receipts)
        {
            var (before,after,preview)=ValidateCommittedBody(data,operation,id,owner,command,receipt);
            validateSource?.Invoke(receipt);
            if(command==82)continue;
            if(command==83)
            {
                var request=StrengthenSoulToolRequest.Parser.ParseFrom(receipt.Request);
                var inputs=request.MaterialSoulToolInstanceIds.Prepend(request.SoulToolInstanceId)
                    .Select(tool=>State(states,before.Items[tool],before.Investments[tool])).ToArray();
                foreach(var input in inputs)states[input].Consumed++;
                var output=State(states,after.Items[request.SoulToolInstanceId],after.Investments[request.SoulToolInstanceId]);
                states[output].Produced++;states[output].Inputs=inputs;
            }
            else
            {
                var request=ConfirmSoulToolDecomposeRequest.Parser.ParseFrom(receipt.Request);
                var payload=request.PreviewToken.Span[..^32];
                if(!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey,payload),request.PreviewToken.Span[^32..]))
                    throw new InvalidDataException("Committed soul tool decomposition preview signature differs.");
                RequireIds(preview!.Ids);
                if(preview.Ids.Length>5 || preview.AccountId!=owner || preview.Version!=Version ||
                    preview.SourceSha256!=SoulToolSourceCatalog.SourceSha256 || preview.PolicySha256!=SoulToolSourceCatalog.PolicySha256 ||
                    operation.CommittedAtMs<0 || (ulong)operation.CommittedAtMs>=preview.ExpiresAtMs ||
                    !preview.Ids.Select(tool=>Hash(before.Items[tool].ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(before.Investments[tool])).ToArray())).SequenceEqual(preview.Fingerprints))
                    throw new InvalidDataException("Committed soul tool preview identity, expiry or actual paid state differs.");
                foreach(var tool in preview.Ids)states[State(states,before.Items[tool],before.Investments[tool])].Consumed++;
            }
        }
        return states;
    }

    private readonly record struct FrozenToolState(Dictionary<ulong,SoulToolInstance> Items, Dictionary<ulong,SoulToolInvestment> Investments);

    private static FrozenToolState ReadFrozenTools(IEnumerable<SoulToolInstance> items, byte[] investmentBytes, string side, string key)
    {
        var byId=new Dictionary<ulong,SoulToolInstance>();
        foreach(var item in items)
            if(item.SoulToolInstanceId==0 || !byId.TryAdd(item.SoulToolInstanceId,item))
                throw new InvalidDataException($"Frozen soul tool receipt {key} has zero or duplicate {side} instance {item.SoulToolInstanceId}.");

        // JSON dictionary deserialization would collapse duplicate properties before the audit could reject them.
        using var document=JsonDocument.Parse(investmentBytes);
        if(document.RootElement.ValueKind!=JsonValueKind.Object)
            throw new InvalidDataException($"Frozen soul tool receipt {key} lacks its {side} investment index.");
        var investments=new Dictionary<ulong,SoulToolInvestment>();
        foreach(var entry in document.RootElement.EnumerateObject())
        {
            if(!ulong.TryParse(entry.Name,NumberStyles.None,CultureInfo.InvariantCulture,out var id) || id==0)
                throw new InvalidDataException($"Frozen soul tool receipt {key} has invalid {side} investment index '{entry.Name}'.");
            if(!byId.ContainsKey(id))
                throw new InvalidDataException($"Frozen soul tool receipt {key} is missing {side} instance {id} for its investment index.");
            var investment=entry.Value.Deserialize<SoulToolInvestment>();
            if(investment?.Materials is null || investment.ExtraDraws is null)
                throw new InvalidDataException($"Frozen soul tool receipt {key} lacks a complete {side} investment for instance {id}.");
            if(!investments.TryAdd(id,investment))
                throw new InvalidDataException($"Frozen soul tool receipt {key} has duplicate {side} investment index for instance {id}.");
        }
        foreach(var id in byId.Keys)
            if(!investments.ContainsKey(id))
                throw new InvalidDataException($"Frozen soul tool receipt {key} is missing {side} investment index for instance {id}.");
        return new(byId,investments);
    }

    private static SoulToolInstance RequireFrozenTool(FrozenToolState state, ulong id, string side, string key) =>
        state.Items.TryGetValue(id,out var item) ? item : throw new InvalidDataException($"Frozen soul tool receipt {key} is missing {side} instance {id}.");

    private static T RequireFrozenRow<T>(IEnumerable<T> rows,Func<T,bool> matches,string description,string key) where T:class
    {
        T? found=null;
        foreach(var row in rows)
        {
            if(!matches(row))continue;
            if(found is not null)throw new InvalidDataException($"Frozen soul tool receipt {key} has duplicate {description}.");
            found=row;
        }
        return found??throw new InvalidDataException($"Frozen soul tool receipt {key} is missing {description}.");
    }

    private static void RequireFrozenSurvivors(FrozenToolState before,FrozenToolState after,IEnumerable<ulong> removed,string key)
    {
        var expected=before.Items.Keys.Except(removed).ToHashSet();
        foreach(var id in expected) _=RequireFrozenTool(after,id,"response upsert",key);
        foreach(var id in after.Items.Keys)
            if(!expected.Contains(id))
                throw new InvalidDataException($"Frozen soul tool receipt {key} has unexpected response upsert instance {id}.");
    }

    private static string State(Dictionary<string,PaidState> states,SoulToolInstance item,SoulToolInvestment investment)
    {
        var quality=Catalog.Definition(item.SoulToolDefinitionId).Quality;
        var experience=investment.Materials.Aggregate(0uL,(sum,m)=>checked(sum+MaterialExperience(m)));
        if(investment.DefinitionId!=item.SoulToolDefinitionId || experience!=checked(Catalog.CumulativeExperience(quality,item.StrengthenLevel)+item.StrengthenExperience) ||
            !investment.ExtraDraws.Select(d=>d.Milestone).SequenceEqual(Enumerable.Range(1,(int)item.StrengthenLevel/5).Select(n=>(uint)n*5)) ||
            investment.ExtraDraws.Any(d=>d.GroupIndex<0 || d.GroupIndex>=Catalog.ExtraPool(quality).Count) ||
            !BuildExtra(quality,investment.ExtraDraws).Equals(item.ExtraAttributes??new SoulToolAttributes()))
            throw new InvalidDataException("Soul tool paid-history state differs from its full source experience and draws.");
        var key=Hash(item.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(investment)).ToArray());
        states.TryAdd(key,new PaidState(item.SoulToolInstanceId,investment.Materials.Count==0));
        return key;
    }

    private static void ValidateCurrentHistory(AccountRecord account, EnterWorldResponse world, Dictionary<string,PaidState> states)
    {
        foreach(var item in world.SoulTools.SelectMany(block=>block.BaselineChunk.SoulTools))
            states[State(states,item,account.SoulToolInvestments![item.SoulToolInstanceId])].Current++;
        if(states.Values.Any(s=>s.Produced>1 || s.Consumed+s.Current!=1 || s.Produced==0 && !s.Pristine) ||
            states.Values.Where(s=>s.Pristine).GroupBy(s=>s.InstanceId).Any(group=>group.Count()!=1))
            throw new InvalidDataException("Soul tool actual cultivation receipts and current investments contain a missing, duplicated or spent state.");
        var visited=new HashSet<string>();var pending=new HashSet<string>();
        void Visit(string key)
        {
            if(visited.Contains(key))return;
            if(!pending.Add(key))throw new InvalidDataException("Soul tool cultivation receipts contain a material ancestry cycle.");
            foreach(var input in states[key].Inputs)Visit(input);
            pending.Remove(key);visited.Add(key);
        }
        foreach(var key in states.Keys)Visit(key);
    }
    private readonly record struct HistoryReceipt(OperationRecord Operation,ByteString Id,ushort Command,SoulToolFrozenReceipt Receipt);
    private static IEnumerable<string> HistoryKeys(SaveData data, ulong accountId)
    {
        var index = ActivityReceiptReadIndex.SoulToolKeys(data);
        if (index is not null) return index.GetValueOrDefault(accountId) ?? [];
        var prefix = FormattableString.Invariant($"{accountId}/");
        return data.Operations.Where(pair => IsReceiptFormat(pair.Value.ReceiptFormat) && pair.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(pair => pair.Key);
    }
    private static IEnumerable<HistoryReceipt> HistoryReceipts(SaveData data, ulong accountId, IEnumerable<string>? exactKeys = null)
    {
        foreach (var key in exactKeys ?? HistoryKeys(data, accountId))
        {
            var operation = data.Operations[key];
            var parts = key.Split('/');
            var command = ushort.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
            var id = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
            // Stream one verified receipt at a time; the thawed world and material ancestry can be large.
            var receipt = JsonSerializer.Deserialize<SoulToolFrozenReceipt>(operation.Response)
                ?? throw new InvalidDataException("Soul tool paid-history receipt is malformed.");
            yield return new(operation, id, command, receipt);
        }
    }
    // Each current world must close against its own graph, without changing historical counts.
    private static Dictionary<string,PaidState> CopyPaidGraph(Dictionary<string,PaidState> prefix) =>
        prefix.ToDictionary(row => row.Key, row => new PaidState(row.Value.InstanceId, row.Value.Pristine)
        {
            Produced = row.Value.Produced, Consumed = row.Value.Consumed, Inputs = row.Value.Inputs
        }, StringComparer.Ordinal);

    // Only one live arena action owns this scope. Cold/frozen callers and authorized v1 receipts use the full source path.
    internal sealed class BattlePaidHistory
    {
        private sealed record Input(string Key, string Format, string RequestHash, long CommittedAtMs, byte[] Response);
        private sealed record Proof(SaveData Source, byte[] SigningKey, Input[] Receipts, Dictionary<string,PaidState> States);
        private readonly Dictionary<ulong,Proof> _owners = [];

        internal static void Validate(SaveData data, AccountRecord account, EnterWorldResponse world, BattlePaidHistory? scope)
        {
            var keys = HistoryKeys(data, account.AccountId).ToArray();
            var prefix = scope?.Match(data, account.AccountId, keys);
            if (keys.Length != 0) FormationReceiptPolicy.RequireCurrent(data);
            ValidateInvestments(account, world);
            var states = prefix is null ? ReadPaidPrefix(data, account.AccountId, HistoryReceipts(data, account.AccountId, keys)) : CopyPaidGraph(prefix);
            if (prefix is null) scope?.Remember(data, account.AccountId, keys, states);
            ValidateCurrentHistory(account, world, states);
            BattleInputAudit.Log.SoulToolHistory(keys.Length, prefix is not null);
        }

        private Dictionary<string,PaidState>? Match(SaveData data, ulong owner, string[] keys)
        {
            if (!_owners.TryGetValue(owner, out var proof) || !ReferenceEquals(proof.Source, data) ||
                !proof.SigningKey.AsSpan().SequenceEqual(data.TicketSigningKey) || proof.Receipts.Length != keys.Length)
                return null;
            for (var i = 0; i < keys.Length; i++)
            {
                var old = proof.Receipts[i];
                var actual = data.Operations[keys[i]];
                if (old.Key != keys[i] || old.Format != actual.ReceiptFormat || old.RequestHash != actual.RequestSha256 ||
                    old.CommittedAtMs != actual.CommittedAtMs || !old.Response.AsSpan().SequenceEqual(actual.Response))
                    return null;
            }
            return proof.States;
        }

        private void Remember(SaveData data, ulong owner, string[] keys, Dictionary<string,PaidState> states)
        {
            if (keys.Length == 0 || keys.Any(key => data.Operations[key].ReceiptFormat == Version)) return;
            if (_owners.Count == 2 && !_owners.ContainsKey(owner)) return;
            _owners[owner] = new(data, data.TicketSigningKey.ToArray(), keys.Select(key =>
            {
                var row = data.Operations[key];
                return new Input(key, row.ReceiptFormat!, row.RequestSha256, row.CommittedAtMs, row.Response.ToArray());
            }).ToArray(), CopyPaidGraph(states));
        }
    }

    private static void ReconcileReplay(SaveData data,ulong accountId,SoulToolMutation mutation,EnterWorldResponse world)
    {
        Reconcile(mutation,world,true);
        var removed=new HashSet<ulong>();
        foreach(var (_,_,command,receipt) in HistoryReceipts(data,accountId))
        {
            if(command==83)removed.UnionWith(StrengthenSoulToolResponse.Parser.ParseFrom(receipt.Response).Mutation.RemovedSoulToolInstanceIds);
            if(command==85)removed.UnionWith(ConfirmSoulToolDecomposeResponse.Parser.ParseFrom(receipt.Response).Mutation.RemovedSoulToolInstanceIds);
        }
        if(removed.Overlaps(mutation.SoulToolUpserts.Select(item=>item.SoulToolInstanceId)))
            throw new InvalidDataException("A currently owned soul tool has a committed consumption or decomposition receipt.");
        mutation.RemovedSoulToolInstanceIds.Clear();mutation.RemovedSoulToolInstanceIds.Add(removed.Order());
    }
    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        foreach(var account in data.Accounts)
        {
            var receipts = HistoryReceipts(data, account.AccountId);
            if (account.World is not null)
            {
                var world = EnterWorldResponse.Parser.ParseFrom(account.World);
                if (startupAudit is null) ValidateHistoryBody(data, account, world, receipts, ValidateSourceReceipt);
                else store.SeedPaidSoulToolHistory(data, account, world, ValidateSourceReceipt);
                continue;
            }
            if (account.SoulToolInvestments is not null || account.NextSoulToolInstanceId is not null)
                throw new InvalidDataException("Soul tool allocation or investment exists without an owned role.");
            foreach (var (operation, id, command, receipt) in receipts)
            {
                ValidateCommittedBody(data, operation, id, account.AccountId, command, receipt);
                ValidateSourceReceipt(receipt);
            }
        }
    }
    private void ValidateSourceReceipt(SoulToolFrozenReceipt receipt)
    {
        // Legacy v1 has no frozen partner context; retain its existing verified investment contract without inventing historical attributes.
        if(receipt.FormationContextVersion is null)return;
        var world=EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var partners=GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnersBefore!);
        var context=HeartMethodService.Context(receipt.HeartMethodBefore,DateTimeOffset.FromUnixTimeSeconds(receipt.HeartMethodAtSeconds!.Value),receipt.SoulCoreBefore,receipt.TitleBefore);
        growth.ApplyFormation(world,partners,context);
        if(!world.ToByteArray().SequenceEqual(receipt.WorldBefore))
            throw new InvalidDataException("Soul tool frozen predecessor lacks its exact source-derived complete formation attributes.");
        var mutation=receipt.Command switch
        {
            82=>ChangeSoulToolPlacementResponse.Parser.ParseFrom(receipt.Response).Mutation,
            83=>StrengthenSoulToolResponse.Parser.ParseFrom(receipt.Response).Mutation,
            85=>ConfirmSoulToolDecomposeResponse.Parser.ParseFrom(receipt.Response).Mutation,
            _=>throw new InvalidDataException("Unsupported soul tool source replay command.")
        };
        var currencies=world.Wallet.Baseline.Currencies.Select(row=>row.Clone()).ToArray();
        var coins=currencies.Single(row=>row.CurrencyId==2);
        coins.Balance=receipt.Command switch
        {
            82=>coins.Balance,
            83=>checked(coins.Balance-StrengthenSoulToolResponse.Parser.ParseFrom(receipt.Response).SoulCoinCost),
            85=>checked(coins.Balance+ConfirmSoulToolDecomposeResponse.Parser.ParseFrom(receipt.Response).Rewards.Single().Quantity),
            _=>throw new InvalidDataException("Unsupported soul tool frozen wallet command.")
        };
        if(!currencies.SequenceEqual(mutation.CurrencyBalances))
            throw new InvalidDataException("Soul tool frozen response differs from its exact source wallet transition.");
        world.Wallet.Baseline.Currencies.Clear();world.Wallet.Baseline.Currencies.Add(currencies);
        var block=world.SoulTools[0];var placements=block.Placements.Select(row=>row.Clone()).ToList();
        if(receipt.Command==82)
        {
            var request=ChangeSoulToolPlacementRequest.Parser.ParseFrom(receipt.Request);
            var owner=world.Heroes.SelectMany(row=>row.BaselineChunk.Heroes).SingleOrDefault(row=>row.HeroInstanceId==request.HeroInstanceId);
            if(owner is null || PartnerCatalog.IsWhiteMaterialDefinition(owner.HeroDefinitionId) || request.Position is <1 or >9 ||
                request.Operation is not (SoulToolPlacementOperation.Equip or SoulToolPlacementOperation.Unequip) ||
                !block.BaselineChunk.SoulTools.SequenceEqual(mutation.SoulToolUpserts))
                throw new InvalidDataException("Soul tool frozen placement changed an instance or lacks actual eligible hero/slot parameters.");
            if(request.Operation==SoulToolPlacementOperation.Equip)
            {
                var item=Owned(world,request.SoulToolInstanceId);
                if(Catalog.Definition(item.SoulToolDefinitionId).Position!=(request.Position-1)/3+1)
                    throw new InvalidDataException("Soul tool frozen placement has the wrong source type for its slot.");
                placements.RemoveAll(row=>row.SoulToolInstanceId==request.SoulToolInstanceId || row.HeroInstanceId==request.HeroInstanceId && row.Position==request.Position);
                placements.Add(new SoulToolPlacement{HeroInstanceId=request.HeroInstanceId,Position=request.Position,SoulToolInstanceId=request.SoulToolInstanceId});
            }
            else
            {
                var previous=placements.SingleOrDefault(row=>row.HeroInstanceId==request.HeroInstanceId && row.Position==request.Position);
                if(request.SoulToolInstanceId!=0 || previous is null)
                    throw new InvalidDataException("Soul tool frozen unequip lacks its exact previously worn slot.");
                placements.Remove(previous);
            }
        }
        if(!placements.SequenceEqual(mutation.Placements))
            throw new InvalidDataException("Soul tool frozen placements differ from the actual requested source operation.");
        block.BaselineChunk.SoulTools.Clear();block.BaselineChunk.SoulTools.Add(mutation.SoulToolUpserts.Select(row=>row.Clone()));
        block.Placements.Clear();block.Placements.Add(placements);
        growth.ApplyFormation(world,partners,context);
        if(!world.Heroes.SelectMany(block=>block.BaselineChunk.Heroes).SequenceEqual(mutation.AffectedHeroes) ||
            world.Formation.Baseline.CombatPower!=mutation.FormationCombatPower)
            throw new InvalidDataException("Soul tool frozen output lacks its exact source-derived complete formation attributes.");
    }
}
