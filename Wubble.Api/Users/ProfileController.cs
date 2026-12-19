using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Wubble.Api.Auth;
using Wubble.Api.Data;
using Wubble.Api.Email;

namespace Wubble.Api.Users;

public sealed class ProfileNameRequest
{
    [Required, MaxLength(80)] public string DisplayName { get; init; } = "";
}

public class ProfileEmailRequest
{
    [Required, EmailAddress, MaxLength(256)] public string Email { get; init; } = "";
}

public sealed class ConfirmProfileEmailRequest : ProfileEmailRequest
{
    [Required, MaxLength(2048)] public string Token { get; init; } = "";
}

[ApiController, Authorize, Route("api/auth/me")]
public sealed class ProfileController(UserManager<User> users, AppDbContext db, IMailSender mail,
    IOptions<AuthOptions> options, ILogger<ProfileController> logger) : ControllerBase
{
    [HttpPatch]
    public async Task<ActionResult<UserResponse>> Update(ProfileNameRequest request)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        user.DisplayName = request.DisplayName.Trim();
        var result = await users.UpdateAsync(user);
        return result.Succeeded ? UserResponse.From(user) : Conflict();
    }

    [HttpPost("email"), EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> RequestEmail(ProfileEmailRequest request, CancellationToken ct)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var email = request.Email.Trim();
        if (await users.FindByEmailAsync(email) is not null)
        {
            return EmailTaken();
        }

        var token = await users.GenerateChangeEmailTokenAsync(user, email);
        var link = QueryHelpers.AddQueryString(options.Value.FrontendBaseUrl.TrimEnd('/') + "/confirm-email-change",
            new Dictionary<string, string?> { ["email"] = email, ["token"] = WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(token)) });
        var message = new OutgoingEmail(email, "Подтвердите новый email в Wubble",
            $"<p>Для смены почты в Wubble <a href=\"{WebUtility.HtmlEncode(link)}\">подтвердите новый адрес</a>.</p>",
            $"Для смены почты в Wubble подтвердите новый адрес:\n{link}");
        try
        {
            await mail.SendAsync(message, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Email change delivery failed for user {UserId}", user.Id);
            return Problem(statusCode: 503, title: "Unable to send confirmation. Try again later.");
        }
        return Accepted();
    }

    [HttpPost("email/confirm"), EnableRateLimiting(RateLimitPolicies.Auth)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ConfirmEmail(ConfirmProfileEmailRequest request)
    {
        var user = await users.GetUserAsync(User);
        if (user is null)
        {
            return Unauthorized();
        }

        var token = EmailVerificationService.DecodeToken(request.Token);
        if (token is not null)
        {
            try
            {
                var result = await users.ChangeEmailAsync(user, request.Email.Trim(), token);
                if (result.Succeeded)
                {
                    return NoContent();
                }

                if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateEmail)))
                {
                    return EmailTaken();
                }

                if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
                {
                    return Conflict();
                }
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "EmailIndex" })
            {
                return EmailTaken();
            }
        }
        return Problem(statusCode: 400, title: AuthErrors.InvalidVerificationToken.Title,
            extensions: new Dictionary<string, object?> { ["code"] = AuthErrors.InvalidVerificationToken.Code });
    }

    private ObjectResult EmailTaken() => Problem(statusCode: 409, title: AuthErrors.EmailTaken.Title,
        extensions: new Dictionary<string, object?> { ["code"] = AuthErrors.EmailTaken.Code });

    [HttpPut("avatar"), RequestSizeLimit(AvatarImage.MaxBytes + 65536)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> UploadAvatar(IFormFile file, CancellationToken ct)
    {
        if (file.Length > AvatarImage.MaxBytes)
        {
            return StatusCode(
                StatusCodes.Status413PayloadTooLarge,
                new
                {
                    message = "Avatar file is too large."
                }
            );
        }
        var bytes = await AvatarImage.ReadAsync(file, ct);
        if (bytes is null)
        {
            return Problem(statusCode: 400, title: "Expected a PNG or JPEG up to 2048 × 2048 pixels.");
        }

        var userId = Guid.Parse(users.GetUserId(User)!);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "UserAvatars" ("UserId", "Content") VALUES ({userId}, {bytes})
            ON CONFLICT ("UserId") DO UPDATE SET "Content" = EXCLUDED."Content"
            """, ct);
        return NoContent();
    }

    [HttpGet("avatar"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<IFormFile>(StatusCodes.Status200OK, "image/png")]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound, "application/problem+json")]
    public async Task<IActionResult> Avatar(CancellationToken ct)
    {
        var id = Guid.Parse(users.GetUserId(User)!);
        var bytes = await db.UserAvatars.Where(a => a.UserId == id).Select(a => a.Content).SingleOrDefaultAsync(ct);
        return bytes is null ? NotFound() : File(bytes, "image/png");
    }
}
