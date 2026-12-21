using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class EquipmentService
{
    public const int MaxDecomposeBatchCount = 5;
    public const int MaxRebirthBatchCount = 20;
    private const ulong RecoveryPreviewLifetimeMs = 5 * 60_000;
    private const int RecoveryPreviewVersion = 2;
    public SellEquipmentResponse Sell(ulong accountId, SellEquipmentRequest request)
    {
        RequireOperation(request.OperationId);
        RequireSelection(request.EquipmentInstanceIds);
        var key = Key(accountId, CommandId.SellEquipment, request.OperationId);
        var hash = Hash(request);
        return store.Commit(data =>
        {
            var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                RequireReplay(saved, hash);
                var replay = SellEquipmentResponse.Parser.ParseFrom(PaidResponse(saved));
                replay.CurrencyBalances.Clear();
                replay.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
                replay.Replayed = true;
                return replay;
            }
            var items = SelectUnworn(world, request.EquipmentInstanceIds);
            var paidBefore=CapturePaid(account,world);
            var late=HasLateInvestment(account,items);
            ulong soulCoins = 0;
            foreach (var item in items)
                soulCoins = checked(soulCoins + growth.Equipment.Recycle(item.Quality).BoundSoulCoins + item.RecycleSoulCoins);
            world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance =
                checked(world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 2).Balance + soulCoins);
            RemoveRecovered(account, world, items);
            foreach(var item in items)MarkPaid(account,item.EquipmentInstanceId);
            var result = new SellEquipmentResponse { RemovedEquipmentInstanceIds = { items.Select(row => row.EquipmentInstanceId) },
                CurrencyBalances = { world.Wallet.Baseline.Currencies.Select(row => row.Clone()) } };
            account.World = world.ToByteArray();
            SavePaid(data,account,key,hash,request,result,paidBefore,late?EquipmentCatalog.LateVersion:EquipmentCatalog.RecoveryVersion,
                late?EquipmentCatalog.LateManifestSha256:EquipmentCatalog.RecoveryManifestSha256,clock.GetUtcNow().ToUnixTimeMilliseconds());
            return result;
        });
    }

    public PreviewEquipmentRecoveryResponse PreviewRecovery(ulong accountId, PreviewEquipmentRecoveryRequest request)
    {
        RequireRecoverySelection(request.Mode, request.EquipmentInstanceIds);
        var data = store.Read();
        var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
        var items = SelectUnworn(world, request.EquipmentInstanceIds);
        var refunds = RecoveryRefunds(account, request.Mode, items);
        var late=HasLateInvestment(account,items);
        var now = clock.GetUtcNow();
        var issuedAt = checked((ulong)now.ToUnixTimeMilliseconds());
        var expires = checked((ulong)now.AddMilliseconds(RecoveryPreviewLifetimeMs).ToUnixTimeMilliseconds());
        var payload = JsonSerializer.SerializeToUtf8Bytes(new RecoveryPreview(accountId, request.Mode, expires,
            late?EquipmentCatalog.LateVersion:EquipmentCatalog.RecoveryVersion,
            late?EquipmentCatalog.LateManifestSha256:EquipmentCatalog.RecoveryManifestSha256,
            items.Select(item => Fingerprint(account, item)).ToArray(), RecoveryPreviewVersion, issuedAt));
        var signature = HMACSHA256.HashData(data.TicketSigningKey, payload);
        return new PreviewEquipmentRecoveryResponse
        {
            PreviewToken = ByteString.CopyFrom(payload.Concat(signature).ToArray()), ExpiresAtMs = expires,
            Refunds = { refunds }, Costs = { RecoveryReward(EquipmentRecoveryResourceKind.Currency, 3,
                RecoveryCost(request.Mode, items.Length)) }
        };
    }

    public ConfirmEquipmentRecoveryResponse ConfirmRecovery(ulong accountId, ConfirmEquipmentRecoveryRequest request)
    {
        RequireOperation(request.OperationId);
        var key = Key(accountId, CommandId.ConfirmEquipmentRecovery, request.OperationId);
        var hash = Hash(request);
        return store.Commit(data =>
        {
            var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                RequireReplay(saved, hash);
                var replay = ConfirmEquipmentRecoveryResponse.Parser.ParseFrom(PaidResponse(saved));
                for (var index = 0; index < replay.CreatedEquipment.Count; index++)
                    replay.CreatedEquipment[index] = RequireCurrent(AllEquipment(world), replay.CreatedEquipment[index]).Clone();
                ReconcileRecovery(replay, world);
                replay.Replayed = true;
                return replay;
            }
            var confirmedAt = clock.GetUtcNow().ToUnixTimeMilliseconds();
            var preview = ReadPreview(data, accountId, request.PreviewToken, confirmedAt);
            var paidBefore=CapturePaid(account,world);
            var current = AllEquipment(world).ToDictionary(row => row.EquipmentInstanceId);
            foreach (var previous in preview.Items)
                if (!current.TryGetValue(previous.InstanceId, out var item) || Fingerprint(account, item) != previous)
                    throw Reject(ResultCode.EquipmentRecoveryPreviewInvalid, "Equipment or actual investment changed after this recovery preview.");
            var selected = SelectUnworn(world, preview.Items.Select(row => row.InstanceId));
            var refunds = RecoveryRefunds(account, preview.Mode, selected);
            var diamonds = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            var cost = RecoveryCost(preview.Mode, selected.Length);
            if (diamonds.Balance < cost) throw Reject(ResultCode.EquipmentCurrencyNotEnough, "Equipment rebirth requires its published diamond cost.");
            diamonds.Balance -= cost;
            var lateInvestments=selected.Where(row=>account.EquipmentInvestments?.ContainsKey(row.EquipmentInstanceId)==true)
                .ToDictionary(row=>row.EquipmentInstanceId,row=>account.EquipmentInvestments![row.EquipmentInstanceId]);
            RemoveRecovered(account, world, selected);
            foreach(var item in selected)MarkPaid(account,item.EquipmentInstanceId);
            var result = new ConfirmEquipmentRecoveryResponse
            {
                RemovedEquipmentInstanceIds = { selected.Select(row => row.EquipmentInstanceId) }, Refunds = { refunds }
            };
            if (preview.Mode == EquipmentRecoveryMode.Rebirth)
                foreach (var previous in selected.Where(row => row.Quality is 2 or 7 or 8))
                {
                    var pristine=RestoreBody(previous,lateInvestments.GetValueOrDefault(previous.EquipmentInstanceId),account,growth.Equipment);
                    world.Equipment[0].BaselineChunk.Equipment.Add(pristine);
                    result.CreatedEquipment.Add(pristine.Clone());
                }
            foreach (var refund in refunds)
            {
                if (refund.Kind == EquipmentRecoveryResourceKind.Currency)
                {
                    var currency = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == refund.DefinitionId);
                    if (currency is null) { currency = new CurrencyBalance { CurrencyId = refund.DefinitionId }; world.Wallet.Baseline.Currencies.Add(currency); }
                    currency.Balance = checked(currency.Balance + refund.Quantity);
                }
                else if (refund.Kind == EquipmentRecoveryResourceKind.Item)
                {
                    var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == refund.DefinitionId);
                    if (item is null) { item = new ItemStack { ItemId = refund.DefinitionId }; world.Inventory.Baseline.Items.Add(item); }
                    item.Quantity = checked(item.Quantity + refund.Quantity);
                    result.ItemStacks.Add(item.Clone());
                }
                // Retained equipment bodies were restored by instance identity above, not newly allocated.
                else if (refund.Kind != EquipmentRecoveryResourceKind.Equipment)
                    throw new InvalidDataException($"Recovery rule contains an unimplemented reward kind {refund.Kind}.");
            }
            result.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
            account.World = world.ToByteArray();
            SavePaid(data,account,key,hash,request,result,paidBefore,preview.RuleVersion,preview.SourceSha256,confirmedAt);
            return result;
        });
    }

    private IReadOnlyList<EquipmentRecoveryReward> RecoveryRefunds(AccountRecord account, EquipmentRecoveryMode mode, EquipmentInstance[] items)=>RecoveryRefunds(growth.Equipment,account,mode,items);
    private static IReadOnlyList<EquipmentRecoveryReward> RecoveryRefunds(EquipmentCatalog catalog,AccountRecord account, EquipmentRecoveryMode mode, EquipmentInstance[] items)
    {
        var rewards = new Dictionary<(EquipmentRecoveryResourceKind Kind, uint Id), ulong>();
        void Add(EquipmentRecoveryResourceKind kind, uint id, ulong quantity)
        {
            if (quantity == 0) return;
            rewards.TryGetValue((kind, id), out var old);
            rewards[(kind, id)] = checked(old + quantity);
        }
        foreach (var item in items)
        {
            var definition = catalog.Definition(item.EquipmentDefinitionId);
            if (mode == EquipmentRecoveryMode.Decompose)
            {
                var basis = catalog.Recycle(item.Quality);
                Add(EquipmentRecoveryResourceKind.Currency, 62, basis.WeaponSoul);
                Add(EquipmentRecoveryResourceKind.Item, basis.BonusItemId, basis.BonusItemQuantity);
            }
            else
            {
                if (item.Quality is 2 or 7 or 8) Add(EquipmentRecoveryResourceKind.Equipment, item.EquipmentDefinitionId, 1);
                else Add(EquipmentRecoveryResourceKind.Item, definition.FragmentItemId, catalog.FragmentComposeCount(item.Quality));
            }
            // ReadRole has proved an absent ledger belongs only to a pristine item with no refundable investment.
            if (account.EquipmentInvestments is not null && account.EquipmentInvestments.TryGetValue(item.EquipmentInstanceId, out var investment))
            {
                Add(EquipmentRecoveryResourceKind.Currency, 2, investment.SoulCoins);
                foreach (var material in investment.RefineMaterials) Add(EquipmentRecoveryResourceKind.Item, material.Key, material.Value);
                foreach(var step in UnrefundedLateSteps(investment).Where(row=>mode==EquipmentRecoveryMode.Decompose ||
                    row.Type!=EquipmentGrowthType.GodQuench && !(row.Type==EquipmentGrowthType.Advance && row.Option==0)))
                {
                    foreach(var paid in step.Currencies)Add(EquipmentRecoveryResourceKind.Currency,paid.Key,paid.Value);
                    foreach(var paid in step.Items)Add(EquipmentRecoveryResourceKind.Item,paid.Key,paid.Value);
                }
            }
        }
        return rewards.OrderBy(row => row.Key.Kind).ThenBy(row => row.Key.Id)
            .Select(row => RecoveryReward(row.Key.Kind, row.Key.Id, row.Value)).ToArray();
    }

    private static ulong[] RequireSelection(IEnumerable<ulong> identities)
    {
        var ids = identities.ToArray();
        if (ids.Length is 0 or > 500 || ids.Any(id => id == 0) || ids.Distinct().Count() != ids.Length)
            throw Reject(ResultCode.BadPayload, "Equipment selection requires distinct owned instance IDs within the existing bag capacity.");
        return ids;
    }
    private static void RequireRecoverySelection(EquipmentRecoveryMode mode, IEnumerable<ulong> identities, bool historical = false)
    {
        var ids = RequireSelection(identities);
        if (mode is not (EquipmentRecoveryMode.Decompose or EquipmentRecoveryMode.Rebirth))
            throw Reject(ResultCode.BadPayload, "Recovery requires a supported mode.");
        if (mode == EquipmentRecoveryMode.Decompose && ids.Length > MaxDecomposeBatchCount)
            throw Reject(ResultCode.BadPayload, $"Equipment decomposition accepts at most {MaxDecomposeBatchCount} instances.");
        if (!historical && mode == EquipmentRecoveryMode.Rebirth && ids.Length > MaxRebirthBatchCount)
            throw Reject(ResultCode.BadPayload, $"Equipment rebirth accepts at most {MaxRebirthBatchCount} instances.");
    }
    private static EquipmentInstance[] SelectUnworn(EnterWorldResponse world, IEnumerable<ulong> ids)
    {
        var equipment = AllEquipment(world);
        var selected = ids.Order().Select(id => RequireEquipment(equipment, id)).ToArray();
        if (selected.Any(item => item.OwnerHeroInstanceId != 0))
            throw Reject(ResultCode.EquipmentWorn, "Worn equipment must be unequipped before sale or recovery.");
        return selected;
    }
    private static void RemoveRecovered(AccountRecord account, EnterWorldResponse world, IEnumerable<EquipmentInstance> items)
    {
        foreach (var item in items)
        {
            foreach (var block in world.Equipment) block.BaselineChunk.Equipment.Remove(item);
            account.EquipmentInvestments?.Remove(item.EquipmentInstanceId);
        }
    }
    private static RecoveryPreview ReadPreview(SaveData data, ulong accountId, ByteString token, long confirmedAt)
    {
        if (token.Length <= 32) throw Reject(ResultCode.EquipmentRecoveryPreviewInvalid, "Equipment recovery preview token is incomplete.");
        var payload = token.Span[..^32];
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey, payload), token.Span[^32..]))
            throw Reject(ResultCode.EquipmentRecoveryPreviewInvalid, "Equipment recovery preview signature is invalid.");
        var preview = JsonSerializer.Deserialize<RecoveryPreview>(payload)
            ?? throw new InvalidDataException("Authenticated equipment recovery preview payload is null.");
        if (preview.AccountId != accountId || !IsRecoveryConfirmationTime(preview, confirmedAt, historical: false) ||
            !(preview.RuleVersion==EquipmentCatalog.RecoveryVersion && preview.SourceSha256==EquipmentCatalog.RecoveryManifestSha256 ||
                preview.RuleVersion==EquipmentCatalog.LateVersion && preview.SourceSha256==EquipmentCatalog.LateManifestSha256))
            throw Reject(ResultCode.EquipmentRecoveryPreviewInvalid,
                "Equipment recovery preview belongs to another account, uses a different source, or is outside its signed time window.");
        RequireRecoverySelection(preview.Mode, preview.Items.Select(row => row.InstanceId));
        return preview;
    }
    private static bool IsRecoveryConfirmationTime(RecoveryPreview preview, long confirmedAt, bool historical)
    {
        if (confirmedAt < 0 || (ulong)confirmedAt >= preview.ExpiresAtMs) return false;
        if (preview is { TokenVersion: null, IssuedAtMs: null })
            // Legacy receipts had no signed lower bound; in-flight v1 previews still have the frozen five-minute lifetime.
            return historical || preview.ExpiresAtMs - (ulong)confirmedAt <= RecoveryPreviewLifetimeMs;
        return preview is { TokenVersion: RecoveryPreviewVersion, IssuedAtMs: { } issuedAt } &&
            issuedAt <= (ulong)confirmedAt && preview.ExpiresAtMs - issuedAt == RecoveryPreviewLifetimeMs;
    }

    private static RecoveryFingerprint Fingerprint(AccountRecord account, EquipmentInstance item)
    {
        var investment = account.EquipmentInvestments is not null && account.EquipmentInvestments.TryGetValue(item.EquipmentInstanceId, out var recorded)
            ? recorded : null;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { SoulCoins = investment?.SoulCoins,
            Materials = investment?.RefineMaterials.OrderBy(row => row.Key).ToArray(),LateSteps=investment?.LateSteps,
            PaidCursor=account.EquipmentPaidCursors?.GetValueOrDefault(item.EquipmentInstanceId)??0 });
        return new RecoveryFingerprint(item.EquipmentInstanceId, Hash(item), Convert.ToHexString(SHA256.HashData(bytes)));
    }
    private static void ReconcileRecovery(ConfirmEquipmentRecoveryResponse response, EnterWorldResponse world)
    {
        var inventory = world.Inventory.Baseline.Items.ToDictionary(row => row.ItemId, row => row.Quantity);
        foreach (var item in response.ItemStacks) item.Quantity = inventory.GetValueOrDefault(item.ItemId);
        response.CurrencyBalances.Clear(); response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
    }
    private static EquipmentRecoveryReward RecoveryReward(EquipmentRecoveryResourceKind kind, uint id, ulong quantity) =>
        new() { Kind = kind, DefinitionId = id, Quantity = quantity };
    private static bool HasLateInvestment(AccountRecord account,IEnumerable<EquipmentInstance> items)=>items.Any(item=>
        account.EquipmentInvestments?.TryGetValue(item.EquipmentInstanceId,out var paid)==true && paid.LateSteps.Count>0);
    private static EquipmentInstance RestoreBody(EquipmentInstance previous,EquipmentInvestment? paid,AccountRecord account,EquipmentCatalog catalog)
    {
        var body=new EquipmentInstance{EquipmentInstanceId=previous.EquipmentInstanceId,EquipmentDefinitionId=previous.EquipmentDefinitionId,Slot=previous.Slot,Quality=previous.Quality,Level=1};
        if(paid?.LateSteps.Count>0)
        {
            var retained=new EquipmentInvestment();
            var before=EquipmentLateState.Read(previous);var after=before with{Star=0,StarExperience=0,Jewel=0,Quench=0,Hole=0,Advance=0};after.Apply(body,catalog);
            retained.LateSteps=paid.LateSteps.ToList();retained.LateRuleVersion=paid.LateRuleVersion;retained.LateSourceSha256=paid.LateSourceSha256;
            retained.LateSteps.Add(new(before,after,0,0,0,1,0,true,[],[]));
            account.EquipmentInvestments??=[];account.EquipmentInvestments.Add(body.EquipmentInstanceId,retained);
        }
        catalog.Apply(body);return body;
    }
    private ulong RecoveryCost(EquipmentRecoveryMode mode, int count) => checked((ulong)count *
        (mode == EquipmentRecoveryMode.Rebirth ? growth.Equipment.RebirthDiamondCost : growth.Equipment.DecomposeDiamondCost));
    private sealed record RecoveryFingerprint(ulong InstanceId, string EquipmentHash, string InvestmentHash);
    private sealed record RecoveryPreview(ulong AccountId, EquipmentRecoveryMode Mode, ulong ExpiresAtMs,
        string RuleVersion, string SourceSha256, RecoveryFingerprint[] Items, int? TokenVersion, ulong? IssuedAtMs);
}
