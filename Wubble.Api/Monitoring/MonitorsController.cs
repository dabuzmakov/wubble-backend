using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wubble.Api.Auth;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

[ApiController, Authorize, Route("api/monitors")]
public sealed class MonitorsController(AppDbContext db, TimeProvider time) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);
    private IQueryable<Monitor> AccessibleMonitors => db.VisibleTo(ActorId).AsNoTracking()
        .Include(m => m.Members.Where(p => p.UserId == ActorId)).Include(m => m.Checks).AsSingleQuery();

    private MonitorResponse Summary(Monitor monitor, IReadOnlySet<Guid> emailSubscriptions)
    {
        if (monitor.OwnerId == ActorId) return monitor.ToResponse();
        return monitor.ToResponse(monitor.Members.Single().Role) with
        {
            EmailNotificationsEnabled = emailSubscriptions.Contains(monitor.Id)
        };
    }

    private Task<HashSet<Guid>> Subscriptions(Guid[] ids, CancellationToken ct) =>
        db.NotificationPreferences.Where(p => p.UserId == ActorId && p.EmailEnabled && ids.Contains(p.MonitorId))
            .Select(p => p.MonitorId).ToHashSetAsync(ct);

    [HttpGet]
    public async Task<ActionResult<Page<MonitorResponse>>> List(
        [Range(1, 100000)] int page = 1, [Range(1, 100)] int pageSize = 20, CancellationToken ct = default)
    {
        var total = await db.VisibleTo(ActorId).CountAsync(ct);
        var items = await AccessibleMonitors.OrderByDescending(m => m.CreatedAt).ThenBy(m => m.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var subscriptions = await Subscriptions(items.Select(m => m.Id).ToArray(), ct);
        return new Page<MonitorResponse>(items.Select(m => Summary(m, subscriptions)).ToArray(), page, pageSize, total);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<MonitorResponse>> Get(Guid id, CancellationToken ct)
    {
        var monitor = await AccessibleMonitors.SingleOrDefaultAsync(m => m.Id == id, ct);
        return monitor is null ? NotFound() : Summary(monitor, await Subscriptions([id], ct));
    }

    [HttpPost]
    [ProducesResponseType<MonitorResponse>(StatusCodes.Status201Created)]
    public async Task<ActionResult<MonitorResponse>> Create(MonitorRequest request, CancellationToken ct)
    {
        var monitor = new Monitor
        {
            OwnerId = ActorId,
            Name = request.Name.Trim(),
            Description = request.Description?.Trim(),
            EmailNotificationsEnabled = request.EmailNotificationsEnabled ?? false,
            CreatedAt = time.GetUtcNow()
        };
        db.Monitors.Add(monitor);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new
        {
            id = monitor.Id
        }, monitor.ToResponse());
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<MonitorResponse>> Update(Guid id, MonitorRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var monitor = await db.LockMonitorAsync(id, ct);
        if (monitor is null)
        {
            return NotFound();
        }

        var role = await db.RoleAsync(monitor, ActorId, ct);
        if (role is null)
        {
            return NotFound();
        }

        if (role != MonitorRoles.Owner)
        {
            return Forbid();
        }

        monitor.Name = request.Name.Trim();
        monitor.Description = request.Description?.Trim();
        if (request.EmailNotificationsEnabled is bool enabled && monitor.EmailNotificationsEnabled != enabled)
        {
            var preference = await db.NotificationPreferences.FindAsync([id, ActorId], ct);
            if (preference != null) preference.EmailEnabled = enabled;
            monitor.EmailNotificationsEnabled = enabled;
            if (!enabled)
                await db.IncidentNotifications.Where(n => n.MonitorId == id && n.RecipientId == ActorId
                    && !n.Telegram && n.SentAt == null).ExecuteDeleteAsync(ct);
        }
        await db.SaveChangesAsync(ct);
        await db.Entry(monitor).Collection(m => m.Checks).LoadAsync(ct);
        await tx.CommitAsync(ct);
        return monitor.ToResponse(role);
    }

    [HttpDelete("{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var monitor = await db.LockMonitorAsync(id, ct);
        if (monitor is null)
        {
            return NotFound();
        }

        var role = await db.RoleAsync(monitor, ActorId, ct);
        if (role is null)
        {
            return NotFound();
        }

        if (role != MonitorRoles.Owner)
        {
            return Forbid();
        }

        var now = time.GetUtcNow();
        if (await db.Checks.AnyAsync(c => c.MonitorId == id && c.RunLeaseId != null && c.LeaseExpiresAt > now, ct))
        {
            return Problem(statusCode: 409, title: "A check is running. Try again after it completes.",
                extensions: new Dictionary<string, object?> { ["code"] = "already_running" });
        }

        db.Monitors.Remove(monitor);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpGet("{id:guid}/incidents")]
    public async Task<ActionResult<Page<IncidentResponse>>> Incidents(Guid id, bool? isOpen = null,
        [Range(1, 100000)] int page = 1, [Range(1, 100)] int pageSize = 20, CancellationToken ct = default)
    {
        if (!await db.VisibleTo(ActorId).AnyAsync(m => m.Id == id, ct))
        {
            return NotFound();
        }

        var query = db.Incidents.AsNoTracking().Where(i => i.Check.MonitorId == id);
        if (isOpen is not null)
        {
            query = query.Where(i => (i.ClosedAt == null) == isOpen);
        }

        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(i => i.OpenedAt).ThenBy(i => i.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new Page<IncidentResponse>(items.Select(i => i.ToResponse(time.GetUtcNow())).ToArray(), page, pageSize, total);
    }
}
