using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using DLHH.Protocol.Arena.V1;
using DLHH.Protocol.Shop.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class ArenaService
{
    private sealed record LegacyPurchase(long AtMs, uint Quantity);
    private sealed class LegacyQuota
    {
        private readonly List<LegacyPurchase> _source = [];
        private readonly Dictionary<uint, ulong> _byDay = [];
        public ulong Total { get; private set; }
        public long LatestAt { get; private set; } = long.MinValue;
        public uint LatestDay { get; private set; }

        public void Add(long at, uint quantity)
        {
            var day = BusinessDay(at);
            _source.Add(new(at, quantity));
            Total = checked(Total + quantity);
            _byDay[day] = checked(_byDay.GetValueOrDefault(day) + quantity);
            LatestAt = Math.Max(LatestAt, at);
            LatestDay = Math.Max(LatestDay, day);
        }

        public ulong Daily(uint day) => _byDay.GetValueOrDefault(day);
        public byte[] ExactProof() => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(_source));
    }
    private readonly record struct FrozenQuotaProof(string WorldSha, string HistorySha, ulong AccountId, ulong Through,
        uint ObservationDay, uint EarliestShopDay, uint? RequiredDay);
    private sealed class QuotaProofs
    {
        internal readonly HashSet<FrozenQuotaProof> Frozen = [];
        internal readonly Dictionary<ulong, FrozenQuotaProof> Current = [];
        internal readonly Dictionary<ulong, string> VerifiedOwners = [];
    }
    private const int FrozenQuotaProofCapacity = 2048;
    // Only live purchases reuse exact proofs. Cold validation has no previous proof.
    private readonly QuotaProofs frozenQuotaProofs = new();

    private readonly record struct QuotaPrefix(ulong Sequence,uint Day,ulong Total,ulong Daily);

    // The caller has checked global purchase order and timestamps. Build only prefixes actually used by a validated snapshot.
    private sealed class QuotaHistory(ArenaReceipt[] purchases, byte[]? exactLegacyScope)
    {
        private readonly List<QuotaPrefix>?[] _byProduct = new List<QuotaPrefix>?[39];
        private readonly Dictionary<ulong, string>? _proofs = exactLegacyScope is null ? null : new();
        private readonly byte[]? _baseProof = exactLegacyScope;
        private byte[]? _latestProof = exactLegacyScope;
        private int _indexed;
        private int _proofIndexed;

        public string ProofAt(ulong through)
        {
            while (_proofIndexed < purchases.Length && purchases[_proofIndexed].PurchaseSequence <= through)
                AddProof(purchases[_proofIndexed++]);
            return through == 0 ? Convert.ToHexString(_baseProof!) : _proofs![through];
        }

        public void Extend(ulong through)
        {
            while (_indexed < purchases.Length && purchases[_indexed].PurchaseSequence <= through)
            {
                var purchase = purchases[_indexed++];
                var request = PurchaseArenaPrestigeItemRequest.Parser.ParseFrom(purchase.Request);
                if (request.ProductId is < 1 or > 39) continue;
                var history = _byProduct[request.ProductId - 1] ??= [];
                var prior = history.Count == 0 ? default : history[^1];
                var day = BusinessDay(purchase.AtMs);
                history.Add(new(purchase.PurchaseSequence, day, checked(prior.Total + request.Quantity),
                    checked((prior.Day == day ? prior.Daily : 0) + request.Quantity)));
            }
        }

        private void AddProof(ArenaReceipt purchase)
        {
            Span<byte> identity = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(identity, purchase.PurchaseSequence);
            BinaryPrimitives.WriteInt64LittleEndian(identity[8..], purchase.AtMs);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            sha.AppendData(_latestProof!);
            sha.AppendData(identity);
            sha.AppendData(purchase.Request);
            _latestProof = sha.GetHashAndReset();
            _proofs!.Add(purchase.PurchaseSequence, Convert.ToHexString(_latestProof));
        }

        public QuotaPrefix At(uint product, ulong through)
        {
            if (_byProduct[product - 1] is not { } history) return default;
            var left = 0;
            var right = history.Count;
            while (left < right)
            {
                var middle = left + (right - left) / 2;
                if (history[middle].Sequence <= through) left = middle + 1;
                else right = middle;
            }
            return left == 0 ? default : history[left - 1];
        }
    }

    private static LegacyQuota LegacyPurchases(SaveData data, ulong accountId)
    {
        var prefix = $"{accountId}/68/";
        return LegacyPurchases(data.Operations.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)));
    }

    private static LegacyQuota LegacyPurchases(IEnumerable<KeyValuePair<string, OperationRecord>> operations)
    {
        var result = new LegacyQuota();
        foreach (var pair in operations)
        {
            var old = pair.Value;
            var mutation = PurchaseShopItemResponse.Parser.ParseFrom(old.Response).Mutation;
            if (mutation is null || mutation.Rewards.Count != 1) continue;
            var reward = mutation.Rewards[0];
            if (reward.RewardType != 4 || reward.DefinitionId != 40677 || reward.Quantity == 0 || reward.Quantity % 10 != 0 || reward.Quantity / 10 > uint.MaxValue) continue;
            var quantity = checked((uint)(reward.Quantity / 10));
            var parts = pair.Key.Split('/');
            if (parts.Length != 3 || parts[2].Length != 32 || !parts[2].All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"Historical arena purchase key '{pair.Key}' requires a 16-byte hexadecimal operation ID.");
            var request = new PurchaseShopItemRequest { OpId = ByteString.CopyFrom(Convert.FromHexString(parts[2])), OfferId = 1001039, Quantity = quantity };
            if (old.RequestSha256 != Hash(request.ToByteArray())) continue;
            ResourceMigration.ValidateOperationResources(old);
            NormalShopCatalog.ValidateOperationSource(old.NormalShopRuleVersion, old.NormalShopSourceSha256);
            if (old.NormalShopRuleVersion is null)
                throw new InvalidDataException("The historical1001039 quota has no published normal-shop source receipt.");
            result.Add(old.CommittedAtMs, quantity);
        }
        return result;
    }

    private static void ValidatePurchaseHistory(SaveData data, long observedAt) => ValidatePurchaseHistory(data,observedAt,null);

    private static void ValidatePurchaseHistory(SaveData data, long observedAt, QuotaProofs? proofs)
    {
        var purchaseRows = new List<ArenaReceipt>();
        var legacyByOwner = new Dictionary<string, List<KeyValuePair<string, OperationRecord>>>(StringComparer.Ordinal);
        var battlesByOwner = new Dictionary<ulong, List<(ArenaReceipt Battle, AccountRecord Frozen)>>();
        foreach (var row in data.Operations)
        {
            if (row.Value.ArenaReceipt is { Command: 71 } purchase) purchaseRows.Add(purchase);
            if (row.Value.ArenaReceipt is { Command: 61 or 62 } battle)
            {
                AddBattleSnapshot(battle, battle.BeforeAccount);
                AddBattleSnapshot(battle, battle.AfterAccount);
                if (battle.BeforeTarget is { } target) AddBattleSnapshot(battle, target);
            }
            var ownerEnd = row.Key.IndexOf('/');
            if (ownerEnd >= 0 && row.Key.AsSpan(ownerEnd).StartsWith("/68/", StringComparison.Ordinal))
            {
                var owner = row.Key[..ownerEnd];
                if (!legacyByOwner.TryGetValue(owner, out var list)) legacyByOwner.Add(owner, list = []);
                list.Add(row);
            }
        }
        var purchases = purchaseRows.OrderBy(row => row.PurchaseSequence).ToArray();
        ulong next = 1;
        var at = data.Arena!.ActivatedAtMs;
        foreach (var receipt in purchases)
        {
            if (receipt.PurchaseSequence != next++ || receipt.AtMs < at || receipt.AtMs > data.Arena.ObservedAtMs)
                throw new InvalidDataException("Arena purchase source sequence is missing, duplicated, rolled back or chronologically invalid.");
            at = receipt.AtMs;
        }
        if (next != data.Arena.NextPurchaseSequence)
            throw new InvalidDataException("Arena purchase consumption cursor has a missing or deleted canonical71 receipt.");
        var purchasesByOwner = purchases.ToLookup(receipt => receipt.AccountId);
        foreach (var account in data.Accounts.Where(a => a.World is not null))
        {
            var oldRows = legacyByOwner.GetValueOrDefault($"{account.AccountId}") ?? [];
            var rows = purchasesByOwner[account.AccountId].ToArray();
            var battles = battlesByOwner.GetValueOrDefault(account.AccountId) ?? [];
            var proof = proofs is null ? null : OwnerQuotaInputs(account, BusinessDay(observedAt), oldRows, rows, battles);
            if (proof is not null && proof == proofs!.VerifiedOwners.GetValueOrDefault(account.AccountId)) continue;
            var legacy = LegacyPurchases(oldRows);
            if (account.Arena is null)
            {
                if (rows.Length != 0) throw new InvalidDataException("An arena purchase is owned by an unenrolled account.");
                if (proofs is not null) proofs.Current.Remove(account.AccountId);
                ValidateQuotaState(World(account).Shop.Baseline, legacy, null, 0, observedAt, null);
                if (proof is not null) proofs!.VerifiedOwners[account.AccountId] = proof;
                continue;
            }
            var initial = ShopBaseline.Parser.ParseFrom(account.Arena.InitialShop);
            if (legacy.LatestAt > account.Arena.EnrolledAtMs)
                throw new InvalidDataException("A historical68 arena purchase was inserted after full-source enrollment.");
            ValidateQuotaState(initial, legacy, null, 0, account.Arena.EnrolledAtMs, null);
            var history = new QuotaHistory(rows,proofs is null ? null : legacy.ExactProof());
            ulong last = 0;
            foreach (var r in rows)
            {
                if (r.BeforeAccount.Arena!.LastPurchaseSequence != last || r.AfterAccount.Arena!.LastPurchaseSequence != r.PurchaseSequence ||
                    !r.BeforeAccount.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop) || !r.AfterAccount.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop))
                    throw new InvalidDataException("Arena canonical purchase before/after consumption markers do not form one actual account history.");
                var day = BusinessDay(r.AtMs);
                ValidateFrozenQuota(r.BeforeAccount,legacy,history,last,r.AtMs,day,proofs);
                ValidateFrozenQuota(r.AfterAccount,legacy,history,r.PurchaseSequence,r.AtMs,day,proofs);
                last = r.PurchaseSequence;
            }
            if (account.Arena.LastPurchaseSequence != last)
                throw new InvalidDataException("Arena current purchase marker or business day was rolled back from its actual history.");
            ValidateFrozenQuota(account, legacy, history, last, observedAt, null, proofs,
                current: true, earliestShopDay: initial.BusinessDay);
            foreach (var (battle, frozen) in battles)
            {
                var marker = frozen.Arena!.LastPurchaseSequence;
                // The verified global sequence above makes position a direct lookup, but every marker must still belong to this owner.
                if (marker != 0 && (marker > (ulong)purchases.Length || purchases[(int)marker - 1].AccountId != account.AccountId ||
                    purchases[(int)marker - 1].AtMs > battle.AtMs) || !frozen.Arena.InitialShop.SequenceEqual(account.Arena.InitialShop))
                    throw new InvalidDataException("A frozen actual arena battle references deleted purchase history or a changed initial source quota.");
                ValidateFrozenQuota(frozen,legacy,history,marker,battle.AtMs,null,proofs);
            }
            if (proof is not null) proofs!.VerifiedOwners[account.AccountId] = proof;
        }

        void AddBattleSnapshot(ArenaReceipt battle, AccountRecord? account)
        {
            if (account is null) return;
            if (!battlesByOwner.TryGetValue(account.AccountId, out var rows)) battlesByOwner.Add(account.AccountId, rows = []);
            rows.Add((battle, account));
        }
    }

    // The global gap/time check above already fixes sequence->owner identity. Reuse an owner only if
    // the ordered observations, all original quota inputs and the accepted business day are exact.
    private static string OwnerQuotaInputs(AccountRecord owner, uint day, List<KeyValuePair<string, OperationRecord>> legacy,
        ArenaReceipt[] purchases, List<(ArenaReceipt Battle, AccountRecord Frozen)> battles)
    {
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Number(day);
        Account(owner);
        Number((ulong)legacy.Count);
        foreach (var (key, row) in legacy)
        {
            Text(key);
            Bytes(row.Response);
            Text(row.RequestSha256);
            Number(unchecked((ulong)row.CommittedAtMs));
            Text(row.ResourceRuleVersion);
            Text(row.ResourceSourceSha256);
            Text(row.NormalShopRuleVersion);
            Text(row.NormalShopSourceSha256);
        }
        Number((ulong)purchases.Length);
        foreach (var row in purchases)
        {
            Number(row.PurchaseSequence);
            Number(unchecked((ulong)row.AtMs));
            Bytes(row.Request);
            Account(row.BeforeAccount);
            Account(row.AfterAccount);
        }
        Number((ulong)battles.Count);
        foreach (var (battle, frozen) in battles)
        {
            Number(unchecked((ulong)battle.AtMs));
            Account(frozen);
        }
        return Convert.ToHexString(digest.GetHashAndReset());

        void Number(ulong value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, value);
            digest.AppendData(bytes);
        }
        void Bytes(byte[]? bytes)
        {
            Number(bytes is null ? ulong.MaxValue : (ulong)bytes.Length);
            if (bytes is not null) digest.AppendData(bytes);
        }
        void Text(string? text)
        {
            Number(text is null ? ulong.MaxValue : (ulong)text.Length);
            if (text is not null) digest.AppendData(MemoryMarshal.AsBytes(text.AsSpan()));
        }
        void Account(AccountRecord? account)
        {
            Number(account is null ? 0UL : 1UL);
            if (account is null) return;
            Number(account.AccountId);
            Bytes(account.World);
            Number(account.Arena is null ? 0UL : 1UL);
            if (account.Arena is not { } state) return;
            Number(unchecked((ulong)state.EnrolledAtMs));
            Number(state.LastPurchaseSequence);
            Bytes(state.InitialShop);
        }
    }

    private static void ValidateFrozenQuota(AccountRecord frozen, LegacyQuota legacy, QuotaHistory history, ulong through,
        long observedAt, uint? requiredDay, QuotaProofs? proofs, bool current = false, uint earliestShopDay = 0)
    {
        // Quota comparison observes only the business day. Chronology, owner, enrollment and live marker still validate above.
        if (proofs is not null && frozen.World is { } world)
        {
            var key = new FrozenQuotaProof(Hash(world), history.ProofAt(through), frozen.AccountId, through,
                BusinessDay(observedAt), earliestShopDay, requiredDay);
            if (current ? proofs.Current.TryGetValue(frozen.AccountId, out var prior) && prior == key : proofs.Frozen.Contains(key))
                return;
            Validate();
            if (current) proofs.Current[frozen.AccountId] = key;
            else if (proofs.Frozen.Count < FrozenQuotaProofCapacity) proofs.Frozen.Add(key);
        }
        else Validate();

        void Validate()
        {
            var shop = World(frozen).Shop.Baseline;
            if (shop.BusinessDay < earliestShopDay)
                throw new InvalidDataException("Arena current purchase marker or business day was rolled back from its actual history.");
            ValidateQuotaState(shop, legacy, history, through, observedAt, requiredDay);
        }
    }

    private static void ValidateQuotaState(ShopBaseline shop, LegacyQuota legacy, QuotaHistory? history, ulong through, long observedAt, uint? requiredDay)
    {
        if (shop.BusinessDay > BusinessDay(observedAt) || legacy.LatestDay > shop.BusinessDay || requiredDay is not null && shop.BusinessDay != requiredDay)
            throw new InvalidDataException("Arena daily quote reset has no actual accepted business-day transition.");
        var source = new Dictionary<uint, ShopPurchaseState>();
        foreach (var counter in shop.Purchases.Where(p => IsArenaOffer(p.OfferId)))
            if (!source.TryAdd(counter.OfferId, counter))
                throw new InvalidDataException("Arena source quota has duplicate product identities.");
        history?.Extend(through);
        for (uint product = 1; product <= 39; product++)
        {
            var prefix = history?.At(product, through) ?? default;
            if (prefix.Day > shop.BusinessDay)
                throw new InvalidDataException("Arena source quota business day precedes a consumed real purchase.");
            var total = prefix.Total;
            var daily = prefix.Day == shop.BusinessDay ? prefix.Daily : 0;
            if (product == 39)
            {
                total = checked(total + legacy.Total);
                daily = checked(daily + legacy.Daily(shop.BusinessDay));
            }
            var counter = source.GetValueOrDefault(1001000 + product);
            if ((counter?.Purchased ?? 0) != daily || (counter?.TotalPurchased ?? 0) != total || total != 0 && counter is null)
                throw new InvalidDataException("Arena current or frozen daily/lifetime quota differs from its complete real68/71 purchase history.");
        }
    }

    private static uint BusinessDay(long atMs)
    {
        var local = DateTimeOffset.FromUnixTimeMilliseconds(atMs).ToOffset(TimeSpan.FromHours(8));
        return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day));
    }
}
