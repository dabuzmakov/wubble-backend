using System.ComponentModel.DataAnnotations;

namespace Wubble.Api.AI;

public sealed class AiOptions
{
    public const string Section = "AI";
    public string Provider { get; init; } = "Gemini";
    public string BaseUrl { get; init; } = "https://generativelanguage.googleapis.com/v1beta/openai/";
    public string Model { get; init; } = "gemini-3.5-flash-lite";
    public string ApiKey { get; init; } = "";
    [Range(1, 4000)] public int MaxMessageLength { get; init; } = 2000;
    [Range(1, 30)] public int MaxAnalysisDays { get; init; } = 30;
    [Range(1, 100)] public int MaxResults { get; init; } = 50;
    [Range(1, 100)] public int MaxIncidents { get; init; } = 50;
    [Range(1, 200)] public int MaxFailureGroups { get; init; } = 100;
    [Range(1, 12)] public int MaxToolCalls { get; init; } = 6;
    [Range(1, 12)] public int MaxIterations { get; init; } = 6;
    [Range(1024, 131072)] public int MaxToolResultBytes { get; init; } = 65536;
    [Range(256, 4096)] public int MaxOutputTokens { get; init; } = 1500;
    [Range(10, 180)] public int TimeoutSeconds { get; init; } = 60;
    [Range(1, 60)] public int RequestsPerMinute { get; init; } = 10;

    public bool HasValidEndpoint() => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
        && uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0
        && uri.Fragment.Length == 0 && BaseUrl.EndsWith('/');
}

public sealed class AiChatRequest
{
    [MaxLength(128)] public string? TimeZone { get; init; }
    public Guid? CheckId { get; init; }
    [Required, StringLength(4000, MinimumLength = 1)]
    public string Message { get; init; } = "";
}

public sealed record AiChatResponse(string Answer);

// Only fixed, safe messages cross the HTTP/tool boundary. Never wrap provider response bodies.
public sealed class AiException(int statusCode, string code, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
}

public sealed class AnalysisInputException(string message) : Exception(message);
