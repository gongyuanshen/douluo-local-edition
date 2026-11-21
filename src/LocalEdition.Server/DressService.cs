using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class DressService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    private readonly bool _timedBinding = store.BindTimedDressClock(clock, (data, at) => SettleTimedDue(data, at, heroes, growth));
    public const string Version = "local-dress-v1";
    private const ushort Command = 148;
    private static DressSourceCatalog Catalog => DressSourceCatalog.Shared;
    private static readonly DressCatalog Rules = DressSourceCatalog.Shared.Data;

    public OperateDressResponse Operate(ulong accountId, OperateDressRequest request)
    {
        _ = TimedDressProtocol.ReadRequest(request.ToByteArray());
        if ((uint)request.Operation == DressTimedWireSchema.ReadStateOperation) return ReadTimedState(accountId);
        ValidateRequest(request);
        store.SettleTimedDressBeforeBusiness();
        if (request.Operation == DressOperation.PreviewReset) { var preview = Preview(accountId, request); return store.Read().Accounts.Single(x => x.AccountId == accountId).DressState?.Timed is not null ? PublishTimed(accountId, preview, request.DressId) : preview; }
        if (TimedDressProtocol.ReadRequest(request.ToByteArray()).SourceCommodityId is not null) _ = WorldPublicationPolicy.RequireActive(store.Read());
        var result = store.ResolveOrCommit<OperateDressResponse>(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account, world, _, _, _) = heroes.ReadRole(data, accountId);
            ValidateInvestments(account, world); RequireOpen(world);
            var key = OperationKey(accountId, request.OperationId);
            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.RequestSha256 != Hash(request.ToByteArray())) throw Reject(ResultCode.RequestConflict, "时装操作标识已用于不同请求。");
                var receipt = ReadReceipt(previous, accountId, Command);
                var replay = OperateDressResponse.Parser.ParseFrom(receipt.Response);
                Reconcile(replay.Mutation, world, request.DressId, true, replay.Mutation.ItemPatches.Select(x => x.DefinitionId).ToArray());
                return replay;
            }
            return null;
        }, data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: store.TimedDressMutationTime());
            ValidateInvestments(account, world); RequireOpen(world);
            var key = OperationKey(accountId, request.OperationId);
            var before = world.ToByteArray(); var stateBefore = StateBytes(account.DressState); var at = store.TimedDressMutationTime();
            var response = Apply(account, world, request, at, data.TicketSigningKey);
            ResourceRecovery.AfterMutation(world);
            growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            Reconcile(response.Mutation, world, request.DressId, false, EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
            account.World = world.ToByteArray();
            var newWire = account.DressState?.Timed is not null || TimedDressProtocol.ReadRequest(request.ToByteArray()).SourceCommodityId is not null;
            var receiptAfter = new DressReceipt(newWire ? TimedUseFormat : Version, newWire ? DressTimedWireSchema.SourceSha256 : DressSourceCatalog.SourceSha256, DressSourceCatalog.PolicySha256, accountId, Command,
                request.ToByteArray(), response.ToByteArray(), before, account.World, stateBefore, StateBytes(account.DressState), at.ToUnixTimeMilliseconds());
            var record = new OperationRecord { ReceiptFormat = receiptAfter.Version, RequestSha256 = Hash(request.ToByteArray()), Response = JsonSerializer.SerializeToUtf8Bytes(receiptAfter), CommittedAtMs = at.ToUnixTimeMilliseconds() };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, request.OperationId, accountId, Command);
            FormationReceiptPolicy.AddCurrent(data, key, record);
            return response;
        });
        return TimedDressProtocol.ReadRequest(request.ToByteArray()).SourceCommodityId is not null || store.Read().Accounts.Single(x => x.AccountId == accountId).DressState?.Timed is not null ? PublishTimed(accountId, result, request.DressId) : result;
    }

    private static OperateDressResponse Apply(AccountRecord account, EnterWorldResponse world, OperateDressRequest request, DateTimeOffset at, byte[] signingKey)
    {
        account.DressState ??= new() { Version = Version };
        switch (request.Operation)
        {
            case DressOperation.Activate:
                var selected = TimedDressProtocol.ReadRequest(request.ToByteArray()).SourceCommodityId;
                if (account.DressState.Timed is not null || selected is { } selectedItem && TimedDressCatalog.Cards.Any(x => x.CommodityId == selectedItem))
                { ActivateTimed(account, world, request, at); break; }
                var definition = Catalog.Get(request.DressId);
                if (selected is { } permanentItem && permanentItem != definition.CommodityDefinitionId) throw Reject(ResultCode.BadPayload, "Selected permanent commodity differs from dress identity.");
                Pay(world, 4, definition.CommodityDefinitionId, 1);
                if (Domain(world).Dresses.Any(x => x.DressId == request.DressId)) Add(world, 4, definition.RepeatItemDefinitionId, 1);
                else
                {
                    Domain(world).Dresses.Add(new PlayerDressState { DressId = request.DressId, OwnershipMode = 1, StrengthenLevel = 1 });
                    account.DressState.Investments.Add(request.DressId, new()
                    { OriginalCommodityId = definition.CommodityDefinitionId, ActivationOperationId = Convert.ToHexString(request.OperationId.Span) });
                }
                break;
            case DressOperation.Equip:
                if (request.DressId != 0) _ = Owned(world, request.DressId);
                Domain(world).ActiveDressId = request.DressId;
                break;
            case DressOperation.Strengthen:
                var item = Owned(world, request.DressId);
                var maximum = Math.Min(Rules.MaximumStrengthenLevel, checked(world.Profile.Baseline.Role.Level * Rules.StrengthenLevelMultiplier));
                if (item.StrengthenLevel >= maximum) throw Reject(ResultCode.DressMaxed, "时装强化已到角色等级或目录上限。");
                var target = Rules.StrengthenLevels.Single(x => x.Level == item.StrengthenLevel + 1);
                var colorIndex = checked((int)Catalog.Get(item.DressId).Quality - 4);
                PayCultivation(account, world, item.DressId, "Strengthen", 52, 0, target.SoulCoinCosts[colorIndex]);
                PayCultivation(account, world, item.DressId, "Strengthen", 4, Rules.StrengthenItemId, target.ItemCosts[colorIndex]);
                item.StrengthenLevel++;
                break;
            case DressOperation.Breakthrough:
                var breakthrough = Owned(world, request.DressId); var quality = Catalog.Get(breakthrough.DressId).Quality;
                var cap = Math.Min(Catalog.BreakthroughMaximum(quality), checked(world.Profile.Baseline.Role.Level * Rules.BreakthroughOwnerLevelMultiplier));
                if (breakthrough.BreakthroughLevel >= cap) throw Reject(ResultCode.DressMaxed, "该品质时装不能突破或已到突破上限。");
                var row = Rules.BreakthroughLevels.Single(x => x.Level == breakthrough.BreakthroughLevel + 1).Qualities.Single(x => x.Quality == quality);
                PayCultivation(account, world, breakthrough.DressId, "Breakthrough", 52, 0, row.BoundCoinCost);
                foreach (var cost in row.ItemCosts) PayCultivation(account, world, breakthrough.DressId, "Breakthrough", cost.RewardType, cost.DefinitionId, cost.Quantity);
                breakthrough.BreakthroughLevel++;
                break;
            case DressOperation.ConfirmReset:
                Reset(account, world, request, at, signingKey);
                break;
            default: throw new InvalidDataException("A nonmutating or unsupported dress operation reached the transaction.");
        }
        if (account.DressState.Timed is { } timedState)
        {
            if (at.ToUnixTimeMilliseconds() < timedState.AcceptedAtMs) throw new InvalidDataException("Timed dress business clock moved backwards.");
            if (request.Operation != DressOperation.Activate) timedState.Sequence = checked(timedState.Sequence + 1);
            timedState.AcceptedAtMs = at.ToUnixTimeMilliseconds();
        }
        return new() { Mutation = new() };
    }

    private static DressBaseline Domain(EnterWorldResponse world) => world.Dress.Baseline;
    private static PlayerDressState Owned(EnterWorldResponse world, uint id) => Domain(world).Dresses.SingleOrDefault(x => x.DressId == id)
        ?? throw Reject(ResultCode.DressNotOwned, "尚未拥有指定永久时装。");
    private static void RequireOpen(EnterWorldResponse world)
    { if (world.Profile.Baseline.Role.Level < DressSourceCatalog.FeatureOpenLevel) throw Reject(ResultCode.UnsupportedCommand, "时装需要角色38级。"); }
    private static ulong Count(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id)?.Quantity ?? 0;
    private static uint CurrencyId(uint type) => type switch { 52 => 2u, 95 => 3u, _ => throw new InvalidDataException("Unknown dress payment currency " + type) };
    private static void Pay(EnterWorldResponse world, uint type, uint id, ulong quantity)
    {
        if (quantity == 0) return;
        if (type == 4)
        {
            var item = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id);
            if (item is null || item.Quantity < quantity) throw Reject(ResultCode.DressMaterialNotEnough, $"时装需要物品{id}×{quantity}。");
            item.Quantity -= quantity; if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
        }
        else
        {
            var currency = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == CurrencyId(type));
            if (currency is null || currency.Balance < quantity) throw Reject(ResultCode.DressCurrencyNotEnough, $"时装需要货币{type}×{quantity}。");
            currency.Balance -= quantity;
        }
    }
    private static void Add(EnterWorldResponse world, uint type, uint id, ulong quantity)
    {
        if (type == 4)
        {
            var item = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id);
            if (item is null) { item = new ItemStack { ItemId = id }; world.Inventory.Baseline.Items.Add(item); }
            item.Quantity = checked(item.Quantity + quantity);
        }
        else
        {
            var currency = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == CurrencyId(type));
            currency.Balance = checked(currency.Balance + quantity);
        }
    }
    private static void PayCultivation(AccountRecord account, EnterWorldResponse world, uint id, string kind, uint type, uint item, ulong quantity)
    {
        Pay(world, type, item, quantity);
        if (quantity != 0) account.DressState!.Investments[id].Costs.Add(new(kind, type, item, quantity));
    }
    private static void Reconcile(DressMutation mutation, EnterWorldResponse world, uint target, bool replayed, IEnumerable<uint> previousItems)
    {
        mutation.ActiveDressId = Domain(world).ActiveDressId;
        mutation.DressUpsert = Domain(world).Dresses.SingleOrDefault(x => x.DressId == target)?.Clone();
        var ids = previousItems.Concat(world.Inventory.Baseline.Items.Select(x => x.ItemId)).Distinct().Order().ToArray();
        mutation.ItemPatches.Clear(); mutation.ItemPatches.Add(ids.Select(id => new DressItemPatch { DefinitionId = id, Quantity = Count(world, id) }));
        mutation.CurrencyPatches.Clear(); mutation.CurrencyPatches.Add(world.Wallet.Baseline.Currencies.Where(x => x.CurrencyId is 2 or 3)
            .Select(x => new DressCurrencyPatch { CurrencyId = x.CurrencyId, Balance = x.Balance }));
        mutation.Formation = world.Formation.Baseline.Clone();
        mutation.Formation.Heroes.Add(world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).OrderBy(x => x.HeroInstanceId).Select(x => x.Clone()));
        mutation.Replayed = replayed;
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    private static byte[] StateBytes(DressState? state) => JsonSerializer.SerializeToUtf8Bytes(state);
    private static string Fingerprint(AccountRecord account, PlayerDressState dress) => Hash(dress.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(account.DressState!.Investments[dress.DressId])).Concat(account.DressState.Timed is null ? Array.Empty<byte>() : BitConverter.GetBytes(account.DressState.Timed.Sequence)).ToArray());
    private static string OperationKey(ulong id, ByteString operation) => $"{id}/{Command}/{Convert.ToHexString(operation.Span)}";
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
