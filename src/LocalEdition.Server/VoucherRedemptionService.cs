using System.Buffers;
using System.Collections.Frozen;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Redeem.V1;
using DLHH.Protocol.Resource.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record VoucherRedemptionTransaction(ulong Owner, uint HomeZoneId, string CodeSha256,
    uint[] ZoneIds, ulong Amount, long StartsAtMs, long ExpiresAtMs, ulong PreviousBalance);

public sealed partial class VoucherRedemptionService(LocalStore store, TimeProvider clock, string catalogRoot)
{
    public const string CatalogFileName = "voucher-redeem-codes.json";
    internal const string Version = "local-voucher-redemption-v1";
    internal const ushort Command = 34;
    // The original native economy store cannot project a larger balance.
    internal const ulong BalanceLimit = int.MaxValue;
    private sealed record CodeRule(uint[] ZoneIds, ulong Amount, long StartsAtMs, long ExpiresAtMs, ResourceRewardSummary[]? Gifts);
    private sealed record Config(byte[] ExactBytes, FrozenDictionary<string, CodeRule> Rules);
    private Config? _config;
    private readonly Lazy<AcquisitionRewards> _giftRewards = new(() => new(catalogRoot));

    public RedeemCodeResponse Redeem(ulong owner, uint homeZoneId, RedeemCodeRequest request, ReadOnlySpan<byte> wire)
    {
        var canonical = new RedeemCodeRequest { OpId = request.OpId, Code = request.Code };
        var code = request.Code.Trim();
        if (request.OpId.Length != 16 || code.Length == 0 || !canonical.Equals(request) ||
            !wire.SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.RedeemCodeInvalid, "兑换码请求无效。");

        if (CrossRoleKey.Decode(owner).ZoneId != homeZoneId)
            throw new InvalidDataException("Voucher session role is not bound to its selected home zone.");

        canonical.Code = code;
        var requestSha = FormationReceiptPolicy.Hash(canonical.ToByteArray());
        var codeSha = FormationReceiptPolicy.Hash(Encoding.UTF8.GetBytes(code));
        var key = FormattableString.Invariant($"{owner}/{Command}/{Convert.ToHexString(request.OpId.Span)}");

        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var operation)) return null;
            var account = RequireRole(data, owner);
            if (operation.ReceiptFormat == GiftVersion)
            {
                var gift = ValidateGiftReceipt(operation, key);
                CheckReplay(operation, requestSha, gift.CodeSha256, codeSha);
                var world = WorldService.ReadSavedWorld(account);
                ResourceRecovery.SettleCurrent(world, clock.GetUtcNow());
                return GiftResponse(gift.Rewards, world, replayed: true);
            }
            var fact = ValidateReceipt(operation, key);
            CheckReplay(operation, requestSha, fact.CodeSha256, codeSha);
            var replay = RedeemCodeResponse.Parser.ParseFrom(operation.Response);
            // Original clients apply the absolute balance even on a replay.
            replay.Rewards.Single().Voucher.AccountBalance = account.VoucherBalance;
            replay.Replayed = true;
            return replay;
        }, data =>
        {
            var account = RequireRole(data, owner);
            var rule = FindCode(Path.Combine(catalogRoot, CatalogFileName), code);
            var at = clock.GetUtcNow();
            var now = at.ToUnixTimeMilliseconds();
            var kind = rule.Gifts is null ? "代金券兑换码" : "礼包码";
            if (!rule.ZoneIds.Contains(homeZoneId))
                throw Reject(ResultCode.RedeemCodeInactive, $"此{kind}不适用于角色归属区服。");
            if (now < rule.StartsAtMs)
                throw Reject(ResultCode.RedeemCodeInactive, $"此{kind}尚未生效。");
            if (now >= rule.ExpiresAtMs)
                throw Reject(ResultCode.RedeemCodeInactive, $"此{kind}已过期。");
            var used = ActivityReceiptReadIndex.VoucherCodes(data);
            if (used is not null ? used.Contains((owner, codeSha)) : data.Operations.Values.Any(o =>
                o.VoucherRedemptionTransaction is { } prior && prior.Owner == owner && prior.CodeSha256 == codeSha ||
                o.GiftCodeRedemptionTransaction is { } gift && gift.Owner == owner && gift.CodeSha256 == codeSha))
                throw Reject(ResultCode.RedeemCodeUsed, $"此角色已使用此{kind}。");
            if (rule.Gifts is { } gifts)
                return CommitGift(data, account, owner, homeZoneId, rule, gifts, requestSha, codeSha, key, at);
            if (account.VoucherBalance > BalanceLimit - rule.Amount)
                throw Reject(ResultCode.ItemResourceAtLimit, "代金券余额达到上限，未领取。");

            var fact = new VoucherRedemptionTransaction(owner, homeZoneId, codeSha, rule.ZoneIds.ToArray(),
                rule.Amount, rule.StartsAtMs, rule.ExpiresAtMs, account.VoucherBalance);
            account.VoucherBalance += rule.Amount;
            var response = Grant(rule.Amount, account.VoucherBalance);
            var record = new OperationRecord
            {
                RequestSha256 = requestSha, CommittedAtMs = now, ReceiptFormat = Version,
                Response = response.ToByteArray(), VoucherRedemptionTransaction = fact
            };
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    internal static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat is Version or GiftVersion ||
        record.VoucherRedemptionTransaction is not null || record.GiftCodeRedemptionTransaction is not null;

    internal static void ValidateOperation(OperationRecord record, string key, ushort command)
    {
        if (command != Command && !IsReceipt(record)) return;
        if (record.ReceiptFormat == GiftVersion) _ = ValidateGiftReceipt(record, key);
        else _ = ValidateReceipt(record, key);
    }

    internal static void ValidateState(SaveData data, FormationReceiptAudit audit)
    {
        var balances = new Dictionary<ulong, (ulong Balance, long At)>();
        var codes = new HashSet<(ulong Owner, string CodeSha256)>();
        var giftOwners = new HashSet<ulong>();
        foreach (var entry in audit.CurrentReceipts)
        {
            var operation = data.Operations[entry.OperationKey];
            ulong before;
            long delta;
            if (entry.Command == Command)
            {
                if (operation.ReceiptFormat == GiftVersion)
                {
                    var gift = ValidateGiftReceipt(operation, entry.OperationKey);
                    if (!codes.Add((gift.Owner, gift.CodeSha256)))
                        throw new InvalidDataException("Gift receipt sequence repeats a redemption code.");
                    giftOwners.Add(gift.Owner);
                    continue;
                }
                var fact = ValidateReceipt(operation, entry.OperationKey);
                if (!codes.Add((fact.Owner, fact.CodeSha256)))
                    throw new InvalidDataException("Voucher receipt sequence repeats a redemption code.");
                (before, delta) = (fact.PreviousBalance, checked((long)fact.Amount));
            }
            else if (entry.Command == 257 && operation.ReceiptFormat == ClaimCenterService.VoucherClaimVersion)
            {
                var credit = ClaimCenterService.VoucherMovement(operation, entry.OperationKey);
                (before, delta) = (credit.Before, checked((long)credit.Amount));
            }
            else if (entry.Command == MonthCardService.PurchaseCommand && operation.ReceiptFormat == MonthCardService.PurchaseVersion)
                (before, delta) = (MonthCardService.PreviousPurchaseBalance(operation, entry.OperationKey), -(long)MonthCardService.VoucherPrice);
            else if (entry.Command == VoucherCommerceService.Command && operation.VoucherCommerce is { } commerce)
            {
                VoucherCommerceService.ValidateOperation(operation, entry.OperationKey, entry.Command);
                (before, delta) = (commerce.Before.VoucherBalance, -checked((long)commerce.ChargedVouchers));
            }
            else if (entry.Command == TianMaRacingService.ActionCommand && operation.ReceiptFormat == TianMaRacingRules.BetVersion)
            {
                var bet = TianMaRacingService.VoucherBetMovement(operation, entry.OperationKey);
                (before, delta) = (bet.Before, -checked((long)bet.Amount));
            }
            else if (entry.Command == 0 && operation.ReceiptFormat == TianMaRacingRules.SettleEventVersion)
            {
                var settle = TianMaRacingService.VoucherSettleMovement(operation, entry.OperationKey);
                (before, delta) = (settle.Before, checked((long)settle.Amount));
            }
            else if (entry.Command == ShrekAcademyService.ExecuteCommand && operation.ReceiptFormat == ShrekAcademyService.ReceiptFormat &&
                     ShrekAcademyService.TryVoucherDebitMovement(operation, entry.OperationKey, out var shrekVoucher))
            {
                (before, delta) = (shrekVoucher.Before, -checked((long)shrekVoucher.Amount));
            }
            else continue;
            var previous = balances.GetValueOrDefault(entry.AccountId);
            if (before != previous.Balance || operation.CommittedAtMs < previous.At)
                throw new InvalidDataException("Voucher receipt sequence has an inconsistent previous balance or time.");
            balances[entry.AccountId] = (checked((ulong)(checked((long)before) + delta)), operation.CommittedAtMs);
        }
        foreach (var account in data.Accounts)
        {
            var recorded = balances.Remove(account.AccountId, out var ending);
            if (account.VoucherBalance != ending.Balance || ((giftOwners.Remove(account.AccountId) || recorded) && account.World is null))
                throw new InvalidDataException("Voucher balance or role differs from the signed redemption and claim history.");
        }
        if (balances.Count != 0 || giftOwners.Count != 0)
            throw new InvalidDataException("A signed redemption receipt belongs to a missing role.");
        ActivityReceiptReadIndex.RecordVoucherCodes(data, codes);
    }

    private static VoucherRedemptionTransaction ValidateReceipt(OperationRecord operation, string key)
    {
        if (operation.ReceiptFormat != Version || operation.VoucherRedemptionTransaction is not { } fact ||
            operation.GiftCodeRedemptionTransaction is not null ||
            key.Split('/') is not [var owner, "34", { Length: 32 } op] || !UpperHex(op, 32) ||
            owner != fact.Owner.ToString(CultureInfo.InvariantCulture) ||
            !CrossRoleKey.TryDecode(fact.Owner, out var zone, out _, out _) || zone != fact.HomeZoneId ||
            !UpperHex(fact.CodeSha256, 64) || !UpperHex(operation.RequestSha256, 64) ||
            !ValidZones(fact.ZoneIds) || !fact.ZoneIds.Contains(fact.HomeZoneId) ||
            fact.StartsAtMs <= 0 || fact.ExpiresAtMs <= fact.StartsAtMs ||
            operation.CommittedAtMs < fact.StartsAtMs || operation.CommittedAtMs >= fact.ExpiresAtMs ||
            fact.Amount is 0 or > BalanceLimit || fact.PreviousBalance > BalanceLimit - fact.Amount ||
            !operation.Response.AsSpan().SequenceEqual(Grant(fact.Amount, fact.PreviousBalance + fact.Amount).ToByteArray()))
            throw new InvalidDataException("Voucher redemption receipt lost its exact role, source, timing or balance facts.");
        return fact;
    }

    private static void CheckReplay(OperationRecord operation, string requestSha, string savedCodeSha, string codeSha)
    {
        if (operation.RequestSha256 != requestSha || savedCodeSha != codeSha)
            throw Reject(ResultCode.RequestConflict, "操作编号已用于其他兑换码。");
    }

    private CodeRule FindCode(string path, string candidate)
    {
        var previous = _config;
        byte[] bytes;
        try { bytes = ReadCatalogBytes(path, previous?.ExactBytes); }
        catch (FileNotFoundException) { throw Reject(ResultCode.RedeemCodeNotFound, "本地尚未配置代金券兑换码。"); }

        // The live read stays in the transaction at its original point; metadata alone cannot prove a hot edit unchanged.
        var config = previous;
        if (config is null || !ReferenceEquals(config.ExactBytes, bytes))
            _config = config = new(bytes, ParseCodes(bytes));
        return config.Rules.TryGetValue(candidate, out var match) ? match :
            throw Reject(ResultCode.RedeemCodeNotFound, "此代金券兑换码不存在。");
    }

    private static byte[] ReadCatalogBytes(string path, byte[]? previous)
    {
        const int minimumPooledSize = 128 * 1024;
        if (previous is null || previous.Length < minimumPooledSize)
        {
            var read = File.ReadAllBytes(path);
            return previous is not null && read.AsSpan().SequenceEqual(previous) ? previous : read;
        }

        // Read the complete current sample from one handle; only an exact match may reuse the existing bytes.
        byte[]? buffer = null;
        try
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                       OperatingSystem.IsWindows() ? FileOptions.SequentialScan : FileOptions.None))
            {
                var length = file.CanSeek ? file.Length : 0;
                if (length == 0)
                {
                    using var contents = new MemoryStream();
                    file.CopyTo(contents);
                    return contents.ToArray();
                }
                if (length > Array.MaxLength) throw new IOException("Voucher catalog exceeds the maximum byte array length.");
                if (length != previous.Length)
                {
                    var changed = GC.AllocateUninitializedArray<byte>((int)length);
                    file.ReadExactly(changed);
                    return changed;
                }

                buffer = ArrayPool<byte>.Shared.Rent(previous.Length);
                file.ReadExactly(buffer.AsSpan(0, previous.Length));
            }
            var current = buffer.AsSpan(0, previous.Length);
            return current.SequenceEqual(previous) ? previous : current.ToArray();
        }
        finally
        {
            if (buffer is not null)
            {
                CryptographicOperations.ZeroMemory(buffer.AsSpan(0, previous.Length));
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    private FrozenDictionary<string, CodeRule> ParseCodes(byte[] bytes)
    {
        using var catalog = JsonDocument.Parse(bytes);
        RequireFields(catalog.RootElement, root: true);
        var rules = new Dictionary<string, CodeRule>(StringComparer.Ordinal);
        foreach (var row in catalog.RootElement.GetProperty("codes").EnumerateArray())
        {
            RequireFields(row, root: false);
            var code = row.GetProperty("code").GetString();
            var zones = row.GetProperty("zoneIds").EnumerateArray().Select(value => value.GetUInt32()).ToArray();
            var amount = row.TryGetProperty("amount", out var voucher) ? voucher.GetUInt64() : 0;
            var gifts = row.TryGetProperty("rewards", out var rewards) ? ParseGifts(rewards) : null;
            var starts = ExplicitTime(row.GetProperty("startsAt"));
            var expires = ExplicitTime(row.GetProperty("expiresAt"));
            if (string.IsNullOrWhiteSpace(code) || code != code.Trim() ||
                !ValidZones(zones) || (gifts is null && amount is (0 or > BalanceLimit)) || starts <= 0 || expires <= starts ||
                !rules.TryAdd(code, new(zones, amount, starts, expires, gifts)))
                throw new InvalidDataException("Voucher code settings have invalid or duplicate identity, zones, amount or expiry.");
        }
        return rules.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void RequireFields(JsonElement element, bool root)
    {
        const string shapeError = "Voucher code settings require exactly the documented JSON fields.";
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(shapeError);

        int seen = 0;
        foreach (var property in element.EnumerateObject())
        {
            int field = root ? (property.NameEquals("codes"u8) ? 1 : 0)
                : property.NameEquals("code"u8) ? 1
                : property.NameEquals("zoneIds"u8) ? 2
                : property.NameEquals("amount"u8) ? 4
                : property.NameEquals("startsAt"u8) ? 8
                : property.NameEquals("expiresAt"u8) ? 16
                : property.NameEquals("rewards"u8) ? 32
                : 0;
            if (field == 0)
            {
                // The old name decoder also rejected malformed Unicode, before the shape error.
                _ = property.Name;
                throw new InvalidDataException(shapeError);
            }
            if ((seen & field) != 0)
                throw new InvalidDataException(shapeError);
            seen |= field;
        }
        if (root ? seen != 1 : seen is not (31 or 59))
            throw new InvalidDataException(shapeError);
    }

    private static long ExplicitTime(JsonElement element)
    {
        var text = element.GetString();
        if (text is null || !(text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-' && text[^3] == ':')) ||
            !element.TryGetDateTimeOffset(out var value))
            throw new InvalidDataException("Voucher code timestamps require explicit ISO 8601 timezone offsets.");
        return value.ToUnixTimeMilliseconds();
    }

    private static AccountRecord RequireRole(SaveData data, ulong owner)
    {
        var account = WorldService.RequireAccount(data, owner);
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "代金券兑换需要已创建角色。");
        return account;
    }

    private static bool ValidZones(uint[]? zones) =>
        zones is { Length: > 0 } && !zones.Contains(0u) && zones.Distinct().Count() == zones.Length;

    private static bool UpperHex(string? text, int length) =>
        text is not null && text.Length == length && text.All(c => char.IsAsciiHexDigit(c) && !char.IsAsciiLetterLower(c));

    private static RedeemCodeResponse Grant(ulong amount, ulong balance) =>
        new() { Rewards = { new RedeemReward { Voucher = new RedeemedVoucher { Quantity = amount, AccountBalance = balance } } } };

    private static CommandRejectedException Reject(ResultCode code, string reason) => new(code, reason);
}
