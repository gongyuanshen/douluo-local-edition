using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.SoulBone.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulBoneService
{
    public SellSoulBonesResponse Sell(ulong accountId, SellSoulBonesRequest request)
    {
        Operation(request.OperationId); Selection(request.SoulBoneInstanceIds);
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 46, request.OperationId);
            if (Replay(data, key, request, request.OperationId, world, SellSoulBonesResponse.Parser, value => value.Mutation, out var replay)) return replay;
            var selected = SelectUnworn(world, request.SoulBoneInstanceIds);
            var mutation = new SoulBoneMutation();
            ulong coins = 0, packs = 0;
            foreach (var item in selected)
            {
                if (request.Dismantle)
                {
                    if (item.Kind != SoulBoneKind.SpiritMaterial || item.SoulBoneDefinitionId is < 12006 or > 12008)
                        throw Reject(ResultCode.SoulBoneTargetInvalid, "Only the three native spirit cores support dismantling.");
                    packs = checked(packs + 1 + checked(item.Experience + Catalog.CompletedStrengthenExperience(item.Quality, item.Level)) / Catalog.ExperiencePackUnit);
                }
                else
                {
                    if (item.Quality >= 5) throw Reject(ResultCode.SoulBoneTargetInvalid, "Native soul-bone sale accepts only unworn quality below orange.");
                    coins = checked(coins + item.TotalExperience);
                }
            }
            foreach (var item in selected) Remove(account, world, mutation, item);
            if (packs != 0) ChangeItem(world, mutation, Catalog.Source.Recovery.ExperiencePackItemId, packs);
            if (coins != 0)
            {
                var wallet = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
                wallet.Balance = checked(wallet.Balance + coins);
            }
            Finish(account, world, partners, mutation);
            return Save(data, key, 46, request, new SellSoulBonesResponse { Mutation = mutation });
        });
    }

    public PreviewSoulBoneRecoveryResponse PreviewRecovery(ulong accountId, PreviewSoulBoneRecoveryRequest request)
    {
        Selection(request.SoulBoneInstanceIds);
        var data = store.Read();
        var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
        var selected = RecoverySelection(account, world, request.SoulBoneInstanceIds);
        var plan = PlanRecovery(account, selected);
        var expires = checked((ulong)clock.GetUtcNow().AddSeconds(Catalog.Source.Recovery.PreviewTtlSeconds).ToUnixTimeMilliseconds());
        var preview = new SoulBoneRecoveryPreview(accountId, expires, SoulBoneCatalog.Version, SoulBoneCatalog.ManifestSha256,
            selected.Select(item => Fingerprint(account, item)).ToArray());
        var payload = JsonSerializer.SerializeToUtf8Bytes(preview);
        var signature = HMACSHA256.HashData(data.TicketSigningKey, payload);
        return new PreviewSoulBoneRecoveryResponse
        { PreviewToken = ByteString.CopyFrom(payload.Concat(signature).ToArray()), ExpiresAtMs = expires, Rewards = { plan.Rewards() } };
    }

    public ConfirmSoulBoneRecoveryResponse ConfirmRecovery(ulong accountId, ConfirmSoulBoneRecoveryRequest request)
    {
        Operation(request.OperationId);
        return store.Commit(data =>
        {
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId);
            var key = Key(accountId, 52, request.OperationId);
            if (Replay(data, key, request, request.OperationId, world, ConfirmSoulBoneRecoveryResponse.Parser, value => value.Mutation, out var replay)) return replay;
            var preview = ReadPreview(data, accountId, request.PreviewToken);
            var selected = RecoverySelection(account, world, preview.Items.Select(item => item.InstanceId));
            if (!selected.Select(item => Fingerprint(account, item)).SequenceEqual(preview.Items))
                throw Reject(ResultCode.SoulBoneStateChanged, "Soul-bone state or actual investment changed after this preview.");
            var plan = PlanRecovery(account, selected);
            if ((ulong)Bones(world).Length + (ulong)plan.ReturnedMaterials.Count > 99999)
                throw Reject(ResultCode.ItemResourceAtLimit, "Recovery would exceed the native soul-bone bag capacity.");
            SpendCurrency(world, 3, checked((ulong)selected.Length * Catalog.RecoveryDiamondCost));
            var mutation = new SoulBoneMutation();
            foreach (var item in selected)
            {
                var reset = Catalog.Create(account.SoulBoneInvestments![item.SoulBoneInstanceId].OriginDefinitionId, item.SoulBoneInstanceId);
                var chunk = world.SoulBones.Single(block => block.BaselineChunk.SoulBones.Contains(item)).BaselineChunk.SoulBones;
                chunk[chunk.IndexOf(item)] = reset;
                account.SoulBoneInvestments.Remove(item.SoulBoneInstanceId);
                RegisterOrigin(account, reset);
                mutation.SoulBoneUpserts.Add(reset);
            }
            foreach (var restored in plan.ReturnedMaterials)
            {
                var item = SoulBoneInstance.Parser.ParseFrom(restored.Instance);
                world.SoulBones[0].BaselineChunk.SoulBones.Add(item);
                account.SoulBoneInvestments!.Add(item.SoulBoneInstanceId, ReadInvestment(restored.Investment));
                mutation.SoulBoneUpserts.Add(item);
            }
            foreach (var item in plan.Items) ChangeItem(world, mutation, item.Key, item.Value);
            var coins = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2);
            var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            coins.Balance = checked(coins.Balance + plan.SoulCoins); diamonds.Balance = checked(diamonds.Balance + plan.Diamonds);
            Finish(account, world, partners, mutation);
            return Save(data, key, 52, request, new ConfirmSoulBoneRecoveryResponse { Mutation = mutation, Rewards = { plan.Rewards() } });
        });
    }

    private RecoveryPlan PlanRecovery(AccountRecord account, IEnumerable<SoulBoneInstance> targets)
    {
        var plan = new RecoveryPlan();
        ulong pooledExperience = 0;
        void RefundMoneyAndItems(SoulBoneInvestment ledger)
        {
            plan.SoulCoins = checked(plan.SoulCoins + ledger.DirectSoulCoins);
            plan.Diamonds = checked(plan.Diamonds + ledger.DirectDiamonds);
            foreach (var item in ledger.Items) plan.AddItem(item.Key, item.Value);
        }
        foreach (var target in targets)
        {
            var ledger = account.SoulBoneInvestments![target.SoulBoneInstanceId];
            plan.Bodies[ledger.OriginDefinitionId] = checked(plan.Bodies.GetValueOrDefault(ledger.OriginDefinitionId) + 1);
            RefundMoneyAndItems(ledger);
            foreach (var direct in ledger.ConsumedMaterials)
            {
                var material = SoulBoneInstance.Parser.ParseFrom(direct.Instance);
                if (material.Quality >= 7)
                {
                    // Entire captured child state and ledger return. Its old money/items must NOT also enter this refund.
                    plan.ReturnedMaterials.Add(direct);
                    plan.Bodies[material.SoulBoneDefinitionId] = checked(plan.Bodies.GetValueOrDefault(material.SoulBoneDefinitionId) + 1);
                }
                else
                {
                    // Approved local nested contract: only this direct captured EXP enters the pool, exactly once.
                    pooledExperience = checked(pooledExperience + material.TotalExperience);
                    var pending = new Stack<SoulBoneInvestment>();
                    pending.Push(ReadInvestment(direct.Investment));
                    while (pending.TryPop(out var consumed))
                    {
                        RefundMoneyAndItems(consumed);
                        foreach (var child in consumed.ConsumedMaterials) pending.Push(ReadInvestment(child.Investment));
                    }
                }
            }
        }
        var packs = pooledExperience / Catalog.ExperiencePackUnit;
        if (packs != 0) plan.AddItem(Catalog.Source.Recovery.ExperiencePackItemId, packs);
        return plan;
    }

    private SoulBoneInstance[] RecoverySelection(AccountRecord account, EnterWorldResponse world, IEnumerable<ulong> ids)
    {
        var selected = SelectUnworn(world, ids);
        if (selected.Any(item => item.Kind != SoulBoneKind.Equippable || !HasPaidInvestment(account.SoulBoneInvestments![item.SoulBoneInstanceId])))
            throw Reject(ResultCode.SoulBoneTargetInvalid, "Recovery requires an unworn cultivated equippable soul-bone with real investment.");
        return selected;
    }
    private static SoulBoneInstance[] SelectUnworn(EnterWorldResponse world, IEnumerable<ulong> ids)
    {
        var selected = ids.Order().Select(id => RequireBone(world, id)).ToArray();
        if (selected.Any(item => item.OwnerHeroInstanceId != 0)) throw Reject(ResultCode.SoulBoneWorn, "Unequip soul-bones before sale, dismantling or recovery.");
        return selected;
    }
    private static void Selection(IEnumerable<ulong> values)
    {
        var ids = values.ToArray();
        if (ids.Length is 0 or > 99999 || ids.Any(id => id == 0) || ids.Distinct().Count() != ids.Length)
            throw Reject(ResultCode.BadPayload, "Soul-bone selection requires distinct positive instance IDs within the native bag capacity.");
    }
    private SoulBoneRecoveryPreview ReadPreview(SaveData data, ulong accountId, ByteString token)
    {
        if (token.Length <= 32) throw Reject(ResultCode.SoulBoneRecoveryPreviewInvalid, "Soul-bone preview token is incomplete.");
        var payload = token.Span[..^32];
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey, payload), token.Span[^32..]))
            throw Reject(ResultCode.SoulBoneRecoveryPreviewInvalid, "Soul-bone preview signature is invalid.");
        var preview = JsonSerializer.Deserialize<SoulBoneRecoveryPreview>(payload)
            ?? throw new InvalidDataException("Authenticated soul-bone preview payload is absent.");
        if (preview.AccountId != accountId || preview.ExpiresAtMs <= checked((ulong)clock.GetUtcNow().ToUnixTimeMilliseconds()) ||
            preview.Version != SoulBoneCatalog.Version || preview.SourceSha256 != SoulBoneCatalog.ManifestSha256)
            throw Reject(ResultCode.SoulBoneRecoveryPreviewInvalid, "Soul-bone preview belongs to another account, expired or uses different rules.");
        Selection(preview.Items.Select(item => item.InstanceId));
        return preview;
    }
    private static SoulBoneFingerprint Fingerprint(AccountRecord account, SoulBoneInstance item) => new(item.SoulBoneInstanceId, Hash(item),
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(account.SoulBoneInvestments![item.SoulBoneInstanceId]))));
    private sealed record SoulBoneFingerprint(ulong InstanceId, string StateSha256, string InvestmentSha256);
    private sealed record SoulBoneRecoveryPreview(ulong AccountId, ulong ExpiresAtMs, string Version, string SourceSha256, SoulBoneFingerprint[] Items);
    private sealed class RecoveryPlan
    {
        public ulong SoulCoins;
        public ulong Diamonds;
        public Dictionary<uint, ulong> Items { get; } = [];
        public Dictionary<uint, ulong> Bodies { get; } = [];
        public List<SoulBoneConsumedMaterial> ReturnedMaterials { get; } = [];
        public void AddItem(uint id, ulong count) => Items[id] = checked(Items.GetValueOrDefault(id) + count);
        public SoulBoneRecoveryReward[] Rewards()
        {
            var rewards = Bodies.OrderBy(row => row.Key).Select(row => Reward(3, row.Key, row.Value)).ToList();
            rewards.AddRange(Items.OrderBy(row => row.Key).Select(row => Reward(4, row.Key, row.Value)));
            if (SoulCoins != 0) rewards.Add(Reward(52, 0, SoulCoins));
            if (Diamonds != 0) rewards.Add(Reward(95, 0, Diamonds));
            return rewards.ToArray();
        }
        private static SoulBoneRecoveryReward Reward(uint type, uint id, ulong count) => new() { RewardType = type, DefinitionId = id, Quantity = count };
    }
}
