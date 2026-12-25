using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wubble.Api.Auth;

namespace Wubble.Api.AI;

[ApiController, Authorize, Route("api/monitors/{monitorId:guid}/ai")]
public sealed class AiController(AiChatService chat) : ControllerBase
{
    [HttpPost("chat"), EnableRateLimiting("ai-chat"), RequestSizeLimit(32768)]
    [ProducesResponseType<AiChatResponse>(200)]
    [ProducesResponseType<ProblemDetails>(400)]
    [ProducesResponseType(401)]
    [ProducesResponseType<ProblemDetails>(404)]
    [ProducesResponseType<ProblemDetails>(422)]
    [ProducesResponseType<ProblemDetails>(429)]
    [ProducesResponseType<ProblemDetails>(502)]
    [ProducesResponseType<ProblemDetails>(503)]
    [ProducesResponseType<ProblemDetails>(504)]
    public async Task<ActionResult<AiChatResponse>> Chat(Guid monitorId, AiChatRequest request, CancellationToken ct)
    {
        var actorId = Guid.Parse(User.FindFirst(AuthClaims.UserId)!.Value);
        try { return await chat.AskAsync(monitorId, actorId, request.Message, ct); }
        catch (AiException ex)
        {
            return Problem(statusCode: ex.StatusCode, title: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
        }
    }
}
