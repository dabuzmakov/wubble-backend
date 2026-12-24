using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wubble.Api.Data;
using Wubble.Api.Monitoring;

namespace Wubble.Api.AI;

// No LLM dependency. Actor and monitor IDs are supplied only by trusted backend code.
public sealed partial class MonitorAnalysisService(AppDbContext db, IOptions<AiOptions> options, TimeProvider time)
{
    private readonly AiOptions limits = options.Value;
    private static readonly RunStatistics Empty = new(0, 0, 0, 0, null, 0, null, null, null);

    public Task<bool> CanViewAsync(Guid monitorId, Guid actorId, CancellationToken ct) =>
        db.VisibleTo(actorId).AsNoTracking().AnyAsync(m => m.Id == monitorId, ct);

    public AnalysisPeriod ValidatePeriod(DateTimeOffset from, DateTimeOffset to, bool comparison = false)
    {
        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        if (from >= to || to > time.GetUtcNow() || (to - from).TotalDays * (comparison ? 2 : 1) > limits.MaxAnalysisDays
            || (comparison && from.Ticks < (to - from).Ticks))
            throw new AnalysisInputException($"Use UTC from < to, no future dates, at most {limits.MaxAnalysisDays} days including the previous comparison period.");
        return new(from, to);
    }

    private async Task EnsureAccess(Guid monitorId, Guid actorId, CancellationToken ct)
    {
        if (!await CanViewAsync(monitorId, actorId, ct))
            throw new AiException(404, "not_found", "Монитор не найден.");
    }

    private IQueryable<CheckResult> Results(Guid monitorId, AnalysisPeriod period) =>
        db.CheckResults.AsNoTracking().Where(r => r.Check.MonitorId == monitorId
            && r.StartedAt >= period.From && r.StartedAt < period.To);

    private IQueryable<Incident> Incidents(Guid monitorId, AnalysisPeriod period) =>
        db.Incidents.AsNoTracking().Where(i => i.Check.MonitorId == monitorId
            && i.OpenedAt < period.To && (i.ClosedAt == null || i.ClosedAt > period.From));

    private static IQueryable<Aggregate> AggregateRuns(IQueryable<CheckResult> query) =>
        query.GroupBy(r => r.CheckId).Select(g => new Aggregate
        {
            CheckId = g.Key,
            Total = g.Count(),
            Up = g.Count(r => r.Outcome == CheckOutcome.Up),
            Down = g.Count(r => r.Outcome == CheckOutcome.Down),
            Errors = g.Count(r => r.Outcome == CheckOutcome.Error),
            Measurements = g.Count(r => r.Outcome != CheckOutcome.Error),
            Average = g.Where(r => r.Outcome != CheckOutcome.Error).Average(r => (double?)r.DurationMs),
            Min = g.Where(r => r.Outcome != CheckOutcome.Error).Min(r => (double?)r.DurationMs),
            Max = g.Where(r => r.Outcome != CheckOutcome.Error).Max(r => (double?)r.DurationMs)
        });

    public async Task<CheckStatisticsReport> GetCheckStatistics(Guid monitorId, Guid actorId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var period = ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        // Existing CRUD limits a monitor to 100 checks. Never load result history here.
        var checks = await db.Checks.AsNoTracking().Where(c => c.MonitorId == monitorId)
            .OrderBy(c => c.Id).Select(c => new { c.Id, c.Name, c.IsEnabled, c.LastOutcome, c.LastCheckedAt,
                c.ExpectedStatusCode, HasBodyCondition = c.BodyContains != null && c.BodyContains != "", c.TimeoutSeconds })
            .Take(101).ToListAsync(ct);
        if (checks.Count > 100)
            throw new AnalysisInputException("Monitor exceeds the supported limit of 100 checks.");
        var results = Results(monitorId, period);
        var aggregates = await AggregateRuns(results).ToDictionaryAsync(a => a.CheckId, ct);
        var incidents = await Incidents(monitorId, period).GroupBy(i => i.CheckId)
            .Select(g => new { Id = g.Key, Total = g.Count(), Opened = g.Count(i => i.OpenedAt >= period.From) })
            .ToDictionaryAsync(g => g.Id, ct);
        var groups = results.Where(r => r.Outcome == CheckOutcome.Down || r.Outcome == CheckOutcome.Error)
            .GroupBy(r => new { r.CheckId, r.Outcome, r.StatusCode, r.ErrorCode })
            .Select(g => new { g.Key.CheckId, g.Key.Outcome, g.Key.StatusCode, g.Key.ErrorCode, Count = g.Count() });
        var groupCount = await groups.CountAsync(ct);
        var failures = await groups.OrderByDescending(g => g.Count).ThenBy(g => g.CheckId)
            .ThenBy(g => g.Outcome).ThenBy(g => g.StatusCode).ThenBy(g => g.ErrorCode)
            .Take(limits.MaxFailureGroups).ToListAsync(ct);
        return new(period, checks.Select(c => new CheckAnalysis(c.Id, c.Name,
            c.IsEnabled ? c.LastOutcome.ToString() : "Paused", c.LastCheckedAt, c.ExpectedStatusCode,
            c.HasBodyCondition, c.TimeoutSeconds, aggregates.GetValueOrDefault(c.Id)?.ToStatistics() ?? Empty,
            incidents.GetValueOrDefault(c.Id)?.Total ?? 0, incidents.GetValueOrDefault(c.Id)?.Opened ?? 0)).ToArray(),
            failures.Select(g => new FailureGroup(g.CheckId, g.Outcome.ToString(), g.StatusCode, g.ErrorCode, g.Count)).ToArray(),
            groupCount, groupCount > failures.Count);
    }

    public async Task<MonitorSummaryReport> GetMonitorSummary(Guid monitorId, Guid actorId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var details = await GetCheckStatistics(monitorId, actorId, from, to, ct);
        var monitor = await db.VisibleTo(actorId).AsNoTracking().Where(m => m.Id == monitorId)
            .Select(m => new { m.Name, m.Description }).SingleOrDefaultAsync(ct)
            ?? throw new AiException(404, "not_found", "Монитор не найден.");
        var stats = details.Checks.Select(c => c.Statistics).ToArray();
        var up = stats.Sum(s => s.SuccessfulRuns);
        var down = stats.Sum(s => s.FailedRuns);
        var measurements = stats.Sum(s => s.DurationMeasurements);
        return new(monitor.Name, monitor.Description, time.GetUtcNow(), details.Checks.Count,
            new(stats.Sum(s => s.TotalRuns), up, down, stats.Sum(s => s.InternalErrors),
                up + down == 0 ? null : 100d * up / (up + down), measurements,
                measurements == 0 ? null : stats.Sum(s => (s.AverageDurationMs ?? 0) * s.DurationMeasurements) / measurements,
                stats.Select(s => s.MinDurationMs).DefaultIfEmpty().Min(), stats.Select(s => s.MaxDurationMs).DefaultIfEmpty().Max()),
            details.Checks.Sum(c => c.OverlappingIncidents), details.Checks.Sum(c => c.IncidentsOpenedInPeriod), details);
    }

    public async Task<IncidentsReport> GetIncidents(Guid monitorId, Guid actorId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct, Guid? checkId = null)
    {
        var period = ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        var now = time.GetUtcNow();
        var query = Incidents(monitorId, period);
        if (checkId.HasValue)
        {
            await CheckName(monitorId, checkId.Value, ct);
            query = query.Where(i => i.CheckId == checkId);
        }
        var total = await query.CountAsync(ct);
        var opened = await query.CountAsync(i => i.OpenedAt >= period.From, ct);
        var rows = await query.OrderByDescending(i => i.OpenedAt).ThenBy(i => i.Id).Take(limits.MaxIncidents)
            .Select(i => new { i.CheckId, i.Check.Name, i.OpenedAt, i.ClosedAt, i.Reason }).ToListAsync(ct);
        return new(period, now, total, opened, total > rows.Count, rows.Select(i =>
        {
            var end = i.ClosedAt ?? now;
            var clippedStart = i.OpenedAt < period.From ? period.From : i.OpenedAt;
            var clippedEnd = end > period.To ? period.To : end;
            return new IncidentAnalysis(i.CheckId, i.Name, i.OpenedAt, i.ClosedAt,
                Math.Max(0, (end - i.OpenedAt).TotalSeconds), Math.Max(0, (clippedEnd - clippedStart).TotalSeconds),
                clippedStart != i.OpenedAt || clippedEnd != end, i.Reason, i.ClosedAt is null ? "Open" : "Closed");
        }).ToArray());
    }

    private async Task<string> CheckName(Guid monitorId, Guid checkId, CancellationToken ct) =>
        await db.Checks.AsNoTracking().Where(c => c.MonitorId == monitorId && c.Id == checkId)
            .Select(c => c.Name).SingleOrDefaultAsync(ct)
        ?? throw new AnalysisInputException("Check not found in the selected monitor.");

    public async Task<CheckResultsReport> GetCheckResults(Guid monitorId, Guid actorId, Guid checkId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var period = ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        var name = await CheckName(monitorId, checkId, ct);
        var query = Results(monitorId, period).Where(r => r.CheckId == checkId);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(r => r.StartedAt).ThenBy(r => r.Id).Take(limits.MaxResults)
            .Select(r => new { r.StartedAt, r.Outcome, r.StatusCode, r.DurationMs, r.ErrorCode, r.ErrorMessage }).ToListAsync(ct);
        return new(period, checkId, name, count, count > rows.Count,
            rows.Select(r => new CheckResultAnalysis(r.StartedAt, r.Outcome.ToString(), r.StatusCode,
                r.DurationMs, r.ErrorCode, r.ErrorMessage)).ToArray());
    }

    public async Task<PerformanceReport> CompareCheckPerformance(Guid monitorId, Guid actorId, Guid checkId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var current = ValidatePeriod(from, to, comparison: true);
        var previous = new AnalysisPeriod(current.From - (current.To - current.From), current.From);
        await EnsureAccess(monitorId, actorId, ct);
        var name = await CheckName(monitorId, checkId, ct);
        var a = (await AggregateRuns(Results(monitorId, current).Where(r => r.CheckId == checkId)).SingleOrDefaultAsync(ct))?.ToStatistics() ?? Empty;
        var b = (await AggregateRuns(Results(monitorId, previous).Where(r => r.CheckId == checkId)).SingleOrDefaultAsync(ct))?.ToStatistics() ?? Empty;
        var delta = a.AverageDurationMs - b.AverageDurationMs;
        return new(checkId, name, current, previous, a, b, delta,
            b.AverageDurationMs is > 0 ? 100 * delta / b.AverageDurationMs : null,
            b.SuccessRatePercent - a.SuccessRatePercent, a.DurationMeasurements == 0 || b.DurationMeasurements == 0);
    }

    private sealed class Aggregate
    {
        public Guid CheckId { get; init; }
        public int Total { get; init; }
        public int Up { get; init; }
        public int Down { get; init; }
        public int Errors { get; init; }
        public int Measurements { get; init; }
        public double? Average { get; init; }
        public double? Min { get; init; }
        public double? Max { get; init; }
        public RunStatistics ToStatistics() => new(Total, Up, Down, Errors,
            Up + Down == 0 ? null : 100d * Up / (Up + Down), Measurements, Average, Min, Max);
    }
}
