using Microsoft.EntityFrameworkCore;
using Wubble.Api.Monitoring;

namespace Wubble.Api.AI;

public sealed partial class MonitorAnalysisService
{
    public Task<bool> HasCheckAsync(Guid monitorId, Guid checkId, CancellationToken ct) =>
        db.Checks.AnyAsync(c => c.Id == checkId && c.MonitorId == monitorId, ct);

    public async Task<object> GetSchedule(Guid monitorId, Guid actorId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        return await db.VisibleTo(actorId).Where(m => m.Id == monitorId)
            .Select(m => new
            {
                m.Name, Checks = m.Checks.OrderBy(c => c.Name).ThenBy(c => c.Id).Take(100).Select(c => new
                {
                    CheckId = c.Id, c.Name, c.Method, c.IsEnabled, c.IntervalSeconds, c.TimeoutSeconds,
                    c.ExpectedStatusCode, c.FailureThreshold, c.RecoveryThreshold, c.LastCheckedAt, c.NextRunAt,
                    c.ConsecutiveFailures, c.ConsecutiveSuccesses, HasBodyCondition = c.BodyContains != null
                }).ToList()
            }).SingleAsync(ct);
    }

    public Task<IncidentsReport> GetCheckIncidents(Guid monitorId, Guid actorId, Guid checkId,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        GetIncidents(monitorId, actorId, from, to, ct, checkId);

    private async Task<(string Name, IQueryable<CheckResult> Runs)> CheckRuns(Guid monitorId, Guid actorId,
        Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var period = ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        var name = await CheckName(monitorId, checkId, ct);
        return (name, Results(monitorId, period).Where(r => r.CheckId == checkId));
    }

    public async Task<object> GetSlowestRuns(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var (name, runs) = await CheckRuns(monitorId, actorId, checkId, from, to, ct);
        return await RunSample(name, runs.Where(r => r.Outcome != CheckOutcome.Error)
            .OrderByDescending(r => r.DurationMs).ThenBy(r => r.Id), ct);
    }

    public async Task<object> GetFailures(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var (name, runs) = await CheckRuns(monitorId, actorId, checkId, from, to, ct);
        return await RunSample(name, runs.Where(r => r.Outcome == CheckOutcome.Down || r.Outcome == CheckOutcome.Error)
            .OrderByDescending(r => r.StartedAt).ThenBy(r => r.Id), ct);
    }

    private async Task<object> RunSample(string name, IOrderedQueryable<CheckResult> runs, CancellationToken ct)
    {
        var total = await runs.CountAsync(ct);
        var items = await runs.Take(limits.MaxResults).Select(r => new
        {
            r.StartedAt, r.DurationMs, r.StatusCode, r.ErrorCode, Outcome = r.Outcome.ToString(), Trigger = r.Trigger.ToString()
        }).ToListAsync(ct);
        return new { name, total, Truncated = total > items.Count, items };
    }

    public async Task<object> GetHttpDistribution(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var (name, runs) = await CheckRuns(monitorId, actorId, checkId, from, to, ct);
        var groups = runs.GroupBy(r => new { r.StatusCode, r.Outcome })
            .Select(g => new { g.Key.StatusCode, g.Key.Outcome, Count = g.Count() });
        var total = await groups.CountAsync(ct);
        var rows = await groups.OrderByDescending(g => g.Count).ThenBy(g => g.StatusCode).ThenBy(g => g.Outcome)
            .Take(limits.MaxFailureGroups).ToListAsync(ct);
        return new { name, Truncated = total > rows.Count, Items = rows.Select(r => new { r.StatusCode, Outcome = r.Outcome.ToString(), r.Count }) };
    }

    public async Task<object> GetTriggerStatistics(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var (name, runs) = await CheckRuns(monitorId, actorId, checkId, from, to, ct);
        var manual = await AggregateRuns(runs.Where(r => r.Trigger == RunTrigger.Manual)).SingleOrDefaultAsync(ct);
        var scheduled = await AggregateRuns(runs.Where(r => r.Trigger == RunTrigger.Scheduled)).SingleOrDefaultAsync(ct);
        return new { name, Manual = manual?.ToStatistics() ?? Empty, Scheduled = scheduled?.ToStatistics() ?? Empty };
    }

    public async Task<object> GetTimeline(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var (name, runs) = await CheckRuns(monitorId, actorId, checkId, from, to, ct);
        var hourly = (to - from).TotalHours <= 48;
        var rows = await runs.GroupBy(r => new { r.StartedAt.Year, r.StartedAt.Month, r.StartedAt.Day,
                Hour = hourly ? r.StartedAt.Hour : 0 })
            .Select(g => new
            {
                g.Key.Year, g.Key.Month, g.Key.Day, g.Key.Hour, Total = g.Count(), Down = g.Count(r => r.Outcome == CheckOutcome.Down),
                Errors = g.Count(r => r.Outcome == CheckOutcome.Error),
                AverageMs = g.Where(r => r.Outcome != CheckOutcome.Error).Average(r => (double?)r.DurationMs)
            }).OrderBy(g => g.Year).ThenBy(g => g.Month).ThenBy(g => g.Day).ThenBy(g => g.Hour).ToListAsync(ct);
        return new { name, BucketHours = hourly ? 1 : 24, Items = rows.Select(r => new
        {
            BucketStart = new DateTimeOffset(r.Year, r.Month, r.Day, r.Hour, 0, 0, TimeSpan.Zero),
            r.Total, r.Down, r.Errors, r.AverageMs
        }) };
    }

    public async Task<object> GetIncidentTotals(Guid monitorId, Guid actorId, Guid checkId, DateTimeOffset from,
        DateTimeOffset to, CancellationToken ct)
    {
        var period = ValidatePeriod(from, to);
        await EnsureAccess(monitorId, actorId, ct);
        var name = await CheckName(monitorId, checkId, ct);
        var incidents = Incidents(monitorId, period).Where(i => i.CheckId == checkId)
            .Select(i => new
            {
                i.CheckId, Recovered = i.ClosedAt < period.To,
                Seconds = ((i.ClosedAt < period.To ? i.ClosedAt.Value : period.To)
                    - (i.OpenedAt > period.From ? i.OpenedAt : period.From)).TotalSeconds
            });
        var totals = await incidents.GroupBy(i => i.CheckId).Select(g => new
        {
            Count = g.Count(), Recoveries = g.Count(i => i.Recovered), Total = g.Sum(i => i.Seconds), Longest = g.Max(i => i.Seconds)
        }).SingleOrDefaultAsync(ct);
        return new { name, Count = totals?.Count ?? 0, Recoveries = totals?.Recoveries ?? 0,
            TotalSeconds = totals?.Total ?? 0, LongestSeconds = totals?.Longest };
    }
}
