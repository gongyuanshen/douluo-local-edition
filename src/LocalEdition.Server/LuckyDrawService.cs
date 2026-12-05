using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public readonly record struct LuckyDrawHomeStamp(bool Published, uint WindowId, bool RedDot);

public sealed class LuckyDrawService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
{
    public const string Feature = LuckyDrawCatalog.Feature;
    public const string Version = LuckyDrawCatalog.Version;
    public const string BoxUseReceiptFormat = "LD-holiday-box-53-v1";
    public const uint DefinitionId = LuckyDrawCatalog.DefinitionId;
    public const ulong ActivityId = LuckyDrawCatalog.ActivityId;

    private static LuckyDrawCatalog Catalog => LuckyDrawCatalog.Shared;
    private readonly Func<int, int> _draw = draw ?? RandomNumberGenerator.GetInt32;
    private readonly Lazy<AcquisitionRewards> _rewards = new(() => new AcquisitionRewards(catalogRoot));
    private readonly Lazy<HeroGrowth> _growth = new(() => new HeroGrowth(
        Path.Combine(catalogRoot, "formation-catalog.json"),
        Path.Combine(catalogRoot, "partner-development-catalog.json")));

    public static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat == Version || record.LuckyDrawTransaction is not null;

    public static bool IsBoxUseReceipt(OperationRecord record) =>
        record.ReceiptFormat == BoxUseReceiptFormat || record.LuckyDrawBoxUseReceipt is not null;

    public bool IsActivated => store.ReadActivityProjection(LuckyDrawMigration.IsActivated);

    public static LuckyDrawHomeStamp StampFromWorld(EnterWorldResponse world)
    {
        var entry = world.Home.Baseline.Activities.SingleOrDefault(x => x.DefinitionId == DefinitionId);
        return entry is null ? new LuckyDrawHomeStamp(false, 0, false) : new LuckyDrawHomeStamp(true, entry.WindowId, entry.RedDot);
    }

    public static void ValidateViewWire(GetFeatureViewRequest request, byte[] payload)
    {
        var canonical = new GetFeatureViewRequest { Feature = Feature, View = "main" };
        if (request.Feature != Feature || request.View != "main" || !payload.AsSpan().SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "至尊抽奖视图请求须为规范 main protobuf。");
    }

    public static LuckyDrawActionPayload ValidateActionWire(ExecuteFeatureActionRequest request, byte[] payload)
    {
        if (request.OperationId.Length != 16 || request.Feature != Feature || request.Action != "draw" || request.PayloadJson.IsEmpty)
            throw Reject(ResultCode.BadPayload, "至尊抽奖操作须携带 16 字节操作号、draw 动作与非空 JSON 载荷。");
        var canonical = new ExecuteFeatureActionRequest
        {
            OperationId = request.OperationId,
            Feature = Feature,
            Action = "draw",
            PayloadJson = request.PayloadJson
        };
        if (!payload.AsSpan().SequenceEqual(canonical.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "至尊抽奖操作请求须为规范 protobuf 编码。");

        LuckyDrawActionPayload parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<LuckyDrawActionPayload>(request.PayloadJson.Span, new JsonSerializerOptions
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            }) ?? throw Reject(ResultCode.BadPayload, "至尊抽奖操作载荷为空。");
        }
        catch (JsonException error)
        {
            throw Reject(ResultCode.BadPayload, "至尊抽奖操作载荷 JSON 格式无效: " + error.Message);
        }

        if (!Catalog.TryGetTier(parsed.TierId, out _) || parsed.Count is not (1 or 5) || parsed.WindowId == 0)
            throw Reject(ResultCode.BadPayload, "至尊抽奖仅支持已登记档位、单抽/五连（1或5）与正数窗口号。");
        return parsed;
    }

    internal static void RemoveHome(EnterWorldResponse world)
    {
        var entries = world.Home.Baseline.Activities;
        foreach (var entry in entries.Where(x => x.DefinitionId == DefinitionId).ToArray())
            entries.Remove(entry);
    }

    public static void RefreshHome(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        RemoveHome(world);

        if (!LuckyDrawMigration.IsActivated(data)) return;
        if (world.Profile.Baseline.Role.Level < LuckyDrawCatalog.MinimumLevel ||
            world.Profile.Baseline.VipLevel < LuckyDrawCatalog.MinimumVip)
            return;

        var eval = Catalog.EvaluateWindow(now);
        if (!eval.IsOpen) return;

        world.Home.Baseline.Activities.Add(new ActivityEntry
        {
            DefinitionId = DefinitionId,
            ActivityId = ActivityId,
            WindowId = eval.WindowId,
            RedDot = HasAnyTicketOrKey(world)
        });
    }

    public static bool HasAnyTicketOrKey(EnterWorldResponse world) =>
        ItemQuantity(world, LuckyDrawCatalog.LuckyTicketItemId) >= 1 ||
        ItemQuantity(world, LuckyDrawCatalog.SupremeKeyItemId) >= 1;

    private static ulong ItemQuantity(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == itemId)?.Quantity ?? 0UL;

    public LuckyDrawHomeStamp CurrentHomeStamp(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var account = WorldService.RequireAccount(data, accountId);
        var world = WorldService.ReadSavedWorld(account);
        var entry = world.Home.Baseline.Activities.SingleOrDefault(x => x.DefinitionId == DefinitionId);
        return entry is null ? new LuckyDrawHomeStamp(false, 0, false) : new LuckyDrawHomeStamp(true, entry.WindowId, entry.RedDot);
    });

    public (HomeChangedPush? Push, LuckyDrawHomeStamp Stamp) ObserveHomeChange(ulong accountId, LuckyDrawHomeStamp? previous)
    {
        var (push, stamp, _) = ObserveHomeChangeCore(accountId, previous);
        return (push, stamp);
    }

    internal sealed record HomePollPoint(object StoreVersion, ulong AccountId, DateTimeOffset ObservedAt,
        LuckyDrawWindowEvaluation Window, LuckyDrawHomeStamp Stamp);

    internal (HomeChangedPush? Push, HomePollPoint? Point) PollHomeChange(ulong accountId,
        LuckyDrawHomeStamp? acknowledged, HomePollPoint? prior)
    {
        var scope = store.ReadActivityProjectionWithVersion<(object Version, DateTimeOffset At)?>(
            (data, version) => LuckyDrawMigration.IsActivated(data) ? (version, clock.GetUtcNow()) : null);
        if (scope is not { } current) return (null, null);
        var window = Catalog.EvaluateWindow(current.At);
        if (prior is not null && ReferenceEquals(prior.StoreVersion, current.Version) && prior.AccountId == accountId &&
            acknowledged == prior.Stamp && current.At >= prior.ObservedAt && prior.Window == window)
            return (null, prior);

        // A concurrent commit or a refresh that writes publishes a different version, so this point can only be reused for the same root.
        var (push, stamp, at) = ObserveHomeChangeCore(accountId, acknowledged);
        return (push, new HomePollPoint(current.Version, accountId, at, Catalog.EvaluateWindow(at), stamp));
    }

    private (HomeChangedPush? Push, LuckyDrawHomeStamp Stamp, DateTimeOffset At) ObserveHomeChangeCore(ulong accountId,
        LuckyDrawHomeStamp? previous)
    {
        HomeChangedPush? emitted = null;
        LuckyDrawHomeStamp nextStamp = default;
        DateTimeOffset observedAt = default;
        store.ResolveOrCommit<object>(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = observedAt = clock.GetUtcNow();
            var before = world.Home.Clone();
            RefreshHome(data, world, now);
            var entry = world.Home.Baseline.Activities.SingleOrDefault(x => x.DefinitionId == DefinitionId);
            nextStamp = entry is null ? new LuckyDrawHomeStamp(false, 0, false) : new LuckyDrawHomeStamp(true, entry.WindowId, entry.RedDot);
            if (!before.Equals(world.Home)) return null;
            if (previous is { } prior && prior != nextStamp)
            {
                emitted = BuildHomePush(world);
            }
            return new object();
        }, data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = observedAt = clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();
            var entry = world.Home.Baseline.Activities.SingleOrDefault(x => x.DefinitionId == DefinitionId);
            nextStamp = entry is null ? new LuckyDrawHomeStamp(false, 0, false) : new LuckyDrawHomeStamp(true, entry.WindowId, entry.RedDot);
            if (previous is null || previous.Value != nextStamp)
                emitted = BuildHomePush(world);
            return new object();
        });
        return (emitted, nextStamp, observedAt);
    }

    private static HomeChangedPush BuildHomePush(EnterWorldResponse world) => new()
    {
        Home = world.Home.Clone(),
        ServerTimeMs = world.Ready.ServerTimeMs,
        RecoveredCurrencies =
        {
            world.Wallet.Baseline.Currencies.Where(row => row.CurrencyId is 5 or 8 or 9).Select(row => row.Clone())
        }
    };

    public GetFeatureViewResponse Get(ulong owner, GetFeatureViewRequest request)
    {
        ValidateViewWire(request, request.ToByteArray());
        return store.ReadActivityProjection(data =>
        {
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            var dto = ProjectActivity(data, world, now);
            return new GetFeatureViewResponse
            {
                ProjectionJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(dto))
            };
        });
    }

    public ExecuteFeatureActionResponse Execute(ulong owner, ExecuteFeatureActionRequest request)
    {
        var wire = request.ToByteArray();
        var payload = ValidateActionWire(request, wire);
        var key = Key(owner, request.OperationId);
        var hash = FormationReceiptPolicy.Hash(wire);

        return store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(key, out var saved)) return null;
            if (saved.ReceiptFormat != Version || saved.RequestSha256 != hash)
                throw Reject(ResultCode.RequestConflict, "至尊抽奖操作号已绑定不同参数。");
            ValidateOperation(saved, key, 259, _growth.Value);
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            var now = clock.GetUtcNow();
            var reply = ExecuteFeatureActionResponse.Parser.ParseFrom(saved.Response);
            _rewards.Value.Reconcile(reply.Grant, world);
            SyncTopLevelState(reply, world);
            var fact = saved.LuckyDrawTransaction!;
            reply.ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(
                BuildActionResult(data, world, now, fact.TierId, fact.WindowId, fact.Draws, replayed: true)));
            return reply;
        }, data =>
        {
            FormationReceiptPolicy.RequireCurrent(data);
            LuckyDrawMigration.RequireActivated(data);
            var now = clock.GetUtcNow();
            var nowMs = now.ToUnixTimeMilliseconds();
            var account = WorldService.RequireAccount(data, owner);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);

            var eval = Catalog.EvaluateWindow(now);
            if (!eval.IsOpen || eval.WindowId != payload.WindowId)
                throw Reject(ResultCode.ActivityUnavailable, "当前周末至尊抽奖窗口未开放或已切换，请刷新活动界面。");
            if (world.Profile.Baseline.Role.Level < LuckyDrawCatalog.MinimumLevel)
                throw Reject(ResultCode.ActivityUnavailable, "角色达到 14 级后开放至尊抽奖。");

            account.World = world.ToByteArray();
            var beforeAccount = JsonSerializer.SerializeToUtf8Bytes(account);

            var (grant, draws, roleName, roleColor) = ApplyDraws(account, world, payload.TierId, payload.Count, now, SamplePool);
            RefreshHome(data, world, now);
            account.World = world.ToByteArray();

            var response = new ExecuteFeatureActionResponse
            {
                Grant = grant,
                ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(
                    BuildActionResult(data, world, now, payload.TierId, eval.WindowId, draws, replayed: false)))
            };
            SyncTopLevelState(response, world);

            var transaction = new LuckyDrawTransaction(
                LuckyDrawCatalog.SourceSha256,
                nowMs,
                account.AccountId,
                roleName,
                roleColor,
                eval.WindowId,
                payload.TierId,
                payload.Count,
                draws,
                wire,
                beforeAccount,
                FormationReceiptPolicy.Hash(account.World),
                FormationReceiptPolicy.Hash(account.PartnerState!));

            var record = new OperationRecord
            {
                ReceiptFormat = Version,
                LuckyDrawTransaction = transaction,
                RequestSha256 = hash,
                Response = response.ToByteArray(),
                CommittedAtMs = nowMs,
                ResourceRuleVersion = BanxiaResourceCatalog.Version,
                ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256
            };
            ValidateOperation(record, key, 259, _growth.Value);
            data.Operations.Add(key, record);
            store.RegisterFinalReceipt(data, key, record);
            return response;
        });
    }

    private int SamplePool(int upperBound)
    {
        var value = _draw(upperBound);
        if (upperBound <= 0 || value < 0 || value >= upperBound)
            throw new InvalidDataException("LuckyDraw CSPRNG returned an out-of-range sample.");
        return value;
    }

    private (ResourceGrantCommit Grant, LuckyDrawDrawEntry[] Draws, string RoleName, uint RoleColor) ApplyDraws(
        AccountRecord account,
        EnterWorldResponse world,
        string tierId,
        int count,
        DateTimeOffset now,
        Func<int, int> sampler)
    {
        var tier = Catalog.RequireTier(tierId);
        var costQty = checked(tier.Cost.Quantity * (ulong)count);
        var costStack = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == tier.Cost.DefinitionId);
        if (costStack is null || costStack.Quantity < costQty)
            throw Reject(ResultCode.ItemNotEnough, "抽奖所需道具数量不足。");

        var protagonist = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(h => h.HeroInstanceId == 1);
        var roleColor = _growth.Value.PartnerBattle.Appearance(
            protagonist.HeroDefinitionId,
            protagonist.BreakthroughLevel,
            protagonist.AscensionLevel).DisplayQuality;
        var roleName = world.Profile.Baseline.Role.Name;

        costStack.Quantity -= costQty;
        if (costStack.Quantity == 0) world.Inventory.Baseline.Items.Remove(costStack);

        var draws = new LuckyDrawDrawEntry[count];
        var rewardSummaries = new List<ResourceRewardSummary>(count);
        for (var i = 0; i < count; i++)
        {
            var roll = sampler(tier.TotalWeight);
            var slot = Catalog.SelectSlot(tierId, roll);
            draws[i] = new LuckyDrawDrawEntry(
                i,
                slot.SlotIndex,
                roll,
                slot.Featured,
                slot.Reward.RewardType,
                slot.Reward.DefinitionId,
                slot.Reward.Quantity);
            rewardSummaries.Add(slot.Reward.ToSummary());
        }

        _rewards.Value.Validate(rewardSummaries);
        var grant = _rewards.Value.Grant(account, world, now, rewardSummaries);
        return (grant, draws, roleName, roleColor);
    }

    private static void SyncTopLevelState(ExecuteFeatureActionResponse response, EnterWorldResponse world)
    {
        response.CurrencyBalances.Clear();
        response.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(row => row.Clone()));
        response.ItemStacks.Clear();
        response.ItemStacks.Add(response.Grant.ItemStacks.Select(row => row.Clone()));
    }

    public static ActivityDto ProjectActivity(SaveData data, EnterWorldResponse world, DateTimeOffset now)
    {
        var activated = LuckyDrawMigration.IsActivated(data);
        var level = world.Profile.Baseline.Role.Level;
        var vip = world.Profile.Baseline.VipLevel;
        var eval = Catalog.EvaluateWindow(now);
        var open = activated && eval.IsOpen && level >= LuckyDrawCatalog.MinimumLevel && vip >= LuckyDrawCatalog.MinimumVip;
        var reason = !activated
            ? "该活动尚未在当前存档启用。"
            : level < LuckyDrawCatalog.MinimumLevel
                ? "角色达到14级后开启。"
                : !eval.IsOpen
                    ? "周末至尊抽奖每周六00:00至周一00:00开放。"
                    : "";

        var tiers = Catalog.Tiers.Select(tier =>
        {
            var rawBalance = ItemQuantity(world, tier.Cost.DefinitionId);
            var clampedBalance = rawBalance > int.MaxValue ? int.MaxValue : (int)rawBalance;
            return new TierDto
            {
                Id = tier.Id,
                Name = tier.Name,
                ChestStyle = tier.ChestStyle,
                Cost = new RewardDto
                {
                    RewardType = checked((int)tier.Cost.RewardType),
                    DefinitionId = checked((int)tier.Cost.DefinitionId),
                    Quantity = checked((int)tier.Cost.Quantity)
                },
                TicketBalance = clampedBalance,
                RedPoint = open && clampedBalance >= 1,
                Pool = tier.Pool.Select(slot => new PoolEntryDto
                {
                    Featured = slot.Featured,
                    Reward = new RewardDto
                    {
                        RewardType = checked((int)slot.Reward.RewardType),
                        DefinitionId = checked((int)slot.Reward.DefinitionId),
                        Quantity = checked((int)slot.Reward.Quantity)
                    }
                }).ToArray()
            };
        }).ToArray();

        return new ActivityDto
        {
            Key = LuckyDrawCatalog.ActivityKey,
            Title = Catalog.Title,
            Name = Catalog.Title,
            Open = open,
            RedPoint = tiers.Any(t => t.RedPoint),
            Reason = reason,
            StartUnix = eval.StartsAtMs / 1000L,
            EndUnix = eval.EndsAtMs / 1000L,
            Window = new WindowDto
            {
                WindowId = eval.IsOpen ? eval.WindowId.ToString(CultureInfo.InvariantCulture) : "",
                StartsAt = eval.StartsAtMs / 1000L,
                EndsAt = eval.EndsAtMs / 1000L
            },
            Pages = Catalog.Pages.Select(uiId => new PageDto { UiId = uiId }).ToArray(),
            LuckyDraw = new LuckyDrawBodyDto { Tiers = tiers }
        };
    }

    private static ActionResultDto BuildActionResult(
        SaveData data,
        EnterWorldResponse world,
        DateTimeOffset now,
        string tierId,
        uint windowId,
        LuckyDrawDrawEntry[] draws,
        bool replayed)
    {
        var rewardDtos = draws.Select(d => new RewardDto
        {
            RewardType = checked((int)d.RewardType),
            DefinitionId = checked((int)d.DefinitionId),
            Quantity = checked((int)d.Quantity)
        }).ToArray();

        return new ActionResultDto
        {
            ServerTime = now.ToUnixTimeSeconds(),
            ActivityKey = LuckyDrawCatalog.ActivityKey,
            Action = "draw",
            RuleId = tierId,
            WindowId = windowId,
            Replayed = replayed,
            Rewards = rewardDtos,
            DrawResults = rewardDtos,
            DrawSlots = draws.Select(d => d.SlotIndex).ToArray(),
            Activity = ProjectActivity(data, world, now)
        };
    }

    public void ValidateSourceReceipts(SaveData data) => ValidateSourceReceipts(data, null);

    internal void ValidateSourceReceipts(SaveData data, FormationReceiptPolicy.StartupAudit? startupAudit)
    {
        FormationReceiptPolicy.RequireCurrent(data, startupAudit);
        LuckyDrawMigration.ValidateState(data);
        var randomBoxes = new RandomBoxCatalog(catalogRoot);
        var dungeonCatalog = new DungeonCatalog(catalogRoot);

        foreach (var (key, record) in data.Operations)
        {
            if (IsReceipt(record))
            {
                ValidateOperation(record, key, 259, _growth.Value);
                ReplayDrawReceipt(data, key, record);
            }
            if (IsBoxUseReceipt(record))
            {
                ValidateBoxUseOperation(record, key, 53, randomBoxes);
                ReplayBoxUseReceipt(data, record, randomBoxes);
            }
            if (record.LuckyDrawStageDrop is { } stageDrop)
            {
                ValidateStageDropOperation(data, key, record, stageDrop, dungeonCatalog);
            }
            if (record.PrivilegeSweepAudit is { } sweepAudit && sweepAudit.Runs.Any(r => r.LuckyDrawDrop is not null))
            {
                ValidatePrivilegeSweepStageDrops(data, record, sweepAudit, dungeonCatalog);
            }
        }
    }

    internal static void ValidateState(SaveData data)
    {
        foreach (var entry in data.FormationReceiptAudit?.CurrentReceipts ?? [])
        {
            var record = data.Operations[entry.OperationKey];
            if (IsReceipt(record) && entry.Command != 259)
                throw new InvalidDataException("LuckyDraw receipt registered under non-259 command.");
            if (IsBoxUseReceipt(record) && entry.Command != 53)
                throw new InvalidDataException("LuckyDraw 40305 box receipt registered under non-53 command.");
        }
    }

    internal static void ValidateOperation(OperationRecord record, string key, ushort command, HeroGrowth growth)
    {
        if (!IsReceipt(record)) return;
        if (command != 259 ||
            record.ReceiptFormat != Version ||
            record.LuckyDrawTransaction is not { BeforeAccount.Length: > 0, WireRequest.Length: > 0 } fact ||
            fact.SourceSha256 != LuckyDrawCatalog.SourceSha256 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            fact.OccurredAtMs != record.CommittedAtMs ||
            fact.Count is not (1 or 5) ||
            fact.Draws is null ||
            fact.Draws.Length != fact.Count)
            throw new InvalidDataException("LuckyDraw 259 receipt header or draw count is invalid.");

        var request = ExecuteFeatureActionRequest.Parser.ParseFrom(fact.WireRequest);
        var payload = ValidateActionWire(request, fact.WireRequest);
        var expectedKey = Key(fact.AccountId, request.OperationId);
        if (key != expectedKey ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.WireRequest) ||
            payload.TierId != fact.TierId ||
            payload.Count != fact.Count ||
            payload.WindowId != fact.WindowId)
            throw new InvalidDataException("LuckyDraw 259 receipt request identity or payload binding differs.");

        var eval = Catalog.EvaluateWindow(fact.OccurredAtMs);
        if (!eval.IsOpen || eval.WindowId != fact.WindowId)
            throw new InvalidDataException("LuckyDraw 259 receipt timestamp falls outside its claimed weekend window.");

        var beforeAccount = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var beforeWorld = WorldService.ReadSavedWorld(beforeAccount);
        var protagonist = beforeWorld.Heroes.SelectMany(b => b.BaselineChunk.Heroes).Single(h => h.HeroInstanceId == 1);
        var expectedColor = growth.PartnerBattle.Appearance(
            protagonist.HeroDefinitionId,
            protagonist.BreakthroughLevel,
            protagonist.AscensionLevel).DisplayQuality;

        if (beforeAccount.AccountId != fact.AccountId ||
            beforeWorld.Profile.Baseline.Role.Level < LuckyDrawCatalog.MinimumLevel ||
            beforeWorld.Profile.Baseline.Role.Name != fact.RoleName ||
            expectedColor == 0 ||
            fact.RoleColor != expectedColor)
            throw new InvalidDataException("LuckyDraw 259 receipt frozen F12 actor metadata differs from actual protagonist state.");

        var tier = Catalog.RequireTier(fact.TierId);
        for (var i = 0; i < fact.Draws.Length; i++)
        {
            var entry = fact.Draws[i];
            var slot = Catalog.SelectSlot(fact.TierId, entry.Roll);
            if (entry.Ordinal != i ||
                entry.SlotIndex != slot.SlotIndex ||
                entry.Featured != slot.Featured ||
                entry.RewardType != slot.Reward.RewardType ||
                entry.DefinitionId != slot.Reward.DefinitionId ||
                entry.Quantity != slot.Reward.Quantity)
                throw new InvalidDataException($"LuckyDraw 259 receipt draw[{i}] differs from deterministic pool selection.");
        }
        _ = tier;
    }

    private void ReplayDrawReceipt(SaveData data, string key, OperationRecord record)
    {
        _ = key;
        var fact = record.LuckyDrawTransaction!;
        if (data.FormationReceiptAudit?.LuckyDraw is not { } activation || record.CommittedAtMs < activation.AtMs)
            throw new InvalidDataException("LuckyDraw 259 receipt predates domain activation.");

        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var world = WorldService.ReadSavedWorld(account);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(fact.OccurredAtMs);
        var cursor = 0;
        int ReplaySampler(int upper)
        {
            if (cursor >= fact.Draws.Length || upper != 10000)
                throw new InvalidDataException("LuckyDraw replay RNG bound or call count differs.");
            return fact.Draws[cursor++].Roll;
        }

        var (grant, draws, _, _) = ApplyDraws(account, world, fact.TierId, fact.Count, now, ReplaySampler);
        if (cursor != fact.Draws.Length)
            throw new InvalidDataException("LuckyDraw replay did not consume all frozen RNG draws.");

        RefreshHome(data, world, now);
        account.World = world.ToByteArray();

        var expectedResponse = new ExecuteFeatureActionResponse
        {
            Grant = grant,
            ResultJson = ByteString.CopyFrom(JsonSerializer.SerializeToUtf8Bytes(
                BuildActionResult(data, world, now, fact.TierId, fact.WindowId, draws, replayed: false)))
        };
        SyncTopLevelState(expectedResponse, world);

        if (!expectedResponse.ToByteArray().AsSpan().SequenceEqual(record.Response) ||
            FormationReceiptPolicy.Hash(account.World) != fact.AfterWorldSha256 ||
            FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256)
            throw new InvalidDataException("LuckyDraw 259 receipt failed exact deterministic state/wire replay.");
    }

    internal static void ValidateBoxUseOperation(OperationRecord record, string key, ushort command, RandomBoxCatalog randomBoxes)
    {
        if (!IsBoxUseReceipt(record)) return;
        if (command != 53 ||
            record.ReceiptFormat != BoxUseReceiptFormat ||
            record.LuckyDrawBoxUseReceipt is not { BeforeAccount.Length: > 0, WireRequest.Length: > 0, Quantity: > 0 } fact ||
            fact.ItemId != LuckyDrawCatalog.HolidayBoxItemId || fact.HomePublicationRetired == false ||
            fact.SourceSha256 != RandomBoxCatalog.ManifestSha256 ||
            record.InventoryRuleVersion != RandomBoxCatalog.Version ||
            record.InventorySourceSha256 != RandomBoxCatalog.ManifestSha256 ||
            record.ResourceRuleVersion != BanxiaResourceCatalog.Version ||
            record.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256 ||
            fact.Draws is null ||
            fact.Draws.Length != fact.Quantity)
            throw new InvalidDataException("LuckyDraw 40305 direct-use receipt header is invalid.");

        var request = DLHH.Protocol.ItemUse.V1.UseDirectItemRequest.Parser.ParseFrom(fact.WireRequest);
        var canonical = new DLHH.Protocol.ItemUse.V1.UseDirectItemRequest
        {
            OperationId = request.OperationId,
            ItemId = LuckyDrawCatalog.HolidayBoxItemId,
            Quantity = fact.Quantity
        };
        var expectedKey = $"{fact.AccountId}/53/{Convert.ToHexString(request.OperationId.Span)}";
        if (request.OperationId.Length != 16 ||
            !fact.WireRequest.AsSpan().SequenceEqual(canonical.ToByteArray()) ||
            key != expectedKey ||
            record.RequestSha256 != FormationReceiptPolicy.Hash(fact.WireRequest))
            throw new InvalidDataException("LuckyDraw 40305 direct-use request identity differs.");

        var rule = randomBoxes.Boxes[LuckyDrawCatalog.HolidayBoxItemId];
        foreach (var d in fact.Draws)
        {
            var selected = rule.Select(d.Sample);
            if (d.ItemId != LuckyDrawCatalog.HolidayBoxItemId ||
                d.UpperBound != rule.TotalWeight ||
                d.SourceOptionId != selected.SourceOptionId ||
                d.RewardType != selected.RewardType ||
                d.DefinitionId != selected.DefinitionId ||
                d.Quantity != selected.Quantity)
                throw new InvalidDataException("LuckyDraw 40305 direct-use draw entry differs from RandomBoxRules.json[40305].");
        }
    }

    private void ReplayBoxUseReceipt(SaveData data, OperationRecord record, RandomBoxCatalog randomBoxes)
    {
        var fact = record.LuckyDrawBoxUseReceipt!;
        var cursor = 0;
        var replayer = new InventoryService(store, clock, catalogRoot, upper =>
        {
            if (cursor >= fact.Draws.Length || upper != randomBoxes.Boxes[LuckyDrawCatalog.HolidayBoxItemId].TotalWeight)
                throw new InvalidDataException("LuckyDraw 40305 replay RNG bound differs.");
            return fact.Draws[cursor++].Sample;
        });
        var account = JsonSerializer.Deserialize<AccountRecord>(fact.BeforeAccount)!;
        var world = WorldService.ReadSavedWorld(account);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(record.CommittedAtMs);
        var (mutation, _) = replayer.ExecuteHolidayBoxDirectUse(data, account, world, fact.Quantity, at,
            publishLuckyDraw: fact.HomePublicationRetired is null);
        if (cursor != fact.Draws.Length ||
            !mutation.ToByteArray().AsSpan().SequenceEqual(record.Response) ||
            FormationReceiptPolicy.Hash(account.World!) != fact.AfterWorldSha256 ||
            FormationReceiptPolicy.Hash(account.PartnerState!) != fact.AfterPartnersSha256)
            throw new InvalidDataException("LuckyDraw 40305 direct-use receipt failed exact replay.");
    }

    private static void ValidateStageDropOperation(
        SaveData data,
        string key,
        OperationRecord record,
        LuckyDrawStageDropAudit drop,
        DungeonCatalog dungeonCatalog)
    {
        if (data.FormationReceiptAudit?.LuckyDraw is not { } activation || record.CommittedAtMs < activation.AtMs)
            throw new InvalidDataException($"Stage-drop audit on {key} predates LuckyDraw activation.");
        var parts = key.Split('/');
        if (parts.Length != 3 || parts[1] is not ("33" or "117"))
            throw new InvalidDataException($"Stage-drop audit on {key} is attached to an invalid command.");

        var stage = dungeonCatalog.GetStage(drop.StageId);
        var eval = Catalog.EvaluateWindow(record.CommittedAtMs);
        var expectedGranted = drop.Sample < LuckyDrawCatalog.StageDropWeight;
        if (drop.RuleVersion != Version ||
            drop.SourceSha256 != LuckyDrawCatalog.SourceSha256 ||
            !eval.IsOpen ||
            drop.WindowId != eval.WindowId ||
            !LuckyDrawCatalog.IsEligibleStageDrop(stage.StageType, stage.Quality) ||
            drop.UpperBound != LuckyDrawCatalog.StageDropTotalWeight ||
            drop.Sample is < 0 or >= LuckyDrawCatalog.StageDropTotalWeight ||
            drop.Granted != expectedGranted)
            throw new InvalidDataException($"Stage-drop audit on {key} violates window, Color>1 or 25% RNG bounds.");
    }

    private static void ValidatePrivilegeSweepStageDrops(
        SaveData data,
        OperationRecord record,
        ForbiddenPrivilegeSweepAudit sweepAudit,
        DungeonCatalog dungeonCatalog)
    {
        if (data.FormationReceiptAudit?.LuckyDraw is not { } activation)
            throw new InvalidDataException("Privilege-sweep LuckyDraw drop exists without activation.");
        foreach (var run in sweepAudit.Runs)
        {
            if (run.LuckyDrawDrop is not { } drop) continue;
            var stage = dungeonCatalog.GetStage(drop.StageId);
            var eval = Catalog.EvaluateWindow(run.AtMs);
            var expectedGranted = drop.Sample < LuckyDrawCatalog.StageDropWeight;
            if (run.AtMs < activation.AtMs ||
                drop.RuleVersion != Version ||
                drop.SourceSha256 != LuckyDrawCatalog.SourceSha256 ||
                !eval.IsOpen ||
                drop.WindowId != eval.WindowId ||
                drop.StageId != run.Drops.StageId ||
                !LuckyDrawCatalog.IsEligibleStageDrop(stage.StageType, stage.Quality) ||
                drop.UpperBound != LuckyDrawCatalog.StageDropTotalWeight ||
                drop.Sample is < 0 or >= LuckyDrawCatalog.StageDropTotalWeight ||
                drop.Granted != expectedGranted)
                throw new InvalidDataException("Privilege-sweep LuckyDraw stage-drop audit is invalid.");
        }
        _ = record;
    }

    private static string Key(ulong accountId, ByteString opId) =>
        $"{accountId}/259/{Convert.ToHexString(opId.Span)}";

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);

    public sealed class ActivityDto
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("title")] public string Title { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("open")] public bool Open { get; set; }
        [JsonPropertyName("red_point")] public bool RedPoint { get; set; }
        [JsonPropertyName("reason")] public string Reason { get; set; } = "";
        [JsonPropertyName("start_unix")] public long StartUnix { get; set; }
        [JsonPropertyName("end_unix")] public long EndUnix { get; set; }
        [JsonPropertyName("window")] public WindowDto Window { get; set; } = new();
        [JsonPropertyName("pages")] public PageDto[] Pages { get; set; } = [];
        [JsonPropertyName("lucky_draw")] public LuckyDrawBodyDto LuckyDraw { get; set; } = new();
    }

    public sealed class WindowDto
    {
        [JsonPropertyName("window_id")] public string WindowId { get; set; } = "";
        [JsonPropertyName("starts_at")] public long StartsAt { get; set; }
        [JsonPropertyName("ends_at")] public long EndsAt { get; set; }
    }

    public sealed class PageDto
    {
        [JsonPropertyName("ui_id")] public int UiId { get; set; }
    }

    public sealed class LuckyDrawBodyDto
    {
        [JsonPropertyName("tiers")] public TierDto[] Tiers { get; set; } = [];
    }

    public sealed class TierDto
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("chest_style")] public string ChestStyle { get; set; } = "";
        [JsonPropertyName("cost")] public RewardDto Cost { get; set; } = new();
        [JsonPropertyName("ticket_balance")] public int TicketBalance { get; set; }
        [JsonPropertyName("red_point")] public bool RedPoint { get; set; }
        [JsonPropertyName("pool")] public PoolEntryDto[] Pool { get; set; } = [];
    }

    public sealed class PoolEntryDto
    {
        [JsonPropertyName("reward")] public RewardDto Reward { get; set; } = new();
        [JsonPropertyName("featured")] public bool Featured { get; set; }
    }

    public sealed class RewardDto
    {
        [JsonPropertyName("reward_type")] public int RewardType { get; set; }
        [JsonPropertyName("definition_id")] public int DefinitionId { get; set; }
        [JsonPropertyName("quantity")] public int Quantity { get; set; }
    }

    public sealed class ActionResultDto
    {
        [JsonPropertyName("server_time")] public long ServerTime { get; set; }
        [JsonPropertyName("activity_key")] public string ActivityKey { get; set; } = "";
        [JsonPropertyName("action")] public string Action { get; set; } = "";
        [JsonPropertyName("rule_id")] public string RuleId { get; set; } = "";
        [JsonPropertyName("window_id")] public uint WindowId { get; set; }
        [JsonPropertyName("replayed")] public bool Replayed { get; set; }
        [JsonPropertyName("rewards")] public RewardDto[] Rewards { get; set; } = [];
        [JsonPropertyName("draw_results")] public RewardDto[] DrawResults { get; set; } = [];
        [JsonPropertyName("draw_slots")] public int[] DrawSlots { get; set; } = [];
        [JsonPropertyName("activity")] public ActivityDto Activity { get; set; } = new();
    }
}
