using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.Boot.V1;
using DLHH.Protocol.Chat.V1;

namespace LocalEdition.Server;

public sealed record CrossPodiumCandidate(
    uint Rank,
    uint WinnerZoneId,
    ulong WinnerRoleAccountId,
    ulong WinnerCrossPlayerId,
    string WinnerZoneName,
    string WinnerRoleName,
    uint WinnerQuality);

public sealed record CrossPodiumRecord(
    string SourceMode,
    string CycleKey,
    uint Rank,
    uint WinnerZoneId,
    ulong WinnerRoleAccountId,
    ulong WinnerCrossPlayerId,
    string WinnerZoneName,
    string WinnerRoleName,
    uint WinnerQuality,
    long SettledAtMs,
    long ValidUntilMs,
    ulong SettlementEventId);

public sealed class CrossChampionNoticeWorldState
{
    public ulong NextEventId { get; set; } = 1UL;
    public List<CrossPodiumRecord> Podiums { get; set; } = [];
    public Dictionary<ulong, ulong> LastDeliveredSettlementEventId { get; set; } = [];
    public Dictionary<ulong, long> LastHolderLoginBroadcastAtMs { get; set; } = [];
}

public sealed class CrossChampionNoticeService
{
    public const string Version = "CS-champion-notice-local-v1";
    public static readonly string SourceSha256 = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        "CS-champion-notice-local-v1|10001|10002|10003|dragon_legend_weekly|peak_arena_64|god_realm_hegemony_4w|cooldown=3600000")));

    public const uint ChampionTemplateId = 10001u;
    public const uint RunnerUpTemplateId = 10002u;
    public const uint ThirdPlaceTemplateId = 10003u;
    public const long HolderLoginCooldownMs = 3_600_000L;

    public const string ModeDragonLegend = "dragon_legend_weekly";
    public const string ModePeakArena64 = "peak_arena_64";
    public const string ModeGodRealmHegemony = "god_realm_hegemony_4w";

    private readonly P3cMultiZoneHost _host;

    public CrossChampionNoticeService(P3cMultiZoneHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public static bool IsSupportedMode(string mode) =>
        mode is ModeDragonLegend or ModePeakArena64 or ModeGodRealmHegemony;

    public static uint TemplateForRank(uint rank) => rank switch
    {
        1u => ChampionTemplateId,
        2u => RunnerUpTemplateId,
        3u => ThirdPlaceTemplateId,
        _ => throw new ArgumentOutOfRangeException(nameof(rank), "Cross-server podium rank must be 1..3.")
    };

    public static string ModeLabel(string sourceMode, uint rank)
    {
        string rankName = rank switch { 1u => "冠军", 2u => "亚军", 3u => "季军", _ => throw new ArgumentOutOfRangeException(nameof(rank)) };
        return sourceMode switch
        {
            ModeDragonLegend => "跨服龙神传说" + rankName,
            ModePeakArena64 => "跨服巅峰决赛" + rankName,
            ModeGodRealmHegemony => "跨服神界争霸" + rankName,
            _ => throw new InvalidDataException("Unknown cross-server podium source mode: " + sourceMode)
        };
    }

    public static string FormatSettlementText(string sourceMode, uint rank, string zoneName, string roleName) =>
        $"{ModeLabel(sourceMode, rank)}【{zoneName}·{roleName}】荣登神界之巅！";

    public static string FormatLoginText(string sourceMode, uint rank, string zoneName, string roleName) =>
        $"{ModeLabel(sourceMode, rank)}【{zoneName}·{roleName}】驾临神界！";

    public bool IsActivated() => _host.ProjectCross(cross => cross.ChampionNoticeActivation is not null);

    public void Activate(DateTimeOffset now)
    {
        var anchorZone = _host.RequireZone(1u);
        var anchorBytes = anchorZone.Store.ExportSnapshot();
        var anchorData = anchorZone.Store.Read();
        if (TemporaryVipService.HasDue(anchorData, now) || DressService.HasTimedDue(anchorData, now))
            throw new InvalidDataException("Settle due temporary VIP and timed dresses before activating CS-champion-notice-local-v1.");

        _host.CommitCross(Array.Empty<uint>(), (cross, _) =>
        {
            if (cross.ChampionNoticeActivation is not null)
                throw new InvalidDataException("CS-champion-notice-local-v1 is already activated.");
            var atMs = now.ToUnixTimeMilliseconds();
            cross.ChampionNoticeActivation = new P3cFeatureActivation(
                Version,
                SourceSha256,
                atMs,
                1u,
                FormationReceiptPolicy.Hash(anchorBytes));
            cross.ChampionNotices ??= new CrossChampionNoticeWorldState();
            _host.AppendCrossOperation(
                cross,
                $"champion-notice/activate/{atMs}",
                "champion-notice",
                Version,
                SourceSha256,
                atMs,
                new { action = "activate", atMs },
                []);
            return true;
        });
    }

    // Callable inside an already-open CommitCross transaction (from F17, F18/F19, or F20 settlement) or standalone!
    public IReadOnlyList<SystemBarrageMessage> RecordPodiumSettlementInTransaction(
        CrossSaveData cross,
        string sourceMode,
        string cycleKey,
        IReadOnlyList<CrossPodiumCandidate> candidates,
        long settledAtMs,
        long validUntilMs)
    {
        if (!IsSupportedMode(sourceMode))
            throw new InvalidDataException("Unsupported podium producer mode: " + sourceMode);
        if (string.IsNullOrWhiteSpace(cycleKey) || validUntilMs <= settledAtMs)
            throw new InvalidDataException("Podium cycle key and positive validity window are required.");

        if (cross.ChampionNoticeActivation is null)
            return [];

        cross.ChampionNotices ??= new CrossChampionNoticeWorldState();
        var state = cross.ChampionNotices;

        // Idempotent per (SourceMode, CycleKey)
        if (state.Podiums.Any(x => x.SourceMode == sourceMode && x.CycleKey == cycleKey))
            return [];

        var validRows = candidates
            .Where(c => c.Rank is >= 1u and <= 3u && c.WinnerCrossPlayerId != 0 && !string.IsNullOrWhiteSpace(c.WinnerRoleName))
            .OrderBy(c => c.Rank)
            .ToArray();
        if (validRows.Length == 0)
            return [];

        if (validRows.Select(x => x.Rank).Distinct().Count() != validRows.Length)
            throw new InvalidDataException("Duplicate rank in cross-server podium settlement.");

        long observedAtMs = _host.Clock.GetUtcNow().ToUnixTimeMilliseconds();
        bool live = settledAtMs <= observedAtMs && observedAtMs < validUntilMs;
        var emitted = new List<SystemBarrageMessage>(validRows.Length);
        var addedRecords = new List<CrossPodiumRecord>(validRows.Length);
        foreach (var row in validRows)
        {
            ulong eventId = state.NextEventId++;
            var record = new CrossPodiumRecord(
                sourceMode,
                cycleKey,
                row.Rank,
                row.WinnerZoneId,
                row.WinnerRoleAccountId,
                row.WinnerCrossPlayerId,
                row.WinnerZoneName,
                row.WinnerRoleName,
                row.WinnerQuality == 0 ? 5u : row.WinnerQuality,
                settledAtMs,
                validUntilMs,
                eventId);
            state.Podiums.Add(record);
            addedRecords.Add(record);
            if (live)
                emitted.Add(BuildBarrage(record, loginArrival: false, eventId, settledAtMs));
        }

        _host.AppendCrossOperation(
            cross,
            $"champion-notice/settle/{sourceMode}/{cycleKey}",
            "champion-notice",
            Version,
            SourceSha256,
            settledAtMs,
            new { action = "settle", sourceMode, cycleKey, records = addedRecords },
            []);

        return emitted;
    }

    public IReadOnlyList<SystemBarrageMessage> RecordPodiumSettlement(
        string sourceMode,
        string cycleKey,
        IReadOnlyList<CrossPodiumCandidate> candidates,
        long settledAtMs,
        long validUntilMs)
    {
        var messages = _host.CommitCross(Array.Empty<uint>(), (cross, _) =>
            RecordPodiumSettlementInTransaction(cross, sourceMode, cycleKey, candidates, settledAtMs, validUntilMs));
        if (messages.Count > 0) PublishSettlements(_host.Clock.GetUtcNow().ToUnixTimeMilliseconds());
        return messages;
    }

    internal void PublishSettlements(long nowMs)
    {
        var online = _host.Sessions.Snapshot().Where(s => s.Level >= 15).Select(s => s.CrossPlayerId).Distinct().ToArray();
        var snapshot = _host.ProjectCross(cross => online.Length == 0 || cross.ChampionNotices is not { } state ? null :
            new
            {
                Podiums = state.Podiums.Where(p => p.SettledAtMs <= nowMs && nowMs < p.ValidUntilMs)
                    .Select(p => p with { }).ToArray(),
                Cursors = online.Select(id => (Id: id, Cursor: state.LastDeliveredSettlementEventId.GetValueOrDefault(id))).ToArray()
            });
        if (snapshot is null) return;
        var ordered = snapshot.Podiums.OrderBy(p => p.SettlementEventId).ToArray();
        foreach (var (id, cursor) in snapshot.Cursors)
            QueueSettlements(id, ordered.Where(p => p.SettlementEventId > cursor)
                .Select(p => BuildBarrage(p, loginArrival: false, p.SettlementEventId, p.SettledAtMs)).ToArray());
    }

    private static SystemBarrageMessage[] Pending(CrossChampionNoticeWorldState state, ulong player, long nowMs)
    {
        var cursor = state.LastDeliveredSettlementEventId.GetValueOrDefault(player);
        return state.Podiums.Where(p => p.SettlementEventId > cursor && p.SettledAtMs <= nowMs && nowMs < p.ValidUntilMs)
            .OrderBy(p => p.SettlementEventId)
            .Select(p => BuildBarrage(p, loginArrival: false, p.SettlementEventId, p.SettledAtMs)).ToArray();
    }

    private void QueueSettlements(ulong player, IReadOnlyList<SystemBarrageMessage> pending)
    {
        if (pending.Count == 0) return;
        var cursor = pending[^1].EventId;
        _host.SendSystemBarrageTo(player, pending, () =>
        {
            _host.AdvanceCross(
                cross => cross.ChampionNotices!.LastDeliveredSettlementEventId.GetValueOrDefault(player) < cursor ? [] : null,
                (cross, _) => cross.ChampionNotices!.LastDeliveredSettlementEventId[player] = cursor);
        });
    }

    // Invoked on 264 LoadOptionalWorld completion for a real player entering main city
    public (IReadOnlyList<SystemBarrageMessage> UnreadSettlementsForCaller, SystemBarrageMessage? LoginBroadcastToAll) OnPlayerEnteredMainCity(
        uint zoneId,
        ulong roleAccountId,
        uint roleLevel,
        DateTimeOffset now)
    {
        ulong callerCrossId = CrossRoleKey.ForHomeRole(zoneId, roleAccountId);
        long nowMs = now.ToUnixTimeMilliseconds();

        SystemBarrageMessage[] unread=[];
        SystemBarrageMessage? login=null;
        CrossPodiumRecord? podium=null;
        _host.AdvanceCross(cross =>
        {
            if(cross.ChampionNoticeActivation is null || cross.ChampionNotices is not { } state)return null;
            if(roleLevel>=15u)unread=Pending(state,callerCrossId,nowMs);
            var bestHeld=state.Podiums
                .Where(p=>p.WinnerCrossPlayerId==callerCrossId && p.SettledAtMs<=nowMs && nowMs<p.ValidUntilMs)
                .OrderBy(p=>p.Rank).ThenByDescending(p=>p.SettledAtMs).FirstOrDefault();
            if(bestHeld is null || state.LastHolderLoginBroadcastAtMs.TryGetValue(callerCrossId,out var lastMs) &&
                nowMs-lastMs<HolderLoginCooldownMs)return null;
            podium=bestHeld with { };
            return [];
        }, (cross, _) =>
        {
            var state=cross.ChampionNotices!;
            var loginEventId=state.NextEventId++;
            state.LastHolderLoginBroadcastAtMs[callerCrossId]=nowMs;
            login=BuildBarrage(podium!,loginArrival:true,loginEventId,nowMs);
            _host.AppendCrossOperation(cross,$"champion-notice/login/{callerCrossId}/{loginEventId}",
                "champion-notice",Version,SourceSha256,nowMs,
                new {action="holder-login",callerCrossId,loginEventId,nowMs,podium},[]);
        });

        QueueSettlements(callerCrossId,unread);
        if(login is not null)_host.BroadcastSystemBarrage([login],minLevel:15u);
        return(unread,login);
    }

    public void ValidateSourceReceipts() => ValidateSourceReceipts(_host.ReadCross(static cross => cross));

    internal void ValidateSourceReceipts(CrossSaveData cross)
    {
        if (cross.ChampionNoticeActivation is null)
        {
            if (cross.ChampionNotices is not null || cross.Operations.Values.Any(o => o.Feature == "champion-notice"))
                throw new InvalidDataException("Champion notice state exists without activation.");
            return;
        }
        if (cross.ChampionNoticeActivation.RuleVersion != Version || cross.ChampionNoticeActivation.SourceSha256 != SourceSha256)
            throw new InvalidDataException("Champion notice activation rule or hash mismatch.");
        var state = cross.ChampionNotices ?? throw new InvalidDataException("Activated champion notice state is missing.");
        foreach (var p in state.Podiums)
        {
            if (!IsSupportedMode(p.SourceMode) || p.Rank is < 1u or > 3u || p.WinnerCrossPlayerId == 0 ||
                string.IsNullOrWhiteSpace(p.WinnerZoneName) || string.IsNullOrWhiteSpace(p.WinnerRoleName) ||
                p.ValidUntilMs <= p.SettledAtMs || p.SettlementEventId == 0 || p.SettlementEventId >= state.NextEventId)
                throw new InvalidDataException($"Invalid CrossPodiumRecord {p.SourceMode}/{p.CycleKey}/R{p.Rank}.");
        }
    }

    private static SystemBarrageMessage BuildBarrage(CrossPodiumRecord record, bool loginArrival, ulong eventId, long occurredAtMs) => new()
    {
        EventId = eventId,
        TemplateId = TemplateForRank(record.Rank),
        OccurredAtMs = checked((ulong)Math.Max(1L, occurredAtMs)),
        Text = loginArrival
            ? FormatLoginText(record.SourceMode, record.Rank, record.WinnerZoneName, record.WinnerRoleName)
            : FormatSettlementText(record.SourceMode, record.Rank, record.WinnerZoneName, record.WinnerRoleName),
        Player = new SystemBarrageActor
        {
            PlayerId = record.WinnerCrossPlayerId,
            Name = record.WinnerRoleName,
            Quality = record.WinnerQuality
        }
    };
}
