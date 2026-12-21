using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Catalog.V1;
using DLHH.Protocol.Community.V1;
using DLHH.Protocol.Handbook.V1;
using DLHH.Protocol.ItemUse.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.Social.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed class HallOfFameProgress
{
    public uint Day { get; set; }
    public uint WorshipCount { get; set; }
    public uint ReceivedCount { get; set; }
    public string? Message { get; set; }
}

// B08: handbook 262/110, hall of fame 254/255, sausage swap 273. Plain idempotent operations (ReceiptFormat null),
// same as direct item use and ordinary sign-in; replay reconciles the saved response against the current save.
public sealed partial class WorldService
{
    // Original FamousPerson*: level_limit[13] OpenLevel 20, g_MaxWorshipTime 5, g_WorshipRewardBind 5000 soul coins.
    private const uint HallOpenLevel = 20, HallDailyWorships = 5, HallMessageMaxLength = 30;
    // FamousPersonMainUI: 6 statues per tab (power / level); only statue players can be worshipped or leave a message.
    private const int HallStatueSlots = 6;
    private const ulong HallWorshipSoulCoins = 5000;
    private const uint EnergySausage = 40002, StaminaSausage = 40003;
    private sealed record HandbookReward(uint Faction, uint Color, uint Required, ResourceRewardSummary[] Rewards);
    private sealed record HandbookRules(IReadOnlyDictionary<uint, HandbookReward> Rewards, IReadOnlyDictionary<uint, (uint Faction, uint Color)> Partners);
    private sealed record HallEntry(AccountRecord Account, PublicPlayerSummary Player);
    private readonly Lazy<AcquisitionRewards> _b08Rewards = new(() => new AcquisitionRewards(catalogRoot));
    private readonly Lazy<HandbookRules> _handbook = new(() => LoadHandbook(catalogRoot));

    public GetHandbookStateResponse ReadHandbook(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var account = RequireAccount(data, accountId);
        var world = RequireWorld(data, accountId);
        var response = new GetHandbookStateResponse();
        response.DiscoveredDefinitionIds.AddRange(HandbookDiscovery.Discovered(account, world).Order());
        response.ClaimedRewardKeys.AddRange((account.ClaimedHandbookRewardKeys ?? []).Order());
        return response;
    });

    public GetHallOfFameResponse ReadHallOfFame(ulong accountId) => store.ReadActivityProjection(data =>
    {
        var mine = RequireWorld(data, accountId); var me = mine.Profile.Baseline; var myPower = mine.Formation.Baseline.CombatPower;
        var account = RequireAccount(data, accountId);
        var players = HallPlayers(data);
        var state = new HallOfFameState
        {
            MyLevel = me.Role.Level, MyCombatPower = myPower, Enabled = true, OpenLevel = HallOpenLevel, DailyWorshipLimit = HallDailyWorships,
            WorshipRemaining = Remaining(account, clock.GetUtcNow()), WorshipReward = new ResourceRewardSummary { RewardType = 52, Quantity = HallWorshipSoulCoins }
        };
        state.Power.AddRange(TopPower(players).Select(Hall));
        state.Level.AddRange(TopLevel(players).Select(Hall));
        state.PowerRank = (uint)(players.Count(p => p.Player.CombatPower > myPower) + 1);
        state.LevelRank = (uint)(players.Count(p => p.Player.Level > me.Role.Level) + 1);
        return new GetHallOfFameResponse { State = state };
    });

    public ClaimHandbookRewardResponse ClaimHandbookReward(ulong accountId, ClaimHandbookRewardRequest request)
    {
        if (request.OpId.Length != 16) throw Rejected(ResultCode.BadPayload, "图鉴领奖需要16字节操作号。");
        var key = OperationKey(accountId, 110, request.OpId); var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var account = RequireAccount(data, accountId); var world = ReadSavedWorld(account); var now = clock.GetUtcNow();
            if (Saved(data, key, hash) is { } saved)
            {
                var replay = ClaimHandbookRewardResponse.Parser.ParseFrom(saved.Response);
                _b08Rewards.Value.Reconcile(replay.Grant, world); replay.Replayed = true; return replay;
            }
            var rewardKey = checked(request.Faction * 10 + request.Quality);
            if (request.Faction is < 1 or > 4 || request.Quality is < 2 or > 6 || !_handbook.Value.Rewards.TryGetValue(rewardKey, out var row))
                throw Rejected(ResultCode.HandbookRewardNotFound, "图鉴奖励不存在。");
            var claimed = account.ClaimedHandbookRewardKeys ??= [];
            if (claimed.Contains(rewardKey)) throw Rejected(ResultCode.HandbookRewardAlreadyClaimed, "图鉴奖励已经领取。");
            var owned = HandbookDiscovery.Discovered(account, world);
            if (_handbook.Value.Partners.Count(p => p.Value == (row.Faction, row.Color) && owned.Contains(p.Key)) < row.Required)
                throw Rejected(ResultCode.HandbookRewardNotReady, "图鉴收集数量不足，不能领取。");
            var rewards = row.Rewards.Select(x => x.Clone()).ToArray();
            _b08Rewards.Value.Validate(rewards); ResourceRecovery.Settle(world, now);
            var grant = _b08Rewards.Value.Grant(account, world, now, rewards);
            claimed.Add(rewardKey); claimed.Sort();
            account.World = world.ToByteArray();
            var response = new ClaimHandbookRewardResponse { OpId = request.OpId, Faction = request.Faction, Quality = request.Quality, RewardKey = rewardKey, Grant = grant };
            Record(data, key, hash, response, now);
            return response;
        });
    }

    public ItemUseMutation SwapSausages(ulong accountId, SwapSausagesRequest request)
    {
        if (request.OperationId.Length != 16 || request.SourceItemId is not (EnergySausage or StaminaSausage) || request.Quantity == 0)
            throw Rejected(ResultCode.BadPayload, "香肠兑换需要16字节操作号、精力或体力香肠和正数量。");
        var key = OperationKey(accountId, 273, request.OperationId); var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        var target = request.SourceItemId == EnergySausage ? StaminaSausage : EnergySausage;
        return store.Commit(data =>
        {
            var account = RequireAccount(data, accountId); var world = ReadSavedWorld(account); var now = clock.GetUtcNow();
            if (Saved(data, key, hash) is { } saved)
            {
                var replay = ItemUseMutation.Parser.ParseFrom(saved.Response);
                foreach (var stack in replay.ItemStacks) stack.Quantity = Quantity(world, stack.ItemId);
                replay.Replayed = true; return replay;
            }
            var source = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == request.SourceItemId);
            if (source is null || source.Quantity < request.Quantity) throw Rejected(ResultCode.ItemNotEnough, "香肠数量不足，暂时无法兑换。");
            source.Quantity -= request.Quantity;
            if (source.Quantity == 0) world.Inventory.Baseline.Items.Remove(source);
            var credit = world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == target);
            if (credit is null) { credit = new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = target }; world.Inventory.Baseline.Items.Add(credit); }
            credit.Quantity = checked(credit.Quantity + request.Quantity);
            account.World = world.ToByteArray();
            var response = new ItemUseMutation { ConsumedQuantity = request.Quantity };
            response.Rewards.Add(new ItemUseRewardSummary { RewardType = 4, DefinitionId = target, Quantity = request.Quantity });
            response.ItemStacks.Add(new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = request.SourceItemId, Quantity = Quantity(world, request.SourceItemId) });
            response.ItemStacks.Add(new DLHH.Protocol.Inventory.V1.ItemStack { ItemId = target, Quantity = Quantity(world, target) });
            Record(data, key, hash, response, now);
            return response;
        });
    }

    public ExecuteHallActionResponse ExecuteHallAction(ulong accountId, ExecuteHallActionRequest request)
    {
        var message = request.Message.Trim();
        if (request.OperationId.Length != 16 ||
            request.Action == HallAction.Worship && (request.TargetPlayerId == 0 || request.Message.Length != 0) ||
            request.Action == HallAction.LeaveMessage && (request.TargetPlayerId != 0 || message.Length == 0 || message.Length > HallMessageMaxLength) ||
            request.Action is not (HallAction.Worship or HallAction.LeaveMessage))
            throw Rejected(ResultCode.BadPayload, $"名人堂操作无效：膜拜需要目标玩家，留言需要1到{HallMessageMaxLength}个字。");
        var key = OperationKey(accountId, 255, request.OperationId); var hash = FormationReceiptPolicy.Hash(request.ToByteArray());
        return store.Commit(data =>
        {
            var account = RequireAccount(data, accountId); var world = ReadSavedWorld(account); var now = clock.GetUtcNow();
            if (Saved(data, key, hash) is { } saved)
            {
                var replay = ExecuteHallActionResponse.Parser.ParseFrom(saved.Response);
                if (replay.Grant is not null) _b08Rewards.Value.Reconcile(replay.Grant, world);
                if (replay.SoulCoins is not null) replay.SoulCoins = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 2).Clone();
                replay.WorshipRemaining = Remaining(account, now); replay.Replayed = true; return replay;
            }
            if (world.Profile.Baseline.Role.Level < HallOpenLevel) throw Rejected(ResultCode.RequestConflict, $"{HallOpenLevel}级开启名人堂。");
            var players = HallPlayers(data);
            var listed = TopPower(players).Concat(TopLevel(players)).ToArray();
            var progress = account.HallOfFame ??= new HallOfFameProgress();
            var today = BusinessDay(now);
            if (progress.Day != today) { progress.Day = today; progress.WorshipCount = 0; }
            var response = new ExecuteHallActionResponse();
            if (request.Action == HallAction.Worship)
            {
                if (request.TargetPlayerId == world.Profile.Baseline.Role.PlayerId) throw Rejected(ResultCode.SocialSelfTarget, "无法给自己点赞。");
                if (progress.WorshipCount >= HallDailyWorships) throw Rejected(ResultCode.RequestConflict, "今天的膜拜次数已用完。");
                var target = listed.FirstOrDefault(x => x.Player.PlayerId == request.TargetPlayerId) ?? throw Rejected(ResultCode.RequestConflict, "只能膜拜名人堂上榜玩家。");
                progress.WorshipCount++;
                var targetProgress = target.Account.HallOfFame ??= new HallOfFameProgress();
                targetProgress.ReceivedCount = checked(targetProgress.ReceivedCount + 1);
                var rewards = new[] { new ResourceRewardSummary { RewardType = 52, Quantity = HallWorshipSoulCoins } };
                _b08Rewards.Value.Validate(rewards); ResourceRecovery.Settle(world, now);
                response.Grant = _b08Rewards.Value.Grant(account, world, now, rewards);
                response.TargetPlayerId = request.TargetPlayerId;
                response.SoulCoins = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 2).Clone();
            }
            else
            {
                if (listed.All(x => x.Account.AccountId != account.AccountId)) throw Rejected(ResultCode.RequestConflict, "只有名人堂上榜玩家可以留言。");
                progress.Message = message;
                // The ledger rejects empty responses; with no worships left the message reply would otherwise serialize to zero bytes.
                response.SoulCoins = world.Wallet.Baseline.Currencies.Single(x => x.CurrencyId == 2).Clone();
            }
            response.WorshipRemaining = HallDailyWorships - progress.WorshipCount;
            account.World = world.ToByteArray();
            Record(data, key, hash, response, now);
            return response;
        });
    }

    private static HallPlayer Hall(HallEntry entry) => new()
    {
        Player = entry.Player.Clone(), WorshipCount = entry.Account.HallOfFame?.ReceivedCount ?? 0, Message = entry.Account.HallOfFame?.Message ?? string.Empty
    };

    private static HallEntry[] HallPlayers(SaveData data) => data.Accounts.Where(a => a.World is not null).Select(a =>
    {
        var w = EnterWorldResponse.Parser.ParseFrom(a.World); var role = w.Profile.Baseline.Role;
        return new HallEntry(a, new PublicPlayerSummary { PlayerId = role.PlayerId, Name = role.Name, Level = role.Level,
            AvatarId = role.AvatarId, AvatarFrameId = TitleService.CurrentAvatarFrameId(a), CombatPower = w.Formation.Baseline.CombatPower });
    }).ToArray();

    private static HallEntry[] TopPower(HallEntry[] all) => all.OrderByDescending(x => x.Player.CombatPower).ThenBy(x => x.Player.PlayerId).Take(HallStatueSlots).ToArray();
    private static HallEntry[] TopLevel(HallEntry[] all) => all.OrderByDescending(x => x.Player.Level).ThenBy(x => x.Player.PlayerId).Take(HallStatueSlots).ToArray();

    private static uint Remaining(AccountRecord account, DateTimeOffset now) =>
        account.HallOfFame is { } progress && progress.Day == BusinessDay(now) ? HallDailyWorships - Math.Min(HallDailyWorships, progress.WorshipCount) : HallDailyWorships;

    private static uint BusinessDay(DateTimeOffset now)
    {
        var local = now.ToOffset(TimeSpan.FromHours(8));
        return checked((uint)(local.Year * 10000 + local.Month * 100 + local.Day));
    }

    private static ulong Quantity(EnterWorldResponse world, uint itemId) => world.Inventory.Baseline.Items.SingleOrDefault(x => x.ItemId == itemId)?.Quantity ?? 0;

    private static string OperationKey(ulong accountId, ushort command, ByteString operationId) => $"{accountId}/{command}/{Convert.ToHexString(operationId.Span)}";

    private static OperationRecord? Saved(SaveData data, string key, string hash)
    {
        if (!data.Operations.TryGetValue(key, out var saved)) return null;
        if (saved.ReceiptFormat is not null || saved.RequestSha256 != hash) throw Rejected(ResultCode.RequestConflict, "该操作号已用于其他请求。");
        return saved;
    }

    private static void Record(SaveData data, string key, string hash, IMessage response, DateTimeOffset now) => data.Operations.Add(key, new OperationRecord
    {
        RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(),
        ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256
    });

    private static HandbookRules LoadHandbook(string root)
    {
        var game = ClientGameCatalog.Parser.ParseFrom(new BanxiaResourceCatalog(root).ReadCatalog("GameCatalog.bytes"));
        using var misc = JsonDocument.Parse(game.MiscGrowthSourceJson.ToByteArray());
        static uint U(JsonElement row, string name) => row.GetProperty(name).GetUInt32();
        var rewards = misc.RootElement.GetProperty("handbookRewards").EnumerateArray().Select(row => new HandbookReward(U(row, "faction"), U(row, "color"), U(row, "requiredCount"),
            row.GetProperty("rewards").EnumerateArray().Select(x => new ResourceRewardSummary { RewardType = U(x, "rewardType"), DefinitionId = U(x, "definitionId"), Quantity = x.GetProperty("quantity").GetUInt64() }).ToArray()))
            .ToDictionary(row => checked(row.Faction * 10 + row.Color));
        var partners = misc.RootElement.GetProperty("handbookPartnerDefinitions").EnumerateArray()
            .ToDictionary(row => U(row, "definitionId"), row => (U(row, "faction"), U(row, "color")));
        if (rewards.Count == 0 || partners.Count == 0 || rewards.Values.Any(x => x.Required == 0 || x.Rewards.Length == 0))
            throw new InvalidDataException("Handbook reward source is incomplete.");
        return new HandbookRules(rewards, partners);
    }

    private static EnterWorldResponse RequireWorld(SaveData data, ulong accountId) =>
        RequireAccount(data, accountId).World is { } world
            ? EnterWorldResponse.Parser.ParseFrom(world)
            : throw new CommandRejectedException(ResultCode.RoleRequired, "The account has not created a role.");

    private static CommandRejectedException Rejected(ResultCode code, string message) => new(code, message);
}
