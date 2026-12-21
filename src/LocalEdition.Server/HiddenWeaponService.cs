using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.HiddenWeapon.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class HiddenWeaponAccountState
{
    public string Version { get; set; } = HiddenWeaponSourceCatalog.Version;
    public string SourceSha256 { get; set; } = HiddenWeaponSourceCatalog.SourceSha256;
    public ulong NextInstanceId { get; set; } = 1;
    public Dictionary<ulong, HiddenWeaponInvestment> Investments { get; set; } = [];
}
public sealed record HiddenWeaponPaidStep(string Kind, uint Before, uint After, string OperationId, IReadOnlyList<HiddenWeaponPaidResource> Costs);
public sealed record HiddenWeaponPaidResource(uint Type, uint DefinitionId, ulong Quantity);
public sealed class HiddenWeaponInvestment
{
    public uint BaseDefinitionId { get; set; }
    public string OriginOperationId { get; set; } = "";
    public string CurrentSha256 { get; set; } = "";
    public List<HiddenWeaponPaidStep> Steps { get; set; } = [];
}
public sealed record HiddenWeaponReceipt(string Version, string SourceSha256, ulong AccountId, ushort Command,
    byte[] Request, byte[] Response, byte[] WorldBefore, byte[] PartnersBefore,
    HiddenWeaponAccountState? StateBefore, HiddenWeaponAccountState StateAfter, uint BusinessDay,
    string BattleSourceSha256, string ExecutionPolicySha256, string? FormationContextVersion = null,
    HeartMethodProgress? HeartMethodBefore = null, long? HeartMethodAtSeconds = null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]SoulCoreCombatContext? SoulCoreBefore=null,
    [property:JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)]TitleCombatContext? TitleBefore=null);

public sealed class HiddenWeaponService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public const string HeartContextReceiptFormat = "personal-hidden-weapon-v2-heart-context";
    public const string CoreContextReceiptFormat="personal-hidden-weapon-v3-core-context";
    public const string FormationContextVersion = "formation-heart-context-v1";
    public static bool IsReceiptFormat(string? format) => format is HiddenWeaponSourceCatalog.Version or HeartContextReceiptFormat or CoreContextReceiptFormat;
    private readonly HiddenWeaponSourceCatalog catalog = new();
    private const int LifecycleProofCapacity = 512;
    private readonly object lifecycleProofGate = new();
    private readonly Dictionary<(string Key,string ReceiptSha,string TicketSha), ulong[]> lifecycleProofs = new();
    private readonly Dictionary<ulong, LifecycleAggregate> lifecycleAggregates = new();
    private readonly ConditionalWeakTable<SaveData, CommittedLifecycleHistory> committedLifecycle = new();
    private sealed record LifecycleAggregate(FormationReceiptAuthority Authority, string TicketSha, LegacyFormationReceipt[] Receipts, ulong[] Removals);

    // Used only after authenticating the store's exact committed root, under its gate. Drafts prove their own history.
    private sealed class CommittedLifecycleHistory(SaveData data)
    {
        internal readonly IReadOnlyDictionary<string, IReadOnlyList<string>> KeysByOwner =
            ActivityReceiptReadIndex.PublishedHiddenLifecycleKeys(data);
        private readonly Dictionary<string, LegacyFormationReceipt> signedRecovery = data.FormationReceiptAudit!.LegacyReceipts
            .Concat(data.FormationReceiptAudit.CurrentReceipts).Where(row => row.Command == 80)
            .ToDictionary(row => row.OperationKey, StringComparer.Ordinal);
        internal readonly Dictionary<ulong,ulong[]> RemovalsByOwner = new();

        internal LegacyFormationReceipt[]? Authenticate(string[] keys, ulong owner)
        {
            var receipts = new LegacyFormationReceipt[keys.Length];
            for (var i = 0; i < keys.Length; i++)
            {
                if (!signedRecovery.TryGetValue(keys[i], out var receipt) || receipt.AccountId != owner) return null;
                receipts[i] = receipt;
            }
            return receipts;
        }
    }
    private sealed record LifecyclePreview(string Version, string SourceSha256, ulong AccountId, HiddenWeaponLifecycleKind Kind,
        ulong[] InstanceIds, long ExpiresAtMs, string StateSha256, HiddenWeaponPaidResource[] Refunds, HiddenWeaponPaidResource[] Costs);

    public GetHiddenWeaponMasteryResponse GetMastery(ulong accountId)
    {
        var (data, equipmentKeys) = store.ReadBattleHistory(accountId);
        var (account, world, _, _, _) = heroes.ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
        ValidateState(account, world, catalog);
        if (world.Profile.Baseline.Role.Level < catalog.Source.FeatureGates.FeatureLevel) throw Reject(ResultCode.HiddenWeaponFeatureLocked, "暗器在玩家20级开放。");
        var guards = Loadouts(world).Where(row => row.Mode == HiddenWeaponLoadoutMode.Guard).OrderBy(row => row.Position).ToArray();
        var result = new GetHiddenWeaponMasteryResponse { GuardCount = checked((uint)guards.Length) };
        foreach (var row in catalog.Source.LevelRules.Where(row => row.MasteryBreakthrough).OrderBy(row => row.UpgradePath).ThenBy(row => row.Level))
        {
            var values = new Dictionary<string, decimal>(); HiddenWeaponSourceCatalog.Add(values, row.MasteryStepAttributes);
            result.Paths.Add(new HiddenWeaponMasteryPath
            {
                UpgradePath = row.UpgradePath, MinimumLevel = row.Level, MasteryLevel = row.MasteryLevel,
                MasteryBreakText = row.MasteryBreakText,
                FlatAttributes = { new[] { "atk", "maxhp", "def", "mdef" }.Select(key => checked((ulong)values.GetValueOrDefault(key))) },
                DamageAddBasisPoints = checked((uint)(values["damadd"] * 10000m))
            });
        }
        var discovered = world.HiddenWeapons[0].DiscoveredDefinitionIds.ToHashSet();
        result.Sets.Add(catalog.Source.Sets.Select(set => new HiddenWeaponSetState { SetId = set.SetId,
            Active = catalog.Source.Definitions.Where(row => row.SetId == set.SetId).All(row => discovered.Contains(row.DefinitionId)) }));
        var formation = world.Formation.Baseline.Formations.Single();
        foreach (var guard in guards)
        {
            var heroId = formation.MainHeroInstanceIds[checked((int)guard.Position - 1)];
            if (heroId == 0) continue; // A positional slot without a current hero has no applied owner attributes.
            result.Guards.Add(ProjectGuard(world, guard, heroId, catalog, growth).Stats);
        }
        return result;
    }
    internal static (HiddenWeaponInstance Item, HiddenWeaponGuardProjection Stats) ProjectGuard(
        EnterWorldResponse world, HiddenWeaponLoadout guard, ulong heroId, HiddenWeaponSourceCatalog catalog, HeroGrowth growth)
    {
        var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == heroId);
        var item = RequireItem(world, guard.HiddenWeaponInstanceId); var bonus = growth.Promotion.GetAttributes(hero).HiddenWeaponGuardBonus;
        var attributes = catalog.GuardAttributes(item, bonus);
        return (item, new HiddenWeaponGuardProjection
        {
            Position = guard.Position, HeroInstanceId = heroId, HiddenWeaponInstanceId = item.HiddenWeaponInstanceId,
            Attack = Whole(attributes["atk"]), Health = Whole(attributes["maxhp"]), PhysicalDefense = Whole(attributes["def"]), MagicDefense = Whole(attributes["mdef"]),
            GuardBonusBasisPoints = checked(item.Attributes.GuardBonusBasisPoints + (uint)(bonus * 10000m))
        });
    }

    public ComposeHiddenWeaponResponse Compose(ulong accountId, ComposeHiddenWeaponRequest request)
    {
        Operation(request.OperationId);
        if (request.HiddenWeaponDefinitionId is < 70001 or > 70008 || request.Count is 0 or > 250)
            throw Reject(ResultCode.BadPayload, "暗器合成需要原始八种配方和1～250数量；进化形态不能独立合成。");
        return Mutate<ComposeHiddenWeaponResponse>(accountId, 74, request, request.OperationId);
    }

    public AdvanceHiddenWeaponStageResponse Advance(ulong accountId, AdvanceHiddenWeaponStageRequest request)
    {
        Operation(request.OperationId);
        if (request.HiddenWeaponInstanceId == 0) throw Reject(ResultCode.BadPayload, "暗器进阶需要实际持有实例。");
        return Mutate<AdvanceHiddenWeaponStageResponse>(accountId, 76, request, request.OperationId);
    }
    public StrengthenHiddenWeaponResponse Strengthen(ulong accountId, StrengthenHiddenWeaponRequest request)
    {
        Operation(request.ActionId);
        if (request.HiddenWeaponInstanceId == 0 || request.DesiredTotal is 0 or > 401 || !request.Seal)
            throw Reject(ResultCode.BadPayload, "暗器强化需要实际实例、1～401完整次数和Seal=true。");
        return Mutate<StrengthenHiddenWeaponResponse>(accountId, 75, request, request.ActionId);
    }

    public ChangeHiddenWeaponLoadoutResponse ChangeLoadout(ulong accountId, ChangeHiddenWeaponLoadoutRequest request)
    {
        Operation(request.OperationId);
        if (request.Mode is not (HiddenWeaponLoadoutMode.Guard or HiddenWeaponLoadoutMode.Battle) ||
            request.Mode == HiddenWeaponLoadoutMode.Guard && request.Position is < 1 or > 6 ||
            request.Mode == HiddenWeaponLoadoutMode.Battle && request.Position != 7)
            throw Reject(ResultCode.BadPayload, "暗器护佑位置为1～6，出战位置为7；实例0表示卸下该位置。");
        return Mutate<ChangeHiddenWeaponLoadoutResponse>(accountId, 77, request, request.OperationId);
    }

    public PurchaseHiddenWeaponAncientShopResponse Purchase(ulong accountId, PurchaseHiddenWeaponAncientShopRequest request)
    {
        Operation(request.OperationId);
        if (request.Count == 0 || !catalog.Source.AncientShop.Any(row => row.ProductId == request.ProductId))
            throw Reject(ResultCode.BadPayload, "远古商店需要原始商品和正数购买数量。");
        return Mutate<PurchaseHiddenWeaponAncientShopResponse>(accountId, 81, request, request.OperationId);
    }

    public PreviewHiddenWeaponLifecycleResponse PreviewLifecycle(ulong accountId, PreviewHiddenWeaponLifecycleRequest request)
    {
        if (request.Kind is not (HiddenWeaponLifecycleKind.Recycle or HiddenWeaponLifecycleKind.Rebirth) || request.HiddenWeaponInstanceIds.Count is 0 or > 5 ||
            request.Kind == HiddenWeaponLifecycleKind.Rebirth && request.HiddenWeaponInstanceIds.Count != 1 ||
            request.HiddenWeaponInstanceIds.Distinct().Count() != request.HiddenWeaponInstanceIds.Count)
            throw Reject(ResultCode.BadPayload, "分解须选1～5件不重复暗器，重生须选1件。");
        var (data, equipmentKeys) = store.ReadBattleHistory(accountId);
        var (account, world, _, _, _) = heroes.ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
        if (world.Profile.Baseline.Role.Level < catalog.Source.FeatureGates.FeatureLevel) throw Reject(ResultCode.UnsupportedCommand, "暗器在玩家20级开放。");
        ValidateState(account, world, catalog);
        var ids = request.HiddenWeaponInstanceIds.Order().ToArray();
        var refunds = Refunds(world, account.HiddenWeaponState!, ids, request.Kind);
        var costs = RecoveryCosts(request.Kind);
        var preview = new LifecyclePreview(HiddenWeaponSourceCatalog.Version, HiddenWeaponSourceCatalog.SourceSha256, accountId, request.Kind, ids,
            clock.GetUtcNow().AddSeconds(catalog.Source.Recovery.PreviewTtlSeconds).ToUnixTimeMilliseconds(), Fingerprint(world, account.HiddenWeaponState!, ids), refunds, costs);
        var payload = JsonSerializer.SerializeToUtf8Bytes(preview);
        return new PreviewHiddenWeaponLifecycleResponse
        {
            PreviewToken = ByteString.CopyFrom(payload.Concat(HMACSHA256.HashData(data.TicketSigningKey, payload)).ToArray()),
            ExpiresAtMs = checked((ulong)preview.ExpiresAtMs), Refunds = { refunds.Select(Summary) }, Costs = { costs.Select(Summary) }
        };
    }

    public ConfirmHiddenWeaponLifecycleResponse ConfirmLifecycle(ulong accountId, ConfirmHiddenWeaponLifecycleRequest request)
    {
        Operation(request.OperationId);
        if (request.Kind is not (HiddenWeaponLifecycleKind.Recycle or HiddenWeaponLifecycleKind.Rebirth) || request.PreviewToken.Length <= 32)
            throw Reject(ResultCode.BadPayload, "暗器回收需要类型和签名预览。");
        return Mutate<ConfirmHiddenWeaponLifecycleResponse>(accountId, 80, request, request.OperationId);
    }

    private T Mutate<T>(ulong accountId, ushort command, IMessage request, ByteString id) where T : class, IMessage<T>, new()
    {
        var key = $"{accountId}/{command}/{Convert.ToHexString(id.Span)}";
        var hash = Hash(request.ToByteArray());
        return store.ResolveHiddenWeaponMutation<T>(accountId,
            (data, equipmentKeys) => Replay(data, equipmentKeys, committedRoot: true), (data, equipmentKeys) =>
        {
            if (Replay(data, equipmentKeys, committedRoot: false) is { } replay) return (replay, null);
            FormationReceiptPolicy.RequireCurrent(data);
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, committedEquipmentKeys: equipmentKeys);
            ValidateState(account, world, catalog);
            if (world.Profile.Baseline.Role.Level < catalog.Source.FeatureGates.FeatureLevel)
                throw Reject(ResultCode.UnsupportedCommand, "暗器在玩家20级开放。");
            var at = clock.GetUtcNow();
            var heartBefore = account.HeartMethods is null ? null : JsonSerializer.Deserialize<HeartMethodProgress>(JsonSerializer.SerializeToUtf8Bytes(account.HeartMethods))!;
            var coreBefore = SoulCoreService.CombatContext(account.SoulCore);
            var titleBefore = TitleEffects.Capture(account,world,at);
            NightMarketBuffEffects.Evaluate(world, at);
            var context = HeartMethodService.Context(heartBefore,at,coreBefore,titleBefore);
            growth.ApplyFormation(world, partners, context);
            // Formation rebuild changes the power projection, not the already checked weapon inventory and paid ledger.
            ValidatePowerProjection(world,Items(world),Loadouts(world));
            var sourceWorld = world.Clone(); var sourcePartners = partners.Clone();
            var before = sourceWorld.ToByteArray(); var beforePartners = sourcePartners.ToByteArray();
            var beforeState = Copy(account.HiddenWeaponState);
            var state = account.HiddenWeaponState ??= new HiddenWeaponAccountState();
            if (command == 80)
            {
                var confirmation = (ConfirmHiddenWeaponLifecycleRequest)request;
                var preview = ReadPreview(confirmation.PreviewToken, data.TicketSigningKey);
                if (preview.AccountId != accountId || preview.Kind != confirmation.Kind || preview.ExpiresAtMs <= at.ToUnixTimeMilliseconds())
                    throw Reject(ResultCode.RequestConflict, "暗器预览归属、类型或有效期不匹配。");
            }
            var day = BusinessDay(at);
            var response = (T)Apply(command, request, id, world, partners, state, day, context);
            var exactWorld = account.World = world.ToByteArray();
            var receipt = new HiddenWeaponReceipt(HiddenWeaponSourceCatalog.Version, HiddenWeaponSourceCatalog.SourceSha256,
                accountId, command, request.ToByteArray(), response.ToByteArray(), before, beforePartners, beforeState, Copy(state)!, day,
                HiddenWeaponBattleCatalog.SourceSha256, HiddenWeaponBattleCatalog.PolicySha256, account.SoulCore is null?FormationContextVersion:SoulCoreService.FormationContextVersion, heartBefore, at.ToUnixTimeSeconds(),coreBefore,titleBefore);
            data.Operations.Add(key, new OperationRecord
            {
                ReceiptFormat = account.SoulCore is null?HeartContextReceiptFormat:CoreContextReceiptFormat, HiddenWeaponRuleVersion = HiddenWeaponSourceCatalog.Version,
                HiddenWeaponSourceSha256 = HiddenWeaponSourceCatalog.SourceSha256,
                HiddenWeaponBattleSourceSha256 = HiddenWeaponBattleCatalog.SourceSha256, HiddenWeaponPolicySha256 = HiddenWeaponBattleCatalog.PolicySha256, RequestSha256 = hash,
                Response=JsonSerializer.SerializeToUtf8Bytes(receipt),TitleContext=receipt.TitleBefore,CommittedAtMs = at.ToUnixTimeMilliseconds()
            });
            var committed = data.Operations[key];
            FormationReceiptPolicy.AddCurrent(data,key,committed);
            Action? rememberRemoval = command == 80
                ? () => RememberRemoval(key, committed, Hash(data.TicketSigningKey), Mutation(response).RemovedHiddenWeaponInstanceIds.ToArray())
                : null;
            return (response, new HiddenWeaponProof(
                () => ValidateSourceApplication(receipt, sourceWorld, sourcePartners, SourceContext(receipt), exactWorld),
                rememberRemoval));
        });

        T? Replay(SaveData data, IReadOnlyList<string> equipmentKeys, bool committedRoot)
        {
            if (!data.Operations.TryGetValue(key, out var committed)) return null;
            FormationReceiptPolicy.RequireCurrent(data);
            if (committed.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "暗器操作ID已用于不同参数。");
            var (account, world, _, _, _) = heroes.ReadRole(data, accountId,
                committedEquipmentKeys: equipmentKeys);
            ValidateState(account, world, catalog);
            var saved = ReadCommittedAfterRegistry(data, committed, id, command, accountId, data.TicketSigningKey);
            ValidateSourceReceipt(saved);
            var replay = new MessageParser<T>(() => new T()).ParseFrom(saved.Response);
            var replayMutation = Mutation(replay);
            var currentRemoval = command == 80 ? replayMutation.RemovedHiddenWeaponInstanceIds.ToArray() : [];
            Reconcile(replayMutation, world);
            var removals = LifecycleRemovals(data, accountId, key, currentRemoval, committedRoot);
            var currentlyOwned = replayMutation.HiddenWeaponUpserts.Select(row => row.HiddenWeaponInstanceId).ToHashSet();
            replayMutation.RemovedHiddenWeaponInstanceIds.Clear();
            replayMutation.RemovedHiddenWeaponInstanceIds.Add(removals.Where(removedId => !currentlyOwned.Contains(removedId)));
            replayMutation.Replayed = true;
            return replay;
        }
    }

    private ulong[] LifecycleRemovals(SaveData data, ulong account, string currentKey, ulong[] currentRemoval, bool committedRoot)
    {
        var owner = account.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var prefix = $"{owner}/80/";
        var index = committedRoot ? committedLifecycle.GetValue(data, root => new(root)) : null;
        if (index is not null && index.RemovalsByOwner.TryGetValue(account, out var existing)) return existing;

        var keys = (index is null
            ? data.Operations.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            : index.KeysByOwner.GetValueOrDefault(owner) ?? []).ToArray();
        if (keys.Length == 0)
        {
            if (index is not null) lifecycleAggregates.Remove(account);
            return [];
        }
        var ticketHash = Hash(data.TicketSigningKey);
        var receipts = index?.Authenticate(keys, account);
        var authority = receipts is { Length: > 0 } ? data.FormationReceiptAuthority : null;
        ulong[] provedRemovals = [];
        var provedCount = 0;
        if (receipts is not null && authority is not null && lifecycleAggregates.TryGetValue(account, out var previous) &&
            ReferenceEquals(previous.Authority, authority) && previous.TicketSha == ticketHash && receipts.AsSpan().StartsWith(previous.Receipts))
        {
            if (receipts.Length == previous.Receipts.Length)
            {
                index!.RemovalsByOwner.Add(account, previous.Removals);
                return previous.Removals;
            }
            provedCount = previous.Receipts.Length;
            provedRemovals = previous.Removals;
        }
        var removals = provedRemovals.Concat(keys.Skip(provedCount).SelectMany((key, offset) => key == currentKey ? currentRemoval :
                VerifiedRemoval(data, key, data.Operations[key], account, ticketHash, receipts?[provedCount + offset].RecordSha256)))
            .Distinct().Order().ToArray();
        index?.RemovalsByOwner.Add(account, removals);
        if (authority is not null)
            lifecycleAggregates[account] = new(authority, ticketHash, receipts!, removals);
        else if (index is not null)
            lifecycleAggregates.Remove(account);
        return removals;
    }

    private ulong[] VerifiedRemoval(SaveData data, string key, OperationRecord operation, ulong owner, string ticketHash, string? authenticatedHash)
    {
        // Formation already hashed this signed record; unproved entries still go through the original exact hash/receipt path.
        var identity = (key, authenticatedHash ?? FormationReceiptPolicy.RecordHash(operation), ticketHash);
        lock (lifecycleProofGate)
            if (lifecycleProofs.TryGetValue(identity, out var known)) return known;
        var parts = key.Split('/');
        var receipt = ReadCommittedAfterRegistry(data, operation, ByteString.CopyFrom(Convert.FromHexString(parts[2])), 80, owner, data.TicketSigningKey);
        ValidateSourceReceipt(receipt);
        var removed = ConfirmHiddenWeaponLifecycleResponse.Parser.ParseFrom(receipt.Response).Mutation.RemovedHiddenWeaponInstanceIds.ToArray();
        RememberRemoval(identity, removed);
        return removed;
    }

    private void RememberRemoval(string key, OperationRecord operation, string ticketHash, ulong[] removed) =>
        RememberRemoval((key, FormationReceiptPolicy.RecordHash(operation), ticketHash), removed);

    private void RememberRemoval((string Key,string ReceiptSha,string TicketSha) identity, ulong[] removed)
    {
        lock (lifecycleProofGate)
            if (lifecycleProofs.Count < LifecycleProofCapacity) lifecycleProofs.TryAdd(identity, removed);
    }

    private IMessage Apply(ushort command, IMessage request, ByteString id, EnterWorldResponse world,
        GetPartnerDevelopmentStateResponse partners, HiddenWeaponAccountState state, uint day, HeartMethodContext? heartMethods,
        ReadOnlySpan<byte> exactValidatedWorld = default)
    {
        var mutation = new HiddenWeaponMutation();
        IMessage response;
        switch (command)
        {
            case 74:
                var compose = (ComposeHiddenWeaponRequest)request;
                var definition = catalog.Definition(compose.HiddenWeaponDefinitionId);
                if (Items(world).Count() + compose.Count > 250) throw Reject(ResultCode.ItemResourceAtLimit, "暗器背包已达原始250上限。");
                Spend(world, mutation, [new(4, definition.FragmentItemId, checked(definition.FragmentComposeCount * (ulong)compose.Count))]);
                for (uint i = 0; i < compose.Count; i++)
                {
                    var item = catalog.Create(definition.DefinitionId, state.NextInstanceId++);
                    world.HiddenWeapons[0].BaselineChunk.HiddenWeapons.Add(item); mutation.HiddenWeaponUpserts.Add(item);
                    state.Investments.Add(item.HiddenWeaponInstanceId, new HiddenWeaponInvestment
                    {
                        BaseDefinitionId = definition.DefinitionId, OriginOperationId = Convert.ToHexString(id.Span), CurrentSha256 = Hash(item.ToByteArray())
                    });
                    Discover(world, definition.DefinitionId);
                }
                response = new ComposeHiddenWeaponResponse { Mutation = mutation }; break;
            case 76:
                var advance = (AdvanceHiddenWeaponStageRequest)request; var target = RequireItem(world, advance.HiddenWeaponInstanceId);
                var path = catalog.Definition(target.HiddenWeaponDefinitionId).UpgradePath;
                if (target.Stage == catalog.MaximumStage(path)) throw Reject(ResultCode.BadPayload, "暗器已达原始进阶上限。");
                var next = catalog.Stage(path, target.Stage + 1); var costs = Costs(next.Costs, target.HiddenWeaponDefinitionId);
                Spend(world, mutation, costs);
                state.Investments[target.HiddenWeaponInstanceId].Steps.Add(new("stage", target.Stage, target.Stage + 1, Convert.ToHexString(id.Span), costs));
                response = new AdvanceHiddenWeaponStageResponse { Mutation = mutation, BeforeStage = target.Stage, AfterStage = ++target.Stage };
                Discover(world, HiddenWeaponSourceCatalog.EffectiveId(target.HiddenWeaponDefinitionId, target.Stage));
                mutation.HiddenWeaponUpserts.Add(target); break;
            case 75:
                var strengthen = (StrengthenHiddenWeaponRequest)request; var strengthened = RequireItem(world, strengthen.HiddenWeaponInstanceId);
                if ((ulong)strengthened.Level + strengthen.DesiredTotal > 401) throw Reject(ResultCode.HiddenWeaponMaxed, "完整强化批次超过原始401内部等级上限。");
                var levelPath = catalog.Definition(strengthened.HiddenWeaponDefinitionId).UpgradePath;
                var rows = Enumerable.Range(1, checked((int)strengthen.DesiredTotal)).Select(offset => catalog.Level(levelPath, checked(strengthened.Level + (uint)offset))).ToArray();
                foreach (var row in rows)
                {
                    var beforeLevel = row.Level - 1; var roleLevel = world.Profile.Baseline.Role.Level;
                    if (row.MasteryBreakthrough ? roleLevel < row.MasteryLevel * 5 : beforeLevel - beforeLevel / 11 >= roleLevel / 5 * 10 + 10)
                        throw Reject(ResultCode.HiddenWeaponFeatureLocked, "完整强化批次中的原始角色等级门槛未达到。");
                }
                var stepCosts = rows.Select(row => Costs(row.Costs, strengthened.HiddenWeaponDefinitionId)).ToArray();
                Spend(world, mutation, stepCosts.SelectMany(step => step));
                var steps = state.Investments[strengthened.HiddenWeaponInstanceId].Steps;
                var operationHex = Convert.ToHexString(id.Span);
                for (var i = 0; i < rows.Length; i++) steps.Add(new("level", rows[i].Level - 1, rows[i].Level, operationHex, stepCosts[i]));
                strengthened.Level = checked(strengthened.Level + strengthen.DesiredTotal); mutation.HiddenWeaponUpserts.Add(strengthened);
                response = new StrengthenHiddenWeaponResponse { Mutation = mutation, ActionId = strengthen.ActionId, ProcessedTotal = strengthen.DesiredTotal,
                    AppliedTotal = strengthen.DesiredTotal, LevelGain = strengthen.DesiredTotal, BreakthroughCount = checked((uint)rows.Count(row => row.MasteryBreakthrough)),
                    SealedTotal = strengthen.DesiredTotal, ActionStatus = strengthened.Level == 401 ? HiddenWeaponActionStatus.Terminal : HiddenWeaponActionStatus.Sealed, TargetMaxed = strengthened.Level == 401 }; break;
            case 77:
                var loadout = (ChangeHiddenWeaponLoadoutRequest)request;
                if (loadout.Mode == HiddenWeaponLoadoutMode.Guard && world.Profile.Baseline.Role.Level < catalog.Source.FeatureGates.GuardLevel)
                    throw Reject(ResultCode.UnsupportedCommand, "暗器护佑在玩家40级开放。");
                if (loadout.HiddenWeaponInstanceId != 0)
                {
                    var selected = RequireItem(world, loadout.HiddenWeaponInstanceId);
                    if (Loadouts(world).Any(row => row.HiddenWeaponInstanceId == loadout.HiddenWeaponInstanceId && row.Position != loadout.Position))
                        throw Reject(ResultCode.BadPayload, "该暗器已在其他位置，必须先卸下。");
                    if (loadout.Mode == HiddenWeaponLoadoutMode.Guard && Loadouts(world).Any(row => row.Mode == HiddenWeaponLoadoutMode.Guard && row.Position != loadout.Position &&
                        RequireItem(world, row.HiddenWeaponInstanceId).HiddenWeaponDefinitionId == selected.HiddenWeaponDefinitionId))
                        throw Reject(ResultCode.BadPayload, "同一暗器家族不能重复护佑。");
                }
                var previous = Loadouts(world).SingleOrDefault(row => row.Position == loadout.Position);
                if (previous is not null) world.HiddenWeapons[0].Loadouts.Remove(previous);
                if (loadout.HiddenWeaponInstanceId != 0) world.HiddenWeapons[0].Loadouts.Add(new HiddenWeaponLoadout
                { Position = loadout.Position, Mode = loadout.Mode, HiddenWeaponInstanceId = loadout.HiddenWeaponInstanceId });
                response = new ChangeHiddenWeaponLoadoutResponse { Mutation = mutation }; break;
            case 81:
                var purchase = (PurchaseHiddenWeaponAncientShopRequest)request; var offer = catalog.Source.AncientShop.Single(row => row.ProductId == purchase.ProductId);
                if (world.Profile.Baseline.Role.Level < offer.RequiredLevel) throw Reject(ResultCode.UnsupportedCommand, "角色等级未达到原始商品要求。");
                var bought = world.HiddenWeapons.SelectMany(block => block.AncientShopPurchases).SingleOrDefault(row => row.ProductId == offer.ProductId);
                if (bought is null)
                { bought = new HiddenWeaponShopPurchaseState { ProductId = offer.ProductId, BusinessDay = day }; world.HiddenWeapons[0].AncientShopPurchases.Add(bought); }
                if (bought.BusinessDay != day) { bought.BusinessDay = day; bought.DailyPurchased = 0; }
                if (offer.DailyLimit != 0 && (ulong)bought.DailyPurchased + purchase.Count > offer.DailyLimit ||
                    offer.LifetimeLimit != 0 && (ulong)bought.TotalPurchased + purchase.Count > offer.LifetimeLimit)
                    throw Reject(ResultCode.BadPayload, "购买数量超过原始每日或累计限次。");
                Spend(world, mutation, offer.Costs.Select(row => new HiddenWeaponPaidResource(row.RewardType, row.DefinitionId, checked(row.Quantity * purchase.Count))).ToArray());
                var reward = new HiddenWeaponPaidResource(offer.RewardType, offer.RewardDefinitionId, checked(offer.RewardQuantity * purchase.Count));
                Grant(world, mutation, [reward]); bought.DailyPurchased = checked(bought.DailyPurchased + purchase.Count); bought.TotalPurchased = checked(bought.TotalPurchased + purchase.Count);
                response = new PurchaseHiddenWeaponAncientShopResponse { Mutation = mutation, Rewards = { Summary(reward) } }; break;
            case 80:
                var confirm = (ConfirmHiddenWeaponLifecycleRequest)request; var preview = ReadPreview(confirm.PreviewToken);
                if (preview.Kind != confirm.Kind || preview.StateSha256 != Fingerprint(world, state, preview.InstanceIds))
                    throw Reject(ResultCode.RequestConflict, "暗器实例、真实投入或佩戴状态已改变，请重新预览。");
                var refunds = Refunds(world, state, preview.InstanceIds, confirm.Kind); var lifecycleCosts = RecoveryCosts(confirm.Kind);
                if (!preview.Refunds.SequenceEqual(refunds) || !preview.Costs.SequenceEqual(lifecycleCosts))
                    throw new InvalidDataException("Frozen hidden-weapon recovery does not match exact source/material refunds.");
                Spend(world, mutation, lifecycleCosts);
                foreach (var instanceId in preview.InstanceIds)
                {
                    var removed = RequireItem(world, instanceId);
                    world.HiddenWeapons.Single(block => block.BaselineChunk.HiddenWeapons.Contains(removed)).BaselineChunk.HiddenWeapons.Remove(removed);
                    state.Investments.Remove(instanceId); mutation.RemovedHiddenWeaponInstanceIds.Add(instanceId);
                }
                Grant(world, mutation, refunds);
                response = new ConfirmHiddenWeaponLifecycleResponse { Mutation = mutation, Refunds = { refunds.Select(Summary) }, Costs = { lifecycleCosts.Select(Summary) } }; break;
            default: throw new InvalidDataException("Unimplemented hidden-weapon command reached its source executor.");
        }
        foreach (var item in mutation.HiddenWeaponUpserts) { catalog.Apply(item); state.Investments[item.HiddenWeaponInstanceId].CurrentSha256 = Hash(item.ToByteArray()); }
        growth.ApplyFormation(world, partners, heartMethods); Reconcile(mutation, world);
        if (exactValidatedWorld.IsEmpty) ValidateState(state, world, catalog);
        else if (!world.ToByteArray().AsSpan().SequenceEqual(exactValidatedWorld))
            throw new InvalidDataException("Hidden-weapon independent source application differs from the exact validated full world.");
        return response;
    }

    private HiddenWeaponPaidResource[] Costs(IEnumerable<HiddenWeaponResourceCost> costs, uint id) => costs.Select(cost => new HiddenWeaponPaidResource(
        cost.RewardType, cost.RewardType == 4 && cost.DefinitionId == 0 ? catalog.Definition(id).FragmentItemId : cost.DefinitionId, cost.Quantity)).ToArray();
    private static uint Currency(uint type) => type switch { 52 => 2, 95 => 3, 75 => 75, _ => throw new InvalidDataException("Unknown hidden-weapon currency type.") };
    private static void Spend(EnterWorldResponse world, HiddenWeaponMutation mutation, IEnumerable<HiddenWeaponPaidResource> values)
    {
        var costs = values.GroupBy(row => (row.Type, row.DefinitionId)).Select(group => new HiddenWeaponPaidResource(group.Key.Type, group.Key.DefinitionId, group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)))).ToArray();
        foreach (var cost in costs)
        {
            if (cost.Type == 4)
            {
                var available = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == cost.DefinitionId)?.Quantity ?? 0;
                if (available < cost.Quantity) throw Reject(ResultCode.HiddenWeaponMaterialNotEnough, $"暗器需要物品{cost.DefinitionId}×{cost.Quantity}。");
            }
            else
            {
                var available = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == Currency(cost.Type))?.Balance ?? 0;
                if (available < cost.Quantity) throw Reject(ResultCode.HiddenWeaponCurrencyNotEnough, $"暗器需要货币类型{cost.Type}×{cost.Quantity}。");
            }
        }
        foreach (var cost in costs)
        {
            if (cost.Type == 4)
            {
                var stack = world.Inventory.Baseline.Items.Single(row => row.ItemId == cost.DefinitionId);
                stack.Quantity -= cost.Quantity; PatchItem(mutation, stack.ItemId);
                if (stack.Quantity == 0) world.Inventory.Baseline.Items.Remove(stack);
            }
            else
            {
                var wallet = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == Currency(cost.Type));
                wallet.Balance -= cost.Quantity; PatchCurrency(mutation, wallet.CurrencyId);
            }
        }
    }
    private static void Grant(EnterWorldResponse world, HiddenWeaponMutation mutation, IEnumerable<HiddenWeaponPaidResource> values)
    {
        foreach (var reward in values)
        {
            if (reward.Type == 4)
            {
                var stack = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == reward.DefinitionId);
                if (stack is null) { stack = new ItemStack { ItemId = reward.DefinitionId }; world.Inventory.Baseline.Items.Add(stack); }
                stack.Quantity = checked(stack.Quantity + reward.Quantity); PatchItem(mutation, stack.ItemId);
            }
            else
            {
                var currencyId = Currency(reward.Type); var wallet = world.Wallet.Baseline.Currencies.SingleOrDefault(row => row.CurrencyId == currencyId);
                if (wallet is null) { wallet = new CurrencyBalance { CurrencyId = currencyId }; world.Wallet.Baseline.Currencies.Add(wallet); }
                wallet.Balance = checked(wallet.Balance + reward.Quantity); PatchCurrency(mutation, currencyId);
            }
        }
    }
    private static void PatchItem(HiddenWeaponMutation mutation, uint id) { if (!mutation.ItemStacks.Any(row => row.ItemId == id)) mutation.ItemStacks.Add(new ItemStack { ItemId = id }); }
    private static void PatchCurrency(HiddenWeaponMutation mutation, uint id) { if (!mutation.CurrencyBalances.Any(row => row.CurrencyId == id)) mutation.CurrencyBalances.Add(new CurrencyBalance { CurrencyId = id }); }
    private void Reconcile(HiddenWeaponMutation mutation, EnterWorldResponse world)
    {
        mutation.HiddenWeaponUpserts.Clear(); mutation.HiddenWeaponUpserts.Add(Items(world).Select(row => row.Clone()));
        mutation.Loadouts.Clear(); mutation.Loadouts.Add(Loadouts(world).Select(row => row.Clone()));
        mutation.DiscoveredDefinitionIds.Clear(); mutation.DiscoveredDefinitionIds.Add(world.HiddenWeapons.SelectMany(block => block.DiscoveredDefinitionIds));
        mutation.AncientShopPurchases.Clear(); mutation.AncientShopPurchases.Add(world.HiddenWeapons.SelectMany(block => block.AncientShopPurchases).Select(row => row.Clone()));
        var source = catalog.Source;
        var itemIds = world.Inventory.Baseline.Items.Select(row => row.ItemId).Concat(mutation.ItemStacks.Select(row => row.ItemId))
            .Concat(source.Definitions.Select(row => row.FragmentItemId)).Concat(source.LevelRules.SelectMany(row => row.Costs).Concat(source.StageRules.SelectMany(row => row.Costs))
                .Where(row => row.RewardType == 4 && row.DefinitionId != 0).Select(row => row.DefinitionId))
            .Concat(source.Recovery.RecycleRewards.SelectMany(row => row.Rewards).Where(row => row.RewardType == 4).Select(row => row.DefinitionId)).Distinct().Order().ToArray();
        mutation.ItemStacks.Clear(); mutation.ItemStacks.Add(itemIds.Select(id => new ItemStack { ItemId = id, Quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id)?.Quantity ?? 0 }));
        mutation.CurrencyBalances.Clear(); mutation.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        mutation.AffectedHeroes.Clear(); mutation.AffectedHeroes.Add(world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.Clone()));
        mutation.FormationCombatPower = world.Formation.Baseline.CombatPower;
    }
    private static HiddenWeaponMutation Mutation(IMessage response) => response switch
    {
        ComposeHiddenWeaponResponse value => value.Mutation, AdvanceHiddenWeaponStageResponse value => value.Mutation,
        StrengthenHiddenWeaponResponse value => value.Mutation,
        ChangeHiddenWeaponLoadoutResponse value => value.Mutation, PurchaseHiddenWeaponAncientShopResponse value => value.Mutation,
        ConfirmHiddenWeaponLifecycleResponse value => value.Mutation,
        _ => throw new InvalidDataException("Unknown hidden-weapon response.")
    };
    private static void Discover(EnterWorldResponse world, uint id) { if (!world.HiddenWeapons.SelectMany(block => block.DiscoveredDefinitionIds).Contains(id)) world.HiddenWeapons[0].DiscoveredDefinitionIds.Add(id); }
    internal static IEnumerable<HiddenWeaponInstance> Items(EnterWorldResponse world) => world.HiddenWeapons.SelectMany(block => block.BaselineChunk.HiddenWeapons);
    internal static IEnumerable<HiddenWeaponLoadout> Loadouts(EnterWorldResponse world) => world.HiddenWeapons.SelectMany(block => block.Loadouts);
    private static HiddenWeaponInstance RequireItem(EnterWorldResponse world, ulong id) => Items(world).SingleOrDefault(row => row.HiddenWeaponInstanceId == id) ?? throw Reject(ResultCode.ItemNotFound, "暗器实例不属于当前角色。");
    public static void ValidateState(AccountRecord account, EnterWorldResponse world, HiddenWeaponSourceCatalog catalog) => ValidateState(account.HiddenWeaponState, world, catalog);
    private static void ValidatePowerProjection(EnterWorldResponse world,IEnumerable<HiddenWeaponInstance> items,IEnumerable<HiddenWeaponLoadout> loadouts)
    {
        var battle = loadouts.SingleOrDefault(row => row.Mode == HiddenWeaponLoadoutMode.Battle);
        var powerWeapon = FormationHiddenWeaponPower.Read(world.Formation.Baseline);
        if (battle is null ? powerWeapon is not null : powerWeapon is null ||
            !items.Any(item => item.HiddenWeaponInstanceId == battle.HiddenWeaponInstanceId && item.Equals(powerWeapon)))
            throw new InvalidDataException("Formation hidden-weapon power contribution differs from the actual battle loadout.");
    }
    private static void ValidateState(HiddenWeaponAccountState? state, EnterWorldResponse world, HiddenWeaponSourceCatalog catalog)
    {
        if (world.HiddenWeapons.Count != 1 || world.HiddenWeapons[0].BaselineChunk.ChunkCount != 1 || world.HiddenWeapons[0].BaselineChunk.ChunkIndex != 0)
            throw new InvalidDataException("Local hidden-weapon domain must retain its complete canonical single baseline.");
        var items = Items(world).ToArray(); var loadouts = Loadouts(world).ToArray();
        ValidatePowerProjection(world,items,loadouts);
        if (state is null)
        {
            if (items.Length != 0 || loadouts.Length != 0 || world.HiddenWeapons.Any(block => block.DiscoveredDefinitionIds.Count != 0 || block.AncientShopPurchases.Count != 0))
                throw new InvalidDataException("Historical hidden-weapon state contains growth without an actual paid origin ledger.");
            return;
        }
        if (state.Version != HiddenWeaponSourceCatalog.Version || state.SourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 || state.NextInstanceId == 0 ||
            items.Length > 250 || items.Select(row => row.HiddenWeaponInstanceId).Distinct().Count() != items.Length ||
            !items.Select(row => row.HiddenWeaponInstanceId).Order().SequenceEqual(state.Investments.Keys.Order()) ||
            items.Any(row => row.HiddenWeaponInstanceId >= state.NextInstanceId) ||
            loadouts.Select(row => row.Position).Distinct().Count() != loadouts.Length || loadouts.Select(row => row.HiddenWeaponInstanceId).Distinct().Count() != loadouts.Length ||
            loadouts.Any(row => !items.Any(item => item.HiddenWeaponInstanceId == row.HiddenWeaponInstanceId) ||
                !(row.Mode == HiddenWeaponLoadoutMode.Guard && row.Position is >= 1 and <= 6 || row.Mode == HiddenWeaponLoadoutMode.Battle && row.Position == 7)))
            throw new InvalidDataException("Hidden-weapon source identity, allocation, placement or investment closure is invalid.");
        if (loadouts.Where(row => row.Mode == HiddenWeaponLoadoutMode.Guard).Select(row => items.Single(item => item.HiddenWeaponInstanceId == row.HiddenWeaponInstanceId).HiddenWeaponDefinitionId).Distinct().Count() != loadouts.Count(row => row.Mode == HiddenWeaponLoadoutMode.Guard))
            throw new InvalidDataException("Saved hidden-weapon guards repeat a source family.");
        foreach (var item in items)
        {
            catalog.Validate(item); var investment = state.Investments[item.HiddenWeaponInstanceId];
            if (investment.BaseDefinitionId != item.HiddenWeaponDefinitionId || investment.OriginOperationId.Length != 32 || investment.CurrentSha256 != Hash(item.ToByteArray()))
                throw new InvalidDataException("Hidden-weapon paid origin or current fingerprint is incomplete.");
            uint level = 0, stage = 0;
            foreach (var step in investment.Steps)
            {
                var cursor = step.Kind switch { "level" => level, "stage" => stage, _ => throw new InvalidDataException("Unknown hidden-weapon paid step.") };
                if (step.Before != cursor || step.After != cursor + 1 || step.OperationId.Length != 32) throw new InvalidDataException("Hidden-weapon investment history is not contiguous.");
                var path = catalog.Definition(item.HiddenWeaponDefinitionId).UpgradePath;
                var expected = (step.Kind == "level" ? catalog.Level(path, step.After).Costs : catalog.Stage(path, step.After).Costs)
                    .Select(cost => new HiddenWeaponPaidResource(cost.RewardType, cost.RewardType == 4 && cost.DefinitionId == 0 ? catalog.Definition(item.HiddenWeaponDefinitionId).FragmentItemId : cost.DefinitionId, cost.Quantity));
                if (!expected.SequenceEqual(step.Costs)) throw new InvalidDataException("Hidden-weapon paid materials differ from their exact original source rule.");
                if (step.Kind == "level") level++; else stage++;
            }
            if (level != item.Level || stage != item.Stage) throw new InvalidDataException("Hidden-weapon growth lacks the complete actual investment trail.");
        }
        var discovered = world.HiddenWeapons.SelectMany(block => block.DiscoveredDefinitionIds).ToArray();
        if (discovered.Distinct().Count() != discovered.Length || discovered.Any(id => !catalog.Source.Definitions.Any(row => row.DefinitionId == id)) ||
            items.Any(item => !discovered.Contains(item.HiddenWeaponDefinitionId) || !discovered.Contains(HiddenWeaponSourceCatalog.EffectiveId(item.HiddenWeaponDefinitionId, item.Stage))))
            throw new InvalidDataException("Hidden-weapon permanent discovery state has missing or invalid source identities.");
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.Validate(data, startupAudit);
        ValidateHistory(data);
        foreach (var account in data.Accounts.Where(row => row.World is not null)) ValidateState(account, EnterWorldResponse.Parser.ParseFrom(account.World), catalog);
        foreach (var (key, record) in data.Operations.Where(pair => IsReceiptFormat(pair.Value.ReceiptFormat)))
        {
            var parts = key.Split('/');
            var receipt = ValidateCommitted(data,record,ByteString.CopyFrom(Convert.FromHexString(parts[2])),ushort.Parse(parts[1]),ulong.Parse(parts[0]),data.TicketSigningKey,startupAudit);
            ValidateSourceReceipt(receipt);
            if (receipt.Command == 80)
                RememberRemoval(key, record, Hash(data.TicketSigningKey), ConfirmHiddenWeaponLifecycleResponse.Parser.ParseFrom(receipt.Response).Mutation.RemovedHiddenWeaponInstanceIds.ToArray());
        }
    }
    public static void ValidateHistory(SaveData data)
    {
        var source = new HiddenWeaponSourceCatalog();
        foreach (var account in data.Accounts.Where(row => row.World is not null))
        {
            var world = EnterWorldResponse.Parser.ParseFrom(account.World);
            var receipts = data.Operations.Where(pair => pair.Key.StartsWith($"{account.AccountId}/", StringComparison.Ordinal) && IsReceiptFormat(pair.Value.ReceiptFormat))
                .Select(pair =>
                {
                    var parts = pair.Key.Split('/');
                    return ValidateCommitted(data,pair.Value, ByteString.CopyFrom(Convert.FromHexString(parts[2])),
                        ushort.Parse(parts[1]), account.AccountId, data.TicketSigningKey);
                }).ToArray();
            if (account.HiddenWeaponState is null)
            {
                if (receipts.Length != 0) throw new InvalidDataException("Hidden-weapon receipts have lost their persistent account ledger.");
                continue;
            }
            var state = account.HiddenWeaponState;
            var created = receipts.Where(row => row.Command == 74).SelectMany(row => ComposeHiddenWeaponResponse.Parser.ParseFrom(row.Response).Mutation.HiddenWeaponUpserts
                .Where(item => item.HiddenWeaponInstanceId >= (row.StateBefore?.NextInstanceId ?? 1) && item.HiddenWeaponInstanceId < row.StateAfter.NextInstanceId)).ToArray();
            var removed = receipts.Where(row => row.Command == 80).SelectMany(row => ConfirmHiddenWeaponLifecycleResponse.Parser.ParseFrom(row.Response).Mutation.RemovedHiddenWeaponInstanceIds).ToArray();
            if (created.Select(row => row.HiddenWeaponInstanceId).Distinct().Count() != created.Length || removed.Distinct().Count() != removed.Length ||
                removed.Any(id => created.All(row => row.HiddenWeaponInstanceId != id)) || state.NextInstanceId != checked((ulong)created.Length + 1) ||
                !created.Where(row => !removed.Contains(row.HiddenWeaponInstanceId)).Select(row => row.HiddenWeaponInstanceId).Order().SequenceEqual(state.Investments.Keys.Order()))
                throw new InvalidDataException("Hidden-weapon allocation and owned/removal closure lacks the complete original acquisition receipts.");
            ValidatePaidStateClosure(account, world, receipts, source, data.TicketSigningKey);
            var discovered = receipts.SelectMany(row => Mutation(ParseResponse(row.Command, row.Response)).DiscoveredDefinitionIds).Distinct().Order();
            if (!discovered.SequenceEqual(world.HiddenWeapons[0].DiscoveredDefinitionIds.Order()))
                throw new InvalidDataException("Hidden-weapon discoveries are missing their actual acquisition/evolution receipts.");
            var purchases = receipts.Where(row => row.Command == 81).Select(row => (Receipt: row, Request: PurchaseHiddenWeaponAncientShopRequest.Parser.ParseFrom(row.Request))).GroupBy(row => row.Request.ProductId).ToArray();
            if (world.HiddenWeapons[0].AncientShopPurchases.Count != purchases.Length) throw new InvalidDataException("Hidden-weapon shop state lacks exact successful purchase receipts.");
            foreach (var group in purchases)
            {
                var latestDay = group.Max(row => row.Receipt.BusinessDay); var current = world.HiddenWeapons[0].AncientShopPurchases.SingleOrDefault(row => row.ProductId == group.Key);
                if (current is null || current.BusinessDay != latestDay || current.TotalPurchased != group.Sum(row => (long)row.Request.Count) || current.DailyPurchased != group.Where(row => row.Receipt.BusinessDay == latestDay).Sum(row => (long)row.Request.Count))
                    throw new InvalidDataException("Hidden-weapon daily/lifetime shop totals differ from actual successful purchase history.");
            }
        }
    }

    private static void ValidatePaidStateClosure(AccountRecord account, EnterWorldResponse world,
        IReadOnlyList<HiddenWeaponReceipt> receipts, HiddenWeaponSourceCatalog source, byte[] signingKey)
    {
        var produced = new HashSet<string>(); var consumed = new Dictionary<string, string>();
        var observed = new HashSet<string>();
        string Node(HiddenWeaponInstance item, HiddenWeaponInvestment investment)
        {
            source.Validate(item);
            if (investment.BaseDefinitionId != item.HiddenWeaponDefinitionId || investment.Steps is null ||
                investment.CurrentSha256 != Hash(item.ToByteArray()))
                throw new InvalidDataException("Hidden-weapon historical state lacks its exact source item/investment binding.");
            return Hash(JsonSerializer.SerializeToUtf8Bytes(new { Item = item.ToByteArray(), Investment = investment }));
        }
        void Produce(string node)
        {
            if (!produced.Add(node)) throw new InvalidDataException("Hidden-weapon paid state has duplicate producers.");
        }
        void Consume(string node, string consumer)
        {
            if (!consumed.TryAdd(node, consumer))
                throw new InvalidDataException($"Hidden-weapon paid state forks or is retained after consumption: {consumed[node]} and {consumer}.");
        }
        foreach (var receipt in receipts)
        {
            var beforeWorld = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
            ValidateState(receipt.StateBefore, beforeWorld, source);
            var beforeItems = Items(beforeWorld).ToDictionary(item => item.HiddenWeaponInstanceId);
            var beforeInvestments = receipt.StateBefore?.Investments ?? new Dictionary<ulong, HiddenWeaponInvestment>();
            var beforeCursor = receipt.StateBefore?.NextInstanceId ?? 1;
            var after = receipt.StateAfter;
            var mutation = Mutation(ParseResponse(receipt.Command, receipt.Response));
            if (after is null || after.Investments is null || after.Version != HiddenWeaponSourceCatalog.Version ||
                after.SourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 || mutation.Replayed ||
                mutation.HiddenWeaponUpserts.Select(item => item.HiddenWeaponInstanceId).Distinct().Count() != mutation.HiddenWeaponUpserts.Count ||
                !mutation.HiddenWeaponUpserts.Select(item => item.HiddenWeaponInstanceId).Order().SequenceEqual(after.Investments.Keys.Order()))
                throw new InvalidDataException("Hidden-weapon receipt lacks its complete source-owned output collection.");
            var afterItems = mutation.HiddenWeaponUpserts.ToDictionary(item => item.HiddenWeaponInstanceId);
            var request = ParseRequest(receipt.Command, receipt.Request);
            var operationId = Convert.ToHexString(OperationId(request).Span);
            var changed = new HashSet<ulong>(); var removed = new HashSet<ulong>();
            foreach (var (id, item) in beforeItems) observed.Add(Node(item, beforeInvestments[id]));
            switch (request)
            {
                case ComposeHiddenWeaponRequest compose:
                    if (compose.Count is 0 or > 250 || after.NextInstanceId != checked(beforeCursor + compose.Count))
                        throw new InvalidDataException("Hidden-weapon composition does not allocate the complete original source batch.");
                    for (var id = beforeCursor; id < after.NextInstanceId; id++)
                    {
                        var initial = source.Create(compose.HiddenWeaponDefinitionId, id);
                        var investment = new HiddenWeaponInvestment { BaseDefinitionId = compose.HiddenWeaponDefinitionId,
                            OriginOperationId = operationId, CurrentSha256 = Hash(initial.ToByteArray()) };
                        if (beforeItems.ContainsKey(id) || !afterItems.TryGetValue(id, out var output) ||
                            Node(output, after.Investments[id]) != Node(initial, investment))
                            throw new InvalidDataException("Hidden-weapon acquisition is not its exact pristine source/origin state.");
                        changed.Add(id); Produce(Node(output, after.Investments[id]));
                    }
                    break;
                case StrengthenHiddenWeaponRequest strengthen:
                    if (!strengthen.Seal || strengthen.DesiredTotal is 0 or > 401)
                        throw new InvalidDataException("Hidden-weapon historical strengthening lacks the exact sealed source batch.");
                    Paid(strengthen.HiddenWeaponInstanceId, "level", strengthen.DesiredTotal);
                    break;
                case AdvanceHiddenWeaponStageRequest advance:
                    Paid(advance.HiddenWeaponInstanceId, "stage", 1);
                    break;
                case ConfirmHiddenWeaponLifecycleRequest confirm:
                    var preview = ReadPreview(confirm.PreviewToken, signingKey);
                    if (receipt.StateBefore is null || preview.InstanceIds.Any(id => !beforeItems.ContainsKey(id)) ||
                        preview.StateSha256 != Fingerprint(beforeWorld, receipt.StateBefore, preview.InstanceIds) ||
                        !mutation.RemovedHiddenWeaponInstanceIds.Order().SequenceEqual(preview.InstanceIds.Order()))
                        throw new InvalidDataException("Hidden-weapon recovery does not consume its signed exact paid predecessor states.");
                    foreach (var id in preview.InstanceIds)
                    {
                        removed.Add(id); Consume(Node(beforeItems[id], beforeInvestments[id]), $"80/{operationId}");
                    }
                    break;
            }
            if (receipt.Command != 74 && after.NextInstanceId != beforeCursor ||
                !beforeItems.Keys.Where(id => !removed.Contains(id)).Concat(changed.Where(id => !beforeItems.ContainsKey(id))).ToHashSet().SetEquals(afterItems.Keys) ||
                receipt.Command != 80 && mutation.RemovedHiddenWeaponInstanceIds.Count != 0)
                throw new InvalidDataException("Hidden-weapon receipt allocates, discards or clones instances outside its actual operation.");
            foreach (var (id, item) in afterItems)
            {
                var output = Node(item, after.Investments[id]); observed.Add(output);
                if (!changed.Contains(id) && output != Node(beforeItems[id], beforeInvestments[id]))
                    throw new InvalidDataException("Hidden-weapon receipt rewrites an unselected instance's paid state.");
            }

            void Paid(ulong id, string kind, uint count)
            {
                if (!beforeItems.TryGetValue(id, out var input) || !afterItems.TryGetValue(id, out var output))
                    throw new InvalidDataException("Hidden-weapon paid operation lacks its owned predecessor or complete output.");
                var previous = beforeInvestments[id]; var expected = input.Clone();
                var investment = new HiddenWeaponInvestment { BaseDefinitionId = previous.BaseDefinitionId,
                    OriginOperationId = previous.OriginOperationId, Steps = previous.Steps.ToList() };
                var path = source.Definition(input.HiddenWeaponDefinitionId).UpgradePath;
                if (kind == "level" ? (ulong)input.Level + count > 401 :
                    (ulong)input.Stage + count > source.MaximumStage(path))
                    throw new InvalidDataException("Hidden-weapon historical paid output exceeds its source growth cap.");
                for (uint index = 0; index < count; index++)
                {
                    var cursor = kind == "level" ? expected.Level : expected.Stage;
                    var next = checked(cursor + 1);
                    var costs = (kind == "level" ? source.Level(path, next).Costs : source.Stage(path, next).Costs)
                        .Select(cost => new HiddenWeaponPaidResource(cost.RewardType,
                            cost.RewardType == 4 && cost.DefinitionId == 0 ? source.Definition(input.HiddenWeaponDefinitionId).FragmentItemId : cost.DefinitionId, cost.Quantity)).ToArray();
                    investment.Steps.Add(new(kind, cursor, next, operationId, costs));
                    if (kind == "level") expected.Level = next; else expected.Stage = next;
                }
                source.Apply(expected); investment.CurrentSha256 = Hash(expected.ToByteArray());
                if (Node(output, after.Investments[id]) != Node(expected, investment))
                    throw new InvalidDataException("Hidden-weapon paid output drops, replaces or invents source cultivation steps.");
                changed.Add(id); Consume(Node(input, previous), $"{receipt.Command}/{operationId}");
                Produce(Node(output, after.Investments[id]));
            }
        }
        var owned = Items(world).ToDictionary(item => item.HiddenWeaponInstanceId);
        foreach (var (id, investment) in account.HiddenWeaponState!.Investments)
            Consume(Node(owned[id], investment), $"current/{id}");
        if (produced.Any(node => !consumed.ContainsKey(node)) || consumed.Keys.Any(node => !produced.Contains(node)) ||
            observed.Any(node => !produced.Contains(node)))
            throw new InvalidDataException("Hidden-weapon paid state is lost or has no actual acquisition/cultivation predecessor.");
    }
    private static HeartMethodContext? SourceContext(HiddenWeaponReceipt receipt) => receipt.FormationContextVersion is null ? null :
        HeartMethodService.Context(receipt.HeartMethodBefore,DateTimeOffset.FromUnixTimeSeconds(receipt.HeartMethodAtSeconds!.Value),receipt.SoulCoreBefore,receipt.TitleBefore);

    private void ValidateSourceReceipt(HiddenWeaponReceipt receipt)
    {
        var world = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnersBefore);
        ValidateState(receipt.StateBefore,world,catalog);
        var context = SourceContext(receipt);
        growth.ApplyFormation(world,partners,context);
        if (!world.ToByteArray().AsSpan().SequenceEqual(receipt.WorldBefore))
            throw new InvalidDataException("Hidden-weapon frozen predecessor lacks source-derived complete formation.");
        ValidateSourceApplication(receipt,world,partners,context);
    }

    private void ValidateSourceApplication(HiddenWeaponReceipt receipt,EnterWorldResponse world,GetPartnerDevelopmentStateResponse partners,HeartMethodContext? context,
        ReadOnlySpan<byte> exactValidatedWorld = default)
    {
        // Live writes freeze this exact detached predecessor; cold replays derive and compare it above.
        if (world.Profile.Baseline.Role.Level < catalog.Source.FeatureGates.FeatureLevel)
            throw new InvalidDataException("Hidden-weapon frozen predecessor lacks source-derived complete formation or feature eligibility.");
        var state = Copy(receipt.StateBefore) ?? new HiddenWeaponAccountState();
        var request = ParseRequest(receipt.Command, receipt.Request); var id = OperationId(request);
        var response = Apply(receipt.Command, request, id, world, partners, state, receipt.BusinessDay, context, exactValidatedWorld);
        if (!response.ToByteArray().SequenceEqual(receipt.Response) || !JsonSerializer.SerializeToUtf8Bytes(state).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.StateAfter)))
            throw new InvalidDataException("Hidden-weapon frozen receipt differs from complete exact source execution.");
    }
    public static HiddenWeaponReceipt ValidateCommitted(SaveData data,OperationRecord record, ByteString id, ushort command, ulong owner, byte[]? signingKey = null) =>
        ValidateCommitted(data, record, id, command, owner, signingKey, null);

    internal static HiddenWeaponReceipt ValidateCommitted(SaveData data, OperationRecord record, ByteString id,
        ushort command, ulong owner, byte[]? signingKey, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        return ReadCommittedAfterRegistry(data,record,id,command,owner,signingKey);
    }

    private static HiddenWeaponReceipt ReadCommittedAfterRegistry(SaveData data,OperationRecord record,ByteString id,
        ushort command,ulong owner,byte[]? signingKey)
    {
        if(record.ReceiptFormat==HiddenWeaponSourceCatalog.Version)
            FormationReceiptPolicy.RequireLegacy(data,$"{owner}/{command}/{Convert.ToHexString(id.Span)}",record);
        var receipt = JsonSerializer.Deserialize<HiddenWeaponReceipt>(record.Response) ?? throw new InvalidDataException("Hidden-weapon receipt is null.");
        if (!IsReceiptFormat(record.ReceiptFormat) || record.HiddenWeaponRuleVersion != HiddenWeaponSourceCatalog.Version || record.HiddenWeaponSourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 ||
            receipt.Version != HiddenWeaponSourceCatalog.Version || receipt.SourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 || receipt.Command != command || receipt.AccountId != owner ||
            record.HiddenWeaponBattleSourceSha256 != HiddenWeaponBattleCatalog.SourceSha256 || record.HiddenWeaponPolicySha256 != HiddenWeaponBattleCatalog.PolicySha256 ||
            receipt.BattleSourceSha256 != HiddenWeaponBattleCatalog.SourceSha256 || receipt.ExecutionPolicySha256 != HiddenWeaponBattleCatalog.PolicySha256 ||
            Hash(receipt.Request) != record.RequestSha256 || id.Length != 16 || !OperationId(ParseRequest(command, receipt.Request)).Equals(id) ||
            receipt.BusinessDay != BusinessDay(DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs)))
            throw new InvalidDataException("Hidden-weapon operation/source/request identity is inconsistent.");
        using var frozenJson = JsonDocument.Parse(record.Response);
        var hasFormationFields = new[] { "FormationContextVersion", "HeartMethodBefore", "HeartMethodAtSeconds", "PartnersBefore" }
            .All(field => frozenJson.RootElement.TryGetProperty(field, out _));
        var hasCoreField=frozenJson.RootElement.TryGetProperty("SoulCoreBefore",out _);
        if(record.ReceiptFormat==CoreContextReceiptFormat)
        {
            if(!hasFormationFields||!hasCoreField||receipt.SoulCoreBefore is null||receipt.FormationContextVersion!=SoulCoreService.FormationContextVersion||receipt.PartnersBefore is null or{Length:0}||receipt.HeartMethodAtSeconds!=record.CommittedAtMs/1000)throw new InvalidDataException("Hidden weapon new Core format lacks its complete actual formation context.");
            SoulCoreService.ValidateContextHeader(receipt.SoulCoreBefore);
        }
        else if(hasCoreField || (record.ReceiptFormat==HeartContextReceiptFormat?
            !hasFormationFields||receipt.FormationContextVersion!=FormationContextVersion||receipt.PartnersBefore is null or{Length:0}||receipt.HeartMethodAtSeconds!=record.CommittedAtMs/1000:
            receipt.FormationContextVersion is not null||receipt.HeartMethodBefore is not null||receipt.HeartMethodAtSeconds is not null))
            throw new InvalidDataException("Hidden weapon legacy format cannot carry Core fields or a different frozen formation context.");
        if (command == 80 && signingKey is not null)
        {
            var request = ConfirmHiddenWeaponLifecycleRequest.Parser.ParseFrom(receipt.Request); var preview = ReadPreview(request.PreviewToken, signingKey);
            if (preview.AccountId != owner || preview.Kind != request.Kind || preview.ExpiresAtMs <= record.CommittedAtMs)
                throw new InvalidDataException("Hidden-weapon recovery receipt used an expired or foreign preview.");
        }
        return receipt;
    }

    internal static SoulCoreCombatContext? FrozenCoreContext(OperationRecord record)=>JsonSerializer.Deserialize<HiddenWeaponReceipt>(record.Response)!.SoulCoreBefore;
    public static void ValidateOperationSource(OperationRecord operation, ushort command)
    {
        var marked = operation.HiddenWeaponRuleVersion is not null || operation.HiddenWeaponSourceSha256 is not null ||
            operation.HiddenWeaponBattleSourceSha256 is not null || operation.HiddenWeaponPolicySha256 is not null || IsReceiptFormat(operation.ReceiptFormat);
        if (command is 74 or 75 or 76 or 77 or 80 or 81 && !marked || marked &&
            (command is not (74 or 75 or 76 or 77 or 80 or 81) || operation.HiddenWeaponRuleVersion != HiddenWeaponSourceCatalog.Version ||
             operation.HiddenWeaponSourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 || !IsReceiptFormat(operation.ReceiptFormat) ||
             operation.HiddenWeaponBattleSourceSha256 != HiddenWeaponBattleCatalog.SourceSha256 || operation.HiddenWeaponPolicySha256 != HiddenWeaponBattleCatalog.PolicySha256))
            throw new InvalidDataException("Hidden-weapon command and exact source receipt provenance must be a complete matching pair.");
    }
    private static IMessage ParseRequest(ushort command, byte[] bytes) => command switch
    {
        74 => ComposeHiddenWeaponRequest.Parser.ParseFrom(bytes), 76 => AdvanceHiddenWeaponStageRequest.Parser.ParseFrom(bytes),
        75 => StrengthenHiddenWeaponRequest.Parser.ParseFrom(bytes),
        77 => ChangeHiddenWeaponLoadoutRequest.Parser.ParseFrom(bytes), 81 => PurchaseHiddenWeaponAncientShopRequest.Parser.ParseFrom(bytes),
        80 => ConfirmHiddenWeaponLifecycleRequest.Parser.ParseFrom(bytes),
        _ => throw new InvalidDataException("Unknown hidden-weapon command in source ledger.")
    };
    private static IMessage ParseResponse(ushort command, byte[] bytes) => command switch
    {
        74 => ComposeHiddenWeaponResponse.Parser.ParseFrom(bytes), 76 => AdvanceHiddenWeaponStageResponse.Parser.ParseFrom(bytes),
        75 => StrengthenHiddenWeaponResponse.Parser.ParseFrom(bytes),
        77 => ChangeHiddenWeaponLoadoutResponse.Parser.ParseFrom(bytes), 80 => ConfirmHiddenWeaponLifecycleResponse.Parser.ParseFrom(bytes),
        81 => PurchaseHiddenWeaponAncientShopResponse.Parser.ParseFrom(bytes), _ => throw new InvalidDataException("Unknown hidden-weapon response in source history.")
    };
    private static ByteString OperationId(IMessage request) => request switch
    {
        ComposeHiddenWeaponRequest row => row.OperationId, AdvanceHiddenWeaponStageRequest row => row.OperationId,
        StrengthenHiddenWeaponRequest row => row.ActionId,
        ChangeHiddenWeaponLoadoutRequest row => row.OperationId, PurchaseHiddenWeaponAncientShopRequest row => row.OperationId,
        ConfirmHiddenWeaponLifecycleRequest row => row.OperationId,
        _ => throw new InvalidDataException("Unknown hidden-weapon request identity.")
    };
    private static HiddenWeaponAccountState? Copy(HiddenWeaponAccountState? state) => state is null ? null : JsonSerializer.Deserialize<HiddenWeaponAccountState>(JsonSerializer.SerializeToUtf8Bytes(state))!;
    private HiddenWeaponPaidResource[] RecoveryCosts(HiddenWeaponLifecycleKind kind) =>
        (kind == HiddenWeaponLifecycleKind.Recycle ? catalog.Source.Recovery.RecycleCosts : catalog.Source.Recovery.RebirthCosts)
        .Select(row => new HiddenWeaponPaidResource(row.RewardType, row.DefinitionId, row.Quantity)).ToArray();
    private HiddenWeaponPaidResource[] Refunds(EnterWorldResponse world, HiddenWeaponAccountState state, IEnumerable<ulong> ids, HiddenWeaponLifecycleKind kind)
    {
        var values = new List<HiddenWeaponPaidResource>();
        foreach (var id in ids)
        {
            var item = RequireItem(world, id);
            if (Loadouts(world).Any(row => row.HiddenWeaponInstanceId == id)) throw Reject(ResultCode.BadPayload, "佩戴或出战暗器必须先卸下。");
            var definition = catalog.Definition(HiddenWeaponSourceCatalog.EffectiveId(item.HiddenWeaponDefinitionId, item.Stage));
            var investment = state.Investments[id];
            values.AddRange(investment.Steps.SelectMany(step => step.Costs).Where(cost => cost.Type == 4));
            if (kind == HiddenWeaponLifecycleKind.Rebirth) values.Add(new(4, definition.FragmentItemId, definition.FragmentComposeCount));
            else
            {
                // Explicit approved local contract: quality8 uses the complete original quality7 base row.
                var source = catalog.Source.Recovery.RecycleRewards.Single(row => row.Quality == (definition.Quality == 8 ? 7 : definition.Quality));
                values.AddRange(source.Rewards.Select(row => new HiddenWeaponPaidResource(row.RewardType, row.DefinitionId, row.Quantity)));
            }
        }
        return values.GroupBy(row => (row.Type, row.DefinitionId)).OrderBy(group => group.Key.Type).ThenBy(group => group.Key.DefinitionId)
            .Select(group => new HiddenWeaponPaidResource(group.Key.Type, group.Key.DefinitionId, group.Aggregate(0uL, (sum, row) => checked(sum + row.Quantity)))).ToArray();
    }
    private static string Fingerprint(EnterWorldResponse world, HiddenWeaponAccountState state, IEnumerable<ulong> ids)
    {
        var selected = ids.Order().ToArray();
        return Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Items = selected.Select(id => RequireItem(world, id).ToByteArray()).ToArray(),
            Investments = selected.Select(id => state.Investments[id]).ToArray(),
            Loadouts = Loadouts(world).Where(row => selected.Contains(row.HiddenWeaponInstanceId)).Select(row => row.ToByteArray()).ToArray()
        }));
    }
    private static LifecyclePreview ReadPreview(ByteString token, byte[]? signingKey = null)
    {
        if (token.Length <= 32) throw Reject(ResultCode.BadPayload, "暗器预览令牌无效。");
        var payload = token.Span[..^32];
        if (signingKey is not null && !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(signingKey, payload), token.Span[^32..]))
            throw Reject(ResultCode.RequestConflict, "暗器预览签名无效。");
        LifecyclePreview preview;
        try { preview = JsonSerializer.Deserialize<LifecyclePreview>(payload) ?? throw new JsonException("Null preview."); }
        catch (JsonException error) { throw new CommandRejectedException(ResultCode.BadPayload, "Malformed hidden-weapon preview: " + error.Message); }
        if (preview.Version != HiddenWeaponSourceCatalog.Version || preview.SourceSha256 != HiddenWeaponSourceCatalog.SourceSha256 ||
            preview.InstanceIds.Length is 0 or > 5 || preview.InstanceIds.Distinct().Count() != preview.InstanceIds.Length ||
            preview.Kind is not (HiddenWeaponLifecycleKind.Recycle or HiddenWeaponLifecycleKind.Rebirth) || preview.Kind == HiddenWeaponLifecycleKind.Rebirth && preview.InstanceIds.Length != 1)
            throw Reject(ResultCode.RequestConflict, "暗器预览源规则或选择范围无效。");
        return preview;
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static uint BusinessDay(DateTimeOffset now) { var date = now.ToOffset(TimeSpan.FromHours(8)); return checked((uint)(date.Year * 10000 + date.Month * 100 + date.Day)); }
    private static HiddenWeaponRewardSummary Summary(HiddenWeaponPaidResource value) => new() { RewardType = value.Type, DefinitionId = value.DefinitionId, Quantity = value.Quantity };
    private static ulong Whole(decimal value) => checked((ulong)Math.Round(value, MidpointRounding.ToEven));
    private static void Operation(ByteString id) { if (id.Length != 16) throw Reject(ResultCode.BadPayload, "暗器操作需要16字节幂等ID。"); }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
