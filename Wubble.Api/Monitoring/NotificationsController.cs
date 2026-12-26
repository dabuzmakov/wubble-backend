using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Wubble.Api.Auth;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public sealed class NotificationPreference
{
    public Guid MonitorId { get; set; }
    public Guid UserId { get; set; }
    public bool EmailEnabled { get; set; }
    public bool TelegramEnabled { get; set; }
    public bool OnFailure { get; set; } = true;
    public bool OnRecovery { get; set; } = true;
    public Guid[]? CheckIds { get; set; }

    public bool Matches(Guid checkId, bool recovery) =>
        (recovery ? OnRecovery : OnFailure) && (CheckIds == null || CheckIds.Contains(checkId));
}

public sealed record NotificationSettings(bool EmailEnabled, bool TelegramEnabled, bool OnFailure = true,
    bool OnRecovery = true, [MaxLength(100)] Guid[]? CheckIds = null);

[ApiController, Authorize, Route("api/monitors/{monitorId:guid}/notifications")]
public sealed class NotificationsController(AppDbContext db) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);

    [HttpPost("test"), EnableRateLimiting("notification-test"), ProducesResponseType(204)]
    public async Task<IActionResult> Test(Guid monitorId, [FromQuery, Required, AllowedValues("email", "telegram")] string channel,
        CancellationToken ct)
    {
        var name = await db.VisibleTo(ActorId).Where(m => m.Id == monitorId).Select(m => m.Name).SingleOrDefaultAsync(ct);
        if (name == null) return NotFound();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var sent = await IncidentNotificationWorker.SendAsync(HttpContext.RequestServices, db, ActorId,
                channel == "telegram", "Wubble: проверка уведомлений",
                $"🔔 Тестовое уведомление Wubble\nМонитор «{name}». Канал работает.", deadline.Token);
            return sent ? NoContent() : Problem(statusCode: 409, title: "Сначала подключите канал уведомлений.");
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return Problem(statusCode: 503, title: "Не удалось отправить уведомление. Проверьте настройки канала.");
        }
    }

    [HttpGet]
    public async Task<ActionResult<NotificationSettings>> Get(Guid monitorId, CancellationToken ct)
    {
        var monitor = await db.VisibleTo(ActorId).SingleOrDefaultAsync(m => m.Id == monitorId, ct);
        if (monitor == null) return NotFound();
        var p = await db.NotificationPreferences.FindAsync([monitorId, ActorId], ct);
        return p == null ? new NotificationSettings(monitor.OwnerId == ActorId && monitor.EmailNotificationsEnabled, false)
            : new NotificationSettings(p.EmailEnabled, p.TelegramEnabled, p.OnFailure, p.OnRecovery, p.CheckIds);
    }

    [HttpPut]
    public async Task<ActionResult<NotificationSettings>> Update(Guid monitorId, NotificationSettings request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var monitor = await db.LockMonitorAsync(monitorId, ct);
        if (monitor == null || await db.RoleAsync(monitor, ActorId, ct) == null) return NotFound();
        if ((request.EmailEnabled || request.TelegramEnabled) && !request.OnFailure && !request.OnRecovery)
            return Problem(statusCode: 400, title: "Выберите хотя бы одно событие.");
        var ids = request.CheckIds?.Distinct().ToArray();
        if (ids != null && ((ids.Length == 0 && (request.EmailEnabled || request.TelegramEnabled)) ||
            await db.Checks.CountAsync(c => c.MonitorId == monitorId && ids.Contains(c.Id), ct) != ids.Length))
            return Problem(statusCode: 400, title: "Выберите проверки этого монитора.");
        if (request.TelegramEnabled)
        {
            var linked = await db.TelegramAccounts.FromSqlInterpolated($"""
                SELECT * FROM "TelegramAccounts" WHERE "UserId" = {ActorId} AND "ChatId" IS NOT NULL FOR UPDATE
                """).ToListAsync(ct);
            if (linked.Count == 0) return Problem(statusCode: 409, title: "Сначала подключите Telegram.");
        }

        var preference = await db.NotificationPreferences.FindAsync([monitorId, ActorId], ct);
        if (preference == null)
        {
            preference = new NotificationPreference { MonitorId = monitorId, UserId = ActorId };
            db.NotificationPreferences.Add(preference);
        }
        var narrowedEvents = (preference.OnFailure && !request.OnFailure) || (preference.OnRecovery && !request.OnRecovery);
        preference.EmailEnabled = request.EmailEnabled;
        preference.TelegramEnabled = request.TelegramEnabled;
        preference.OnFailure = request.OnFailure;
        preference.OnRecovery = request.OnRecovery;
        preference.CheckIds = ids;
        if (monitor.OwnerId == ActorId) monitor.EmailNotificationsEnabled = request.EmailEnabled;
        var pending = db.IncidentNotifications.Where(n => n.MonitorId == monitorId && n.RecipientId == ActorId
            && n.SentAt == null);
        await pending.Where(n => (n.Telegram ? !request.TelegramEnabled : !request.EmailEnabled)
            || (n.IsRecovery ? !request.OnRecovery : !request.OnFailure)
            || (n.EventCount > 1 && narrowedEvents)).ExecuteDeleteAsync(ct);
        if (ids != null) await pending.Where(n => !ids.Contains(n.CheckId)).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return request with { CheckIds = ids };
    }
}
