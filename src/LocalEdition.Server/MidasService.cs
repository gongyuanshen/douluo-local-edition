using System.Globalization;
using System.Security.Cryptography;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Midas.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record MidasDrawAudit(uint Step, uint Level, uint Vip, uint Roll, uint Multiplier, ulong DiamondCost, ulong BaseSoulCoins, ulong SoulCoins, ulong CreatedAtMs);
public sealed class MidasProgress
{
    public uint BusinessDay { get; set; }
    public List<MidasDrawAudit> Draws { get; set; } = [];
    public List<uint> ClaimedThresholds { get; set; } = [];
}

public sealed class MidasService
{
    private readonly LocalStore _store; private readonly TimeProvider _clock; private readonly MidasCatalog _catalog; private readonly AcquisitionRewards _rewards;
    private readonly Func<int, int> _draw;
    public MidasService(LocalStore store, TimeProvider clock, string catalogRoot, Func<int, int>? draw = null)
    {
        _store = store; _clock = clock; _catalog = new(catalogRoot); _rewards = new(catalogRoot); _draw = draw ?? RandomNumberGenerator.GetInt32;
        _rewards.Validate(_catalog.Steps.SelectMany(s => s.Box));
    }
    public static MidasProgress NewProgress() => new();
    public static void RequireCurrent(SaveData data)
    {
        if (data.MidasRuleVersion != MidasCatalog.Version || data.Accounts.Any(a => a.World is not null && a.Midas is null))
            throw new InvalidDataException("Point-gold requires explicit --migrate-midas <save-path> with a complete backup; no historical draws are inferred.");
    }
    public static void ValidateShape(SaveData data)
    {
        if (data.MidasRuleVersion is null)
        {
            if (data.Accounts.Any(a => a.Midas is not null)) throw new InvalidDataException("Midas state exists without explicit rules activation.");
            return;
        }
        RequireCurrent(data);
        foreach (var account in data.Accounts.Where(a => a.Midas is not null))
        {
            var s = account.Midas!;
            if (account.World is null || s.Draws is null || s.ClaimedThresholds is null || s.Draws.Count > 30 ||
             s.BusinessDay == 0 && (s.Draws.Count != 0 || s.ClaimedThresholds.Count != 0) || s.BusinessDay != 0 && !DateOnly.TryParseExact(s.BusinessDay.ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
             !s.Draws.Select(d => d.Step).SequenceEqual(Enumerable.Range(1, s.Draws.Count).Select(v => (uint)v)) || s.Draws.Any(d => d.Roll is < 1 or > 1000 || d.Multiplier is < 1 or > 4 || d.SoulCoins != checked(d.BaseSoulCoins * d.Multiplier) || Day(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)d.CreatedAtMs))) != s.BusinessDay) ||
             s.ClaimedThresholds.Distinct().Count() != s.ClaimedThresholds.Count || s.ClaimedThresholds.Any(t => t is not (10 or 20 or 30) || t > s.Draws.Count))
                throw new InvalidDataException("Midas state contains an invalid business day, draw sequence, sampling outcome or box claims.");
        }
    }
    public void ValidateSourceReceipts(SaveData data)
    {
        var claimedLedger = new List<(ulong Owner, uint Day, uint Threshold)>();
        var drawLedger = data.Operations.Where(p => p.Value.MidasDraw is not null).Select(p => (Owner: ulong.Parse(p.Key.Split('/')[0], CultureInfo.InvariantCulture), Draw: p.Value.MidasDraw!)).ToArray();
        foreach (var group in drawLedger.GroupBy(p => (p.Owner, Day(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)p.Draw.CreatedAtMs))))))
            if (!group.OrderBy(p => p.Draw.Step).Select(p => p.Draw.Step).SequenceEqual(Enumerable.Range(1, group.Count()).Select(v => (uint)v)))
                throw new InvalidDataException("Midas draw ledger lost a source ordinal or contains a duplicate same-day step.");
        foreach (var account in data.Accounts.Where(a => a.Midas is not null))
            if (!account.Midas!.Draws.SequenceEqual(drawLedger.Where(p => p.Owner == account.AccountId && Day(DateTimeOffset.FromUnixTimeMilliseconds(checked((long)p.Draw.CreatedAtMs))) == account.Midas.BusinessDay).OrderBy(p => p.Draw.Step).Select(p => p.Draw)))
                throw new InvalidDataException("Current Midas draw state differs from its actual committed source ledger.");
        foreach (var state in data.Accounts.Select(a => a.Midas).OfType<MidasProgress>()) foreach (var draw in state.Draws) _catalog.ValidateDraw(draw);
        foreach (var (key, op) in data.Operations.Where(p => p.Value.MidasRuleVersion is not null))
        {
            var parts = key.Split('/'); var command = ushort.Parse(parts[1], CultureInfo.InvariantCulture); MidasCatalog.ValidateOperation(op, command);
            var id = ByteString.CopyFrom(Convert.FromHexString(parts[2]));
            if (op.MidasDraw is { } draw)
            {
                _catalog.ValidateDraw(draw); var response = DrawMidasResponse.Parser.ParseFrom(op.Response);
                if (response.OpId != id || op.RequestSha256 != Hash(new DrawMidasRequest { OpId = id })) throw new InvalidDataException("Midas draw ledger identity differs from its committed request.");
            }
            else
            {
                var response = ClaimMidasBoxResponse.Parser.ParseFrom(op.Response);
                var matches = new uint[] { 10, 20, 30 }.Where(t => op.RequestSha256 == Hash(new ClaimMidasBoxRequest { OpId = id, Threshold = t })).ToArray();
                if (response.OpId != id || matches.Length != 1 || !response.State.Boxes.Single(b => b.Threshold == matches[0]).Claimed ||
                 !response.Grant.Rewards.SequenceEqual(_catalog.Steps[(int)matches[0] - 1].Box)) throw new InvalidDataException("Midas box receipt differs from its exact threshold/source grant.");
                claimedLedger.Add((ulong.Parse(parts[0], CultureInfo.InvariantCulture), Day(DateTimeOffset.FromUnixTimeMilliseconds(op.CommittedAtMs)), matches[0]));
            }
        }
        if (claimedLedger.Distinct().Count() != claimedLedger.Count) throw new InvalidDataException("Midas ledger contains a duplicate account/day/box claim.");
        foreach (var account in data.Accounts.Where(a => a.Midas is not null))
        {
            var state = account.Midas!;
            if (!state.ClaimedThresholds.Order().SequenceEqual(claimedLedger.Where(c => c.Owner == account.AccountId && c.Day == state.BusinessDay).Select(c => c.Threshold).Order()))
                throw new InvalidDataException("Current Midas box claims differ from their actual committed source ledger.");
            if (account.DailyTasks is { } daily && daily.CounterRuleVersion is DailyTaskService.CounterVersion or DailyTaskService.FriendCounterVersion or DailyTaskService.GuildCounterVersion or DailyTaskService.DungeonCounterVersion or DailyTaskService.ForbiddenCounterVersion &&
             daily.BusinessDay.Replace("-", "", StringComparison.Ordinal) == state.BusinessDay.ToString(CultureInfo.InvariantCulture) && daily.Counters[DailyTaskService.MidasCounter] != (ulong)state.Draws.Count)
                throw new InvalidDataException("Daily220 count differs from actual same-day committed Midas draws.");
        }
    }
    public GetMidasStateResponse GetState(ulong accountId) => _store.Commit(data =>
    {
        var account = Account(data, accountId); var world = EnterWorldResponse.Parser.ParseFrom(account.World); var now = _clock.GetUtcNow(); ResourceRecovery.Settle(world, now);
        var state = EnsureDay(account, now); var response = new GetMidasStateResponse { State = View(world, state) }; account.World = world.ToByteArray(); return response;
    });
    public WorldPublicationCapture DrawPublished(ulong accountId, DrawMidasRequest request, Func<SaveData, DrawMidasResponse, WorldPublicationStamp, byte[]> serialize)
    {
        ValidateDrawRequest(request);
        var key = Key(accountId, 242, request.OpId); var hash = Hash(request);
        return _store.CommitPublished(accountId, data => DrawCore(data, accountId, request, key, hash), serialize);
    }

    public DrawMidasResponse Draw(ulong accountId, DrawMidasRequest request)
    {
        ValidateDrawRequest(request);
        var key = Key(accountId, 242, request.OpId); var hash = Hash(request);
        return _store.Commit(data => DrawCore(data, accountId, request, key, hash));
    }
    private static void ValidateDrawRequest(DrawMidasRequest request)
    {
        RequireId(request.OpId);
        if (!request.Equals(new DrawMidasRequest { OpId = request.OpId })) throw Reject(ResultCode.BadPayload, "Midas draw supports only the original operation-ID field; unknown request fields are not published.");
    }
    private DrawMidasResponse DrawCore(SaveData data, ulong accountId, DrawMidasRequest request, string key, string hash)
    {
            var account = Account(data, accountId); var world = EnterWorldResponse.Parser.ParseFrom(account.World); var now = _clock.GetUtcNow(); ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Point-gold operation ID has different request parameters.");
                MidasCatalog.ValidateOperation(saved, 242); ResourceMigration.ValidateOperationResources(saved); _catalog.ValidateDraw(saved.MidasDraw!);
                var replay = DrawMidasResponse.Parser.ParseFrom(saved.Response); replay.State = View(world, EnsureDay(account, now)); _rewards.Reconcile(replay.Grant, world); replay.Replayed = true; account.World = world.ToByteArray(); return replay;
            }
            var state = EnsureDay(account, now); var view = View(world, state);
            // The original compiled MidasFailure consumer uses255/250/105/243;
            // the shared protocol names250 VoucherPurchaseLimit rather than a Midas-specific name.
            if (!view.CanDraw) throw Reject(!view.Enabled ? ResultCode.ActivityUnavailable : view.Count >= 30 ? ResultCode.VoucherPurchaseLimit : view.Count >= view.Maximum ? ResultCode.ShopVipLevelNotEnough : ResultCode.ActivityResourceNotEnough, view.LimitReason);
            DailyTaskService.EnsureDay(account, world, now);
            var step = (uint)state.Draws.Count + 1; var vip = world.Profile.Baseline.VipLevel; var cost = _catalog.Steps[(int)step - 1].Price; var basis = _catalog.Base(step, world.Profile.Baseline.Role.Level);
            var roll = checked((uint)(_draw(1000) + 1)); var multiplier = _catalog.Multiplier(vip, roll); var amount = checked(basis * multiplier);
            world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 3).Balance -= cost;
            var grant = _rewards.Grant(account, world, _clock.GetUtcNow(), [new() { RewardType = 52, Quantity = amount }]);
            var draw = new MidasDrawAudit(step, world.Profile.Baseline.Role.Level, vip, roll, multiplier, cost, basis, amount, checked((ulong)now.ToUnixTimeMilliseconds())); state.Draws.Add(draw);
            DailyTaskService.Record(account, DailyTaskService.MidasCounter, 1);
            var response = new DrawMidasResponse { OpId = request.OpId, State = View(world, state), Grant = grant, Multiplier = multiplier, SoulCoins = amount }; account.World = world.ToByteArray();
            data.Operations.Add(key, Receipt(hash, response, now, draw)); return response;
    }
    public ClaimMidasBoxResponse Claim(ulong accountId, ClaimMidasBoxRequest request)
    {
        RequireId(request.OpId); if (request.Threshold is not (10 or 20 or 30)) throw Reject(ResultCode.BadPayload, "Point-gold box threshold must be10,20 or30.");
        if (!request.Equals(new ClaimMidasBoxRequest { OpId = request.OpId, Threshold = request.Threshold })) throw Reject(ResultCode.BadPayload, "Midas box supports only the original operation-ID and threshold fields; unknown request fields are not published.");
        var key = Key(accountId, 243, request.OpId); var hash = Hash(request);
        return _store.Commit(data =>
        {
            var account = Account(data, accountId); var world = EnterWorldResponse.Parser.ParseFrom(account.World); var now = _clock.GetUtcNow(); ResourceRecovery.Settle(world, now);
            if (data.Operations.TryGetValue(key, out var saved))
            {
                if (saved.RequestSha256 != hash) throw Reject(ResultCode.RequestConflict, "Point-gold box operation ID has different parameters.");
                MidasCatalog.ValidateOperation(saved, 243); ResourceMigration.ValidateOperationResources(saved); var replay = ClaimMidasBoxResponse.Parser.ParseFrom(saved.Response);
                replay.State = View(world, EnsureDay(account, now)); _rewards.Reconcile(replay.Grant, world); replay.Replayed = true; account.World = world.ToByteArray(); return replay;
            }
            var state = EnsureDay(account, now); var box = View(world, state).Boxes.Single(b => b.Threshold == request.Threshold);
            // Original MidasFailure99 is already-claimed; shared schema names it DungeonBoxAlreadyClaimed.
            if (!box.Claimable) throw Reject(box.Claimed ? ResultCode.DungeonBoxAlreadyClaimed : ResultCode.ActivityUnavailable, "This point-gold cumulative box is not claimable today.");
            var grant = _rewards.Grant(account, world, _clock.GetUtcNow(), _catalog.Steps[(int)request.Threshold - 1].Box); state.ClaimedThresholds.Add(request.Threshold);
            var response = new ClaimMidasBoxResponse { OpId = request.OpId, State = View(world, state), Grant = grant }; account.World = world.ToByteArray(); data.Operations.Add(key, Receipt(hash, response, now, null)); return response;
        });
    }
    private MidasState View(EnterWorldResponse world, MidasProgress state)
    {
        var level = world.Profile.Baseline.Role.Level; var vip = world.Profile.Baseline.VipLevel; var max = _catalog.Maximum(vip); var count = (uint)state.Draws.Count; var enabled = level >= 20;
        var next = count < 30 ? _catalog.Steps[(int)count] : null; var cost = next?.Price ?? 0; var available = world.Wallet.Baseline.Currencies.Single(c => c.CurrencyId == 3).Balance >= cost;
        var view = new MidasState
        {
            BusinessDay = state.BusinessDay,
            Enabled = enabled,
            Count = count,
            Maximum = max,
            ConfiguredMaximum = 30,
            NextDiamondCost = cost,
            BaseSoulCoins = enabled && next is not null ? _catalog.Base(count + 1, level) : 0,
            CanDraw = enabled && count < max && available,
            LimitReason = !enabled ? "点金手69需要角色20级。" : count >= 30 ? "今日点金次数已用完。" : count >= max ? "VIP等级不足。" : !available ? "钻石不足" : ""
        };
        view.Records.Add(state.Draws.Select(d => new MidasRecord { Multiplier = d.Multiplier, DiamondCost = d.DiamondCost, SoulCoins = d.SoulCoins, CreatedAtMs = d.CreatedAtMs }));
        view.Boxes.Add(_catalog.Steps.Where(s => s.Box.Count != 0).Select(s => new MidasBoxState { Threshold = s.Step, Claimed = state.ClaimedThresholds.Contains(s.Step), Claimable = enabled && count >= s.Step && !state.ClaimedThresholds.Contains(s.Step), Rewards = { s.Box.Select(r => new MidasReward { RewardType = r.RewardType, DefinitionId = r.DefinitionId, Quantity = r.Quantity }) } }));
        view.RedDot = enabled && count < max || view.Boxes.Any(b => b.Claimable); return view;
    }
    private static MidasProgress EnsureDay(AccountRecord account, DateTimeOffset now)
    {
        var state = account.Midas!; var day = Day(now);
        if (state.BusinessDay > day) throw new InvalidDataException("Midas business day moved backwards.");
        if (state.BusinessDay != day) account.Midas = state = new MidasProgress { BusinessDay = day }; return state;
    }
    private static AccountRecord Account(SaveData data, ulong id)
    {
        var account = data.Accounts.SingleOrDefault(a => a.AccountId == id) ?? throw Reject(ResultCode.InvalidCredentials, "Midas account is absent.");
        if (account.World is null) throw Reject(ResultCode.RoleRequired, "Point-gold requires a role."); RequireCurrent(data); return account;
    }
    private static OperationRecord Receipt(string hash, IMessage response, DateTimeOffset now, MidasDrawAudit? draw) => new() { RequestSha256 = hash, Response = response.ToByteArray(), CommittedAtMs = now.ToUnixTimeMilliseconds(), ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256, MidasRuleVersion = MidasCatalog.Version, MidasSourceSha256 = MidasCatalog.ManifestSha256, MidasDraw = draw, TaskRuleVersion = draw is null ? null : TaskCatalog.Version, TaskSourceSha256 = draw is null ? null : TaskCatalog.ManifestSha256 };
    public static uint Day(DateTimeOffset now) => uint.Parse(now.ToOffset(TimeSpan.FromHours(8)).ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    private static string Hash(IMessage request) => Convert.ToHexString(SHA256.HashData(request.ToByteArray()));
    private static string Key(ulong id, uint command, ByteString op) => $"{id}/{command}/{Convert.ToHexString(op.Span)}";
    private static void RequireId(ByteString id) { if (id.Length != 16) throw Reject(ResultCode.BadPayload, "Midas requires a16-byte operation ID."); }
    private static CommandRejectedException Reject(ResultCode code, string message) => new(code, message);
}
