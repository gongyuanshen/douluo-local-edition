using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.SoulWeapon.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed partial class SoulWeaponService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth, Func<int, int>? random = null)
{
    public const string Version = "local-soul-weapon-v1";
    private static SoulWeaponSourceCatalog Catalog => SoulWeaponSourceCatalog.Shared;
    private static JsonElement Policy => Catalog.Source.GetProperty("execution_policy");
    private readonly Func<int, int> _draw = random ?? RandomNumberGenerator.GetInt32;

    public ChangeSoulWeaponLoadoutResponse ChangeLoadout(ulong id, ChangeSoulWeaponLoadoutRequest r) => Execute(id, 97, r, ChangeSoulWeaponLoadoutResponse.Parser);
    public ComposeSoulWeaponResponse Compose(ulong id, ComposeSoulWeaponRequest r) => Execute(id, 98, r, ComposeSoulWeaponResponse.Parser);
    public StrengthenSoulWeaponResponse Strengthen(ulong id, StrengthenSoulWeaponRequest r) => Execute(id, 99, r, StrengthenSoulWeaponResponse.Parser);
    public AdvanceSoulWeaponResponse Advance(ulong id, AdvanceSoulWeaponRequest r) => Execute(id, 100, r, AdvanceSoulWeaponResponse.Parser);
    public StarSoulWeaponResponse Star(ulong id, StarSoulWeaponRequest r) => Execute(id, 101, r, StarSoulWeaponResponse.Parser);
    public ToggleSoulWeaponWashLockResponse SetWashLock(ulong id, ToggleSoulWeaponWashLockRequest r) => Execute(id, 102, r, ToggleSoulWeaponWashLockResponse.Parser);
    public ProposeSoulWeaponWashResponse ProposeWash(ulong id, ProposeSoulWeaponWashRequest r) => Execute(id, 103, r, ProposeSoulWeaponWashResponse.Parser);
    public AcceptSoulWeaponWashResponse ReplaceWash(ulong id, AcceptSoulWeaponWashRequest r) => Execute(id, 104, r, AcceptSoulWeaponWashResponse.Parser);
    public CastSoulWeaponResponse CastSoul(ulong id, CastSoulWeaponRequest r) => Execute(id, 105, r, CastSoulWeaponResponse.Parser);
    public ForgeSoulWeaponResponse Forge(ulong id, ForgeSoulWeaponRequest r) => Execute(id, 106, r, ForgeSoulWeaponResponse.Parser);
    public PurchaseSoulWeaponShopResponse Purchase(ulong id, PurchaseSoulWeaponShopRequest r) => Execute(id, 108, r, PurchaseSoulWeaponShopResponse.Parser);
    public ConfirmSoulWeaponLifecycleResponse ConfirmLifecycle(ulong id, ConfirmSoulWeaponLifecycleRequest r) => Execute(id, 188, r, ConfirmSoulWeaponLifecycleResponse.Parser);

    private T Execute<T>(ulong id, ushort command, IMessage request, MessageParser<T> parser) where T : IMessage<T>
    {
        ValidateRequest(command, request);
        return store.Commit(data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            var at = clock.GetUtcNow();
            var (account, world, _, partners, _) = heroes.ReadRole(data, id, projectionTime: at);
            ValidateInvestments(account, world); RequireOpen(world);
            var key = OperationKey(id, command, request);
            if (data.Operations.TryGetValue(key, out var previous))
            {
                if (previous.RequestSha256 != Hash(request.ToByteArray())) throw Reject(ResultCode.RequestConflict, "魂兵操作标识已用于不同请求。");
                var receipt = ReadReceipt(previous, id, command); var replay = parser.ParseFrom(receipt.Response);
                var mutation = Mutation(replay); Reconcile(mutation, world, true, mutation.ItemStacks.Select(x => x.ItemId).ToArray());
                var current = Items(world).Select(x => x.SoulWeaponInstanceId).ToHashSet();
                foreach (var retired in Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore)).Concat(Items(EnterWorldResponse.Parser.ParseFrom(receipt.WorldAfter)))
                    .Select(x => x.SoulWeaponInstanceId).Distinct().Where(x => !current.Contains(x)))
                    if (!mutation.RemovedSoulWeaponInstanceIds.Contains(retired)) mutation.RemovedSoulWeaponInstanceIds.Add(retired);
                if (replay is ProposeSoulWeaponWashResponse washReplay && request is ProposeSoulWeaponWashRequest { Mode: SoulWeaponWashMode.Auto } washRequest)
                {
                    var session = account.SoulWeaponState!.WashSessions[Convert.ToHexString(washRequest.AutoSessionId.Span)];
                    washReplay.ProcessedTotal = session.Processed; washReplay.Stopped = session.Stopped;
                }
                return replay;
            }
            var before = world.ToByteArray(); var stateBefore = StateBytes(account.SoulWeaponState); var draws = new List<SoulWeaponDraw>();
            int Draw(int upper)
            {
                var value = _draw(upper);
                if (value < 0 || value >= upper) throw new InvalidDataException("Soul-weapon RNG returned an out-of-range result.");
                draws.Add(new(upper, value)); return value;
            }
            var response = Apply(command, request, account, world, at, Draw, data.TicketSigningKey);
            Refresh(world); growth.ApplyFormation(world, partners, HeartMethodService.Context(account, at));
            CompleteWash(command, request, account, world);
            Reconcile(Mutation(response), world, false, EnterWorldResponse.Parser.ParseFrom(before).Inventory.Baseline.Items.Select(x => x.ItemId));
            account.World = world.ToByteArray();
            var receiptAfter = new SoulWeaponReceipt(Version, SoulWeaponSourceCatalog.SourceSha256, SoulWeaponSourceCatalog.PolicySha256, id, command,
                request.ToByteArray(), response.ToByteArray(), before, account.World, stateBefore, StateBytes(account.SoulWeaponState), draws.ToArray(), at.ToUnixTimeMilliseconds());
            var record = new OperationRecord { ReceiptFormat = Version, RequestSha256 = Hash(request.ToByteArray()), Response = JsonSerializer.SerializeToUtf8Bytes(receiptAfter), CommittedAtMs = at.ToUnixTimeMilliseconds() };
            data.Operations.Add(key, record);
            ValidateCommitted(data, record, OperationId(request), id, command);
            store.RegisterFinalReceipt(data, key, record);
            return parser.ParseFrom(response.ToByteArray());
        });
    }

    private static IMessage Apply(ushort command, IMessage request, AccountRecord account, EnterWorldResponse world, DateTimeOffset at, Func<int, int> draw, byte[] signingKey)
    {
        account.SoulWeaponState ??= new() { Version = Version };
        return command switch
        {
            97 => ApplyLoadout(account, world, (ChangeSoulWeaponLoadoutRequest)request),
            98 => ApplyCompose(account, world, (ComposeSoulWeaponRequest)request),
            99 => ApplyStrengthen(account, world, (StrengthenSoulWeaponRequest)request),
            100 => ApplyAdvance(account, world, (AdvanceSoulWeaponRequest)request, draw),
            101 => ApplyStar(account, world, (StarSoulWeaponRequest)request, draw),
            102 => ApplyLock(account, world, (ToggleSoulWeaponWashLockRequest)request),
            103 => ApplyWash(account, world, (ProposeSoulWeaponWashRequest)request, draw),
            104 => ApplyReplace(account, world, (AcceptSoulWeaponWashRequest)request),
            105 => ApplyCast(account, world, (CastSoulWeaponRequest)request, draw),
            106 => ApplyForge(world, (ForgeSoulWeaponRequest)request, draw),
            108 => ApplyPurchase(world, (PurchaseSoulWeaponShopRequest)request),
            188 => ApplyLifecycle(account, world, (ConfirmSoulWeaponLifecycleRequest)request, at, signingKey),
            _ => throw new InvalidDataException("Unsupported soul-weapon mutation command.")
        };
    }
    private static SoulWeaponMutation Mutation(IMessage response) => (SoulWeaponMutation)response.Descriptor.FindFieldByNumber(1).Accessor.GetValue(response);
    private static SoulWeaponDomainBlock Domain(EnterWorldResponse world) => world.SoulWeapons[0];
    private static SoulWeaponInstance[] Items(EnterWorldResponse world) => world.SoulWeapons.SelectMany(x => x.BaselineChunk.SoulWeapons).ToArray();
    private static SoulWeaponInstance Owned(EnterWorldResponse world, ulong id) => Items(world).SingleOrDefault(x => x.SoulWeaponInstanceId == id) ?? throw Reject(ResultCode.SoulWeaponNotFound, "指定魂兵实例不存在。");
    private static SoulWeaponInvestment Investment(AccountRecord account, ulong id) => account.SoulWeaponState!.Investments[id];
    private static void RequireOpen(EnterWorldResponse world)
    { if (world.Profile.Baseline.Role.Level < 85) throw Reject(ResultCode.SoulWeaponFeatureLocked, "魂兵需要角色85级。"); }
    private static uint N(JsonElement row, string key) => row.GetProperty(key).GetUInt32();
    private static uint Fragment(uint definition) => N(Policy.GetProperty("fragment_materials").EnumerateArray().Single(x => N(x, "weapon_definition_id") == definition), "definition_id");
    private static ulong Count(EnterWorldResponse world, uint id) => world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id)?.Quantity ?? 0;
    private static uint CurrencyId(uint type) => type switch { 52 => 2u, 95 => 3u, 58 or 59 or 60 or 61 or 62 => type, _ => throw new InvalidDataException("Unknown soul-weapon source currency " + type) };
    private static ulong Balance(EnterWorldResponse world, uint type) => world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == CurrencyId(type))?.Balance ?? 0;
    private static bool CanPay(EnterWorldResponse world, uint type, uint id, ulong quantity) => (type == 4 ? Count(world, id) : Balance(world, type)) >= quantity;
    private static void Pay(EnterWorldResponse world, uint type, uint id, ulong quantity)
    {
        if (!CanPay(world, type, id, quantity)) throw Reject(type == 4 ? ResultCode.SoulWeaponMaterialNotEnough : ResultCode.SoulWeaponCurrencyNotEnough, $"魂兵需要资源{type}/{id}×{quantity}。");
        if (type == 4)
        {
            var item = world.Inventory.Baseline.Items.Single(x => x.ItemId == id); item.Quantity -= quantity;
            if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
        }
        else world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == CurrencyId(type)).Balance -= quantity;
    }
    private static void Add(EnterWorldResponse world, uint type, uint id, ulong quantity)
    {
        if (quantity == 0) return;
        if (type == 4)
        {
            var item = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id);
            if (item is null) { item = new ItemStack { ItemId = id }; world.Inventory.Baseline.Items.Add(item); }
            item.Quantity = checked(item.Quantity + quantity);
        }
        else
        {
            var item = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == CurrencyId(type));
            if (item is null) { item = new() { CurrencyId = CurrencyId(type) }; world.Wallet.Baseline.Currencies.Add(item); }
            item.Balance = checked(item.Balance + quantity);
        }
    }
    private static void PayCultivation(AccountRecord account, EnterWorldResponse world, SoulWeaponInstance item, string kind, uint type, uint id, ulong quantity)
    { Pay(world, type, id, quantity); RecordCost(account, item, kind, type, id, quantity); }
    private static void RecordCost(AccountRecord account, SoulWeaponInstance item, string kind, uint type, uint id, ulong quantity)
    {
        var costs = Investment(account, item.SoulWeaponInstanceId).Costs; var index = costs.FindIndex(x => x.Kind == kind && x.RewardType == type && x.DefinitionId == id);
        if (index < 0) costs.Add(new(kind, type, id, quantity));
        else costs[index] = costs[index] with { Quantity = checked(costs[index].Quantity + quantity) };
    }
    private static void Refresh(EnterWorldResponse world)
    { foreach (var item in Items(world)) Catalog.Apply(item); ResourceRecovery.AfterMutation(world); }
    private static void Reconcile(SoulWeaponMutation mutation, EnterWorldResponse world, bool replay, IEnumerable<uint> previousItems)
    {
        var ids = previousItems.Concat(world.Inventory.Baseline.Items.Select(x => x.ItemId)).Distinct().Order().ToArray();
        mutation.SoulWeaponUpserts.Clear(); mutation.SoulWeaponUpserts.Add(Items(world).Select(x => x.Clone()));
        mutation.ItemStacks.Clear(); mutation.ItemStacks.Add(ids.Select(id => new ItemStack { ItemId = id, Quantity = Count(world, id) }));
        mutation.CurrencyBalances.Clear(); mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => x.Clone()));
        mutation.AffectedHeroes.Clear(); mutation.AffectedHeroes.Add(world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).Select(x => x.Clone()));
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower; mutation.ForgeState = Domain(world).ForgeState.Clone();
        mutation.ShopPurchases.Clear(); mutation.ShopPurchases.Add(Domain(world).ShopPurchases.OrderBy(x => x.OfferId).Select(x => x.Clone())); mutation.Replayed = replay;
    }
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static byte[] StateBytes(SoulWeaponState? state) => JsonSerializer.SerializeToUtf8Bytes(state);
    private static string Fingerprint(AccountRecord account, SoulWeaponInstance item) => Hash(item.ToByteArray().Concat(JsonSerializer.SerializeToUtf8Bytes(Investment(account, item.SoulWeaponInstanceId))).ToArray());
    private static ByteString OperationId(IMessage request) => (ByteString)request.Descriptor.FindFieldByNumber(1).Accessor.GetValue(request);
    private static string OperationKey(ulong id, ushort command, IMessage request) => $"{id}/{command}/{Convert.ToHexString(OperationId(request).Span)}";
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
