using Microsoft.EntityFrameworkCore;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public static class MonitorRoles
{
    public const string Owner = "Owner";
    public const string Editor = "Editor";
    public const string Viewer = "Viewer";

    public static IQueryable<Monitor> VisibleTo(this AppDbContext db, Guid userId) =>
        db.Monitors.Where(m => m.OwnerId == userId || m.Members.Any(p => p.UserId == userId));

    public static Task<string?> RoleAsync(this AppDbContext db, Monitor? monitor, Guid userId, CancellationToken ct)
    {
        if (monitor is null)
        {
            return Task.FromResult<string?>(null);
        }

        if (monitor.OwnerId == userId)
        {
            return Task.FromResult<string?>(Owner);
        }

        return db.MonitorMembers.Where(m => m.MonitorId == monitor.Id && m.UserId == userId)
            .Select(m => m.Role).SingleOrDefaultAsync(ct);
    }
}

public static class MonitoringStorage
{
    // Один порядок блокировок для claim, завершения, изменения и удаления: сначала Monitor.
    public static async Task<Monitor?> LockMonitorAsync(this AppDbContext db, Guid id, CancellationToken ct)
        => (await db.Monitors.FromSqlInterpolated($"SELECT * FROM \"Monitors\" WHERE \"Id\" = {id} FOR UPDATE")
            .ToListAsync(ct)).SingleOrDefault();
}

public sealed class MonitoringOptions
{
    public int NotificationWindowMinutes { get; init; } = 15;
    public int MaxConcurrentRuns { get; init; } = 10;
    public int PollIntervalSeconds { get; init; } = 5;
    public bool SchedulerEnabled { get; init; } = true;
}

public sealed class RunCapacity(Microsoft.Extensions.Options.IOptions<MonitoringOptions> options) : IDisposable
{
    public SemaphoreSlim Semaphore { get; } = new(options.Value.MaxConcurrentRuns);
    public void Dispose() => Semaphore.Dispose();
}
