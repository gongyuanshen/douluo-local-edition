using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Growth.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class HeartMethodProgress
{
    public required string Version { get; set; }
    public required string SourceSha256 { get; set; }
    public required string PolicySha256 { get; set; }
    public required ulong Sequence { get; set; }
    public required byte[] State { get; set; }
    public required Dictionary<ulong, uint[]> PreviewRetainedRows { get; set; }
}
public sealed record HeartMethodContext(GrowthState State)
{
    public SoulCoreCombatContext? SoulCore {get;init;}
    public TitleCombatContext? Title {get;init;}
    [System.Text.Json.Serialization.JsonIgnore]
    public long? CurrentEvaluationAtMs {get;init;}
}
public sealed record HeartMethodDraw(int Upper, int Value);
public sealed record HeartMethodReceipt(string Version, string SourceSha256, string PolicySha256, ulong AccountId,
    ulong Sequence, ushort Command, byte[] Request, HeartMethodProgress? Before, HeartMethodProgress After,
    byte[] WorldBefore, byte[] PartnerBefore, byte[] Response, HeartMethodDraw[] Draws, long AtSeconds,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SoulCoreProgress? SoulCoreBefore=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] WorldPublicationStamp? Publication=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TitleCombatContext? TitleBefore=null);

public sealed class HeartMethodService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes,
    HeroGrowth growth, Func<int, int> draw)
{
    public const string CoreContextReceiptFormat="heart-method-v2-core-context";
    public const GrowthAction AutoWashAction = (GrowthAction)18;
    public const GrowthAction ResetAction = (GrowthAction)19;
    public const uint MaxLevel = HeartMethodCatalog.MaxLevel;
    public const uint MaxBreakthroughLevel = HeartMethodCatalog.MaxBreakthroughLevel;
    public sealed record HeartMethodResetRefund(
        ulong UpgradePills,
        ulong BreakthroughMaterials,
        ulong Diamonds,
        ulong Insights,
        ulong AdvancedBreakthroughStones);
    public static HeartMethodResetRefund ResetRefundsDetailed(uint level, uint breakthroughLevel)
    {
        if (level > MaxLevel)
            throw new InvalidDataException($"Unsupported heart-method level {level}.");
        if (breakthroughLevel > MaxBreakthroughLevel)
            throw new InvalidDataException($"Unsupported heart-method breakthrough level {breakthroughLevel}.");
        if (level > (breakthroughLevel + 1u) * 50u)
            throw new InvalidDataException($"Heart-method level {level} exceeds breakthrough {breakthroughLevel} cap.");
        if (breakthroughLevel > 0u && level < breakthroughLevel * 50u)
            throw new InvalidDataException($"Heart-method level {level} is below breakthrough {breakthroughLevel} floor.");
        // Frozen 92e949e1 Lv1..150 branch (Lv150 => exact 310,000 pills), extended smoothly for Lv151..300.
        var baseLevel = Math.Min(level, 150u);
        var tier1 = Math.Min(baseLevel, 50u);
        var tier2 = baseLevel > 50u ? Math.Min(baseLevel, 100u) - 50u : 0u;
        var tier3 = baseLevel > 100u ? baseLevel - 100u : 0u;
        var pills = checked(tier1 * 200uL + tier2 * 1000uL + tier3 * 5000uL);
        var insights = 0uL;
        if (level > 150u)
        {
            pills = checked(pills + (level - 150u) * 5000uL);
            var insightTier1 = level > 200u ? Math.Min(level, 250u) - 200u : 0u;
            var insightTier2 = level > 250u ? level - 250u : 0u;
            insights = checked(insightTier1 * 800uL + insightTier2 * 1000uL);
        }
        var materials = breakthroughLevel switch
        {
            0 => 0uL,
            1 => 30000uL,
            2 => 80000uL,
            3 => 130000uL,
            4 => 180000uL,
            5 => 230000uL,
            _ => throw new InvalidDataException($"Unsupported heart-method breakthrough level {breakthroughLevel}.")
        };
        var diamonds = breakthroughLevel switch
        {
            0 => 0uL,
            1 => 5000uL,
            >= 2 and <= 5 => 13000uL,
            _ => throw new InvalidDataException($"Unsupported heart-method breakthrough level {breakthroughLevel}.")
        };
        var advancedStones = breakthroughLevel switch
        {
            0 or 1 or 2 => 0uL,
            3 => 1uL,
            4 => 3uL,
            5 => 8uL,
            _ => throw new InvalidDataException($"Unsupported heart-method breakthrough level {breakthroughLevel}.")
        };
        return new(pills, materials, diamonds, insights, advancedStones);
    }
    public static (ulong UpgradePills, ulong BreakthroughMaterials, ulong Diamonds) ResetRefunds(uint level, uint breakthroughLevel)
    {
        var refund = ResetRefundsDetailed(level, breakthroughLevel);
        return (refund.UpgradePills, refund.BreakthroughMaterials, refund.Diamonds);
    }
    private static string LedgerKind(GrowthAction action) =>
        action == AutoWashAction ? "HeartMethodAutoWash" : action.ToString();
    private static HeartMethodProgress NewProgress() => new() { Version = HeartMethodCatalog.Version,
        SourceSha256 = HeartMethodCatalog.SourceSha256, PolicySha256 = HeartMethodCatalog.PolicySha256,
        Sequence = 0, State = new GrowthState().ToByteArray(), PreviewRetainedRows = [] };
    private static HeartMethodProgress Clone(HeartMethodProgress value) =>
        JsonSerializer.Deserialize<HeartMethodProgress>(JsonSerializer.SerializeToUtf8Bytes(value))!;
    public static HeartMethodContext? Context(AccountRecord account, DateTimeOffset now)
    {
        var context=Context(account.HeartMethods, now, SoulCoreService.CombatContext(account.SoulCore));
        var world=WorldService.ReadSavedWorld(account);
        var title=TitleEffects.Capture(account,world,now);
        if (context is null && title is null && NightMarketBuffEffects.Read(world) is null) return null;
        return new(context?.State??new GrowthState()){SoulCore=context?.SoulCore,Title=title,CurrentEvaluationAtMs=now.ToUnixTimeMilliseconds()};
    }
    public static HeartMethodContext? Context(HeartMethodProgress? progress,DateTimeOffset now,SoulCoreCombatContext? core,TitleCombatContext? title=null)
    {
        var heart=Context(progress,now);
        if(title is not null)TitleEffects.Validate(title);
        return core is null&&title is null?heart:new(heart?.State??new GrowthState()){SoulCore=core,Title=title};
    }
    public static HeartMethodContext? Context(HeartMethodProgress? progress, DateTimeOffset now)
    {
        if (progress is null) return null;
        ValidateShape(progress);
        var state = GrowthState.Parser.ParseFrom(progress.State);
        Normalize(state, now.ToUnixTimeSeconds());
        return new(state);
    }

    public GetGrowthStateResponse Read(ulong accountId, GetGrowthStateRequest request)
    {
        if (!request.Equals(new GetGrowthStateRequest { HeroInstanceId = request.HeroInstanceId }))
            throw Reject(ResultCode.BadPayload, "Heart-method read includes fields outside the native selected-hero request.");
        DateTimeOffset? observedAt = null;
        return store.ResolveNoOpOrCommit(data => ReadCore(data, commit: false), data => ReadCore(data, commit: true)!);

        GetGrowthStateResponse? ReadCore(SaveData data, bool commit)
        {
            var capturedAt = observedAt ??= clock.GetUtcNow();
            var (account, world, hero, partners, _) = heroes.ReadRole(data, accountId, request.HeroInstanceId == 0 ? 1 : request.HeroInstanceId,projectionTime:capturedAt);
            var before = account.HeartMethods is null ? null : Clone(account.HeartMethods);
            var next = before is null ? NewProgress() : Clone(before);
            var state = GrowthState.Parser.ParseFrom(next.State); var at = capturedAt.ToUnixTimeSeconds();
            growth.ApplyFormation(world, partners, Context(account, capturedAt));
            Normalize(state, at);
            var opens = hero.Level >= 120 && state.HeartMethods.All(row => row.HeroInstanceId != hero.HeroInstanceId);
            if (!opens && (before is not null ? state.ToByteArray().SequenceEqual(before.State) : state.HeartMethods.Count == 0))
                return Publish(data,account,StampReceipt(data,account,new GetGrowthStateResponse { State = Project(account, world, hero.HeroInstanceId, at) }, world),world,capturedAt);
            if (!commit) return null;

            var draws = new List<HeartMethodDraw>();
            int Sample(int upper) { var value = draw(upper); CheckDraw(upper, value); draws.Add(new(upper, value)); return value; }
            if (opens)
            {
                var method = new DLHH.Protocol.Growth.V1.HeartMethod { HeroInstanceId = hero.HeroInstanceId };
                method.Attributes.Add(new HeartMethodAttribute { Row = 1, AttributeId = checked((uint)Sample(148) + 1), Using = true });
                state.HeartMethods.Add(method);
            }
            next.State = state.ToByteArray();
            next.Sequence++;
            var worldBefore = world.ToByteArray();
            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            account.HeartMethods = next;
            growth.ApplyFormation(world, partners, Context(account, capturedAt));
            var response = StampReceipt(data,account,new GetGrowthStateResponse { State = Project(account, world, hero.HeroInstanceId, at) }, world);
            var operationId=ByteString.CopyFrom(Guid.NewGuid().ToByteArray());
            var sealsPartner = hero.HeroInstanceId > 1;
            AddReceipt(data, account, 223, operationId, request.ToByteArray(), before, next,
                worldBefore, partners.ToByteArray(), response.ToByteArray(), draws.ToArray(), capturedAt,TitleEffects.Capture(account,world,capturedAt), deferCurrent: sealsPartner);
            account.World = world.ToByteArray();
            if(sealsPartner)
                PartnerInvestmentLedger.Seal(data,$"{accountId}/223/{Convert.ToHexString(operationId.Span)}",investmentCapture,"HeartMethodOpen",HeartMethodCatalog.SourceSha256);
            return Publish(data,account,response,world,capturedAt);
        }
    }

    public ExecuteGrowthActionResponse Execute(ulong accountId, ExecuteGrowthActionRequest request)
    {
        ValidateRequest(request);
        var key = $"{accountId}/224/{Convert.ToHexString(request.OpId.Span)}"; var hash = Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var capturedAt=clock.GetUtcNow();
            var (account, world, hero, partners, _) = heroes.ReadRole(data, accountId, request.HeroInstanceId,projectionTime:capturedAt);
            var at = capturedAt.ToUnixTimeSeconds();
            growth.ApplyFormation(world, partners, Context(account, capturedAt));
            if (data.Operations.TryGetValue(key, out var committed))
            {
                if (committed.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Heart-method operation ID was already used with different arguments.");
                ValidateCommitted(committed, accountId, 224, request.OpId);
                var original = JsonSerializer.Deserialize<HeartMethodReceipt>(committed.Response)!;
                var replay = ExecuteGrowthActionResponse.Parser.ParseFrom(original.Response);
                Reconcile(replay, account, world, hero.HeroInstanceId, at); replay.Replayed = true; return Publish(data,account,StampReceipt(data,account,replay,world),world,capturedAt);
            }
            if (hero.Level < 120) throw Reject(ResultCode.RequestConflict, "Heart method opens at partner level120.");
            if (account.HeartMethods is null || GrowthState.Parser.ParseFrom(account.HeartMethods.State).HeartMethods.All(row => row.HeroInstanceId != hero.HeroInstanceId))
                throw Reject(ResultCode.RequestConflict, "Open the selected partner's heart-method page before operating.");
            var before = Clone(account.HeartMethods); var next = Clone(before); var worldBefore = world.ToByteArray();
            var investmentCapture=PartnerInvestmentLedger.Capture(account,hero.HeroInstanceId,world,partners);
            var draws = new List<HeartMethodDraw>();
            int Sample(int upper) { var value = draw(upper); CheckDraw(upper, value); draws.Add(new(upper, value)); return value; }
            var response = Apply(world, partners, next, request, at, Sample); account.HeartMethods = next;
            growth.ApplyFormation(world, partners, Context(account, capturedAt));
            Reconcile(response, account, world, hero.HeroInstanceId, at);
            response=StampReceipt(data,account,response,world);
            var sealsPartner = hero.HeroInstanceId > 1 && request.Action != GrowthAction.HeartMethodActivatePrivilege;
            AddReceipt(data, account, 224, request.OpId, request.ToByteArray(), before, next, worldBefore,
                partners.ToByteArray(), response.ToByteArray(), draws.ToArray(), capturedAt,TitleEffects.Capture(account,world,capturedAt), deferCurrent: sealsPartner);
            account.World = world.ToByteArray(); account.PartnerState = partners.ToByteArray();
            if(sealsPartner)
                PartnerInvestmentLedger.Seal(data,key,investmentCapture,LedgerKind(request.Action),HeartMethodCatalog.SourceSha256);
            return Publish(data,account,response,world,capturedAt);
        });
    }

    private static ExecuteGrowthActionResponse Apply(EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        HeartMethodProgress next, ExecuteGrowthActionRequest request, long at, Func<int, int> sample)
    {
        var state = GrowthState.Parser.ParseFrom(next.State); Normalize(state, at);
        var method = state.HeartMethods.Single(row => row.HeroInstanceId == request.HeroInstanceId);
        var response = new ExecuteGrowthActionResponse(); var rows = request.RetainedRows.ToArray();
        void ClearPreview() { method.WashPreview.Clear(); next.PreviewRetainedRows.Remove(method.HeroInstanceId); }
        void RequireItem(uint id, ulong quantity)
        {
            if (quantity == 0) return;
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id);
            if (item is null || item.Quantity < quantity) throw Reject(ResultCode.ItemNotEnough, "Heart-method exact source materials are insufficient.");
        }
        void RequireDiamonds(ulong amount)
        {
            if (amount == 0) return;
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            if (currency.Balance < amount) throw Reject(ResultCode.ShopCurrencyNotEnough, "Heart-method actual diamond balance is insufficient.");
        }
        void Item(uint id, ulong quantity)
        {
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id);
            if (item is null || item.Quantity < quantity) throw Reject(ResultCode.ItemNotEnough, "Heart-method exact source materials are insufficient.");
            item.Quantity -= quantity; if (item.Quantity == 0) world.Inventory.Baseline.Items.Remove(item);
            response.ItemPatches.Add(new GrowthItemPatch { ItemId = id });
        }
        void Diamonds(ulong amount)
        {
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            if (currency.Balance < amount) throw Reject(ResultCode.ShopCurrencyNotEnough, "Heart-method actual diamond balance is insufficient.");
            currency.Balance -= amount; response.CurrencyPatches.Add(new GrowthCurrencyPatch { CurrencyId = 3 });
        }
        void CreditItem(uint id, ulong quantity)
        {
            if (quantity == 0) return;
            var item = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == id);
            if (item is null)
            {
                item = new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = id, Quantity = quantity };
                world.Inventory.Baseline.Items.Add(item);
            }
            else item.Quantity = checked(item.Quantity + quantity);
            response.ItemPatches.Add(new GrowthItemPatch { ItemId = id });
        }
        void CreditDiamonds(ulong amount)
        {
            if (amount == 0) return;
            var currency = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == 3);
            currency.Balance = checked(currency.Balance + amount);
            response.CurrencyPatches.Add(new GrowthCurrencyPatch { CurrencyId = 3 });
        }
        switch (request.Action)
        {
            case GrowthAction.HeartMethodUpgrade:
                if (method.Level >= MaxLevel || method.Level == (method.BreakthroughLevel + 1) * 50)
                    throw Reject(ResultCode.RequestConflict, "Heart-method maximum level or required breakthrough prevents this upgrade.");
                var pillCost = HeartMethodCatalog.UpgradePillCost(method.Level);
                var insightCost = HeartMethodCatalog.UpgradeInsightCost(method.Level);
                RequireItem(HeartMethodCatalog.UpgradePillItemId, pillCost);
                RequireItem(HeartMethodCatalog.InsightItemId, insightCost);
                Item(HeartMethodCatalog.UpgradePillItemId, pillCost);
                if (insightCost > 0) Item(HeartMethodCatalog.InsightItemId, insightCost);
                method.Level++; ClearPreview(); break;
            case GrowthAction.HeartMethodBreakthrough:
                if (method.BreakthroughLevel >= MaxBreakthroughLevel || method.Level != (method.BreakthroughLevel + 1) * 50)
                    throw Reject(ResultCode.RequestConflict, "Heart-method breakthroughs occur once each at 50, 100, 150, 200 and 250.");
                var (btMaterials, btDiamonds, btAdvancedStones) = HeartMethodCatalog.BreakthroughCost(method.BreakthroughLevel);
                RequireItem(HeartMethodCatalog.BreakthroughMaterialItemId, btMaterials);
                RequireItem(HeartMethodCatalog.AdvancedBreakthroughStoneItemId, btAdvancedStones);
                RequireDiamonds(btDiamonds);
                Item(HeartMethodCatalog.BreakthroughMaterialItemId, btMaterials);
                if (btAdvancedStones > 0) Item(HeartMethodCatalog.AdvancedBreakthroughStoneItemId, btAdvancedStones);
                if (btDiamonds > 0) Diamonds(btDiamonds);
                method.BreakthroughLevel++;
                if (method.Attributes.Count < HeartMethodCatalog.ExpectedAttributeCount(method.BreakthroughLevel))
                {
                    var candidates = HeartMethodCatalog.Approved.Attributes.Keys.Order().Except(method.Attributes.Select(row => row.AttributeId)).ToArray();
                    method.Attributes.Add(new HeartMethodAttribute { Row = checked((uint)method.Attributes.Count + 1u), AttributeId = candidates[sample(candidates.Length)] });
                }
                ClearPreview(); break;
            case GrowthAction.HeartMethodWash:
            case GrowthAction.HeartMethodWashPreview:
                if (rows.Length >= method.Attributes.Count || rows.Any(row => row > method.Attributes.Count))
                    throw Reject(ResultCode.BadPayload, "Wash must redraw at least one currently unlocked row.");
                Item(HeartMethodCatalog.WashStoneItemId, HeartMethodCatalog.WashStoneCost(rows.Length));
                ClearPreview();
                foreach (var row in method.Attributes)
                {
                    var replacement = row.Clone();
                    if (!rows.Contains(row.Row))
                    {
                        var roll = sample(10000); var quality = 1u;
                        foreach (var weight in HeartMethodCatalog.QualityWeights) { if (roll < weight) break; roll -= weight; quality++; }
                        var pool = HeartMethodCatalog.Approved.Attributes.Values.Where(value => value.Quality == quality).OrderBy(value => value.Id).ToArray();
                        replacement.AttributeId = pool[sample(pool.Length)].Id;
                    }
                    method.WashPreview.Add(replacement);
                }
                next.PreviewRetainedRows[method.HeroInstanceId] = rows; break;
            case GrowthAction.HeartMethodWashReplace:
                if (method.WashPreview.Count == 0 || !next.PreviewRetainedRows.TryGetValue(method.HeroInstanceId, out var retained) || !retained.SequenceEqual(rows))
                    throw Reject(ResultCode.RequestConflict, "Wash preview or retained set changed; wash again before accepting.");
                method.Attributes.Clear(); method.Attributes.Add(method.WashPreview.Select(row => row.Clone())); ClearPreview(); break;
            case GrowthAction.HeartMethodWashDiscard:
                if (method.WashPreview.Count == 0) throw Reject(ResultCode.RequestConflict, "There is no paid wash preview to discard.");
                ClearPreview(); break;
            case AutoWashAction:
                if (rows.Length >= method.Attributes.Count || rows.Any(row => row > method.Attributes.Count))
                    throw Reject(ResultCode.BadPayload, "Auto-wash must redraw at least one currently unlocked row.");
                if (method.WashPreview.Count != 0 &&
                    (!next.PreviewRetainedRows.TryGetValue(method.HeroInstanceId, out var previewRetained) || !previewRetained.SequenceEqual(rows)))
                    throw Reject(ResultCode.RequestConflict, "Wash preview exists with different retained rows; replace or discard before changing locks.");
                var targetRule = HeartMethodCatalog.Approved.Attributes[request.DefinitionId];
                if (method.Attributes.Any(row => !rows.Contains(row.Row) &&
                    HeartMethodCatalog.MatchesAutoWashTarget(HeartMethodCatalog.Approved.Attributes[row.AttributeId], targetRule)))
                    throw Reject(ResultCode.RequestConflict, "Target heart-method attribute is already owned on an unlocked row.");
                if (method.WashPreview.Count != 0 &&
                    method.WashPreview.Any(row => !rows.Contains(row.Row) &&
                    HeartMethodCatalog.MatchesAutoWashTarget(HeartMethodCatalog.Approved.Attributes[row.AttributeId], targetRule)))
                {
                    method.Attributes.Clear();
                    method.Attributes.Add(method.WashPreview.Select(row => row.Clone()));
                    ClearPreview();
                    break;
                }
                var costPerWash = HeartMethodCatalog.WashStoneCost(rows.Length);
                var stockStones = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == HeartMethodCatalog.WashStoneItemId)?.Quantity ?? 0uL;
                if (stockStones < costPerWash)
                    throw Reject(ResultCode.ItemNotEnough, "Heart-method exact source materials are insufficient.");
                var maxIterations = (uint)Math.Min(request.Quantity, stockStones / costPerWash);
                ClearPreview();
                uint executed = 0;
                var matched = false;
                HeartMethodAttribute[]? lastRoll = null;
                for (var iteration = 0u; iteration < maxIterations; iteration++)
                {
                    executed++;
                    var rolled = new HeartMethodAttribute[method.Attributes.Count];
                    var hitThisRoll = false;
                    for (var i = 0; i < method.Attributes.Count; i++)
                    {
                        var currentRow = method.Attributes[i];
                        var candidate = currentRow.Clone();
                        if (!rows.Contains(currentRow.Row))
                        {
                            var roll = sample(10000); var quality = 1u;
                            foreach (var weight in HeartMethodCatalog.QualityWeights) { if (roll < weight) break; roll -= weight; quality++; }
                            var pool = HeartMethodCatalog.Approved.Attributes.Values.Where(value => value.Quality == quality).OrderBy(value => value.Id).ToArray();
                            candidate.AttributeId = pool[sample(pool.Length)].Id;
                            if (HeartMethodCatalog.MatchesAutoWashTarget(HeartMethodCatalog.Approved.Attributes[candidate.AttributeId], targetRule))
                                hitThisRoll = true;
                        }
                        rolled[i] = candidate;
                    }
                    lastRoll = rolled;
                    if (hitThisRoll)
                    {
                        matched = true;
                        break;
                    }
                }
                Item(HeartMethodCatalog.WashStoneItemId, checked(executed * costPerWash));
                if (matched)
                {
                    method.Attributes.Clear();
                    method.Attributes.Add(lastRoll!);
                    ClearPreview();
                }
                else
                {
                    method.WashPreview.Add(lastRoll!);
                    next.PreviewRetainedRows[method.HeroInstanceId] = rows;
                }
                break;
            case GrowthAction.HeartMethodActivatePrivilege:
                var privilege = state.Privileges.SingleOrDefault(row => row.PrivilegeId == request.PrivilegeId);
                Diamonds(request.PrivilegeId == 1 ? 3000uL : 5000uL);
                if (privilege is null) { privilege = new HeartMethodPrivilege { PrivilegeId = request.PrivilegeId }; state.Privileges.Add(privilege); }
                privilege.ActiveUntil = checked(Math.Max(at, privilege.ActiveUntil) + 30L * 86400L); privilege.PendingUntil = 0; break;
            case GrowthAction.HeartMethodSwitchAttributes:
                if (at < method.AttributeSwitchAvailableAt) throw Reject(ResultCode.RequestConflict, "Heart-method attribute switching has a60-minute local cooldown.");
                if (rows.Length == 0 || rows[0] != 1 || rows.Length > Slots(state, method, at) || rows.Any(row => row > method.Attributes.Count))
                    throw Reject(ResultCode.BadPayload, "Choose first row and only live privilege slots within the unlocked breakthrough rows.");
                foreach (var row in method.Attributes) row.Using = rows.Contains(row.Row);
                method.AttributeSwitchAvailableAt = checked(at + 3600); ClearPreview(); break;
            case ResetAction:
                if (method.HeroInstanceId != 1)
                    throw Reject(ResultCode.UnsupportedCommand, "仅主角支持心法独立重生，普通魂师请通过魂师重生重置。");
                if (method.Level == 0 && method.BreakthroughLevel == 0)
                    throw Reject(ResultCode.RequestConflict, "主角心法尚未升级或突破，无需重生。");
                var refund = ResetRefundsDetailed(method.Level, method.BreakthroughLevel);
                CreditItem(HeartMethodCatalog.UpgradePillItemId, refund.UpgradePills);
                CreditItem(HeartMethodCatalog.BreakthroughMaterialItemId, refund.BreakthroughMaterials);
                CreditItem(HeartMethodCatalog.InsightItemId, refund.Insights);
                CreditItem(HeartMethodCatalog.AdvancedBreakthroughStoneItemId, refund.AdvancedBreakthroughStones);
                CreditDiamonds(refund.Diamonds);
                ClearPreview();
                method.Level = 0;
                method.BreakthroughLevel = 0;
                method.AttributeSwitchAvailableAt = 0;
                method.Attributes.Clear();
                method.Attributes.Add(new HeartMethodAttribute { Row = 1, AttributeId = checked((uint)sample(148) + 1), Using = true });
                break;
            default: throw Reject(ResultCode.UnsupportedCommand, "This growth action is outside the implemented heart-method module.");
        }
        next.State = state.ToByteArray(); next.Sequence++; ValidateShape(next); return response;
    }

    private void Reconcile(ExecuteGrowthActionResponse response, AccountRecord account, EnterWorldResponse world, ulong heroId, long at)
    {
        response.State = Project(account, world, heroId, at);
        foreach (var patch in response.ItemPatches) patch.Quantity = world.Inventory.Baseline.Items.SingleOrDefault(row => row.ItemId == patch.ItemId)?.Quantity ?? 0;
        foreach (var patch in response.CurrencyPatches) patch.Balance = world.Wallet.Baseline.Currencies.Single(row => row.CurrencyId == patch.CurrencyId).Balance;
        response.CombatState = Combat(world);
    }
    private GrowthState Project(AccountRecord account, EnterWorldResponse world, ulong heroId, long at)
    {
        if(account.SoulCore is not null)return SoulCoreService.ProjectState(account,world,DateTimeOffset.FromUnixTimeSeconds(at),growth.SoulCores,growth);
        var state=ProjectHeartState(account.HeartMethods,world,at);
        state.DomainAura=growth.DomainAura.State(world,heroId);return state;
    }
    internal static GrowthState ProjectHeartState(HeartMethodProgress? progress,EnterWorldResponse world,long at)
    {
        var state = progress is null ? new GrowthState() : GrowthState.Parser.ParseFrom(progress.State);
        Normalize(state, at);
        var ownedIds = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.HeroInstanceId).ToHashSet();
        foreach (var retired in state.HeartMethods.Where(row => !ownedIds.Contains(row.HeroInstanceId)).ToArray()) state.HeartMethods.Remove(retired);
        foreach (var hero in world.Heroes.SelectMany(block => block.BaselineChunk.Heroes))
            if (state.HeartMethods.All(row => row.HeroInstanceId != hero.HeroInstanceId)) state.HeartMethods.Add(new DLHH.Protocol.Growth.V1.HeartMethod { HeroInstanceId = hero.HeroInstanceId });
        return state;
    }
    private GetGrowthStateResponse Publish(SaveData data,AccountRecord account,GetGrowthStateResponse response,EnterWorldResponse world,DateTimeOffset capturedAt)
    {
        if(account.SoulCore is null)return response;
        var snapshot=SoulCoreService.PublicationWorld(account,world,growth,capturedAt);
        return SoulCoreService.PublishGrowth(response,account,snapshot,growth,SoulCoreService.CurrentStamp(data,account.AccountId),capturedAt);
    }
    private ExecuteGrowthActionResponse Publish(SaveData data,AccountRecord account,ExecuteGrowthActionResponse response,EnterWorldResponse world,DateTimeOffset capturedAt)
    {
        if(account.SoulCore is null)return response;
        var snapshot=SoulCoreService.PublicationWorld(account,world,growth,capturedAt);
        return SoulCoreService.PublishGrowth(response,account,snapshot,growth,SoulCoreService.CurrentStamp(data,account.AccountId),capturedAt);
    }
    private static GetGrowthStateResponse StampReceipt(SaveData data,AccountRecord account,GetGrowthStateResponse response,EnterWorldResponse world)=>account.SoulCore is null?HeartMethodProtocol.Stamp(response,world):GrowthDomainProtocol.StampReceipt(response,account,world,SoulCoreService.CurrentStamp(data,account.AccountId));
    private static ExecuteGrowthActionResponse StampReceipt(SaveData data,AccountRecord account,ExecuteGrowthActionResponse response,EnterWorldResponse world)=>account.SoulCore is null?HeartMethodProtocol.Replace(response,world):GrowthDomainProtocol.StampReceipt(response,account,world,SoulCoreService.CurrentStamp(data,account.AccountId));
    private static EnterWorldResponse ReadSnapshot(HeartMethodReceipt receipt,IMessage response)
    {
        if(receipt.SoulCoreBefore is null)return HeartMethodProtocol.Read(response,receipt.Command);
        var header=GrowthDomainProtocol.ReadReceipt(response,receipt.Command,receipt.AccountId);var core=receipt.SoulCoreBefore;
        if(header.Publication!=receipt.Publication||header.CoreSequence!=core.Sequence||header.ShopGeneration!=core.ShopGeneration||header.ChallengeGeneration!=core.ChallengeGeneration||header.ChallengeBand!=core.ChallengeBand||header.FormationId!=core.FormationId||header.NextFreeAtMs!=core.NextFreeAtMs||header.PurchasedRefreshes!=core.PurchasedRefreshCount)throw new InvalidDataException("Heart Core-context response generation/publication differs from its frozen predecessor.");
        return header.World;
    }
    internal static SoulCoreCombatContext? FrozenCoreContext(OperationRecord operation)=>SoulCoreService.CombatContext(JsonSerializer.Deserialize<HeartMethodReceipt>(operation.Response)!.SoulCoreBefore);
    private static int Slots(GrowthState state, DLHH.Protocol.Growth.V1.HeartMethod method, long at) =>
        Math.Min(method.Attributes.Count, 1 + state.Privileges.Count(row => row.ActiveUntil > at));
    private static void Normalize(GrowthState state, long at)
    {
        foreach (var method in state.HeartMethods)
        {
            var retained = 0; var slots = Slots(state, method, at);
            foreach (var row in method.Attributes.OrderBy(row => row.Row))
            {
                if (row.Row == 1) row.Using = true;
                if (row.Using && ++retained > slots) row.Using = false;
            }
            foreach (var preview in method.WashPreview) preview.Using = method.Attributes.Single(row => row.Row == preview.Row).Using;
        }
    }
    private void AddReceipt(SaveData data, AccountRecord account, ushort command, ByteString operationId, byte[] request,
        HeartMethodProgress? before, HeartMethodProgress after, byte[] worldBefore, byte[] partners, byte[] response, HeartMethodDraw[] draws, DateTimeOffset capturedAt,TitleCombatContext? titleBefore, bool deferCurrent = false)
    {
        var at = capturedAt.ToUnixTimeSeconds();
        var receipt = new HeartMethodReceipt(HeartMethodCatalog.Version, HeartMethodCatalog.SourceSha256, HeartMethodCatalog.PolicySha256,
            account.AccountId, after.Sequence, command, request, before, Clone(after), worldBefore, partners, response, draws, at,account.SoulCore is null?null:SoulCoreService.Copy(account.SoulCore),account.SoulCore is null?null:SoulCoreService.CurrentStamp(data,account.AccountId),titleBefore);
        var operation = new OperationRecord {
            ReceiptFormat = account.SoulCore is null?HeartMethodCatalog.Version:CoreContextReceiptFormat, RequestSha256 = Hash(request), Response = JsonSerializer.SerializeToUtf8Bytes(receipt), TitleContext=titleBefore,
            CommittedAtMs = capturedAt.ToUnixTimeMilliseconds() };
        ValidateCommitted(operation, account.AccountId, command, operationId); ValidateFrozenSource(operation, receipt);
        var key=$"{account.AccountId}/{command}/{Convert.ToHexString(operationId.Span)}";data.Operations.Add(key,operation);
        if(!deferCurrent && (account.SoulCore is not null||titleBefore is not null))FormationReceiptPolicy.AddCurrent(data,key,operation);
    }
    private static void ValidateRequest(ExecuteGrowthActionRequest request)
    {
        var isAutoWash = request.Action == AutoWashAction;
        var expected = new ExecuteGrowthActionRequest
        {
            OpId = request.OpId,
            Action = request.Action,
            HeroInstanceId = request.HeroInstanceId,
            PrivilegeId = request.PrivilegeId,
            DefinitionId = isAutoWash ? request.DefinitionId : 0u,
            Quantity = isAutoWash ? request.Quantity : 0u
        };
        expected.RetainedRows.Add(request.RetainedRows);
        if (!expected.Equals(request) || request.OpId.Length != 16 || request.HeroInstanceId == 0 ||
            ((uint)request.Action is < 10 or > 17 && request.Action != AutoWashAction && request.Action != ResetAction) ||
            request.RetainedRows.Count > 3 ||
            (isAutoWash && (request.DefinitionId is < 1 or > 148 || request.Quantity is < 1 or > HeartMethodCatalog.AutoWashMaxAttempts || request.RetainedRows.Count > 2)) ||
            !request.RetainedRows.SequenceEqual(request.RetainedRows.Distinct().Order()) || request.RetainedRows.Any(row => row is < 1 or > 3) ||
            request.Action == GrowthAction.HeartMethodActivatePrivilege && request.PrivilegeId is not (1 or 2) ||
            request.Action != GrowthAction.HeartMethodActivatePrivilege && request.PrivilegeId != 0 ||
            request.Action is not (GrowthAction.HeartMethodWash or GrowthAction.HeartMethodWashPreview or GrowthAction.HeartMethodWashReplace or GrowthAction.HeartMethodSwitchAttributes or AutoWashAction) && request.RetainedRows.Count != 0)
            throw Reject(ResultCode.BadPayload, "Heart-method native request identity, action, privilege or ordered retained rows are invalid.");
        if (request.Action == ResetAction && request.HeroInstanceId != 1)
            throw Reject(ResultCode.UnsupportedCommand, "仅主角支持心法独立重生，普通魂师请通过魂师重生重置。");
    }
    public static void ValidateShape(HeartMethodProgress progress)
    {
        if (progress.Version != HeartMethodCatalog.Version || progress.SourceSha256 != HeartMethodCatalog.SourceSha256 ||
            progress.PolicySha256 != HeartMethodCatalog.PolicySha256 || progress.State is null || progress.PreviewRetainedRows is null)
            throw new InvalidDataException("Heart-method state is missing the exact approved source and policy provenance.");
        var state = GrowthState.Parser.ParseFrom(progress.State);
        var expected = new GrowthState(); expected.HeartMethods.Add(state.HeartMethods); expected.Privileges.Add(state.Privileges);
        if (!state.Equals(expected) || state.HeartMethods.Select(row => row.HeroInstanceId).Distinct().Count() != state.HeartMethods.Count ||
            state.Privileges.Select(row => row.PrivilegeId).Distinct().Count() != state.Privileges.Count ||
            state.Privileges.Any(row => row.PrivilegeId is not (1 or 2) || row.ActiveUntil <= 0 || row.PendingUntil != 0))
            throw new InvalidDataException("Heart-method persistent state contains unsupported domains, duplicate identities or fake pending payments.");
        foreach (var method in state.HeartMethods)
        {
            if (method.HeroInstanceId == 0 || method.Level > MaxLevel || method.BreakthroughLevel > MaxBreakthroughLevel || method.Level > (method.BreakthroughLevel + 1) * 50 ||
                method.BreakthroughLevel > 0 && method.Level < method.BreakthroughLevel * 50 || method.AttributeSwitchAvailableAt < 0 ||
                method.Attributes.Count != HeartMethodCatalog.ExpectedAttributeCount(method.BreakthroughLevel) ||
                !method.Attributes.Select(row => row.Row).SequenceEqual(Enumerable.Range(1, method.Attributes.Count).Select(row => (uint)row)) ||
                method.Attributes.Any(row => row.AttributeId is < 1 or > 148) || !method.Attributes[0].Using ||
                method.WashPreview.Count != 0 && !progress.PreviewRetainedRows.ContainsKey(method.HeroInstanceId))
                throw new InvalidDataException("Heart-method saved level, breakthrough rows, source attributes or persistent wash preview is inconsistent.");
            if (method.WashPreview.Count != 0 &&
                (!method.WashPreview.Select(row => row.Row).SequenceEqual(method.Attributes.Select(row => row.Row)) ||
                 method.WashPreview.Where((row, index) => row.AttributeId is < 1 or > 148 || row.Using != method.Attributes[index].Using).Any()))
                throw new InvalidDataException($"Heart-method preview for hero {method.HeroInstanceId} differs from the unlocked rows or their activation set.");
        }
    }
    public static void ValidateCommitted(OperationRecord operation, ulong accountId, ushort command, ByteString operationId)
    {
        var receipt = JsonSerializer.Deserialize<HeartMethodReceipt>(operation.Response) ?? throw new InvalidDataException("Heart-method receipt is null.");
        if (operation.ReceiptFormat is not(HeartMethodCatalog.Version or CoreContextReceiptFormat) || receipt.Version != HeartMethodCatalog.Version ||
            receipt.SourceSha256 != HeartMethodCatalog.SourceSha256 || receipt.PolicySha256 != HeartMethodCatalog.PolicySha256 ||
            receipt.AccountId != accountId || receipt.Command != command || command is not (223 or 224) || command == 224 && receipt.Request.Length == 0 ||
            Hash(receipt.Request) != operation.RequestSha256 || receipt.Sequence != receipt.After.Sequence ||
            receipt.Sequence != (receipt.Before?.Sequence ?? 0) + 1 || receipt.AtSeconds != DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs).ToUnixTimeSeconds() ||
            command == 224 && !ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request).OpId.Equals(operationId))
            throw new InvalidDataException("Heart-method receipt identity, source, policy, operation or state sequence does not agree.");
        if(operation.ReceiptFormat==CoreContextReceiptFormat){if(receipt.SoulCoreBefore is null||receipt.Publication is null)throw new InvalidDataException("Heart Core-context receipt is missing its required source/publication fields.");SoulCoreService.ValidateContextHeader(SoulCoreService.CombatContext(receipt.SoulCoreBefore)!);}
        else{using var fields=JsonDocument.Parse(operation.Response);if(fields.RootElement.TryGetProperty("SoulCoreBefore",out _)||fields.RootElement.TryGetProperty("Publication",out _))throw new InvalidDataException("Heart legacy format cannot carry Core or new publication fields.");}
        ValidateShape(receipt.After); if (receipt.Before is not null) ValidateShape(receipt.Before);
        foreach (var sample in receipt.Draws) CheckDraw(sample.Upper, sample.Value);
        ValidateTransition(receipt);
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        ValidateState(data);
        foreach (var operation in data.Operations.Values.Where(row => row.ReceiptFormat is HeartMethodCatalog.Version or CoreContextReceiptFormat))
            ValidateFrozenSource(operation, JsonSerializer.Deserialize<HeartMethodReceipt>(operation.Response)!);
    }
    private void ValidateFrozenSource(OperationRecord operation, HeartMethodReceipt receipt)
    {
        var world = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnerBefore);
        var at = DateTimeOffset.FromUnixTimeMilliseconds(operation.CommittedAtMs);
        growth.ApplyFormation(world, partners, Context(receipt.Before, at,SoulCoreService.CombatContext(receipt.SoulCoreBefore),receipt.TitleBefore));
        if (!world.ToByteArray().SequenceEqual(receipt.WorldBefore))
            throw new InvalidDataException("Heart-method frozen predecessor does not have its actual complete source-derived formation attributes.");
        if (receipt.Command == 224)
        {
            var next = Clone(receipt.Before!); var index = 0;
            Apply(world, partners, next, ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request), receipt.AtSeconds, _ => receipt.Draws[index++].Value);
        }
        growth.ApplyFormation(world, partners, Context(receipt.After, at,SoulCoreService.CombatContext(receipt.SoulCoreBefore),receipt.TitleBefore));
        var expected=HeartMethodProtocol.SnapshotOnly(world);
        var actual=ReadSnapshot(receipt,receipt.Command==223?GetGrowthStateResponse.Parser.ParseFrom(receipt.Response):ExecuteGrowthActionResponse.Parser.ParseFrom(receipt.Response));
        if (!expected.Equals(actual)) throw new InvalidDataException("Heart-method frozen authoritative five-domain snapshot differs from real source execution.");
        var state = receipt.Command == 223 ? GetGrowthStateResponse.Parser.ParseFrom(receipt.Response).State :
            ExecuteGrowthActionResponse.Parser.ParseFrom(receipt.Response).State;
        var selectedHero = receipt.Command == 223 ? GetGrowthStateRequest.Parser.ParseFrom(receipt.Request).HeroInstanceId :
            ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request).HeroInstanceId;
        if(receipt.SoulCoreBefore is not null){var frozen=new AccountRecord{AccountId=receipt.AccountId,Username="frozen",PasswordSalt=[],PasswordHash=[],ResumeCredential=[],RegistrationId=[],RegistrationRequestHash="",World=world.ToByteArray(),PartnerState=partners.ToByteArray(),HeartMethods=receipt.After,SoulCore=SoulCoreService.Copy(receipt.SoulCoreBefore)};if(!Project(frozen,world,selectedHero,receipt.AtSeconds).Equals(state))throw new InvalidDataException("Heart Core-context complete Growth response differs from frozen actual source projection.");}
        if (!growth.DomainAura.State(world, selectedHero == 0 ? 1 : selectedHero).Equals(state.DomainAura))
            throw new InvalidDataException("Heart-method frozen domain aura differs from the real source-derived formation.");
    }
    private static void ValidateTransition(HeartMethodReceipt receipt)
    {
        var world = EnterWorldResponse.Parser.ParseFrom(receipt.WorldBefore);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(receipt.PartnerBefore);
        if (world.Profile.Baseline.Role.PlayerId != receipt.AccountId)
            throw new InvalidDataException("Heart-method receipt predecessor belongs to another role.");
        var next = receipt.Before is null ? NewProgress() : Clone(receipt.Before); var cursor = 0;
        int Sample(int upper)
        {
            if (cursor >= receipt.Draws.Length || receipt.Draws[cursor].Upper != upper)
                throw new InvalidDataException("Heart-method receipt sampling pool or number of draws was altered.");
            return receipt.Draws[cursor++].Value;
        }
        if (receipt.Command == 223)
        {
            var request = GetGrowthStateRequest.Parser.ParseFrom(receipt.Request); var heroId = request.HeroInstanceId == 0 ? 1uL : request.HeroInstanceId;
            var hero = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == heroId);
            var state = GrowthState.Parser.ParseFrom(next.State); Normalize(state, receipt.AtSeconds);
            if (hero.Level >= 120 && state.HeartMethods.All(row => row.HeroInstanceId != heroId))
            {
                var method = new DLHH.Protocol.Growth.V1.HeartMethod { HeroInstanceId = heroId };
                method.Attributes.Add(new HeartMethodAttribute { Row = 1, AttributeId = checked((uint)Sample(148) + 1), Using = true }); state.HeartMethods.Add(method);
            }
            next.State = state.ToByteArray(); next.Sequence++;
            var response = GetGrowthStateResponse.Parser.ParseFrom(receipt.Response);
            ValidateProjectedState(response.State,next,world,receipt.AtSeconds,receipt.SoulCoreBefore);
            ValidateSnapshot(ReadSnapshot(receipt,response),world,receipt.AccountId);
        }
        else
        {
            var request = ExecuteGrowthActionRequest.Parser.ParseFrom(receipt.Request); ValidateRequest(request);
            if (receipt.Before is null || world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Single(row => row.HeroInstanceId == request.HeroInstanceId).Level < 120)
                throw new InvalidDataException("Heart-method paid action lacks an actually opened level120 predecessor.");
            var expected = Apply(world, partners, next, request, receipt.AtSeconds, Sample);
            var actual = ExecuteGrowthActionResponse.Parser.ParseFrom(receipt.Response);
            if (actual.Replayed || actual.CombatState is null || actual.ItemPatches.Count != expected.ItemPatches.Count ||
                actual.CurrencyPatches.Count != expected.CurrencyPatches.Count ||
                actual.ItemPatches.Select(row => row.ItemId).Distinct().Count() != actual.ItemPatches.Count ||
                actual.CurrencyPatches.Select(row => row.CurrencyId).Distinct().Count() != actual.CurrencyPatches.Count ||
                actual.ItemPatches.Any(row => !expected.ItemPatches.Any(value => value.ItemId == row.ItemId) ||
                    row.Quantity != (world.Inventory.Baseline.Items.SingleOrDefault(value => value.ItemId == row.ItemId)?.Quantity ?? 0)) ||
                actual.CurrencyPatches.Any(row => !expected.CurrencyPatches.Any(value => value.CurrencyId == row.CurrencyId) ||
                    row.Balance != world.Wallet.Baseline.Currencies.Single(value => value.CurrencyId == row.CurrencyId).Balance))
                throw new InvalidDataException("Heart-method frozen result does not prove exact actual material and diamond debits, including deleted stacks.");
            ValidateProjectedState(actual.State,next,world,receipt.AtSeconds,receipt.SoulCoreBefore);
            var snapshot=ReadSnapshot(receipt,actual);
            ValidateSnapshot(snapshot, world, receipt.AccountId);
            if (!Combat(snapshot).Equals(actual.CombatState))
                throw new InvalidDataException("Heart-method combat response differs from its authoritative complete-roster snapshot.");
        }
        if (cursor != receipt.Draws.Length || !JsonSerializer.SerializeToUtf8Bytes(next).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.After)))
            throw new InvalidDataException("Heart-method committed attributes, preview, privilege or sequence differs from exact source execution.");
    }
    private static void ValidateSnapshot(EnterWorldResponse snapshot, EnterWorldResponse expected, ulong accountId)
    {
        if (snapshot.Profile?.Baseline?.Role?.PlayerId != accountId || !snapshot.Inventory.Equals(expected.Inventory) ||
            !snapshot.Wallet.Equals(expected.Wallet) || !snapshot.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.HeroInstanceId)
                .SequenceEqual(expected.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.HeroInstanceId)))
            throw new InvalidDataException("Heart-method complete-roster snapshot has another role, invented/deleted identity or noncurrent item/wallet balances.");
    }
    private static void ValidateProjectedState(GrowthState actual, HeartMethodProgress progress, EnterWorldResponse world, long at,SoulCoreProgress? core)
    {
        var expected = GrowthState.Parser.ParseFrom(progress.State); Normalize(expected, at);
        var ownedIds = world.Heroes.SelectMany(block => block.BaselineChunk.Heroes).Select(row => row.HeroInstanceId).ToHashSet();
        foreach (var retired in expected.HeartMethods.Where(row => !ownedIds.Contains(row.HeroInstanceId)).ToArray()) expected.HeartMethods.Remove(retired);
        foreach (var hero in world.Heroes.SelectMany(block => block.BaselineChunk.Heroes))
            if (expected.HeartMethods.All(row => row.HeroInstanceId != hero.HeroInstanceId)) expected.HeartMethods.Add(new DLHH.Protocol.Growth.V1.HeartMethod { HeroInstanceId = hero.HeroInstanceId });
        expected.DomainAura = actual?.DomainAura;
        if(core is not null){GrowthDomainProtocol.ValidateFields(actual!);expected.SoulCoreItems.Add(actual!.SoulCoreItems);expected.SoulCoreCharts.Add(actual.SoulCoreCharts);expected.SoulCoreBattleBaseId=actual.SoulCoreBattleBaseId;expected.SoulCoreFightFigureCount=actual.SoulCoreFightFigureCount;expected.SoulCoreAchievementIds.Add(actual.SoulCoreAchievementIds);expected.Altar=actual.Altar;expected.Shop=actual.Shop;expected.Challenge=actual.Challenge;}
        if (!expected.Equals(actual))
            throw new InvalidDataException("Heart-method frozen client state differs from the actual paid source transition.");
    }
    public static void ValidateState(SaveData data)
    {
        var actions = data.Operations.Where(row => row.Value.ReceiptFormat is HeartMethodCatalog.Version or CoreContextReceiptFormat)
            .Select(row => (row.Value, row.Key, End: row.Key.IndexOf('/'))).Where(row => row.End >= 0)
            .ToLookup(row => row.Key[..row.End], row => row.Value, StringComparer.Ordinal);
        var recoveries = data.Operations.Values.Select(row => row.PartnerRecovery).OfType<PartnerRecoveryReceipt>()
            .ToLookup(row => row.AccountId);
        foreach (var account in data.Accounts)
        {
            var receipts = actions[account.AccountId.ToString()].Select(row => JsonSerializer.Deserialize<HeartMethodReceipt>(row.Response)!)
                .Select(row => (row.Before, row.After))
                .Concat(recoveries[account.AccountId].Where(row => row.CultivationBefore.Heart?.Sequence != row.CultivationAfter.Heart?.Sequence)
                    .Select(row => (Before: row.CultivationBefore.Heart, After: row.CultivationAfter.Heart!)))
                .OrderBy(row => row.After.Sequence).ToArray();
            if (account.HeartMethods is null && receipts.Length == 0) continue;
            if (account.HeartMethods is null || receipts.Length == 0) throw new InvalidDataException("Heart-method current progress and actual committed receipt history must exist together.");
            HeartMethodProgress? previous = null;
            foreach (var receipt in receipts)
            {
                if (!JsonSerializer.SerializeToUtf8Bytes(previous).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(receipt.Before)))
                    throw new InvalidDataException("Heart-method committed state history has a missing or altered predecessor.");
                previous = receipt.After;
            }
            if (!JsonSerializer.SerializeToUtf8Bytes(previous).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(account.HeartMethods)))
                throw new InvalidDataException("Heart-method mutable current progress differs from its committed state history.");
            var owned=EnterWorldResponse.Parser.ParseFrom(account.World).Heroes.SelectMany(block=>block.BaselineChunk.Heroes).Select(hero=>hero.HeroInstanceId).ToHashSet();
            foreach(var method in GrowthState.Parser.ParseFrom(account.HeartMethods.State).HeartMethods.Where(method=>!owned.Contains(method.HeroInstanceId)))
            {
                var retired=(data.FormationReceiptAudit?.CurrentReceipts??[]).Select(entry=>data.Operations[entry.OperationKey].PartnerInvestment)
                    .Any(proof=>proof is not null&&proof.AccountId==account.AccountId&&proof.Kind=="Sell"&&proof.Consumed.Any(snapshot=>snapshot.HeroInstanceId==method.HeroInstanceId));
                if(!retired)throw new InvalidDataException("Retained heart-method history belongs to a missing partner without an exact protected sale snapshot.");
            }
        }
    }
    private static void CheckDraw(int upper, int value) { if (upper <= 0 || value < 0 || value >= upper) throw new InvalidDataException("Heart-method random source returned an out-of-range result."); }
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value));
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
    internal static GrowthCombatState Combat(EnterWorldResponse world)
    {
        var combat = new GrowthCombatState { FormationCombatPower = world.Formation.Baseline.CombatPower };
        foreach (var hero in world.Heroes.SelectMany(block => block.BaselineChunk.Heroes))
            combat.Heroes.Add(new GrowthHeroCombat {
                HeroInstanceId = hero.HeroInstanceId,
                Attack = hero.Attack,
                Health = hero.Health,
                PhysicalDefense = hero.PhysicalDefense,
                MagicDefense = hero.MagicDefense,
                CombatPower = hero.CombatPower,
                NextBreakthroughAttack = hero.NextBreakthroughAttack,
                NextBreakthroughHealth = hero.NextBreakthroughHealth,
                NextBreakthroughPhysicalDefense = hero.NextBreakthroughPhysicalDefense,
                NextBreakthroughMagicDefense = hero.NextBreakthroughMagicDefense,
                BreakthroughDisplayAttack = hero.BreakthroughDisplayAttack,
                BreakthroughDisplayHealth = hero.BreakthroughDisplayHealth,
                BreakthroughDisplayPhysicalDefense = hero.BreakthroughDisplayPhysicalDefense,
                BreakthroughDisplayMagicDefense = hero.BreakthroughDisplayMagicDefense,
                CriticalChancePartsPerMillion = hero.CriticalChancePartsPerMillion,
                DamageAddPartsPerMillion = hero.DamageAddPartsPerMillion,
                AntiCriticalChancePartsPerMillion = hero.AntiCriticalChancePartsPerMillion,
                DamageReducePartsPerMillion = hero.DamageReducePartsPerMillion,
                HitPartsPerMillion = hero.HitPartsPerMillion,
                PvpDamageAddPartsPerMillion = hero.PvpDamageAddPartsPerMillion,
                DodgePartsPerMillion = hero.DodgePartsPerMillion,
                PvpDamageReducePartsPerMillion = hero.PvpDamageReducePartsPerMillion,
                GoodDamageAddPartsPerMillion = hero.GoodDamageAddPartsPerMillion,
                GoodDamageReducePartsPerMillion = hero.GoodDamageReducePartsPerMillion,
                BeastDamageAddPartsPerMillion = hero.BeastDamageAddPartsPerMillion,
                BeastDamageReducePartsPerMillion = hero.BeastDamageReducePartsPerMillion,
                EvilDamageAddPartsPerMillion = hero.EvilDamageAddPartsPerMillion,
                EvilDamageReducePartsPerMillion = hero.EvilDamageReducePartsPerMillion,
                NeutralDamageAddPartsPerMillion = hero.NeutralDamageAddPartsPerMillion,
                NeutralDamageReducePartsPerMillion = hero.NeutralDamageReducePartsPerMillion,
                AdvancedAttributesConfirmed = hero.AdvancedAttributesConfirmed,
            });
        return combat;
    }
}

