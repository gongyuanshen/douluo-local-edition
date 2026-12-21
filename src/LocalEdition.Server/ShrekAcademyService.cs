using System.Globalization;
using System.Text.Json;
using Dlhh.FeatureView.V1;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;
using DLHH.Protocol.DragonLegend.V1;
using DLHH.Protocol.Dress.V1;
using DLHH.Protocol.Equipment.V1;
using DLHH.Protocol.Hero.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.ShrekAcademy.V1;
using DLHH.Protocol.Wallet.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class ShrekAcademyService
{
    public const string ReceiptFormat = "local-shrek-academy-v1";
    public const ushort GetStateCommand = 225;
    public const ushort ExecuteCommand = 226;

    public const string ActionClaimTask = "shrek_claim_task";
    public const string ActionClaimLevel = "shrek_claim_level";
    public const string ActionBuyLevel = "shrek_buy_level";
    public const string ActionActivateSenior = "shrek_activate_senior";
    public const string ActionShopBuy = "shrek_shop_buy";
    public const string ActionShopRefresh = "shrek_shop_refresh";
    public const string ActionShopView = "shrek_shop_view";
    public const string ActionSelectGroup = "shrek_select_group";

    private const string DisplayPeriodLockedReason = "活动学期已结束";
    private const string SeniorLockedReason = "激活进阶战令后可领取";

    private readonly LocalStore _store;
    private readonly TimeProvider _clock;
    private readonly ShrekAcademyCatalog _catalog;
    private readonly Lazy<AcquisitionRewards> _rewards;

    public ShrekAcademyCatalog Catalog => _catalog;

    public ShrekAcademyService(LocalStore store, TimeProvider clock, string catalogRoot, ShrekAcademyCatalog? catalogOverride = null)
    {
        _store = store;
        _clock = clock;
        _catalog = catalogOverride ?? ShrekAcademyCatalog.Shared;
        _rewards = new Lazy<AcquisitionRewards>(() =>
        {
            var r = new AcquisitionRewards(catalogRoot);
            var levelRewards = _catalog.Rewards.SelectMany(e => e.Rewards).Select(ShrekAcademyCatalog.ToAcquisitionReward);
            var shopRewards = _catalog.CreditShopItems.Select(s => new ResourceRewardSummary
            {
                RewardType = s.Item.EncType,
                DefinitionId = s.Item.Id,
                Quantity = s.Item.Quantity
            });
            var directCredits = _catalog.SeniorOptions
                .Where(o => o.DirectGiftCredits > 0)
                .Select(o => new ResourceRewardSummary
                {
                    RewardType = ShrekAcademyCatalog.CreditCurrencyId,
                    DefinitionId = 0,
                    Quantity = o.DirectGiftCredits
                });
            r.Validate(levelRewards.Concat(shopRewards).Concat(directCredits));
            return r;
        });
    }

    public GetShrekAcademyStateResponse GetState(ulong accountId)
    {
        return _store.ReadActivityProjection(data =>
        {
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            return new GetShrekAcademyStateResponse
            {
                State = BuildState(data, accountId, world, now, _catalog)
            };
        });
    }

    public ExecuteShrekAcademyActionResponse Execute(ulong accountId, ExecuteShrekAcademyActionRequest request) =>
        Execute(accountId, request, request.ToByteArray());

    public ExecuteShrekAcademyActionResponse Execute(ulong accountId, ExecuteShrekAcademyActionRequest request, ReadOnlySpan<byte> wire)
    {
        ValidateWire(request, wire);
        var rawRequest = request.ToByteArray();
        var requestHash = FormationReceiptPolicy.Hash(rawRequest);
        var opKey = OperationKey(accountId, request.OperationId);

        return _store.ResolveOrCommit(data =>
        {
            if (!data.Operations.TryGetValue(opKey, out var prior)) return null;
            if (!IsReceipt(prior) || prior.RequestSha256 != requestHash)
                throw Reject(ResultCode.RequestConflict, "史莱克学院操作编号已绑定其他请求或参数。");
            var receipt = ReadReceipt(prior, request.OperationId, ExecuteCommand, _catalog);
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            var now = _clock.GetUtcNow();
            ResourceRecovery.Settle(world, now);
            var replayed = ExecuteShrekAcademyActionResponse.Parser.ParseFrom(receipt.Response);
            replayed.Replayed = true;
            replayed.State = BuildState(data, accountId, world, now, _catalog);
            ReconcileSnapshots(replayed, world);
            return replayed;
        }, data =>
        {
            var now = _clock.GetUtcNow();
            var atMs = now.ToUnixTimeMilliseconds();
            var account = WorldService.RequireAccount(data, accountId);
            var world = WorldService.ReadSavedWorld(account);
            ResourceRecovery.Settle(world, now);

            var window = _catalog.ResolveWindow(now);
            if (!window.IsActionPeriod && !window.IsDisplayPeriod)
                throw Reject(ResultCode.ActivityUnavailable, "当前不在史莱克学院开放期。");

            var ws = EnsureMutableWindow(data, accountId, window, now, _catalog);
            var today = ShrekAcademyCatalog.BusinessDay(now);
            var expBefore = ws.Experience;
            var levelBefore = _catalog.ComputeLevel(expBefore).Level;
            var seniorBefore = ws.SeniorActivatedOptionId;
            var voucherBefore = account.VoucherBalance;

            ulong voucherCost = 0;
            ulong diamondCost = 0;
            ulong creditCost = 0;
            var wireRewards = new List<ShrekReward>();
            var touchedCurrencies = new HashSet<uint>();
            var touchedItems = new HashSet<uint>();

            switch (request.Action)
            {
                case ActionClaimTask:
                    ExecuteClaimTask(window, ws, today, now, request);
                    break;

                case ActionClaimLevel:
                    ExecuteClaimLevel(account, world, now, ws, request, wireRewards, touchedCurrencies, touchedItems);
                    break;

                case ActionBuyLevel:
                    diamondCost = ExecuteBuyLevel(world, window, now, ws, request, touchedCurrencies);
                    break;

                case ActionActivateSenior:
                    (voucherCost, diamondCost) = ExecuteActivateSenior(account, world, window, now, ws, request, wireRewards, touchedCurrencies);
                    break;

                case ActionShopBuy:
                    creditCost = ExecuteShopBuy(account, world, now, ws, request, wireRewards, touchedCurrencies, touchedItems);
                    break;

                case ActionShopRefresh:
                    diamondCost = ExecuteShopRefresh(accountId, world, window, today, ws, touchedCurrencies);
                    break;

                case ActionShopView:
                    ws.ShopViewedBusinessDay = today;
                    break;

                case ActionSelectGroup:
                    ExecuteSelectGroup(window, ws, request);
                    break;

                default:
                    throw Reject(ResultCode.BadPayload, $"不支持的史莱克学院操作: {request.Action}");
            }

            if (diamondCost > 0)
                RecordTaskEvent(data, accountId, "D_xiaohao", diamondCost, now, _catalog);

            RefreshHome(data, accountId, world, now, _catalog);
            account.World = world.ToByteArray();

            var expAfter = ws.Experience;
            var levelAfter = _catalog.ComputeLevel(expAfter).Level;
            var seniorAfter = ws.SeniorActivatedOptionId;

            var response = new ExecuteShrekAcademyActionResponse
            {
                State = BuildState(data, accountId, world, now, _catalog),
                Replayed = false
            };
            response.Rewards.Add(wireRewards);
            foreach (var cid in touchedCurrencies.OrderBy(x => x))
            {
                response.Wallet.Add(new ShrekCurrencyBalance
                {
                    CurrencyId = cid,
                    Balance = GetCurrencyBalance(world, cid)
                });
            }
            foreach (var iid in touchedItems.OrderBy(x => x))
            {
                response.Inventory.Add(new ShrekItemStack
                {
                    ItemId = iid,
                    Quantity = GetItemQuantity(world, iid)
                });
            }

            var receipt = new ShrekAcademyReceipt(
                ReceiptFormat,
                _catalog.SourceSha256,
                _catalog.PolicySha256,
                accountId,
                ExecuteCommand,
                window.WindowId,
                request.Action,
                request.RuleId ?? "",
                request.Slot,
                request.Quantity,
                request.Choice,
                voucherBefore,
                voucherCost,
                diamondCost,
                creditCost,
                expBefore,
                expAfter,
                levelBefore,
                levelAfter,
                seniorBefore,
                seniorAfter,
                rawRequest,
                response.ToByteArray());

            var record = new OperationRecord
            {
                ReceiptFormat = ReceiptFormat,
                RequestSha256 = requestHash,
                Response = JsonSerializer.SerializeToUtf8Bytes(receipt),
                CommittedAtMs = atMs
            };

            _ = ReadReceipt(record, request.OperationId, ExecuteCommand, _catalog);
            data.Operations.Add(opKey, record);
            if (data.FormationReceiptAudit is not null)
                _store.RegisterFinalReceipt(data, opKey, record);
            return response;
        });
    }

    public static void RefreshHome(SaveData data, ulong accountId, EnterWorldResponse world, DateTimeOffset now, ShrekAcademyCatalog? catalog = null)
    {
        var effectiveCatalog = catalog ?? ShrekAcademyCatalog.Shared;
        var entries = world.Home.Baseline.Activities;
        var existing = entries.SingleOrDefault(row => row.DefinitionId == ShrekAcademyCatalog.ActivityDefinitionId);
        if (existing is not null && existing.ActivityId != ShrekAcademyCatalog.ActivityId)
            throw new InvalidDataException("ShrekAcademy Home activity identity collides with another activity.");

        var window = effectiveCatalog.ResolveWindow(now);
        if (!window.IsActionPeriod && !window.IsDisplayPeriod)
        {
            if (existing is not null) entries.Remove(existing);
            return;
        }

        if (existing is null)
        {
            existing = new ActivityEntry
            {
                DefinitionId = ShrekAcademyCatalog.ActivityDefinitionId,
                ActivityId = ShrekAcademyCatalog.ActivityId
            };
            entries.Add(existing);
        }

        var state = BuildState(data, accountId, world, now, effectiveCatalog);
        existing.WindowId = window.WindowId;
        existing.RedDot = HasRedDot(state);
    }

    public static bool HasRedDot(ShrekState state) =>
        state.LevelRewards.Any(r => r.Claimable) ||
        state.Tasks.Any(t => t.Claimable) ||
        (state.Shop?.RedPoint ?? false);

    public static void RecordTaskEvent(SaveData data, ulong accountId, string enumName, ulong delta, DateTimeOffset now, ShrekAcademyCatalog? catalog = null)
    {
        if (delta == 0 || string.IsNullOrEmpty(enumName)) return;
        var effectiveCatalog = catalog ?? ShrekAcademyCatalog.Shared;
        if (!effectiveCatalog.TrackedEnumNames.Contains(enumName)) return;

        var window = effectiveCatalog.ResolveWindow(now);
        if (!window.IsActionPeriod) return;

        var ws = EnsureMutableWindow(data, accountId, window, now, effectiveCatalog);
        if (effectiveCatalog.DailyMissionsByEnum.ContainsKey(enumName))
            ws.DailyCounters[enumName] = checked(ws.DailyCounters.GetValueOrDefault(enumName) + delta);
        if (effectiveCatalog.WeeklyMissionsByEnum.ContainsKey(enumName))
            ws.WeeklyCounters[enumName] = checked(ws.WeeklyCounters.GetValueOrDefault(enumName) + delta);
        if (effectiveCatalog.SeasonMissionsByEnum.ContainsKey(enumName))
            ws.SeasonCounters[enumName] = checked(ws.SeasonCounters.GetValueOrDefault(enumName) + delta);
    }

    internal static void ObserveProgress(SaveData origin, SaveData pending)
    {
        if (pending.Operations.Count <= origin.Operations.Count) return;

        var catalog = ShrekAcademyCatalog.Shared;
        var addedByAccount = new Dictionary<ulong, List<(ushort Command, OperationRecord Record)>>();
        foreach (var (key, record) in pending.Operations)
        {
            if (origin.Operations.ContainsKey(key)) continue;
            if (!TryParseNumericOperationKey(key, out var accountId, out var command)) continue;
            if (!addedByAccount.TryGetValue(accountId, out var list))
            {
                list = [];
                addedByAccount.Add(accountId, list);
            }
            list.Add((command, record));
        }

        if (addedByAccount.Count == 0) return;

        foreach (var (accountId, ops) in addedByAccount)
        {
            var oldAcc = origin.Accounts.SingleOrDefault(a => a.AccountId == accountId);
            var newAcc = pending.Accounts.SingleOrDefault(a => a.AccountId == accountId);
            if (oldAcc?.World is null || newAcc?.World is null) continue;

            var maxAtMs = ops.Max(x => x.Record.CommittedAtMs);
            var now = DateTimeOffset.FromUnixTimeMilliseconds(maxAtMs);
            var window = catalog.ResolveWindow(now);
            if (!window.IsActionPeriod) continue;

            var deltas = new Dictionary<string, ulong>(StringComparer.Ordinal);
            static void AddDelta(Dictionary<string, ulong> map, string name, ulong amount)
            {
                if (amount == 0) return;
                map[name] = checked(map.GetValueOrDefault(name) + amount);
            }

            // 1. Observe all 17 DailyTaskService counters (exact delta between origin & pending).
            if (newAcc.DailyTasks is { } newDaily)
            {
                var sameDay = oldAcc.DailyTasks is { } oldDaily &&
                              string.Equals(oldDaily.BusinessDay, newDaily.BusinessDay, StringComparison.Ordinal);
                foreach (var (counterKey, newVal) in newDaily.Counters)
                {
                    if (!catalog.TrackedEnumNames.Contains(counterKey)) continue;
                    var oldVal = sameDay ? oldAcc.DailyTasks!.Counters.GetValueOrDefault(counterKey) : 0UL;
                    if (newVal > oldVal) AddDelta(deltas, counterKey, newVal - oldVal);
                }
            }

            // 2. Observe world-level deltas (diamonds spent, partner level/breakthrough gains).
            EnterWorldResponse? beforeWorld = null;
            EnterWorldResponse? afterWorld = null;
            EnterWorldResponse GetBeforeWorld() => beforeWorld ??= WorldService.ReadSavedWorld(oldAcc);
            EnterWorldResponse GetAfterWorld() => afterWorld ??= WorldService.ReadSavedWorld(newAcc);

            var hasShrek226 = ops.Any(x => x.Command == ExecuteCommand && IsReceipt(x.Record));

            // 3. Observe command-specific events across the remaining 15 mission EnumNames.
            foreach (var (command, record) in ops)
            {
                switch (command)
                {
                    case ExecuteCommand when IsReceipt(record):
                        // CMD 226 records its own diamondCost (D_xiaohao) inline prior to building response.State.
                        break;

                    case 39 when record.ReceiptFormat == EquipmentService.PaidHistoryFormat:
                        TryObserveEquipmentGrowth(record, deltas);
                        break;

                    case 76: // StrengthenHiddenWeapon
                        AddDelta(deltas, "AnqiQianghua", 1);
                        break;

                    case 77: // AdvanceHiddenWeaponStage
                        AddDelta(deltas, "AnqiJinjie", 1);
                        break;

                    case 125: // SendFriendRequest
                    case 126: // ResolveFriendRequest
                        AddDelta(deltas, "AddFriend", 1);
                        break;

                    case 133: // SendChatMessage
                        TryObserveWorldChat(record, deltas);
                        break;

                    case 148: // OperateDress
                        TryObserveDress(record, deltas);
                        break;

                    case 203: // DragonLegend
                        if (record.DragonLegendReceipt?.Battle is not null)
                            AddDelta(deltas, "A_LongShenChuanShuoFightCount", 1);
                        break;

                    case 257: // ClaimCenter
                        AddDelta(deltas, "CenterReward", 1);
                        break;

                    case 259 when record.ReceiptFormat == WorldBossService.ReceiptFormat:
                        TryObserveWorldBoss(record, deltas);
                        break;

                    case (ushort)CommandId.AdvanceHeroDestiny:
                        AddDelta(deltas, "PartnerUpTm", 1);
                        break;
                }
            }

            // Diamond consumption (D_xiaohao): CMD 226 records inline; all other numeric commands observe net world diamond spend.
            if (!hasShrek226 && !oldAcc.World.AsSpan().SequenceEqual(newAcc.World))
            {
                var beforeDiamonds = GetCurrencyBalance(GetBeforeWorld(), 3);
                var afterDiamonds = GetCurrencyBalance(GetAfterWorld(), 3);
                if (beforeDiamonds > afterDiamonds)
                    AddDelta(deltas, "D_xiaohao", beforeDiamonds - afterDiamonds);
            }

            // Partner level-up (PartnerUpLv) & breakthrough (PartnerUpTp) on existing hero instances.
            var mayTouchHeroes = ops.Any(x => x.Command is 35 or 36 or 73 or 228 or (ushort)CommandId.AdvanceHeroDestiny);
            if (mayTouchHeroes && !oldAcc.World.AsSpan().SequenceEqual(newAcc.World))
            {
                var beforeHeroes = GetBeforeWorld().Heroes
                    .SelectMany(b => b.BaselineChunk.Heroes)
                    .ToDictionary(h => h.HeroInstanceId);
                ulong levelGain = 0;
                ulong breakthroughGain = 0;
                foreach (var hero in GetAfterWorld().Heroes.SelectMany(b => b.BaselineChunk.Heroes))
                {
                    if (!beforeHeroes.TryGetValue(hero.HeroInstanceId, out var prev)) continue;
                    if (hero.Level > prev.Level) levelGain = checked(levelGain + (hero.Level - prev.Level));
                    if (hero.BreakthroughLevel > prev.BreakthroughLevel)
                        breakthroughGain = checked(breakthroughGain + (hero.BreakthroughLevel - prev.BreakthroughLevel));
                }
                AddDelta(deltas, "PartnerUpLv", levelGain);
                AddDelta(deltas, "PartnerUpTp", breakthroughGain);
            }

            foreach (var (enumName, amount) in deltas)
                RecordTaskEvent(pending, accountId, enumName, amount, now, catalog);
        }
    }

    public static bool IsReceipt(OperationRecord record) =>
        record.ReceiptFormat == ReceiptFormat;

    public static void ValidateCommitted(OperationRecord record, ByteString operationId, uint command) =>
        _ = ReadReceipt(record, operationId, command, ShrekAcademyCatalog.Shared);

    public void ValidateSourceReceipts(SaveData data)
    {
        foreach (var (key, record) in data.Operations)
        {
            if (!IsReceipt(record)) continue;
            var parts = key.Split('/');
            if (parts.Length != 3 ||
                !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
                !ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var cmd) ||
                cmd != ExecuteCommand)
                throw new InvalidDataException($"ShrekAcademy receipt key is malformed: {key}");
            var opId = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
            var receipt = ReadReceipt(record, opId, cmd, _catalog);
            if (receipt.AccountId != owner)
                throw new InvalidDataException($"ShrekAcademy receipt owner mismatch on {key}.");
        }
    }

    public static ulong DecodeGrossDiamondCost(string key, OperationRecord record)
    {
        if (record.ReceiptFormat is null) return 0;
        if (record.ReceiptFormat != ReceiptFormat)
            throw new InvalidDataException($"Seven-day gross expense received unexpected command-226 format: {key}, {record.ReceiptFormat}.");
        var parts = key.Split('/');
        if (parts.Length != 3)
            throw new InvalidDataException($"Seven-day gross expense command-226 key malformed: {key}");
        var opId = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
        var receipt = ReadReceipt(record, opId, ExecuteCommand, ShrekAcademyCatalog.Shared);
        return receipt.DiamondCost;
    }

    public static bool TryVoucherDebitMovement(OperationRecord record, string key, out (ulong Before, ulong Amount) movement)
    {
        movement = default;
        if (record.ReceiptFormat != ReceiptFormat) return false;
        var parts = key.Split('/');
        if (parts.Length != 3 ||
            !ulong.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var owner) ||
            !ushort.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var cmd) ||
            cmd != ExecuteCommand)
            throw new InvalidDataException($"ShrekAcademy voucher movement key malformed: {key}");
        var opId = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
        var receipt = ReadReceipt(record, opId, cmd, ShrekAcademyCatalog.Shared);
        if (receipt.AccountId != owner)
            throw new InvalidDataException($"ShrekAcademy voucher movement owner mismatch on {key}.");
        if (receipt.VoucherCost == 0) return false;
        if (receipt.VoucherBefore < receipt.VoucherCost)
            throw new InvalidDataException($"ShrekAcademy voucher movement underflow on {key}.");
        movement = (receipt.VoucherBefore, receipt.VoucherCost);
        return true;
    }

    private void ExecuteClaimTask(ShrekSeasonWindow window, ShrekAcademyWindowState ws, string today, DateTimeOffset now, ExecuteShrekAcademyActionRequest request)
    {
        if (!window.IsActionPeriod)
            throw Reject(ResultCode.ActivityUnavailable, "当前为展示领奖期，无法领取任务经验。");

        var missionId = ParseUintRuleOrSlot(request.RuleId, request.Slot);
        if (missionId == 0 || !_catalog.MissionsById.TryGetValue(missionId, out var mission))
            throw Reject(ResultCode.BadPayload, "无效的史莱克学院任务编号。");

        var weekIdx = window.WeekIndex(now);
        var activeMissions = mission.Group switch
        {
            1 => _catalog.SelectDailyMissions(window.WindowId, today),
            2 => _catalog.SelectWeeklyMissions(window.WindowId, weekIdx),
            3 => _catalog.SeasonMissions,
            _ => throw Reject(ResultCode.BadPayload, "无效的任务分组。")
        };

        if (!activeMissions.Any(m => m.DefineId == missionId))
            throw Reject(ResultCode.RequestConflict, "该任务不在当前周期的任务列表中。");
        if (mission.RequiresSenior && !ws.SeniorActivated)
            throw Reject(ResultCode.ActivityUnavailable, "激活进阶战令后方可领取试炼任务奖励。");

        var (counters, claimedSet) = mission.Group switch
        {
            1 => (ws.DailyCounters, ws.ClaimedDailyMissionIds),
            2 => (ws.WeeklyCounters, ws.ClaimedWeeklyMissionIds),
            _ => (ws.SeasonCounters, ws.ClaimedSeasonMissionIds)
        };

        if (claimedSet.Contains(missionId))
            throw Reject(ResultCode.RequestConflict, "该任务经验奖励已领取。");

        var progress = counters.GetValueOrDefault(mission.EnumName);
        if (progress < mission.Param1)
            throw Reject(ResultCode.RequestConflict, "任务目标尚未达成。");

        claimedSet.Add(missionId);
        ws.Experience = checked(ws.Experience + mission.Experience);
    }

    private void ExecuteClaimLevel(
        AccountRecord account,
        EnterWorldResponse world,
        DateTimeOffset now,
        ShrekAcademyWindowState ws,
        ExecuteShrekAcademyActionRequest request,
        List<ShrekReward> wireRewards,
        HashSet<uint> touchedCurrencies,
        HashSet<uint> touchedItems)
    {
        var currentLevel = _catalog.ComputeLevel(ws.Experience).Level;
        var groupId = EffectiveRewardGroup(ws);
        var grantItems = new List<ShrekRewardItemRule>();

        var isClaimAll = (string.IsNullOrEmpty(request.RuleId) ||
                          string.Equals(request.RuleId, "all", StringComparison.OrdinalIgnoreCase) ||
                          request.RuleId == "0") &&
                         request.Slot == 0 && request.Quantity == 0;

        if (isClaimAll)
        {
            for (uint lv = 1; lv <= currentLevel; lv++)
            {
                if (!ws.ClaimedNormalLevels.Contains(lv))
                {
                    var items = _catalog.GetLevelRewards(groupId, 1, lv);
                    if (items.Length > 0)
                    {
                        ws.ClaimedNormalLevels.Add(lv);
                        grantItems.AddRange(items);
                    }
                }
                if (ws.SeniorActivated && !ws.ClaimedSeniorLevels.Contains(lv))
                {
                    var items = _catalog.GetLevelRewards(groupId, 2, lv);
                    if (items.Length > 0)
                    {
                        ws.ClaimedSeniorLevels.Add(lv);
                        grantItems.AddRange(items);
                    }
                }
            }
            if (grantItems.Count == 0)
                throw Reject(ResultCode.RequestConflict, "当前没有可领取的等级奖励。");
        }
        else
        {
            var (trackMode, targetLevel) = ParseLevelSelector(request);
            if (targetLevel is < 1 or > ShrekAcademyCatalog.MaxLevel)
                throw Reject(ResultCode.BadPayload, "史莱克学院等级参数超出范围。");
            if (targetLevel > currentLevel)
                throw Reject(ResultCode.RequestConflict, "尚未达到该奖励所需等级。");

            if (trackMode == 2 && !ws.SeniorActivated)
                throw Reject(ResultCode.ActivityUnavailable, "请先激活进阶战令再领取进阶轨奖励。");

            if (trackMode is 0 or 1)
            {
                var items = _catalog.GetLevelRewards(groupId, 1, targetLevel);
                if (items.Length > 0 && !ws.ClaimedNormalLevels.Contains(targetLevel))
                {
                    ws.ClaimedNormalLevels.Add(targetLevel);
                    grantItems.AddRange(items);
                }
                else if (trackMode == 1)
                {
                    throw Reject(ResultCode.RequestConflict, items.Length == 0 ? "该等级无普通轨奖励。" : "该等级普通轨奖励已领取。");
                }
            }

            if (trackMode == 2 || (trackMode == 0 && ws.SeniorActivated))
            {
                var items = _catalog.GetLevelRewards(groupId, 2, targetLevel);
                if (items.Length > 0 && !ws.ClaimedSeniorLevels.Contains(targetLevel))
                {
                    ws.ClaimedSeniorLevels.Add(targetLevel);
                    grantItems.AddRange(items);
                }
                else if (trackMode == 2)
                {
                    throw Reject(ResultCode.RequestConflict, items.Length == 0 ? "该等级无进阶轨奖励。" : "该等级进阶轨奖励已领取。");
                }
            }

            if (grantItems.Count == 0)
                throw Reject(ResultCode.RequestConflict, "该等级没有可领取的奖励。");
        }

        ApplyRewards(account, world, now, grantItems, wireRewards, touchedCurrencies, touchedItems);
    }

    private ulong ExecuteBuyLevel(
        EnterWorldResponse world,
        ShrekSeasonWindow window,
        DateTimeOffset now,
        ShrekAcademyWindowState ws,
        ExecuteShrekAcademyActionRequest request,
        HashSet<uint> touchedCurrencies)
    {
        if (!window.IsActionPeriod)
            throw Reject(ResultCode.ActivityUnavailable, "展示领奖期无法购买等级。");
        if (!_catalog.IsLevelPurchaseOpen(window, now))
            throw Reject(ResultCode.ActivityUnavailable, "当前未进入买等级开放窗口（结束前48小时冲刺期开放）。");

        var buyType = ParseUintRuleOrSlot(request.RuleId, request.Choice);
        if (!_catalog.BuyLevelTiersByType.TryGetValue(buyType, out var tier))
            throw Reject(ResultCode.BadPayload, "无效的买等级档位。");

        var (currentLevel, currentStart, _) = _catalog.ComputeLevel(ws.Experience);
        if (currentLevel >= ShrekAcademyCatalog.MaxLevel)
            throw Reject(ResultCode.RequestConflict, "史莱克学院已达到最高等级。");

        uint levelsToBuy;
        ulong diamondCost;
        if (buyType == 1)
        {
            levelsToBuy = request.Quantity == 0 ? 1u : request.Quantity;
            if (levelsToBuy == 0 || checked(currentLevel + levelsToBuy) > ShrekAcademyCatalog.MaxLevel)
                throw Reject(ResultCode.RequestConflict, "购买等级数量超出上限。");
            diamondCost = checked(tier.Spend * levelsToBuy);
        }
        else
        {
            if (request.Quantity != 0 && request.Quantity != tier.BuyLevel)
                throw Reject(ResultCode.BadPayload, "多级打包档位数量必须匹配规则档位。");
            levelsToBuy = tier.BuyLevel;
            if (checked(currentLevel + levelsToBuy) > ShrekAcademyCatalog.MaxLevel)
                throw Reject(ResultCode.RequestConflict, "剩余可升等级不足该打包档位，请改用单级购买。");
            diamondCost = tier.Spend;
        }

        var diamonds = RequireCurrencyRow(world, 3);
        if (diamonds.Balance < diamondCost)
            throw Reject(ResultCode.ActivityResourceNotEnough, $"钻石不足，购买等级需要 {diamondCost} 钻石。");

        diamonds.Balance -= diamondCost;
        touchedCurrencies.Add(3);
        ws.Experience = AdvanceExperienceByLevels(_catalog, ws.Experience, currentLevel, currentStart, levelsToBuy);
        return diamondCost;
    }

    private (ulong VoucherCost, ulong DiamondCost) ExecuteActivateSenior(
        AccountRecord account,
        EnterWorldResponse world,
        ShrekSeasonWindow window,
        DateTimeOffset now,
        ShrekAcademyWindowState ws,
        ExecuteShrekAcademyActionRequest request,
        List<ShrekReward> wireRewards,
        HashSet<uint> touchedCurrencies)
    {
        if (!window.IsActionPeriod)
            throw Reject(ResultCode.ActivityUnavailable, "展示领奖期无法激活进阶战令。");
        if (ws.SeniorActivated)
            throw Reject(ResultCode.RequestConflict, "本期进阶战令已激活，请勿重复激活。");

        var optionId = ParseUintRuleOrSlot(request.RuleId, request.Slot);
        if (!_catalog.SeniorOptionsById.TryGetValue(optionId, out var option))
            throw Reject(ResultCode.BadPayload, "无效的史莱克进阶战令档位（仅支持 1 或 2）。");

        if (request.Choice > 2)
            throw Reject(ResultCode.BadPayload, "无效的激活支付方式（0=自动优先代金券, 1=仅代金券, 2=仅钻石）。");

        ulong voucherCost = 0;
        ulong diamondCost = 0;
        var diamonds = RequireCurrencyRow(world, 3);

        switch (request.Choice)
        {
            case 1:
                if (account.VoucherBalance < option.VoucherCost)
                    throw Reject(ResultCode.VoucherBalanceNotEnough, $"代金券不足，激活需 {option.VoucherCost} 代金券。");
                account.VoucherBalance -= option.VoucherCost;
                voucherCost = option.VoucherCost;
                break;

            case 2:
                if (diamonds.Balance < option.DiamondFallbackCost)
                    throw Reject(ResultCode.ActivityResourceNotEnough, $"钻石不足，激活需 {option.DiamondFallbackCost} 钻石。");
                diamonds.Balance -= option.DiamondFallbackCost;
                diamondCost = option.DiamondFallbackCost;
                touchedCurrencies.Add(3);
                break;

            default: // 0: auto -> voucher first, diamond fallback
                if (account.VoucherBalance >= option.VoucherCost)
                {
                    account.VoucherBalance -= option.VoucherCost;
                    voucherCost = option.VoucherCost;
                }
                else if (diamonds.Balance >= option.DiamondFallbackCost)
                {
                    diamonds.Balance -= option.DiamondFallbackCost;
                    diamondCost = option.DiamondFallbackCost;
                    touchedCurrencies.Add(3);
                }
                else
                {
                    throw Reject(ResultCode.VoucherBalanceNotEnough,
                        $"代金券（需 {option.VoucherCost}）与钻石（需 {option.DiamondFallbackCost}）均不足，无法激活进阶战令。");
                }
                break;
        }

        ws.SeniorActivated = true;
        ws.SeniorActivatedOptionId = option.OptionId;

        if (option.BonusLevels > 0)
        {
            var (currentLevel, currentStart, _) = _catalog.ComputeLevel(ws.Experience);
            var levelsToAdd = Math.Min(option.BonusLevels, ShrekAcademyCatalog.MaxLevel - currentLevel);
            if (levelsToAdd > 0)
                ws.Experience = AdvanceExperienceByLevels(_catalog, ws.Experience, currentLevel, currentStart, levelsToAdd);
        }

        if (option.DirectGiftCredits > 0)
        {
            var creditRule = new ShrekRewardItemRule(ShrekAcademyCatalog.CreditCurrencyId, option.DirectGiftCredits, 0);
            var touchedItems = new HashSet<uint>();
            ApplyRewards(account, world, now, [creditRule], wireRewards, touchedCurrencies, touchedItems);
        }

        return (voucherCost, diamondCost);
    }

    private ulong ExecuteShopBuy(
        AccountRecord account,
        EnterWorldResponse world,
        DateTimeOffset now,
        ShrekAcademyWindowState ws,
        ExecuteShrekAcademyActionRequest request,
        List<ShrekReward> wireRewards,
        HashSet<uint> touchedCurrencies,
        HashSet<uint> touchedItems)
    {
        ShrekAcademyShopSlotState? targetSlot = null;
        if (request.Slot is >= 1 and <= 6)
        {
            targetSlot = ws.ShopSlots.SingleOrDefault(s => s.Slot == request.Slot);
            if (targetSlot is null)
                throw Reject(ResultCode.BadPayload, "学分商店货架槽位无效。");
            if (!string.IsNullOrEmpty(request.RuleId))
            {
                if (!uint.TryParse(request.RuleId, NumberStyles.None, CultureInfo.InvariantCulture, out var expectedDef) ||
                    expectedDef != targetSlot.DefinitionId)
                    throw Reject(ResultCode.BadPayload, "学分商店槽位与商品编号不匹配。");
            }
        }
        else
        {
            if (!uint.TryParse(request.RuleId, NumberStyles.None, CultureInfo.InvariantCulture, out var defId) || defId == 0)
                throw Reject(ResultCode.BadPayload, "学分商店购买需要有效的商品编号或槽位。");
            targetSlot = ws.ShopSlots.FirstOrDefault(s => s.DefinitionId == defId);
            if (targetSlot is null)
                throw Reject(ResultCode.RequestConflict, "当前货架未上架该学分商品，请刷新商店。");
        }

        if (targetSlot.Purchased)
            throw Reject(ResultCode.RequestConflict, "该学分商品已兑换。");

        var offerRule = _catalog.CreditShopById[targetSlot.DefinitionId];
        var price = offerRule.Price.Quantity;
        var credits = RequireCurrencyRow(world, ShrekAcademyCatalog.CreditCurrencyId);
        if (credits.Balance < price)
            throw Reject(ResultCode.ActivityResourceNotEnough, $"史莱克学分不足，兑换需要 {price} 学分。");

        credits.Balance -= price;
        touchedCurrencies.Add(ShrekAcademyCatalog.CreditCurrencyId);
        targetSlot.Purchased = true;

        var rewardRule = new ShrekRewardItemRule(offerRule.Item.EncType, offerRule.Item.Quantity, offerRule.Item.Id);
        ApplyRewards(account, world, now, [rewardRule], wireRewards, touchedCurrencies, touchedItems);
        return price;
    }

    private ulong ExecuteShopRefresh(
        ulong accountId,
        EnterWorldResponse world,
        ShrekSeasonWindow window,
        string today,
        ShrekAcademyWindowState ws,
        HashSet<uint> touchedCurrencies)
    {
        var shopPolicy = _catalog.Policy.CreditShop;
        if (ws.ShopRefreshesUsedToday >= shopPolicy.MaxRefreshesPerDay)
            throw Reject(ResultCode.ActivityUnavailable, "今日学分商店刷新次数已用完。");

        ulong diamondCost = 0;
        var isFree = ws.ShopRefreshesUsedToday < shopPolicy.DailyFreeRefreshes;
        if (!isFree)
        {
            var diamonds = RequireCurrencyRow(world, 3);
            if (diamonds.Balance < shopPolicy.RefreshDiamondCost)
                throw Reject(ResultCode.ActivityResourceNotEnough, $"钻石不足，刷新学分商店需要 {shopPolicy.RefreshDiamondCost} 钻石。");
            diamonds.Balance -= shopPolicy.RefreshDiamondCost;
            diamondCost = shopPolicy.RefreshDiamondCost;
            touchedCurrencies.Add(3);
        }

        ws.ShopRefreshesUsedToday++;
        ws.ShopRefreshGeneration++;
        PopulateShopSlots(ws, _catalog, $"shop:{accountId}:{window.WindowId}:{today}:{ws.ShopRefreshGeneration}");
        return diamondCost;
    }

    private static void ExecuteSelectGroup(ShrekSeasonWindow window, ShrekAcademyWindowState ws, ExecuteShrekAcademyActionRequest request)
    {
        if (!window.IsActionPeriod)
            throw Reject(ResultCode.ActivityUnavailable, "展示领奖期无法切换奖励组。");
        if (ws.ClaimedNormalLevels.Count > 0 || ws.ClaimedSeniorLevels.Count > 0)
            throw Reject(ResultCode.RequestConflict, "已领取本期等级奖励，无法再切换自选奖励组。");

        var groupId = ParseUintRuleOrSlot(request.RuleId, request.Choice);
        if (groupId is < 1 or > ShrekAcademyCatalog.MaxRewardGroupId)
            throw Reject(ResultCode.BadPayload, "无效的史莱克学院奖励组编号（仅支持 1-4）。");
        ws.SelectedRewardGroup = groupId;
    }

    private void ApplyRewards(
        AccountRecord account,
        EnterWorldResponse world,
        DateTimeOffset now,
        IEnumerable<ShrekRewardItemRule> items,
        List<ShrekReward> wireRewards,
        HashSet<uint> touchedCurrencies,
        HashSet<uint> touchedItems)
    {
        var itemList = items.ToArray();
        if (itemList.Length == 0) return;
        var acqRewards = itemList.Select(ShrekAcademyCatalog.ToAcquisitionReward).ToArray();
        _rewards.Value.Grant(account, world, now, acqRewards);

        foreach (var item in itemList)
        {
            wireRewards.Add(ShrekAcademyCatalog.ToWireReward(item));
            if (item.RewardType == 4)
            {
                touchedItems.Add(item.DefinitionId);
            }
            else
            {
                var walletId = AcquisitionRewards.WalletCurrencyId(item.RewardType == 51 ? 95u : item.RewardType);
                if (walletId != 0) touchedCurrencies.Add(walletId);
            }
        }
    }

    internal static ShrekState BuildState(SaveData data, ulong accountId, EnterWorldResponse world, DateTimeOffset now, ShrekAcademyCatalog catalog)
    {
        var window = catalog.ResolveWindow(now);
        var today = ShrekAcademyCatalog.BusinessDay(now);
        var weekIdx = window.WeekIndex(now);
        var existing = data.ShrekAcademy?.Accounts.GetValueOrDefault(accountId)?.Windows.GetValueOrDefault(window.WindowId);

        var selectedGroup = existing is { SelectedRewardGroup: >= 1 and <= ShrekAcademyCatalog.MaxRewardGroupId }
            ? existing.SelectedRewardGroup
            : window.Template.GroupId;
        var experience = existing?.Experience ?? 0UL;
        var seniorActivated = existing?.SeniorActivated ?? false;
        var seniorOptionId = existing?.SeniorActivatedOptionId ?? 0u;
        var (level, currentStart, nextTarget) = catalog.ComputeLevel(experience);

        var sameDailyDay = existing is not null && string.Equals(existing.DailyBusinessDay, today, StringComparison.Ordinal);
        var sameWeek = existing is not null && existing.WeeklyIndex == weekIdx;
        var sameShopDay = existing is not null && string.Equals(existing.ShopBusinessDay, today, StringComparison.Ordinal) &&
                          existing.ShopSlots.Count == (int)catalog.Policy.CreditShop.SlotCount;

        var dailyCounters = sameDailyDay ? existing!.DailyCounters : null;
        var claimedDaily = sameDailyDay ? existing!.ClaimedDailyMissionIds : null;
        var weeklyCounters = sameWeek ? existing!.WeeklyCounters : null;
        var claimedWeekly = sameWeek ? existing!.ClaimedWeeklyMissionIds : null;
        var seasonCounters = existing?.SeasonCounters;
        var claimedSeason = existing?.ClaimedSeasonMissionIds;
        var claimedNormal = existing?.ClaimedNormalLevels;
        var claimedSenior = existing?.ClaimedSeniorLevels;

        var diamondBalance = GetCurrencyBalance(world, 3);
        var creditBalance = GetCurrencyBalance(world, ShrekAcademyCatalog.CreditCurrencyId);

        var state = new ShrekState
        {
            Open = window.IsActionPeriod || window.IsDisplayPeriod,
            WindowId = window.WindowId,
            StartsAtMs = window.StartsAtMs,
            ActionEndsAtMs = window.ActionEndsAtMs,
            DisplayEndsAtMs = window.DisplayEndsAtMs,
            ServerTimeMs = checked((ulong)now.ToUnixTimeMilliseconds()),
            MaxLevel = ShrekAcademyCatalog.MaxLevel,
            Experience = experience,
            Level = level,
            CurrentLevelStart = currentStart,
            NextLevelExperience = nextTarget,
            Senior = seniorActivated,
            SelectedRewardGroup = selectedGroup
        };

        // 1. Tasks (Daily + Weekly + Season)
        void AddMission(ShrekMissionRule mission, Dictionary<string, ulong>? counters, HashSet<uint>? claimedSet)
        {
            var rawProgress = counters?.GetValueOrDefault(mission.EnumName) ?? 0UL;
            var claimed = claimedSet?.Contains(mission.DefineId) ?? false;
            string lockedReason;
            if (!window.IsActionPeriod)
                lockedReason = DisplayPeriodLockedReason;
            else if (mission.RequiresSenior && !seniorActivated)
                lockedReason = SeniorLockedReason;
            else
                lockedReason = "";

            var claimable = window.IsActionPeriod && !claimed && (!mission.RequiresSenior || seniorActivated) && rawProgress >= mission.Param1;
            state.Tasks.Add(new ShrekTask
            {
                DefinitionId = mission.DefineId,
                Description = mission.Describe,
                Experience = checked((uint)mission.Experience),
                Group = mission.Group,
                Progress = Math.Min(rawProgress, mission.Param1),
                Threshold = mission.Param1,
                Claimed = claimed,
                Claimable = claimable,
                RouteAvailable = window.IsActionPeriod && ShrekAcademyCatalog.IsExecutableRoute(mission.RouteUiId),
                RouteUiId = mission.RouteUiId,
                RouteParameter = mission.RouteParameter,
                LockedReason = lockedReason
            });
        }

        foreach (var m in catalog.SelectDailyMissions(window.WindowId, today))
            AddMission(m, dailyCounters, claimedDaily);
        foreach (var m in catalog.SelectWeeklyMissions(window.WindowId, weekIdx))
            AddMission(m, weeklyCounters, claimedWeekly);
        foreach (var m in catalog.SeasonMissions)
            AddMission(m, seasonCounters, claimedSeason);

        // 2. LevelRewards: strictly 300 rows (1..150 normal + senior) for 4.2 client contract.
        for (var i = 0; i < catalog.Levels.Count; i++)
        {
            var lvRule = catalog.Levels[i];
            var lv = lvRule.Level;

            var normalItems = catalog.GetLevelRewards(selectedGroup, 1, lv);
            var normalClaimed = claimedNormal?.Contains(lv) ?? false;
            var normalRow = new ShrekLevelReward
            {
                Track = "normal",
                Level = lv,
                Show = lvRule.Show,
                Claimed = normalClaimed,
                Claimable = !normalClaimed && lv <= level && normalItems.Length > 0
            };
            foreach (var it in normalItems) normalRow.Rewards.Add(ShrekAcademyCatalog.ToWireReward(it));
            state.LevelRewards.Add(normalRow);

            var seniorItems = catalog.GetLevelRewards(selectedGroup, 2, lv);
            var seniorClaimed = claimedSenior?.Contains(lv) ?? false;
            var seniorRow = new ShrekLevelReward
            {
                Track = "senior",
                Level = lv,
                Show = lvRule.Show,
                Claimed = seniorClaimed,
                Claimable = seniorActivated && !seniorClaimed && lv <= level && seniorItems.Length > 0
            };
            foreach (var it in seniorItems) seniorRow.Rewards.Add(ShrekAcademyCatalog.ToWireReward(it));
            state.LevelRewards.Add(seniorRow);
        }

        // 3. BuyLevels: strictly 3 tiers (1/10/30 levels).
        var buyOpen = catalog.IsLevelPurchaseOpen(window, now);
        foreach (var tier in catalog.BuyLevelTiers)
        {
            var targetLv = Math.Min(ShrekAcademyCatalog.MaxLevel, level + tier.BuyLevel);
            var canBuy = buyOpen && level < ShrekAcademyCatalog.MaxLevel &&
                         (tier.BuyType == 1 || level + tier.BuyLevel <= ShrekAcademyCatalog.MaxLevel);
            state.BuyLevels.Add(new ShrekBuyLevel
            {
                BuyType = tier.BuyType,
                Levels = tier.BuyLevel,
                TargetLevel = targetLv,
                OriginalCost = checked((uint)tier.OriginalCost),
                DiscountText = tier.Discount,
                Cost = ShrekAcademyCatalog.ToWireReward(95, 0, tier.Spend),
                CostBalance = diamondBalance,
                Available = canBuy
            });
        }

        // 4. SeniorOptions: strictly 2 zero-cash options (Paid=true, RechargeTierId="").
        foreach (var opt in catalog.SeniorOptions)
        {
            var wireOpt = new ShrekSeniorOption
            {
                OptionId = opt.OptionId,
                PriceYuan = checked((uint)opt.VoucherCost),
                RechargeTierId = "",
                Paid = true,
                Activated = seniorActivated && seniorOptionId == opt.OptionId,
                Claimable = window.IsActionPeriod && !seniorActivated
            };
            if (opt.DisplayItemIds is not null)
            {
                foreach (var badgeItemId in opt.DisplayItemIds)
                    wireOpt.Rewards.Add(ShrekAcademyCatalog.ToWireReward(4, badgeItemId, 1));
            }
            if (opt.DirectGiftCredits > 0)
                wireOpt.Rewards.Add(ShrekAcademyCatalog.ToWireReward(ShrekAcademyCatalog.CreditCurrencyId, 0, opt.DirectGiftCredits));
            state.SeniorOptions.Add(wireOpt);
        }

        // 5. Shop: strictly 6 offers + non-zero RefreshCost=(2,3,50).
        var shopPolicy = catalog.Policy.CreditShop;
        var refreshesUsed = sameShopDay ? existing!.ShopRefreshesUsedToday : 0u;
        var refreshRemaining = shopPolicy.MaxRefreshesPerDay > refreshesUsed ? shopPolicy.MaxRefreshesPerDay - refreshesUsed : 0u;
        var viewedToday = existing is not null && string.Equals(existing.ShopViewedBusinessDay, today, StringComparison.Ordinal);

        var shop = new ShrekShop
        {
            CurrencyBalance = creditBalance,
            RefreshCost = ShrekAcademyCatalog.ToWireReward(95, 0, shopPolicy.RefreshDiamondCost),
            RefreshCostBalance = diamondBalance,
            RefreshRemaining = refreshRemaining,
            RedPoint = !viewedToday
        };

        IReadOnlyList<(uint DefId, bool Purchased)> slots;
        if (sameShopDay)
        {
            slots = existing!.ShopSlots.OrderBy(s => s.Slot).Select(s => (s.DefinitionId, s.Purchased)).ToArray();
        }
        else
        {
            var drawn = catalog.DrawShopOffers($"shop:{accountId}:{window.WindowId}:{today}:0");
            slots = drawn.Select(o => (o.DefineId, false)).ToArray();
        }

        foreach (var (defId, purchased) in slots)
        {
            var offerRule = catalog.CreditShopById[defId];
            shop.Offers.Add(new ShrekShopOffer
            {
                DefinitionId = offerRule.DefineId,
                Cost = ShrekAcademyCatalog.ToWireReward(offerRule.Price.EncType, offerRule.Price.Id, offerRule.Price.Quantity),
                Reward = ShrekAcademyCatalog.ToWireReward(offerRule.Item.EncType, offerRule.Item.Id, offerRule.Item.Quantity),
                CostBalance = creditBalance,
                Purchased = purchased,
                CanBuy = !purchased && creditBalance >= offerRule.Price.Quantity
            });
        }
        state.Shop = shop;

        return state;
    }

    private static ShrekAcademyWindowState EnsureMutableWindow(
        SaveData data,
        ulong accountId,
        ShrekSeasonWindow window,
        DateTimeOffset now,
        ShrekAcademyCatalog catalog)
    {
        data.ShrekAcademy ??= new ShrekAcademySaveState();
        if (!data.ShrekAcademy.Accounts.TryGetValue(accountId, out var accState))
        {
            accState = new ShrekAcademyAccountState();
            data.ShrekAcademy.Accounts.Add(accountId, accState);
        }

        var today = ShrekAcademyCatalog.BusinessDay(now);
        var weekIdx = window.WeekIndex(now);

        if (!accState.Windows.TryGetValue(window.WindowId, out var ws))
        {
            ws = new ShrekAcademyWindowState
            {
                WindowId = window.WindowId,
                SeasonDefineId = window.Template.DefineId,
                SelectedRewardGroup = window.Template.GroupId,
                DailyBusinessDay = today,
                WeeklyIndex = weekIdx,
                ShopBusinessDay = today
            };
            PopulateShopSlots(ws, catalog, $"shop:{accountId}:{window.WindowId}:{today}:0");
            accState.Windows.Add(window.WindowId, ws);
            return ws;
        }

        if (!string.Equals(ws.DailyBusinessDay, today, StringComparison.Ordinal))
        {
            ws.DailyBusinessDay = today;
            ws.DailyCounters.Clear();
            ws.ClaimedDailyMissionIds.Clear();
        }

        if (ws.WeeklyIndex != weekIdx)
        {
            ws.WeeklyIndex = weekIdx;
            ws.WeeklyCounters.Clear();
            ws.ClaimedWeeklyMissionIds.Clear();
        }

        if (!string.Equals(ws.ShopBusinessDay, today, StringComparison.Ordinal) ||
            ws.ShopSlots.Count != (int)catalog.Policy.CreditShop.SlotCount)
        {
            ws.ShopBusinessDay = today;
            ws.ShopRefreshesUsedToday = 0;
            ws.ShopRefreshGeneration = 0;
            PopulateShopSlots(ws, catalog, $"shop:{accountId}:{window.WindowId}:{today}:0");
        }

        return ws;
    }

    private static void PopulateShopSlots(ShrekAcademyWindowState ws, ShrekAcademyCatalog catalog, string seed)
    {
        ws.ShopSlots.Clear();
        var drawn = catalog.DrawShopOffers(seed);
        for (var i = 0; i < drawn.Count; i++)
        {
            ws.ShopSlots.Add(new ShrekAcademyShopSlotState
            {
                Slot = checked((uint)(i + 1)),
                DefinitionId = drawn[i].DefineId,
                Purchased = false
            });
        }
    }

    private static ulong AdvanceExperienceByLevels(ShrekAcademyCatalog catalog, ulong currentExp, uint currentLevel, ulong currentStart, uint levelsToAdd)
    {
        var targetLevel = Math.Min(ShrekAcademyCatalog.MaxLevel, checked(currentLevel + levelsToAdd));
        var progressInLevel = currentExp >= currentStart ? currentExp - currentStart : 0UL;
        var targetStart = catalog.ExperienceForLevel(targetLevel);
        if (targetLevel >= ShrekAcademyCatalog.MaxLevel) return targetStart;
        var nextStart = catalog.ExperienceForLevel(targetLevel + 1);
        var maxCarry = nextStart > targetStart ? nextStart - targetStart - 1 : 0UL;
        return checked(targetStart + Math.Min(progressInLevel, maxCarry));
    }

    private static uint EffectiveRewardGroup(ShrekAcademyWindowState ws) =>
        ws.SelectedRewardGroup is >= 1 and <= ShrekAcademyCatalog.MaxRewardGroupId ? ws.SelectedRewardGroup : 1u;

    private static (int TrackMode, uint Level) ParseLevelSelector(ExecuteShrekAcademyActionRequest request)
    {
        var rule = request.RuleId ?? "";
        if (rule.StartsWith("normal:", StringComparison.OrdinalIgnoreCase))
            return (1, ParsePositiveUint(rule[7..]));
        if (rule.StartsWith("senior:", StringComparison.OrdinalIgnoreCase))
            return (2, ParsePositiveUint(rule[7..]));
        if (rule.StartsWith("1:", StringComparison.Ordinal))
            return (1, ParsePositiveUint(rule[2..]));
        if (rule.StartsWith("2:", StringComparison.Ordinal))
            return (2, ParsePositiveUint(rule[2..]));
        if (string.Equals(rule, "normal", StringComparison.OrdinalIgnoreCase))
            return (1, request.Slot != 0 ? request.Slot : request.Quantity);
        if (string.Equals(rule, "senior", StringComparison.OrdinalIgnoreCase))
            return (2, request.Slot != 0 ? request.Slot : request.Quantity);
        if (uint.TryParse(rule, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLv) && parsedLv > 0)
            return (request.Choice is 1 or 2 ? (int)request.Choice : 0, parsedLv);
        if (string.IsNullOrEmpty(rule) && request.Slot > 0)
            return (request.Choice is 1 or 2 ? (int)request.Choice : 0, request.Slot);
        return (0, 0);
    }

    private static uint ParsePositiveUint(string text) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0u;

    private static uint ParseUintRuleOrSlot(string? ruleId, uint fallback)
    {
        if (!string.IsNullOrEmpty(ruleId) &&
            uint.TryParse(ruleId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
            return parsed;
        return fallback;
    }

    private static void ValidateWire(ExecuteShrekAcademyActionRequest request, ReadOnlySpan<byte> wire)
    {
        if (request.OperationId.Length != 16)
            throw Reject(ResultCode.BadPayload, "史莱克学院操作需要16字节幂等操作编号。");
        if (!wire.IsEmpty && !wire.SequenceEqual(request.ToByteArray()))
            throw Reject(ResultCode.BadPayload, "史莱克学院请求必须使用规范 Protobuf 编码。");
        if (request.Action is not (ActionClaimTask or ActionClaimLevel or ActionBuyLevel or ActionActivateSenior or
            ActionShopBuy or ActionShopRefresh or ActionShopView or ActionSelectGroup))
            throw Reject(ResultCode.BadPayload, $"未知的史莱克学院操作类型: {request.Action}");
    }

    private static ShrekAcademyReceipt ReadReceipt(OperationRecord record, ByteString operationId, uint command, ShrekAcademyCatalog catalog)
    {
        if (record.ReceiptFormat != ReceiptFormat || command != ExecuteCommand || operationId.Length != 16)
            throw new InvalidDataException("ShrekAcademy operation receipt header is invalid.");
        ShrekAcademyReceipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<ShrekAcademyReceipt>(record.Response)
                ?? throw new InvalidDataException("ShrekAcademy receipt payload is null.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("ShrekAcademy receipt payload JSON is invalid.", ex);
        }

        if (receipt.Version != ReceiptFormat ||
            receipt.SourceSha256 != catalog.SourceSha256 ||
            receipt.PolicySha256 != catalog.PolicySha256 ||
            receipt.Command != ExecuteCommand ||
            receipt.AccountId == 0 ||
            receipt.WindowId == 0 ||
            receipt.Request is null || receipt.Response is null ||
            FormationReceiptPolicy.Hash(receipt.Request) != record.RequestSha256)
            throw new InvalidDataException("ShrekAcademy receipt failed integrity/hash verification.");

        var req = ExecuteShrekAcademyActionRequest.Parser.ParseFrom(receipt.Request);
        if (!req.OperationId.Equals(operationId) || req.Action != receipt.Action)
            throw new InvalidDataException("ShrekAcademy receipt request does not match operation identity.");

        if (receipt.Action is ActionClaimTask or ActionClaimLevel or ActionShopBuy or ActionShopView or ActionSelectGroup)
        {
            if (receipt.DiamondCost != 0 || receipt.VoucherCost != 0)
                throw new InvalidDataException($"ShrekAcademy non-diamond action {receipt.Action} recorded diamond/voucher spend.");
        }
        else if (receipt.Action == ActionBuyLevel && receipt.DiamondCost == 0)
        {
            throw new InvalidDataException("ShrekAcademy buy-level receipt recorded zero diamond cost.");
        }
        else if (receipt.Action == ActionActivateSenior && receipt.VoucherCost == 0 && receipt.DiamondCost == 0)
        {
            throw new InvalidDataException("ShrekAcademy senior activation receipt recorded zero voucher and zero diamond cost.");
        }

        return receipt;
    }

    private static void ReconcileSnapshots(ExecuteShrekAcademyActionResponse response, EnterWorldResponse world)
    {
        for (var i = 0; i < response.Wallet.Count; i++)
            response.Wallet[i].Balance = GetCurrencyBalance(world, response.Wallet[i].CurrencyId);
        for (var i = 0; i < response.Inventory.Count; i++)
            response.Inventory[i].Quantity = GetItemQuantity(world, response.Inventory[i].ItemId);
    }

    private static ulong GetCurrencyBalance(EnterWorldResponse world, uint currencyId) =>
        world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyId)?.Balance ?? 0UL;

    private static CurrencyBalance RequireCurrencyRow(EnterWorldResponse world, uint currencyId)
    {
        var row = world.Wallet.Baseline.Currencies.SingleOrDefault(c => c.CurrencyId == currencyId);
        if (row is null)
        {
            row = new CurrencyBalance { CurrencyId = currencyId, Balance = 0 };
            world.Wallet.Baseline.Currencies.Add(row);
        }
        return row;
    }

    private static ulong GetItemQuantity(EnterWorldResponse world, uint itemId) =>
        world.Inventory.Baseline.Items.SingleOrDefault(i => i.ItemId == itemId)?.Quantity ?? 0UL;

    private static string OperationKey(ulong accountId, ByteString operationId) =>
        $"{accountId}/{ExecuteCommand}/{Convert.ToHexString(operationId.Span)}";

    private static bool TryParseNumericOperationKey(string key, out ulong accountId, out ushort command)
    {
        accountId = 0;
        command = 0;
        var first = key.IndexOf('/');
        if (first <= 0) return false;
        var second = key.IndexOf('/', first + 1);
        if (second <= first + 1) return false;
        if (!ulong.TryParse(key.AsSpan(0, first), NumberStyles.None, CultureInfo.InvariantCulture, out accountId) || accountId == 0)
            return false;
        return ushort.TryParse(key.AsSpan(first + 1, second - first - 1), NumberStyles.None, CultureInfo.InvariantCulture, out command);
    }

    private static void TryObserveEquipmentGrowth(OperationRecord record, Dictionary<string, ulong> deltas)
    {
        try
        {
            using var json = JsonDocument.Parse(record.Response);
            if (!json.RootElement.TryGetProperty("Request", out var reqProp)) return;
            var req = AdvanceEquipmentGrowthRequest.Parser.ParseFrom(reqProp.GetBytesFromBase64());
            uint applied = 1;
            if (json.RootElement.TryGetProperty("Response", out var respProp))
            {
                var resp = AdvanceEquipmentGrowthResponse.Parser.ParseFrom(respProp.GetBytesFromBase64());
                applied = Math.Max(1u, resp.AppliedTotal);
            }
            if (req.GrowthType == EquipmentGrowthType.Star)
                deltas["EquipmentUpStar"] = checked(deltas.GetValueOrDefault("EquipmentUpStar") + applied);
            else if (req.GrowthType is EquipmentGrowthType.Quench or EquipmentGrowthType.GodQuench)
                deltas["EquipJewelImprove"] = checked(deltas.GetValueOrDefault("EquipJewelImprove") + applied);
        }
        catch
        {
            // Ignore unrelated or historical format variations during passive observation.
        }
    }

    private static void TryObserveWorldChat(OperationRecord record, Dictionary<string, ulong> deltas)
    {
        try
        {
            if (record.ChatReceipt is { Request: { Length: > 0 } rawReq })
            {
                var req = SendChatMessageRequest.Parser.ParseFrom(rawReq);
                if (req.Channel == ChatChannel.World)
                    deltas["WorldChat"] = checked(deltas.GetValueOrDefault("WorldChat") + 1);
            }
        }
        catch
        {
        }
    }

    private static void TryObserveDress(OperationRecord record, Dictionary<string, ulong> deltas)
    {
        try
        {
            using var json = JsonDocument.Parse(record.Response);
            if (!json.RootElement.TryGetProperty("Request", out var reqProp)) return;
            var req = OperateDressRequest.Parser.ParseFrom(reqProp.GetBytesFromBase64());
            if (req.Operation == DressOperation.Strengthen)
                deltas["QhDress"] = checked(deltas.GetValueOrDefault("QhDress") + 1);
            else if (req.Operation == DressOperation.Breakthrough)
                deltas["TpDress"] = checked(deltas.GetValueOrDefault("TpDress") + 1);
        }
        catch
        {
        }
    }

    private static void TryObserveWorldBoss(OperationRecord record, Dictionary<string, ulong> deltas)
    {
        try
        {
            using var json = JsonDocument.Parse(record.Response);
            if (!json.RootElement.TryGetProperty("Request", out var reqProp)) return;
            var req = ExecuteFeatureActionRequest.Parser.ParseFrom(reqProp.GetBytesFromBase64());
            if (req.Action == "world-attack")
                deltas["World_Boss"] = checked(deltas.GetValueOrDefault("World_Boss") + 1);
        }
        catch
        {
        }
    }

    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
