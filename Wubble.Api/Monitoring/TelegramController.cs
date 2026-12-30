using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Wubble.Api.Auth;
using Wubble.Api.Data;

namespace Wubble.Api.Monitoring;

public sealed class TelegramOptions
{
    public string BotToken { get; init; } = "";
    public string BotUsername { get; init; } = "";
    public string WebhookSecret { get; init; } = "";
    public bool Configured => !string.IsNullOrWhiteSpace(BotToken) && !string.IsNullOrWhiteSpace(BotUsername)
        && WebhookSecret.Length >= 32;
}

public sealed class TelegramAccount
{
    public Guid UserId
    {
        get; set;
    }
    public long? ChatId
    {
        get; set;
    }
    public string? Username
    {
        get; set;
    }
    public string? LinkHash
    {
        get; set;
    }
    public DateTimeOffset? ExpiresAt
    {
        get; set;
    }
}

public sealed class TelegramSender(HttpClient http, IOptions<TelegramOptions> options)
{
    private sealed record TelegramResult(bool Ok);
    public async Task SendAsync(long chatId, string text, CancellationToken ct)
    {
        if (!options.Value.Configured)
        {
            throw new InvalidOperationException("Telegram is not configured.");
        }

        using var response = await http.PostAsJsonAsync(
            $"https://api.telegram.org/bot{options.Value.BotToken}/sendMessage",
            new
            {
                chat_id = chatId,
                text,
                link_preview_options = new
                {
                    is_disabled = true
                }
            }, ct);
        if (!response.IsSuccessStatusCode || (await response.Content.ReadFromJsonAsync<TelegramResult>(ct))?.Ok is not true)
        {
            throw new HttpRequestException("Telegram rejected the message.", null, response.StatusCode);
        }
    }
}

public sealed record TelegramUpdate(TelegramMessage? Message);
public sealed record TelegramMessage(string? Text, TelegramChat? Chat);
public sealed record TelegramChat(
    long Id,
    string Type,
    string? Username
);

public sealed record TelegramStatus(
    bool Configured,
    bool Connected,
    string? Username
);
public sealed record TelegramLink(string Url, DateTimeOffset ExpiresAt);

[ApiController, Authorize, Route("api/telegram")]
public sealed class TelegramController(AppDbContext db, IOptions<TelegramOptions> options, TimeProvider time) : ControllerBase
{
    private Guid ActorId => Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);
    private static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    [HttpGet]
    public async Task<TelegramStatus> Status(CancellationToken ct)
    {
        var account = await db.TelegramAccounts
            .Where(a => a.UserId == ActorId && a.ChatId != null)
            .Select(a => new { a.Username })
            .SingleOrDefaultAsync(ct);

        return new TelegramStatus(
            options.Value.Configured,
            account is not null,
            account?.Username
        );
    }

    [HttpPost("link"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<TelegramLink>> Link(CancellationToken ct)
    {
        if (!options.Value.Configured)
        {
            return Problem(statusCode: 503, title: "Telegram пока не настроен.");
        }

        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var expires = time.GetUtcNow().AddMinutes(10);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "TelegramAccounts" ("UserId", "LinkHash", "ExpiresAt") VALUES ({ActorId}, {Hash(token)}, {expires})
            ON CONFLICT ("UserId") DO UPDATE SET "LinkHash" = EXCLUDED."LinkHash", "ExpiresAt" = EXCLUDED."ExpiresAt"
            WHERE "TelegramAccounts"."ChatId" IS NULL
            """, ct);
        if (changed == 0)
        {
            return Conflict();
        }

        return new TelegramLink($"https://t.me/{options.Value.BotUsername.TrimStart('@')}?start={token}", expires);
    }

    [AllowAnonymous, HttpPost("webhook"), RequestSizeLimit(65536)]
    public async Task<IActionResult> Webhook(
    TelegramUpdate update,
    CancellationToken ct)
    {
        var secret = Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();

        if (!options.Value.Configured || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(options.Value.WebhookSecret)))
        {
            return Unauthorized();
        }

        if (update.Message is not { Chat: { Type: "private", Id: > 0 } chat, Text: { } text }
            || !text.StartsWith("/start ", StringComparison.Ordinal)
            || text.Length != 50)
        {
            return Ok();
        }

        var hash = Hash(text[7..]);
        var now = time.GetUtcNow();

        try
        {
            var changed = await db.TelegramAccounts
                .Where(a => a.LinkHash == hash
                    && a.ExpiresAt > now
                    && a.ChatId == null)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(a => a.ChatId, chat.Id)
                    .SetProperty(a => a.Username, chat.Username)
                    .SetProperty(a => a.LinkHash, (string?)null)
                    .SetProperty(a => a.ExpiresAt, (DateTimeOffset?)null), ct);

            if (changed == 0)
            {
                return Ok();
            }

            return Ok(new
            {
                method = "sendMessage",
                chat_id = chat.Id,
                parse_mode = "HTML",
                text = """
                ✅ <b>Telegram успешно подключён!</b>

                Теперь вы можете получать уведомления о состоянии ваших сайтов прямо в этом чате.

                Перейдите в Wubble, откройте настройки нужного монитора и включите Telegram-уведомления.

                🌐 https://wubble-frontend-35kd.onrender.com
                """,
                link_preview_options = new
                {
                    is_disabled = true
                },
                reply_markup = new
                {
                    inline_keyboard = new[]
                    {
                    new[]
                    {
                        new
                        {
                            text = "Открыть Wubble",
                            url = "https://wubble-frontend-35kd.onrender.com"
                        }
                    }
                }
                }
            });
        }
        catch (PostgresException ex)
            when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Ok(new
            {
                method = "sendMessage",
                chat_id = chat.Id,
                text = "⚠️ Этот чат уже подключён к другому аккаунту Wubble."
            });
        }
    }

    [HttpDelete, ProducesResponseType(204)]
    public async Task<IActionResult> Disconnect(CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        await db.TelegramAccounts
            .Where(a => a.UserId == ActorId)
            .ExecuteDeleteAsync(ct);

        await db.NotificationPreferences
            .Where(p => p.UserId == ActorId)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.TelegramEnabled, false), ct);

        await db.IncidentNotifications
            .Where(n => n.RecipientId == ActorId
                && n.Telegram
                && n.SentAt == null)
            .ExecuteDeleteAsync(ct);

        await tx.CommitAsync(ct);

        return NoContent();
    }
}
