using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public sealed class NotificationQueue(AppDbContext db, IOptions<MonitoringOptions> options)
{
    // Called under the monitor lock, in the transaction recording the incident.
    public async Task EnqueueAsync(Monitor monitor, Incident incident, DateTimeOffset now, bool recovery, CancellationToken ct)
    {
        var recipients = await db.NotificationPreferences.AsNoTracking().Where(p => p.MonitorId == monitor.Id
            && (p.UserId == monitor.OwnerId || db.MonitorMembers.Any(m => m.MonitorId == monitor.Id && m.UserId == p.UserId)))
            .ToListAsync(ct);
        if (monitor.EmailNotificationsEnabled && recipients.All(p => p.UserId != monitor.OwnerId))
            recipients.Add(new NotificationPreference { UserId = monitor.OwnerId, EmailEnabled = true });
        if (recipients.Count == 0) return;

        // A fixed deadline prevents continuous flapping from postponing delivery indefinitely.
        var open = await db.IncidentNotifications.FromSqlInterpolated($"""
            SELECT * FROM "IncidentNotifications" WHERE "CheckId" = {incident.CheckId}
            AND "SentAt" IS NULL AND "Attempts" = 0 AND "NextAttemptAt" > {now}
            ORDER BY "Id" FOR UPDATE
            """).ToListAsync(ct);
        foreach (var p in recipients.Where(p => p.Matches(incident.CheckId, recovery)))
        {
            if (p.EmailEnabled) Append(p.UserId, false);
            if (p.TelegramEnabled) Append(p.UserId, true);
        }

        void Append(Guid recipient, bool telegram)
        {
            var batch = open.FirstOrDefault(n => n.RecipientId == recipient && n.Telegram == telegram);
            if (batch == null)
            {
                batch = new IncidentNotification
                {
                    MonitorId = monitor.Id, CheckId = incident.CheckId, RecipientId = recipient, Telegram = telegram,
                    CreatedAt = now, NextAttemptAt = now.AddMinutes(options.Value.NotificationWindowMinutes),
                    EventCount = 0
                };
                db.IncidentNotifications.Add(batch);
            }
            batch.EventCount++;
            batch.LastEventAt = now;
            batch.IncidentId = incident.Id;
            batch.IsRecovery = recovery;
        }
    }
}
