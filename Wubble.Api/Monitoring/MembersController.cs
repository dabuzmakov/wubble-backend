using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wubble.Api.Auth;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public sealed class MemberRoleRequest
{
    [Required, AllowedValues(MonitorRoles.Editor, MonitorRoles.Viewer)] public string Role { get; init; } = "";
}

public sealed class AcceptInvitationRequest
{
    [Required, StringLength(43, MinimumLength = 43)] public string Token { get; init; } = "";
}

public sealed record InvitationResponse(Guid Id, Guid MonitorId, string Role, DateTimeOffset ExpiresAt, string Token, string Url);
public sealed record InvitationPreview(string MonitorName, string Role, DateTimeOffset ExpiresAt, bool AlreadyMember);
public sealed record MemberResponse(Guid UserId, string DisplayName, string Role);

[ApiController, Authorize, Route("api/monitors/{monitorId:guid}")]
public sealed class MembersController(AppDbContext db, TimeProvider time, IOptions<AuthOptions> auth) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);

    [HttpGet("members")]
    public async Task<ActionResult<List<MemberResponse>>> List(Guid monitorId, CancellationToken ct)
    {
        var visible = db.VisibleTo(ActorId).Where(m => m.Id == monitorId);
        var owner = await visible.Select(m => new MemberResponse(m.OwnerId, m.Owner.DisplayName ?? m.Owner.UserName!,
            MonitorRoles.Owner)).SingleOrDefaultAsync(ct);
        if (owner is null)
        {
            return NotFound();
        }

        var members = await visible.SelectMany(m => m.Members).OrderBy(m => m.UserId)
            .Select(m => new MemberResponse(m.UserId, m.User.DisplayName ?? m.User.UserName!, m.Role)).ToListAsync(ct);
        members.Insert(0, owner);
        return members;
    }

    // All membership writes take the same monitor lock as check edits and manual runs.
    private async Task<ActionResult?> RequireOwnerAsync(Guid monitorId, CancellationToken ct)
    {
        var monitor = await db.LockMonitorAsync(monitorId, ct);
        var role = await db.RoleAsync(monitor, ActorId, ct);
        if (role is null)
        {
            return NotFound();
        }

        return role == MonitorRoles.Owner ? null : Forbid();
    }

    [HttpPost("invitations")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<InvitationResponse>> Invite(Guid monitorId, MemberRoleRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await RequireOwnerAsync(monitorId, ct) is { } denied)
        {
            return denied;
        }

        var now = time.GetUtcNow();
        await db.MonitorInvitations.Where(i => i.MonitorId == monitorId && i.ExpiresAt <= now.AddDays(-7)).ExecuteDeleteAsync(ct);
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var invite = new MonitorInvitation
        {
            MonitorId = monitorId,
            Role = request.Role,
            TokenHash = Hash(token),
            ExpiresAt = now.AddDays(1)
        };
        db.MonitorInvitations.Add(invite);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var url = $"{auth.Value.FrontendBaseUrl.TrimEnd('/')}/invite/{monitorId}#token={token}";
        return new InvitationResponse(invite.Id, monitorId, invite.Role, invite.ExpiresAt, token, url);
    }

    [HttpPost("invitations/preview"), AllowAnonymous, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<InvitationPreview>> Preview(Guid monitorId, AcceptInvitationRequest request, CancellationToken ct)
    {
        var hash = Hash(request.Token);
        var invite = await db.MonitorInvitations.SingleOrDefaultAsync(i => i.MonitorId == monitorId && i.TokenHash == hash, ct);
        if (InvalidInvitation(invite) is { } error) return error;
        if (User.Identity?.IsAuthenticated != true) return Unauthorized();
        var monitor = await db.Monitors.SingleOrDefaultAsync(m => m.Id == monitorId, ct);
        if (monitor == null) return NotFound();
        var member = await db.RoleAsync(monitor, ActorId, ct) != null;
        return new InvitationPreview(monitor.Name, invite!.Role, invite.ExpiresAt, member);
    }

    private ActionResult? InvalidInvitation(MonitorInvitation? invite)
    {
        if (invite == null) return NotFound();
        if (invite.UsedAt == null && invite.ExpiresAt > time.GetUtcNow()) return null;
        return Problem(statusCode: 404, title: "Приглашение недоступно.",
            extensions: new Dictionary<string, object?> { ["code"] = invite.UsedAt != null ? "invitation_used" : "invitation_expired" });
    }

    [HttpDelete("invitations/{id:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Revoke(Guid monitorId, Guid id, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await RequireOwnerAsync(monitorId, ct) is { } denied)
        {
            return denied;
        }

        var count = await db.MonitorInvitations.Where(i => i.MonitorId == monitorId && i.Id == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return count == 0 ? NotFound() : NoContent();
    }

    [HttpPost("invitations/accept")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Accept(Guid monitorId, AcceptInvitationRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var monitor = await db.LockMonitorAsync(monitorId, ct);
        if (monitor is null)
        {
            return NotFound();
        }

        var hash = Hash(request.Token);
        var now = time.GetUtcNow();
        var invite = await db.MonitorInvitations.SingleOrDefaultAsync(i => i.MonitorId == monitorId
            && i.TokenHash == hash, ct);
        if (InvalidInvitation(invite) is { } error) return error;

        if (await db.RoleAsync(monitor, ActorId, ct) is not null)
        {
            return Conflict();
        }

        db.MonitorMembers.Add(new MonitorMember { MonitorId = monitorId, UserId = ActorId, Role = invite!.Role });
        invite.UsedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpPatch("members/{userId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangeRole(Guid monitorId, Guid userId, MemberRoleRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await RequireOwnerAsync(monitorId, ct) is { } denied)
        {
            return denied;
        }

        if (userId == ActorId)
        {
            return Conflict();
        }

        var member = await db.MonitorMembers.FindAsync([monitorId, userId], ct);
        if (member is null)
        {
            return NotFound();
        }

        member.Role = request.Role;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    [HttpDelete("members/{userId:guid}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Remove(Guid monitorId, Guid userId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var monitor = await db.LockMonitorAsync(monitorId, ct);
        var role = await db.RoleAsync(monitor, ActorId, ct);
        if (role is null)
        {
            return NotFound();
        }

        if (role != MonitorRoles.Owner && userId != ActorId)
        {
            return Forbid();
        }

        if (userId == monitor!.OwnerId)
        {
            return Conflict();
        }

        var count = await db.MonitorMembers.Where(m => m.MonitorId == monitorId && m.UserId == userId).ExecuteDeleteAsync(ct);
        await db.NotificationPreferences.Where(p => p.MonitorId == monitorId && p.UserId == userId).ExecuteDeleteAsync(ct);
        await db.IncidentNotifications.Where(n => n.MonitorId == monitorId && n.RecipientId == userId && n.SentAt == null)
            .ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return count == 0 ? NotFound() : NoContent();
    }

    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
}
