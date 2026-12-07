namespace Wubble.Api.Auth;

public interface IRecaptchaVerifier
{
    Task<bool> IsValidAsync(string token, CancellationToken ct);
}