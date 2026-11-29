using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DLHH.Protocol.ForbiddenLand.V1;
using DLHH.Protocol.Resource.V1;
using DLHH.Protocol.World.V1;
using Google.Protobuf;

namespace LocalEdition.Server;

public sealed record ForbiddenPatrolEventIdentity(string Version, string SourceSha256, ulong AccountId, ulong JobId,
    uint LandId, uint EventSequence, string Kind, long ScheduledAtMs);
public sealed class ForbiddenPatrolEventReceipt
{
    public required ForbiddenPatrolEventIdentity Identity { get; set; }
    public required ulong Sequence { get; set; }
    public required long CommittedAtMs { get; set; }
    public required AccountRecord BeforeAccount { get; set; }
    public required AccountRecord AfterAccount { get; set; }
    public required ForbiddenRandomDraw[] RandomDraws { get; set; }
    public required byte[] Request { get; set; }
    public required byte[] Response { get; set; }
}
public sealed record ForbiddenPrivilegePeriod(uint DefinitionId, long StartsAtMs, long EndsAtMs);

public sealed partial class ForbiddenService
{
    public const string PatrolEventFormat = "personal-forbidden-patrol-event-v1";
    public const string PatrolSystemNamespace = "system.forbidden-patrol";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LocalStore, object> PatrolWorkerGates = new();
    private sealed record DuePatrolEvent(ulong AccountId, uint LandId, ulong JobId, uint EventSequence, string Kind, long ScheduledAtMs);

    // This gate only serializes duplicate workers sharing the same actual LocalStore.
    // State, RNG, idempotency and receipts all remain in that store's original Commit.
    public int SettlePatrolEvents()
    {
        lock (PatrolWorkerGates.GetValue(store, _ => new object()))
        {
            if (!store.ReadSettlementDecision(data =>
            {
                ValidateShape(data);
                return NextPatrolEvent(data, clock.GetUtcNow().ToUnixTimeMilliseconds()) is not null;
            })) return 0;
            ValidateSourceReceipts(store.Read());
            var count = 0;
            while (NextPatrolEvent(store.Read(), clock.GetUtcNow().ToUnixTimeMilliseconds()) is { } due)
            {
                store.Commit(data =>
                {
                    RequireCurrent(data); ValidateShape(data);
                    var actual = NextPatrolEvent(data, clock.GetUtcNow().ToUnixTimeMilliseconds());
                    if (actual != due) throw new InvalidDataException("A patrol due-event changed outside its serialized worker; no event was committed.");
                    var key = MaterializePatrolEvent(data, due, DailyTaskService.CurrentCounterVersion(data.Accounts.Single(row=>row.AccountId==due.AccountId)));
                    FormationReceiptPolicy.AddCurrent(data, key, data.Operations[key]);
                    return true;
                });
                count = checked(count + 1);
            }
            return count;
        }
    }

    private DuePatrolEvent? NextPatrolEvent(SaveData data, long now)
    {
        if (data.Forbidden is null) return null; // Explicitly inactive legacy domain, not missing active metadata.
        RequireCurrent(data);
        var due = new List<DuePatrolEvent>();
        foreach (var account in data.Accounts.Where(row => row.Forbidden is { Opened: true }))
        foreach (var land in account.Forbidden!.PatrolLands.Where(row => row.Job?.Phase == ForbiddenPatrolPhase.Running))
        {
            var job = land.Job!;
            if (now < job.AccountedThroughMs || now < job.StartedAtMs)
                throw new InvalidDataException($"Patrol server clock moved backwards for account{account.AccountId}/job{job.JobId}.");
            var interval = checked((long)ForbiddenCatalog.U(Style(job.PatrolType), "intervalSeconds") * 1000);
            var next = checked(job.StartedAtMs + (job.MaterializedIntervals + 1L) * interval);
            if (next <= job.ReadyAtMs)
                due.Add(new(account.AccountId, land.LandId, job.JobId, checked(job.MaterializedIntervals + 1), "interval", next));
            else due.Add(new(account.AccountId, land.LandId, job.JobId, checked(job.MaterializedIntervals + 1), "completion", job.ReadyAtMs));
        }
        return due.Where(row => row.ScheduledAtMs <= now).OrderBy(row => row.ScheduledAtMs).ThenBy(row => row.LandId)
            .ThenBy(row => row.AccountId).FirstOrDefault();
    }

    private string MaterializePatrolEvent(SaveData data, DuePatrolEvent due, string taskCounterVersion)
    {
        var account = data.Accounts.Single(row => row.AccountId == due.AccountId); var progress = account.Forbidden!;
        var land = PatrolLand(progress, due.LandId); var job = land.Job!;
        var identity = new ForbiddenPatrolEventIdentity(PatrolEventFormat, ForbiddenCatalog.ManifestSha256, due.AccountId,
            due.JobId, due.LandId, due.EventSequence, due.Kind, due.ScheduledAtMs);
        var request = JsonSerializer.SerializeToUtf8Bytes(identity); var operationKey = PatrolEventOperationKey(identity);
        if (data.Operations.ContainsKey(operationKey))
            throw new InvalidDataException("Patrol event receipt exists ahead of its actual job cursor; source repair is required, never redraw.");
        var before = Copy(account); var world = EnterWorldResponse.Parser.ParseFrom(account.World);
        ResourceRecovery.Settle(world, clock.GetUtcNow());
        var audit = new List<ForbiddenRandomDraw>();
        AccruePatrolTime(progress, job, due.ScheduledAtMs);
        if (due.Kind == "interval")
        {
            var row = DrawPatrolEvent(audit, due.LandId, 2); var reward = ForbiddenCatalog.Reward(row);
            var doubled = false;
            var privileged = false;
            if (reward.RewardType != 1)
            {
                var rate = job.FrozenSkillLevel == 0 ? 0 : ForbiddenCatalog.U(catalog.Table("jdxl")[due.LandId]
                    .GetProperty("skilllist").GetProperty(job.FrozenSkillLevel.ToString(CultureInfo.InvariantCulture)), "rate");
                doubled = Sample(audit, "patrol-skill-double", ForbiddenCatalog.U(row, "defineid"), 100) < rate;
                reward.Quantity = checked(reward.Quantity * (doubled ? 2uL : 1));
                privileged = PrivilegeActive(progress, 5001, due.ScheduledAtMs);
                if (privileged) reward.Quantity = checked((reward.Quantity * 110 + 99) / 100);
            }
            rewards.Validate([reward]); job.PendingRewards.Add(reward);
            job.Events.Add(new ForbiddenLandPatrolEvent { EventId = ForbiddenCatalog.U(row, "defineid"), OccurredAtMs = checked((ulong)due.ScheduledAtMs),
                Privilege = privileged, RewardType = reward.RewardType, DefinitionId = reward.DefinitionId, Quantity = reward.Quantity, RewardMultiplier = doubled ? 2u : 1 });
            var riot = Sample(audit, "patrol-riot", due.LandId, 100) < ForbiddenCatalog.U(catalog.Table("jdxl")[due.LandId], "bdrate");
            if (riot && job.Treasure is not { Consumed: false })
            {
                var source = DrawPatrolEvent(audit, due.LandId, 3);
                job.Treasure = new(job.NextTreasureId, ForbiddenCatalog.U(source, "defineid"), due.ScheduledAtMs, false);
                job.NextTreasureId = checked(job.NextTreasureId + 1);
                job.Events.Add(new ForbiddenLandPatrolEvent { EventId = ForbiddenCatalog.U(source, "defineid"), OccurredAtMs = checked((ulong)due.ScheduledAtMs) });
            }
            job.MaterializedIntervals = checked(job.MaterializedIntervals + 1);
        }
        else
        {
            var range = Style(job.PatrolType).GetProperty("fragmentBaseRange"); var minimum = range[0].GetUInt32(); var maximum = range[1].GetUInt32();
            var amount = checked((ulong)(minimum + Sample(audit, "patrol-completion-fragment", due.LandId, checked((int)(maximum - minimum + 1)))) * job.TimeType);
            var reward = ForbiddenCatalog.Reward(4, job.PartnerFragmentId, amount); rewards.Validate([reward]); job.PendingRewards.Add(reward);
            job.Events.Add(new ForbiddenLandPatrolEvent { EventId = 1, OccurredAtMs = checked((ulong)due.ScheduledAtMs), RewardType = 4,
                DefinitionId = reward.DefinitionId, Quantity = reward.Quantity, RewardMultiplier = 1 });
            job.Phase = ForbiddenPatrolPhase.Ready;
        }
        DailyTaskService.EnsureDayForVersion(account, world, clock.GetUtcNow(), taskCounterVersion);
        land.Epoch = checked(land.Epoch + 1); progress.StateVersion = checked(progress.StateVersion + 1);
        var sequence = progress.NextOperationSequence; progress.NextOperationSequence = checked(sequence + 1);
        Bind(account, world); account.World = world.ToByteArray();
        var response = JsonSerializer.SerializeToUtf8Bytes(new { identity, authoritativeAfterWorld = account.World });
        var receipt = new ForbiddenPatrolEventReceipt { Identity = identity, Sequence = sequence,
            CommittedAtMs = clock.GetUtcNow().ToUnixTimeMilliseconds(), BeforeAccount = before, AfterAccount = Copy(account),
            RandomDraws = audit.ToArray(), Request = request, Response = response };
        data.Operations.Add(operationKey, new OperationRecord { RequestSha256 = Hash(request), Response = response, CommittedAtMs = receipt.CommittedAtMs,
            ResourceRuleVersion = BanxiaResourceCatalog.Version, ResourceSourceSha256 = BanxiaResourceCatalog.ManifestSha256,
            TaskRuleVersion = TaskCatalog.Version, TaskSourceSha256 = TaskCatalog.ManifestSha256,
            ReceiptFormat = PatrolEventFormat, ForbiddenRuleVersion = ForbiddenCatalog.Version, ForbiddenSourceSha256 = ForbiddenCatalog.ManifestSha256,
            ForbiddenPatrolEvent = receipt });
        return operationKey;
    }

    private JsonElement DrawPatrolEvent(List<ForbiddenRandomDraw> audit, uint land, uint type)
    {
        var rows = catalog.Table("jdxlevent").Values.Where(row => ForbiddenCatalog.U(row, "landid") == land && ForbiddenCatalog.U(row, "eventtype") == type)
            .OrderBy(row => ForbiddenCatalog.U(row, "defineid")).ToArray();
        var total = checked(rows.Sum(row => (int)ForbiddenCatalog.U(row, "odds")));
        var value = Sample(audit, "patrol-event-type" + type, land, total); var sum = 0;
        return rows.Single(row => { var start = sum; sum = checked(sum + (int)ForbiddenCatalog.U(row, "odds")); return value >= start && value < sum; });
    }
    private static bool PrivilegeActive(ForbiddenAccountState progress, uint definition, long atMs) =>
        progress.PrivilegePeriods.Any(row => row.DefinitionId == definition && row.StartsAtMs <= atMs && atMs < row.EndsAtMs);

    private static void AccruePatrolTime(ForbiddenAccountState progress, ForbiddenPatrolJob job, long through)
    {
        if (through < job.AccountedThroughMs || through > job.ReadyAtMs) throw new InvalidDataException("Patrol elapsed-time cursor moved backwards or beyond its actual job.");
        var cursor = job.AccountedThroughMs;
        while (cursor < through)
        {
            var local = DateTimeOffset.FromUnixTimeMilliseconds(cursor).ToOffset(TimeSpan.FromHours(8));
            var boundary = new DateTimeOffset(local.Date.AddDays(1), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
            var end = Math.Min(boundary, through); var elapsed = checked((ulong)(end - cursor)); var day = Day(local);
            var index = progress.PatrolDayTimes.FindIndex(row => row.BusinessDay == day);
            if (index < 0) progress.PatrolDayTimes.Add(new(day, elapsed));
            else progress.PatrolDayTimes[index] = progress.PatrolDayTimes[index] with { Milliseconds = checked(progress.PatrolDayTimes[index].Milliseconds + elapsed) };
            progress.WorkedMilliseconds = checked(progress.WorkedMilliseconds + elapsed); cursor = end;
        }
        job.AccountedThroughMs = through;
    }
    // A task view derives its real elapsed hours from durable jobs. It does not
    // draw/materialize events, grant loot, change occupation or advance a job.
    // Background event commits separately retain the exact historical day split.
    internal static ulong CurrentPatrolDayMilliseconds(AccountRecord account, DateTimeOffset now)
    {
        if (account.Forbidden is null || !account.Forbidden.Opened) return 0; // Explicit inactive/unopened state.
        var progress = account.Forbidden; var day = Day(now);
        var local = now.ToOffset(TimeSpan.FromHours(8));
        var start = new DateTimeOffset(local.Date, TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        var timestamp = now.ToUnixTimeMilliseconds();
        var stored = progress.PatrolDayTimes.SingleOrDefault(row => row.BusinessDay == day);
        var total = stored is null ? 0uL : stored.Milliseconds; // No recorded interval in this business day is exactly0.
        foreach (var job in progress.PatrolLands.Select(row => row.Job).Where(row => row?.Phase == ForbiddenPatrolPhase.Running))
        {
            if (timestamp < job!.AccountedThroughMs) throw new InvalidDataException("Patrol task clock moved behind its actual elapsed-time cursor.");
            var from = Math.Max(start, job.AccountedThroughMs); var end = Math.Min(timestamp, job.ReadyAtMs);
            if (end > from) total = checked(total + (ulong)(end - from));
        }
        return total;
    }
    public static string PatrolEventOperationKey(ForbiddenPatrolEventIdentity identity) =>
        $"{identity.AccountId}/{PatrolSystemNamespace}/{Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity)).AsSpan(0, 16))}";

    private static void ValidatePatrolEventSource(OperationRecord operation, ushort command)
    {
        var r = operation.ForbiddenPatrolEvent!; var id = r.Identity;
        if (command != 0 || operation.ReceiptFormat != PatrolEventFormat || operation.ForbiddenRuleVersion != ForbiddenCatalog.Version ||
            operation.ForbiddenSourceSha256 != ForbiddenCatalog.ManifestSha256 || operation.ForbiddenReceipt is not null || operation.ForbiddenFriendReceipt is not null ||
            id.Version != PatrolEventFormat || id.SourceSha256 != ForbiddenCatalog.ManifestSha256 || id.AccountId == 0 || id.JobId == 0 || id.LandId is < 1 or > 6 ||
            id.EventSequence == 0 || id.Kind is not ("interval" or "completion") || id.ScheduledAtMs <= 0 || r.CommittedAtMs < id.ScheduledAtMs ||
            r.CommittedAtMs != operation.CommittedAtMs || r.Sequence == 0 || r.RandomDraws is null || r.BeforeAccount.AccountId != id.AccountId || r.AfterAccount.AccountId != id.AccountId ||
            r.BeforeAccount.Forbidden?.NextOperationSequence != r.Sequence || r.AfterAccount.Forbidden?.NextOperationSequence != checked(r.Sequence + 1) ||
            !r.Request.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(id)) || Hash(r.Request) != operation.RequestSha256 || !r.Response.AsSpan().SequenceEqual(operation.Response) ||
            operation.ResourceRuleVersion != BanxiaResourceCatalog.Version || operation.ResourceSourceSha256 != BanxiaResourceCatalog.ManifestSha256)
            throw new InvalidDataException("Patrol automatic event lacks its exact source/system/account/job/sequence/scheduled-time closure.");
        var before = PatrolLand(r.BeforeAccount.Forbidden!, id.LandId).Job;
        var after = PatrolLand(r.AfterAccount.Forbidden!, id.LandId).Job;
        if (before is null || after is null || before.JobId != id.JobId || after.JobId != id.JobId || before.Phase != ForbiddenPatrolPhase.Running ||
            id.EventSequence != checked(before.MaterializedIntervals + 1) || after.AccountedThroughMs != id.ScheduledAtMs ||
            (id.Kind == "interval" ? after.MaterializedIntervals != id.EventSequence || after.Phase != ForbiddenPatrolPhase.Running :
                after.MaterializedIntervals != before.MaterializedIntervals || after.Phase != ForbiddenPatrolPhase.Ready || id.ScheduledAtMs != before.ReadyAtMs) ||
            r.RandomDraws.Any(draw => draw.UpperBound <= 0 || draw.Value < 0 || draw.Value >= draw.UpperBound) ||
            !r.Response.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(new { identity = id, authoritativeAfterWorld = r.AfterAccount.World })))
            throw new InvalidDataException("Patrol event does not match its actual before/after job, RNG range or authority-bearing after-world.");
    }
}

public sealed class ForbiddenPatrolWorker(WorldService worlds, ILogger<ForbiddenPatrolWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var count = 0;
        ZoneSettlement.TickWorlds(logger, nameof(ForbiddenPatrolWorker), worlds, zone => count += zone.Forbidden.SettlePatrolEvents());
        logger.LogDebug("Patrol startup materialized {Count} actual due events.", count);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            count = 0;
            ZoneSettlement.TickWorlds(logger, nameof(ForbiddenPatrolWorker), worlds, zone => count += zone.Forbidden.SettlePatrolEvents());
            if (count != 0) logger.LogDebug("Patrol materialized {Count} actual due events.", count);
        }
    }
}
