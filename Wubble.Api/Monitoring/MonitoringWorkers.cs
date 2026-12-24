using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wubble.Api.Data;
using Wubble.Api.Email;

namespace Wubble.Api.Monitoring;

public sealed class MonitoringScheduler(IServiceScopeFactory scopes, IOptions<MonitoringOptions> options,
    TimeProvider time, ILogger<MonitoringScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.SchedulerEnabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollIntervalSeconds));
        do
        {
            try
            {
                await RunDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Monitoring scheduler iteration failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunDueAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow();
        var due = await db.Checks.AsNoTracking().Where(c => c.IsEnabled && c.NextRunAt <= now
                && (c.RunLeaseId == null || c.LeaseExpiresAt <= now))
            .OrderBy(c => c.NextRunAt).ThenBy(c => c.Id)
            .Take(options.Value.MaxConcurrentRuns)
            .Select(c => new { c.MonitorId, c.Id }).ToListAsync(ct);
        await Parallel.ForEachAsync(due, new ParallelOptions
        {
            MaxDegreeOfParallelism = options.Value.MaxConcurrentRuns,
            CancellationToken = ct,
        }, async (item, token) =>
        {
            using var runScope = scopes.CreateScope();
            try
            {
                await runScope.ServiceProvider.GetRequiredService<CheckRunner>()
                    .RunAsync(item.MonitorId, item.Id, null, RunTrigger.Scheduled, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogError(ex, "Scheduled check {CheckId} failed", item.Id); }
        });
    }
}

public sealed class IncidentNotificationWorker(IServiceScopeFactory scopes, TimeProvider time,
    ILogger<IncidentNotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                await SendPendingAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Incident notification iteration failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task SendPendingAsync(CancellationToken ct)
    {
        for (var index = 0; index < 10; index++)
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = time.GetUtcNow();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var pending = await db.IncidentNotifications.FromSqlInterpolated($"""
                SELECT n.* FROM "IncidentNotifications" n
                WHERE n."SentAt" IS NULL AND n."Attempts" < 5 AND n."NextAttemptAt" <= {now}
                AND NOT EXISTS (
                    SELECT 1 FROM "IncidentNotifications" earlier
                    WHERE earlier."CheckId" = n."CheckId" AND earlier."RecipientId" = n."RecipientId"
                    AND earlier."Telegram" = n."Telegram" AND earlier."SentAt" IS NULL AND earlier."Attempts" < 5
                    AND (earlier."CreatedAt", earlier."Id") < (n."CreatedAt", n."Id"))
                ORDER BY n."NextAttemptAt", n."Id" LIMIT 1 FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct);
            var message = pending.SingleOrDefault();
            if (message == null) return;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                if (await DeliverAsync(scope.ServiceProvider, db, message, deadline.Token))
                {
                    message.Attempts++;
                    message.SentAt = time.GetUtcNow();
                }
                else db.IncidentNotifications.Remove(message);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                message.Attempts++;
                // Provider exceptions may contain a bot token, email address or request body.
                logger.LogWarning("Delivery {Id} via {Channel}, attempt {Attempt} failed ({Error})",
                    message.Id, message.Telegram ? "Telegram" : "Email", message.Attempts, ex.GetType().Name);
                message.NextAttemptAt = now.AddMinutes(Math.Pow(2, message.Attempts - 1));
            }
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
    }

    private static async Task<bool> DeliverAsync(IServiceProvider services, AppDbContext db, IncidentNotification message,
        CancellationToken ct)
    {
        var monitor = await db.VisibleTo(message.RecipientId).SingleOrDefaultAsync(m => m.Id == message.MonitorId, ct);
        if (monitor == null) return false;
        var preference = await db.NotificationPreferences.FindAsync([monitor.Id, message.RecipientId], ct)
            ?? new NotificationPreference { EmailEnabled = monitor.OwnerId == message.RecipientId && monitor.EmailNotificationsEnabled };
        if (!(message.Telegram ? preference.TelegramEnabled : preference.EmailEnabled)
            || !preference.Matches(message.CheckId, message.IsRecovery)) return false;
        var incident = await db.Incidents.Include(i => i.Check).SingleOrDefaultAsync(i => i.Id == message.IncidentId
            && i.CheckId == message.CheckId && i.Check.MonitorId == monitor.Id, ct);
        if (incident == null) return false;

        var title = message.IsRecovery ? "Восстановление" : "Сбой";
        var detail = message.IsRecovery ? "Проверка снова проходит." : incident.Reason;
        if (detail == "Check failed.") detail = "Проверка завершилась ошибкой.";
        var summary = message.EventCount > 1
            ? $"Событий за период с {message.CreatedAt:dd.MM HH:mm:ss} до {message.LastEventAt:dd.MM HH:mm:ss} UTC — {message.EventCount}. Последнее событие — {title.ToLowerInvariant()}."
            : $"{title} {message.LastEventAt:dd.MM.yyyy HH:mm:ss} UTC";
        var icon = message.IsRecovery ? "🟢" : "🔴";
        var text = $"{icon} {monitor.Name} / {incident.Check.Name}\n{summary}\n{detail}";
        var frontend = services.GetRequiredService<IOptions<Wubble.Api.Auth.AuthOptions>>().Value.FrontendBaseUrl;
        if (Uri.TryCreate(frontend, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
            text += $"\n\nОткрыть инцидент → {frontend.TrimEnd('/')}/monitors/{monitor.Id}/checks/{incident.CheckId}/incidents/{incident.Id}";
        return await SendAsync(services, db, message.RecipientId, message.Telegram,
            message.EventCount > 1 ? "Wubble: сводка событий" : $"Wubble: {title}", text, ct);
    }

    internal static async Task<bool> SendAsync(IServiceProvider services, AppDbContext db, Guid recipientId,
        bool telegram, string subject, string text, CancellationToken ct)
    {
        if (telegram)
        {
            var account = await db.TelegramAccounts.FindAsync([recipientId], ct);
            if (account?.ChatId is not long chat) return false;
            await services.GetRequiredService<TelegramSender>().SendAsync(chat, text, ct);
        }
        else
        {
            var email = await db.Users.Where(u => u.Id == recipientId && u.EmailConfirmed).Select(u => u.Email)
                .SingleOrDefaultAsync(ct);
            if (email == null) return false;
            var mail = new OutgoingEmail(email, subject,
                $"<pre>{WebUtility.HtmlEncode(text)}</pre>", text);
            await services.GetRequiredService<IMailSender>().SendAsync(mail, ct);
        }
        return true;
    }
}
