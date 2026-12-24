using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wubble.Api.AI;
using Wubble.Api.Monitoring;

namespace Wubble.AiChecks;

internal sealed class ApiFactory(string connection, bool live = false, int rateLimit = 60, int resultBytes = 65536)
    : WebApplicationFactory<AiController>
{
    public ScriptedHandler Handler { get; } = new();
    public HashSet<string> LiveTools { get; } = [];
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            if (live) config.AddUserSecrets<AiController>();
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = connection,
                ["Jwt:SigningKey"] = "wubble-ai-tests-only-64-byte-key-012345678901234567890123456789012345",
                ["Recaptcha:SecretKey"] = "test-only",
                ["Monitoring:SchedulerEnabled"] = "false",
                ["AI:MaxResults"] = live ? "50" : "2",
                ["AI:MaxIncidents"] = live ? "50" : "1",
                ["AI:MaxFailureGroups"] = live ? "100" : "1",
                ["AI:MaxToolCalls"] = live ? "6" : "2",
                ["AI:MaxIterations"] = "4",
                ["AI:MaxToolResultBytes"] = resultBytes.ToString(),
                ["AI:TimeoutSeconds"] = live ? "60" : "10",
                ["AI:RequestsPerMinute"] = rateLimit.ToString(),
                ["Logging:LogLevel:Default"] = "None",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "None"
            });
            if (!live) config.AddInMemoryCollection(new Dictionary<string, string?> { ["AI:ApiKey"] = "test-only" });
        });
        builder.ConfigureServices(services =>
        {
            foreach (var descriptor in services.Where(s => s.ServiceType == typeof(IHostedService)
                && (s.ImplementationType == typeof(MonitoringScheduler) || s.ImplementationType == typeof(IncidentNotificationWorker)
                    || s.ImplementationType == typeof(ResultCleanupWorker))).ToArray())
                services.Remove(descriptor);
            if (live)
            {
                services.AddHttpClient<IChatClient, OpenAiCompatibleChatClient>()
                    .AddHttpMessageHandler(() => new ToolObserver(LiveTools));
            }
            else
            {
                services.RemoveAll<IChatClient>();
                services.AddScoped<IChatClient>(sp => new OpenAiCompatibleChatClient(
                    new HttpClient(Handler, disposeHandler: false), sp.GetRequiredService<IOptions<AiOptions>>()));
            }
        });
    }
}

// Record only successful tool round trips, without retaining credentials or conversation text.
internal sealed class ToolObserver(HashSet<string> tools) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        var calls = new Dictionary<string, string>();
        foreach (var message in body["messages"]!.AsArray())
        {
            if (message?["tool_calls"] is JsonArray functions)
                foreach (var call in functions)
                    calls[call!["id"]!.GetValue<string>()] = call["function"]!["name"]!.GetValue<string>();
            if (message?["tool_call_id"] is JsonNode id && calls.TryGetValue(id.GetValue<string>(), out var name)
                && JsonNode.Parse(message["content"]!.GetValue<string>()) is JsonObject result && !result.ContainsKey("error"))
                tools.Add(name);
        }
        return await base.SendAsync(request, ct);
    }
}

internal sealed class ScriptedHandler : HttpMessageHandler
{
    public Queue<Func<JsonNode, CancellationToken, Task<HttpResponseMessage>>> Steps { get; } = new();
    public List<JsonNode> Requests { get; } = [];
    public void Reply(JsonNode body) => Steps.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") }));
    public void Status(int code) => Steps.Enqueue((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)code)
        { Content = new StringContent("provider-private-details-must-not-escape") }));
    public void Reset() { Steps.Clear(); Requests.Clear(); }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        Requests.Add(body);
        if (Steps.Count == 0) throw new InvalidOperationException("Unexpected provider request.");
        return await Steps.Dequeue()(body, ct);
    }
    public static JsonNode Text(string text) => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["finish_reason"] = "stop", ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = text }
        })
    };
    public static JsonNode Tool(string name, object arguments, string id = "call_1") => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["finish_reason"] = "tool_calls", ["message"] = new JsonObject
            {
                ["role"] = "assistant", ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = id, ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name, ["arguments"] = System.Text.Json.JsonSerializer.Serialize(arguments) },
                    ["extra_content"] = new JsonObject { ["google"] = new JsonObject { ["thought_signature"] = "opaque-test-signature" } }
                })
            }
        })
    };
}
