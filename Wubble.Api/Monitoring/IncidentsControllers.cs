using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Wubble.Api.Auth;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

[ApiController, Authorize, Route("api/incidents")]
public sealed class IncidentsController(AppDbContext db) : ControllerBase
{
    private Guid ActorId =>
        Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);

    [HttpGet]
    public async Task<ActionResult<Page<EventResponse>>> List(
        [Range(1, 100000)] int page = 1,
        [Range(1, 100)] int pageSize = 10,
        CancellationToken ct = default)
    {
        var visibleMonitors = db.VisibleTo(ActorId);

        // События падения.
        var downEvents =
            from incident in db.Incidents.AsNoTracking()
            join check in db.Checks.AsNoTracking()
                on incident.CheckId equals check.Id
            join monitor in visibleMonitors
                on check.MonitorId equals monitor.Id
            select new
            {
                IncidentId = incident.Id,
                MonitorId = monitor.Id,
                MonitorName = monitor.Name,
                CheckId = check.Id,
                CheckName = check.Name,
                Type = "Down",
                Reason = incident.Reason,
                OccurredAt = incident.OpenedAt
            };

        // События восстановления.
        var upEvents =
            from incident in db.Incidents.AsNoTracking()
            where incident.ClosedAt != null
            join check in db.Checks.AsNoTracking()
                on incident.CheckId equals check.Id
            join monitor in visibleMonitors
                on check.MonitorId equals monitor.Id
            select new
            {
                IncidentId = incident.Id,
                MonitorId = monitor.Id,
                MonitorName = monitor.Name,
                CheckId = check.Id,
                CheckName = check.Name,
                Type = "Up",
                Reason = "Проверка восстановлена",
                OccurredAt = incident.ClosedAt!.Value
            };

        var total = await downEvents.CountAsync(ct) + await upEvents.CountAsync(ct);

        // Для страницы N достаточно N * pageSize самых свежих записей из каждого источника.
        var needed = (int)Math.Min((long)page * pageSize, int.MaxValue);

        var down = await downEvents
            .OrderByDescending(e => e.OccurredAt).ThenBy(e => e.IncidentId)
            .Take(needed)
            .ToListAsync(ct);

        var up = await upEvents
            .OrderByDescending(e => e.OccurredAt).ThenBy(e => e.IncidentId)
            .Take(needed)
            .ToListAsync(ct);

        var items = down.Concat(up)
            .OrderByDescending(e => e.OccurredAt)
            .ThenBy(e => e.IncidentId)
            .ThenBy(e => e.Type)
            .Skip((int)Math.Min((long)(page - 1) * pageSize, int.MaxValue))
            .Take(pageSize)
            .Select(e => new EventResponse(
                e.IncidentId, e.MonitorId, e.MonitorName,
                e.CheckId, e.CheckName, e.Type, e.Reason, e.OccurredAt))
            .ToArray();

        return new Page<EventResponse>(items, page, pageSize, total);

    }

}