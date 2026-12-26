using Microsoft.EntityFrameworkCore;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public sealed class ResultCleanupWorker(IServiceScopeFactory scopes, TimeProvider time,
    ILogger<ResultCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15), time);
        do
        {
            try { await CleanupAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Check history cleanup failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cutoff = time.GetUtcNow().AddDays(-30);
        int deleted;
        do
        {
            deleted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM "CheckResults" WHERE "Id" IN (
                    SELECT "Id" FROM "CheckResults" WHERE "StartedAt" < {cutoff}
                    ORDER BY "StartedAt" LIMIT 2000 FOR UPDATE SKIP LOCKED
                )
                """, ct);
        } while (deleted == 2000);
    }
}
