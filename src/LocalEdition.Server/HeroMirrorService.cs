using System.Security.Cryptography;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Formation.V1;
using DLHH.Protocol.HeroMirror.V1;
using DLHH.Protocol.Inventory.V1;
using DLHH.Protocol.PartnerDevelopment.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record HeroMirrorQuote(string Version, ulong AccountId, ulong SourceId, uint SourceDefinitionId, uint TargetDefinitionId, long ExpiresAtMs, string Fingerprint);

// B08 189/190: original MirrorManager.lua rules. The copy keeps every cultivation level and swaps HeroDefinitionId in place.
public sealed partial class HeroMirrorService(LocalStore store, TimeProvider clock, HeroDevelopmentService heroes, HeroGrowth growth)
{
    public const string Version = "hero-mirror-v1";
    public const string Kind = "HeroMirror";
    private const ushort Command = 190;
    private const uint DiamondCurrency = 3;
    private const uint MartialSoulCurrency = 61;
    private sealed record Partner(uint Id, uint Faction, uint Color, bool IsRare, uint GoldFaceId, uint GoldModelId);
    private sealed record Rules(uint OpenLevel, uint CrossFactionOpenLevel, uint RedSourceOpenLevel, uint GoldSourceOpenLevel, uint BaseCopies,
        uint NormalScale, uint RareScale, uint NormalDivisor, uint RedDivisor, uint Rounding, uint RedEssenceItemId, uint TicketItemId,
        IReadOnlyDictionary<uint, Partner> Partners);
    private sealed record Plan(AccountRecord Account, EnterWorldResponse World, GetPartnerDevelopmentStateResponse Partners, HeroSummary Hero,
        Partner From, Partner To, ulong Diamonds, ulong Essence, string Fingerprint);
    private enum Payment { None, Resources, Ticket }
    private readonly Lazy<Rules> _rules = new(() => Load(growth.CatalogRoot));

    public PreviewHeroMirrorResponse Preview(ulong accountId, PreviewHeroMirrorRequest request)
    {
        var data = store.Read();
        var now = clock.GetUtcNow();
        var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: now);
        var plan = Quote(account, world, partners, request.SourceHeroInstanceId, request.TargetHeroDefinitionId, Version);
        return Preview(data, plan, now, Version);
    }

    private PreviewHeroMirrorResponse Preview(SaveData data, Plan plan, DateTimeOffset now, string version)
    {
        var source = plan.Hero.Clone();
        var sourceState = plan.Partners.States.Single(x => x.HeroInstanceId == source.HeroInstanceId).Clone();
        // Preview only projects on a detached copy; shortages are shown by the client, the charge happens on confirm.
        try { Mutate(plan, Payment.None, now); }
        catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or KeyNotFoundException)
        { throw Reject(ResultCode.RequestConflict, "目标魂师无法承接当前培养，不能镜像：" + error.Message); }
        var target = All(plan.World).Single(x => x.HeroInstanceId == source.HeroInstanceId);
        var quote = new HeroMirrorQuote(version, plan.Account.AccountId, source.HeroInstanceId, plan.From.Id, plan.To.Id, now.AddMinutes(5).ToUnixTimeMilliseconds(), plan.Fingerprint);
        var payload = JsonSerializer.SerializeToUtf8Bytes(quote);
        var response = new PreviewHeroMirrorResponse
        {
            PreviewToken = Convert.ToBase64String([.. payload, .. HMACSHA256.HashData(data.TicketSigningKey, payload)]),
            SourceHeroInstanceId = source.HeroInstanceId, SourceHeroDefinitionId = plan.From.Id, TargetHeroDefinitionId = plan.To.Id,
            Source = Projection(source, sourceState),
            Target = Projection(target, plan.Partners.States.Single(x => x.HeroInstanceId == source.HeroInstanceId))
        };
        response.Costs.Add(new HeroMirrorCost { RewardType = 95, Quantity = plan.Diamonds });
        response.Costs.Add(new HeroMirrorCost { RewardType = 61, Quantity = plan.Diamonds });
        if (plan.Essence > 0) response.Costs.Add(new HeroMirrorCost { RewardType = 4, DefinitionId = _rules.Value.RedEssenceItemId, Quantity = plan.Essence });
        return response;
    }

    public ConfirmHeroMirrorResponse Confirm(ulong accountId, ConfirmHeroMirrorRequest request)
    {
        if (request.OperationId.Length != 16 || string.IsNullOrEmpty(request.PreviewToken))
            throw Reject(ResultCode.BadPayload, "魂师镜像确认需要16字节操作号和预览凭证。");
        var key = $"{accountId}/{Command}/{Convert.ToHexString(request.OperationId.Span)}";
        var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            if (data.Operations.TryGetValue(key, out var existing))
            {
                if (existing.ReceiptFormat != Version || existing.RequestSha256 != hash)
                    throw Reject(ResultCode.RequestConflict, "魂师镜像操作号已用于另一请求。");
                return Replay(data, accountId, existing) ??
                    throw Reject(ResultCode.RequestConflict, "镜像已完成，魂师之后又有变化，请重新登录同步；不会重复扣费。");
            }
            var now = clock.GetUtcNow();
            var quote = ReadQuote(data, accountId, request.PreviewToken, now);
            var (account, world, _, partners, _) = heroes.ReadRole(data, accountId, projectionTime: now);
            var plan = Quote(account, world, partners, quote.SourceId, quote.TargetDefinitionId, quote.Version);
            if (plan.From.Id != quote.SourceDefinitionId || plan.Fingerprint != quote.Fingerprint)
                throw Reject(ResultCode.RequestConflict, "魂师或镜像价格已变化，请重新预览。");
            var capture = PartnerInvestmentLedger.Capture(plan.Account, plan.Hero.HeroInstanceId, plan.World, plan.Partners);
            var grant = Mutate(plan, request.UseMirrorTicket ? Payment.Ticket : Payment.Resources, now);
            var hero = All(plan.World).Single(x => x.HeroInstanceId == quote.SourceId);
            var response = new ConfirmHeroMirrorResponse
            {
                Grant = grant, Hero = hero.Clone(), DiscoveredDefinitionId = hero.HeroDefinitionId,
                Development = plan.Partners.States.Single(x => x.HeroInstanceId == hero.HeroInstanceId).Clone()
            };
            data.Operations.Add(key, new OperationRecord { ReceiptFormat = Version, RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds() });
            PartnerInvestmentLedger.Seal(data, key, capture, Kind, Version);
            // The whole role must still load; any incompatible cultivation rolls the commit back.
            try { _ = heroes.ReadRole(data, accountId); }
            catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException or KeyNotFoundException)
            { throw Reject(ResultCode.RequestConflict, "目标魂师无法承接当前培养，不能镜像：" + error.Message); }
            return response;
        });
    }

    private Plan Quote(AccountRecord account, EnterWorldResponse world, GetPartnerDevelopmentStateResponse partners,
        ulong sourceId, uint targetId, string version)
    {
        var rules = _rules.Value;
        var level = world.Profile.Baseline.Role.Level;
        if (level < rules.OpenLevel) throw Reject(ResultCode.RequestConflict, $"{rules.OpenLevel}级开启该功能");
        var hero = sourceId <= 1 ? null : All(world).SingleOrDefault(x => x.HeroInstanceId == sourceId);
        if (hero is null) throw Reject(ResultCode.BadPayload, "镜像来源魂师不存在。");
        if (PartnerDevelopmentService.InFormation(world, sourceId))
            throw Reject(ResultCode.RequestConflict, "阵容和援助中的魂师不能镜像。");
        if (!rules.Partners.TryGetValue(hero.HeroDefinitionId, out var from) || from.Faction == 0)
            throw Reject(ResultCode.RequestConflict, "该魂师不能镜像。");
        if (!CanMirror(rules, hero, from, level)) throw Reject(ResultCode.RequestConflict, "该魂师当前不能镜像。");
        if (!rules.Partners.TryGetValue(targetId, out var to) || !MatchesTarget(from, to, hero.GoldAdvanced))
            throw Reject(ResultCode.BadPayload, "镜像目标魂师无效。");
        if (from.Color == 5 && to.Faction != from.Faction && level < rules.CrossFactionOpenLevel)
            throw Reject(ResultCode.RequestConflict, $"{rules.CrossFactionOpenLevel}级后可以复制其他阵营的魂师");
        var state = partners.States.Single(x => x.HeroInstanceId == sourceId);
        if (state.TrainingPending is not null)
            throw Reject(ResultCode.RequestConflict, "请先确认或放弃当前培养结果再镜像。");
        if (version == BatchFeature && !PartnerDevelopmentService.Pristine(hero, state, account))
            throw Reject(ResultCode.RequestConflict, "批量镜像只能选择1级未培养的魂师。");
        // MirrorManager.getMirrorCost: breakthrough + awakening same-name cards + 1, plus fengshen fragments.
        ulong copies = rules.BaseCopies, fragments = 0;
        for (uint next = 1; next <= hero.BreakthroughLevel; next++) copies = checked(copies + growth.Partners.Breakthrough(from.Id, next).PartnerCost);
        if (growth.Awakening.IsAvailable(from.Id))
            for (uint next = 1; next <= hero.AwakeningLevel; next++) copies = checked(copies + growth.Awakening.Level(from.Id, next).SamePartnerCost);
        for (uint next = 1; next <= hero.AscensionLevel; next++) fragments = checked(fragments + growth.Partners.Fengshen(from.Id, next).FragmentCost);
        var red = from.Color == 6;
        decimal raw; var essence = false;
        if (hero.GoldAdvanced) { raw = (copies + (decimal)fragments / rules.RedDivisor) * rules.RareScale; essence = red; }
        else if (to.IsRare && !from.IsRare) raw = (copies + (decimal)fragments / rules.NormalDivisor) * rules.RareScale;
        else if (red) { raw = (copies + (decimal)fragments / rules.RedDivisor) * rules.RareScale; essence = true; }
        else raw = rules.NormalScale * (copies + (decimal)fragments / rules.NormalDivisor);
        var diamonds = checked((ulong)(decimal.Floor(raw / rules.Rounding) * rules.Rounding));
        var essenceCost = essence ? diamonds / rules.Rounding : 0;
        var fingerprint = FormationReceiptPolicy.Hash(JsonSerializer.SerializeToUtf8Bytes(new
            { History = PartnerInvestmentLedger.History(account, world, partners, sourceId), Target = to.Id, Diamonds = diamonds, Essence = essenceCost }));
        return new Plan(account, world, partners, hero, from, to, diamonds, essenceCost, fingerprint);
    }

    private ResourceGrantCommit Mutate(Plan plan, Payment payment, DateTimeOffset now)
    {
        var rules = _rules.Value; var world = plan.World; var hero = plan.Hero; var debited = new List<uint>();
        if (payment == Payment.Ticket) { DebitItem(world, rules.TicketItemId, 1, "镜像符不足"); debited.Add(rules.TicketItemId); }
        else if (payment == Payment.Resources)
        {
            DebitCurrency(world, DiamondCurrency, plan.Diamonds, "钻石不足");
            DebitCurrency(world, MartialSoulCurrency, plan.Diamonds, "武魂不足");
            if (plan.Essence > 0) { DebitItem(world, rules.RedEssenceItemId, plan.Essence, "红色魂师精华不足"); debited.Add(rules.RedEssenceItemId); }
        }
        var nextAwakening = hero.AwakeningLevel < AwakeningCatalog.MaximumLevel && growth.Awakening.IsAvailable(plan.To.Id) ? growth.Awakening.Level(plan.To.Id, hero.AwakeningLevel + 1) : null;
        hero.HeroDefinitionId = plan.To.Id;
        for (var index = 0; index < hero.AwakeningItemIds.Count; index++)
            if (hero.AwakeningItemIds[index] != 0)
                hero.AwakeningItemIds[index] = nextAwakening?.ItemIds[index] ?? throw Reject(ResultCode.RequestConflict, "目标魂师没有对应的觉醒装备位，不能镜像。");
        var state = plan.Partners.States.Single(x => x.HeroInstanceId == hero.HeroInstanceId);
        if (TrainingCatalog.Totals(state).Any(value => value != 0))
        {
            if (!growth.Training.IsAvailable(plan.To.Id)) throw Reject(ResultCode.RequestConflict, "目标魂师不能培养，已培养的魂师不能镜像成它。");
            var caps = growth.Training.Caps(hero);
            state.TrainingAttack = Math.Min(state.TrainingAttack, caps[0]);
            state.TrainingMaxHp = Math.Min(state.TrainingMaxHp, caps[1]);
            state.TrainingDefense = Math.Min(state.TrainingDefense, caps[2]);
            state.TrainingMagicDefense = Math.Min(state.TrainingMagicDefense, caps[3]);
            if (plan.Account.TrainingInvestments?.GetValueOrDefault(hero.HeroInstanceId) is { } investment) investment.Accepted = TrainingCatalog.Totals(state);
        }
        growth.ApplyFormation(world, plan.Partners, HeartMethodService.Context(plan.Account, now));
        plan.Account.World = world.ToByteArray(); plan.Account.PartnerState = plan.Partners.ToByteArray();
        var grant = new ResourceGrantCommit();
        grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => new ResourceCurrencyBalanceSet { CurrencyId = x.CurrencyId, Balance = x.Balance }));
        grant.ItemStacks.Add(debited.Select(id => new ItemStack { ItemId = id, Quantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id)?.Quantity ?? 0 }));
        return grant;
    }

    private static ConfirmHeroMirrorResponse? Replay(SaveData data, ulong accountId, OperationRecord record)
    {
        var response = ConfirmHeroMirrorResponse.Parser.ParseFrom(record.Response);
        var account = WorldService.RequireAccount(data, accountId); var world = WorldService.ReadSavedWorld(account);
        var partners = GetPartnerDevelopmentStateResponse.Parser.ParseFrom(account.PartnerState!);
        var hero = All(world).SingleOrDefault(x => x.HeroInstanceId == response.Hero.HeroInstanceId);
        if (hero is null || hero.HeroDefinitionId != response.Hero.HeroDefinitionId) return null;
        response.Replayed = true; response.Hero = hero.Clone();
        response.Development = partners.States.Single(x => x.HeroInstanceId == hero.HeroInstanceId).Clone();
        response.Grant.CurrencyBalances.Clear();
        response.Grant.CurrencyBalances.Add(world.Wallet.Baseline.Currencies.Select(x => new ResourceCurrencyBalanceSet { CurrencyId = x.CurrencyId, Balance = x.Balance }));
        foreach (var item in response.Grant.ItemStacks) item.Quantity = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == item.ItemId)?.Quantity ?? 0;
        return response;
    }

    private static HeroMirrorQuote ReadQuote(SaveData data, ulong accountId, string token, DateTimeOffset now)
    {
        byte[] bytes;
        try { bytes = Convert.FromBase64String(token); }
        catch (FormatException) { throw Reject(ResultCode.BadPayload, "魂师镜像预览凭证无效。"); }
        if (bytes.Length <= 32 || !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(data.TicketSigningKey, bytes.AsSpan(0, bytes.Length - 32)), bytes.AsSpan(bytes.Length - 32)))
            throw Reject(ResultCode.BadPayload, "魂师镜像预览签名无效。");
        var quote = JsonSerializer.Deserialize<HeroMirrorQuote>(bytes.AsSpan(0, bytes.Length - 32)) ?? throw Reject(ResultCode.BadPayload, "魂师镜像预览内容无效。");
        if (quote.Version is not (Version or BatchFeature) || quote.AccountId != accountId || quote.ExpiresAtMs <= now.ToUnixTimeMilliseconds())
            throw Reject(ResultCode.RequestConflict, "魂师镜像预览已过期，请重新预览。");
        return quote;
    }

    private HeroMirrorPartnerProjection Projection(HeroSummary hero, PartnerDevelopmentState state)
    {
        var caps = growth.Training.IsAvailable(hero.HeroDefinitionId) ? growth.Training.Caps(hero) : new int[4];
        static uint U(int value) => (uint)Math.Max(0, value);
        // PartnerCatalog.Calculate: destiny adds 0.06 * (DestinyLevel - 1) to every attribute percent.
        return new HeroMirrorPartnerProjection
        {
            DefinitionId = hero.HeroDefinitionId, Level = hero.Level, BreakthroughLevel = hero.BreakthroughLevel, FengshenLevel = hero.AscensionLevel,
            DestinyLevel = hero.DestinyLevel, AwakeningLevel = hero.AwakeningLevel, DestinyBonusPercent = hero.DestinyLevel <= 1 ? 0 : checked((hero.DestinyLevel - 1) * 6),
            Attributes = new HeroMirrorAttributes { Attack = hero.Attack, Health = hero.Health, PhysicalDefense = hero.PhysicalDefense, MagicDefense = hero.MagicDefense },
            Training = new HeroMirrorTrainingProjection
            {
                Attack = U(state.TrainingAttack), AttackMaximum = U(caps[0]), Health = U(state.TrainingMaxHp), HealthMaximum = U(caps[1]),
                PhysicalDefense = U(state.TrainingDefense), PhysicalDefenseMaximum = U(caps[2]), MagicDefense = U(state.TrainingMagicDefense), MagicDefenseMaximum = U(caps[3])
            }
        };
    }

    private static bool CanMirror(Rules rules, HeroSummary hero, Partner from, uint level) => hero.GoldAdvanced
        ? level >= rules.GoldSourceOpenLevel && from.GoldFaceId > 0 && from.GoldModelId > 0
        : from.Color == 5 || from.Color == 6 && level >= rules.RedSourceOpenLevel;

    private static bool MatchesTarget(Partner from, Partner to, bool gold) =>
        to.Id != from.Id && to.Color == from.Color && to.Faction != 0 && (!gold || to.GoldFaceId > 0 && to.GoldModelId > 0);

    // Test/inspection hook: same-color mirror targets for a source definition.
    public uint[] Targets(uint sourceDefinitionId) => _rules.Value.Partners.TryGetValue(sourceDefinitionId, out var from)
        ? _rules.Value.Partners.Values.Where(x => MatchesTarget(from, x, false)).Select(x => x.Id).Order().ToArray() : [];
    public bool IsSource(uint definitionId) => _rules.Value.Partners.TryGetValue(definitionId, out var row) && row.Faction != 0;

    internal static void ValidateCommitted(OperationRecord record, ByteString operationId)
    {
        var response = ConfirmHeroMirrorResponse.Parser.ParseFrom(record.Response);
        if (operationId.Length != 16 || record.PartnerInvestment is not { Kind: HeroMirrorService.Kind, SourceRule: Version } proof || response.Replayed ||
            response.Hero is null || response.Grant is null || proof.HeroInstanceId != response.Hero.HeroInstanceId ||
            response.DiscoveredDefinitionId != response.Hero.HeroDefinitionId || Target(proof) != response.Hero.HeroDefinitionId)
            throw new InvalidDataException("Hero mirror receipt differs from its committed investment proof.");
    }

    internal static void ValidateProof(PartnerInvestmentProof proof)
    {
        var before = All(EnterWorldResponse.Parser.ParseFrom(proof.WorldBefore)); var after = All(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter));
        var b = before.Single(x => x.HeroInstanceId == proof.HeroInstanceId); var a = after.Single(x => x.HeroInstanceId == proof.HeroInstanceId);
        if (before.Length != after.Length || a.HeroDefinitionId == b.HeroDefinitionId || a.Level != b.Level || a.Experience != b.Experience ||
            a.BreakthroughLevel != b.BreakthroughLevel || a.StarLevel != b.StarLevel || a.DestinyLevel != b.DestinyLevel || a.DestinyProgress != b.DestinyProgress ||
            a.AwakeningLevel != b.AwakeningLevel || a.AscensionLevel != b.AscensionLevel || a.GoldAdvanced != b.GoldAdvanced ||
            !a.Promotions.SequenceEqual(b.Promotions) || !a.SoulSpirits.SequenceEqual(b.SoulSpirits) ||
            !a.AwakeningItemIds.Select(x => x != 0).SequenceEqual(b.AwakeningItemIds.Select(x => x != 0)) ||
            proof.Costs.Length == 0 || proof.Claims.Length != 0 || proof.Consumed.Length != 0)
            throw new InvalidDataException("Hero mirror may only swap the definition; every cultivation level must be conserved.");
    }

    internal static uint Target(PartnerInvestmentProof proof) =>
        All(EnterWorldResponse.Parser.ParseFrom(proof.WorldAfter)).Single(x => x.HeroInstanceId == proof.HeroInstanceId).HeroDefinitionId;

    internal static ulong PaidDiamonds(OperationRecord record) =>
        (record.PartnerInvestment ?? throw new InvalidDataException("Hero mirror receipt has no investment proof.")).Costs
            .Where(x => x.RewardType == 95).Aggregate(0UL, (sum, x) => checked(sum + x.Quantity));

    private static Rules Load(string root)
    {
        var game = ClientGameCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(root).ReadCatalog("GameCatalog.bytes"));
        using var misc = JsonDocument.Parse(game.MiscGrowthSourceJson.ToByteArray());
        var policy = misc.RootElement.GetProperty("mirrorPolicy");
        static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
        var partners = misc.RootElement.GetProperty("mirrorPartnerDefinitions").EnumerateArray()
            .Select(row => new Partner(U(row, "definitionId"), U(row, "faction"), U(row, "color"), Flag(row.GetProperty("isRare")), U(row, "goldFaceId"), U(row, "goldModelId")))
            .ToDictionary(row => row.Id);
        if (U(policy, "unboundDiamondRewardType") != 95 || U(policy, "wuhunRewardType") != 61 || U(policy, "roundingUnit") == 0 || partners.Count == 0)
            throw new InvalidDataException("Hero mirror source policy differs from the published diamond/martial-soul contract.");
        return new Rules(U(policy, "openLevel"), U(policy, "crossFactionOpenLevel"), U(policy, "redSourceOpenLevel"), U(policy, "goldSourceOpenLevel"),
            U(policy, "basePartnerCopies"), U(policy, "normalScale"), U(policy, "rareScale"), U(policy, "normalFengshenDivisor"), U(policy, "redFengshenDivisor"),
            U(policy, "roundingUnit"), U(policy, "redEssenceItemId"), U(policy, "mirrorTicketItemId"), partners);
    }

    private static bool Flag(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true, JsonValueKind.False => false, JsonValueKind.Number => value.GetInt32() != 0,
        _ => throw new InvalidDataException("Hero mirror isRare flag is invalid.")
    };

    private static void DebitCurrency(EnterWorldResponse world, uint id, ulong amount, string shortage)
    {
        var row = world.Wallet.Baseline.Currencies.SingleOrDefault(x => x.CurrencyId == id);
        if (row is null || row.Balance < amount) throw Reject(ResultCode.ItemNotEnough, shortage);
        row.Balance -= amount;
    }

    private static void DebitItem(EnterWorldResponse world, uint id, ulong amount, string shortage)
    {
        var row = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == id);
        if (row is null || row.Quantity < amount) throw Reject(ResultCode.ItemNotEnough, shortage);
        row.Quantity -= amount;
        if (row.Quantity == 0) world.Inventory.Baseline.Items.Remove(row);
    }

    private static HeroSummary[] All(EnterWorldResponse world) => world.Heroes.SelectMany(x => x.BaselineChunk.Heroes).ToArray();
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
