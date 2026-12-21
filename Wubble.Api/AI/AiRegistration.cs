using Microsoft.Extensions.AI;

namespace Wubble.Api.AI;

public static class AiRegistration
{
    public static IServiceCollection AddWubbleAi(this IServiceCollection services)
    {
        services.AddOptions<AiOptions>().BindConfiguration(AiOptions.Section).ValidateDataAnnotations()
            .Validate(o => o.HasValidEndpoint(), "AI:BaseUrl must be an HTTPS URL ending in /, without credentials or query.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Model), "AI:Model is required.")
            .Validate(o => o.Provider is "Gemini" or "OpenAICompatible", "AI:Provider must be Gemini or OpenAICompatible.");
        // Lazy: missing AI credentials must not break existing API or build-time OpenAPI generation.
        services.AddHttpClient<IChatClient, OpenAiCompatibleChatClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddScoped<MonitorAnalysisService>();
        services.AddScoped<AiChatService>();
        return services;
    }
}
