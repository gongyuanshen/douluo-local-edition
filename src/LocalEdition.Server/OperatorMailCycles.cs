using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalEdition.Server;

public sealed record OperatorMailSchedule(OperatorMailDraft Draft, DateOnly StartsOn, DateOnly EndsBefore);
public sealed record OperatorMailCycle(OperatorMailSchedule Schedule, long ActivatedAtMs, DateOnly? CompletedThrough, string Signature);

public sealed partial class OperatorMailService
{
    private static readonly TimeSpan CycleOffset = TimeSpan.FromHours(8);
    private static readonly byte[] CycleSeed = "operator-mail-weekly-local-v1"u8.ToArray();

    public OperatorMailCycle[] Cycles() => store.ReadUnsettledProjection(ReadCycles);

    private static OperatorMailCycle[] ReadCycles(SaveData data) =>
        (data.OperatorMailCycles?.Values ?? Enumerable.Empty<OperatorMailCycle>())
        .OrderByDescending(x => x.ActivatedAtMs).Select(Detached).ToArray();

    internal object ManagementState() => store.ReadUnsettledProjection(data =>
    {
        var cycles = ReadCycles(data);
        var periods = new Dictionary<Guid, DateOnly>();
        foreach (var cycle in cycles)
            if (cycle.CompletedThrough is { } through)
                for (var date = cycle.Schedule.StartsOn; date <= through; date = date.AddDays(7))
                    periods.Add(PeriodId(cycle.Schedule.Draft.Id, date), date);
        return new { roles = Recipients(data), jobs = ReadJobs(data), cycles, periods };
    });

    public OperatorMailCycle Schedule(OperatorMailSchedule schedule)
    {
        if (schedule.Draft is null) throw new ArgumentException("排期缺少邮件内容。");
        schedule = schedule with { Draft = Normalize(schedule.Draft) };
        var draft = schedule.Draft;
        return store.ResolveOrCommit(data =>
        {
            RequireZone(data, draft.ZoneId);
            if (data.OperatorMailCycles?.GetValueOrDefault(draft.Id) is not { } prior) return null;
            if (prior.Schedule.StartsOn != schedule.StartsOn || prior.Schedule.EndsBefore != schedule.EndsBefore ||
                !SameDraft(prior.Schedule.Draft, draft))
                throw Rejected("此排期编号已确认另一份排期，不能覆盖。");
            return Detached(prior);
        }, data =>
        {
            var at = Now();
            ValidateSchedule(schedule, at);
            ValidateItems(draft);
            if (draft.Scope == "roles") _ = SelectRecipients(data, draft);
            var cycle = SignCycle(data, new(schedule, at, null, ""));
            (data.OperatorMailCycles ??= []).Add(draft.Id, cycle);
            return Detached(cycle);
        });
    }

    public int ProcessCycles()
    {
        if (!store.ReadSettlementDecision(data =>
            {
                if (data.OperatorMailCycles is not { Count: > 0 } cycles) return false;
                var observed = Now();
                return cycles.Values.Any(x => IsDue(x, observed));
            })) return 0;
        long at = 0;
        return store.ResolveOrCommit(data =>
        {
            at = Now();
            return data.OperatorMailCycles!.Values.Any(x => IsDue(x, at)) ? null : Array.Empty<Guid>();
        }, data =>
        {
            var processed = new List<Guid>();
            foreach (var cycle in data.OperatorMailCycles!.Values.Where(x => IsDue(x, at)).OrderBy(x => x.ActivatedAtMs)
                         .ThenBy(x => x.Schedule.Draft.Id).ToArray())
            {
                var schedule = cycle.Schedule;
                var period = Next(cycle);
                for (; period < schedule.EndsBefore && At(period) <= at; period = period.AddDays(7))
                {
                    var id = PeriodId(schedule.Draft.Id, period);
                    var draft = schedule.Draft with { Id = id };
                    var recipients = SelectRecipients(data, draft, At(period));
                    var job = DeliverFrozen(data, new(draft, recipients, at, at, null, null, "", schedule.Draft.Id), at);
                    (data.OperatorMail ??= []).Add(id, job);
                    processed.Add(id);
                }
                // The cursor, signed occurrence receipts and every recipient mail use the same home-zone commit.
                data.OperatorMailCycles[schedule.Draft.Id] = SignCycle(data, cycle with { CompletedThrough = period.AddDays(-7) });
            }
            ValidateState(data, requireAuthority: true);
            return processed.ToArray();
        }).Length;
    }

    private static HashSet<Guid> ValidateCycles(SaveData data, bool requireAuthority)
    {
        var periods = new HashSet<Guid>();
        if (data.Accounts.Any(a => a.OperatorMailRoleCreatedAtMs is { } at && (at <= 0 || a.World is null)))
            throw new InvalidDataException("运营邮件角色创建时间不匹配已创建角色。");
        if (data.OperatorMailCycles is null) return periods;
        foreach (var (id, cycle) in data.OperatorMailCycles)
        {
            if (cycle?.Schedule?.Draft is not { } draft || id != draft.Id || draft.ZoneId != Zone(data) || cycle.ActivatedAtMs <= 0 ||
                cycle.Signature is not { Length: 64 } || !cycle.Signature.All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"运营邮件排期 {id} 的身份或签名格式无效。");
            var schedule = cycle.Schedule;
            try { ValidateDraft(draft); ValidateSchedule(schedule, cycle.ActivatedAtMs); }
            catch (ArgumentException error) { throw new InvalidDataException($"运营邮件排期 {id} 的冻结规则无效。", error); }
            if (requireAuthority && !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(cycle.Signature),
                    Convert.FromHexString(SignCycle(data, cycle).Signature)))
                throw new InvalidDataException($"运营邮件排期 {id} 签名不匹配。");
            if (cycle.CompletedThrough is not { } through) continue;
            if (through < schedule.StartsOn || through >= schedule.EndsBefore || through.DayOfWeek != DayOfWeek.Monday)
                throw new InvalidDataException($"运营邮件排期 {id} 的完成期无效。");
            for (var period = schedule.StartsOn; period <= through; period = period.AddDays(7))
            {
                var periodId = PeriodId(id, period);
                if (!periods.Add(periodId) || data.OperatorMail?.GetValueOrDefault(periodId) is not { DeliveredAtMs: long sent } job ||
                    job.CycleId != id || job.Draft is null || !SameDraft(job.Draft, draft with { Id = periodId }) || sent < At(period) ||
                    sent >= At(schedule.EndsBefore) || job.FrozenAtMs != sent || job.ConfirmedAtMs != sent)
                    throw new InvalidDataException($"运营邮件排期 {id} 的 {period:yyyy-MM-dd} 期缺少或不匹配投递回执。");
            }
        }
        return periods;
    }

    private static void ValidateSchedule(OperatorMailSchedule schedule, long at)
    {
        if (schedule.StartsOn.Year < 2000 || schedule.StartsOn.DayOfWeek != DayOfWeek.Monday ||
            schedule.EndsBefore.DayOfWeek != DayOfWeek.Monday || schedule.EndsBefore <= schedule.StartsOn || At(schedule.StartsOn) <= at)
            throw new ArgumentException("首发与截止须为 UTC+8 周一零点；首发须在未来，截止须晚于首发且不含当天。");
    }

    private static DateOnly Next(OperatorMailCycle cycle) => cycle.CompletedThrough?.AddDays(7) ?? cycle.Schedule.StartsOn;
    internal static bool HasRemainingDeliveries(OperatorMailCycle cycle, long at) =>
        at < At(cycle.Schedule.EndsBefore) && Next(cycle) < cycle.Schedule.EndsBefore;
    private static bool IsDue(OperatorMailCycle cycle, long at) => HasRemainingDeliveries(cycle, at) && At(Next(cycle)) <= at;
    private static long At(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), CycleOffset).ToUnixTimeMilliseconds();

    private static Guid PeriodId(Guid id, DateOnly period)
    {
        Span<byte> input = stackalloc byte[16 + 4 + CycleSeed.Length];
        id.TryWriteBytes(input);
        BinaryPrimitives.WriteInt32LittleEndian(input[16..], period.DayNumber);
        CycleSeed.CopyTo(input[20..]);
        return new Guid(SHA256.HashData(input).AsSpan(0, 16));
    }

    private static OperatorMailCycle SignCycle(SaveData data, OperatorMailCycle cycle) => cycle with
    {
        Signature = Convert.ToHexString(HMACSHA256.HashData((data.FormationReceiptAuthority ??
            throw new InvalidDataException("运营邮件排期缺少区服签名凭据。")).SigningKey,
            JsonSerializer.SerializeToUtf8Bytes(cycle with { Signature = "operator-mail-weekly-local-v1" })))
    };

    private static OperatorMailCycle Detached(OperatorMailCycle cycle)
    {
        var draft = cycle.Schedule.Draft;
        return cycle with { Signature = "", Schedule = cycle.Schedule with
            { Draft = draft with { RoleIds = draft.RoleIds.ToArray(), Items = draft.Items.ToArray() } } };
    }
}

public sealed class OperatorMailCycleWorker(OperatorMailService[] zones, TimeProvider clock, ILogger<OperatorMailCycleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        TickCycles();
        await Task.Yield();
        do
        {
            foreach (var zone in zones)
            {
                stoppingToken.ThrowIfCancellationRequested();
                zone.ResumeConfirmed(logger);
            }
            if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            TickCycles();
        } while (true);

        void TickCycles()
        {
            foreach (var zone in zones) StoreWriteRetry.Tick(logger, nameof(OperatorMailCycleWorker), () => zone.ProcessCycles());
        }
    }
}
