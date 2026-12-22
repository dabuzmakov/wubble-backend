using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Wubble.Api.AI;

/// <summary>
/// Small text/tool adapter for the documented Chat Completions wire format.
/// Keeps the original assistant JSON, including Gemini extra_content thought signatures,
/// when sending tool results. The business layer only uses IChatClient.
/// </summary>
public sealed class OpenAiCompatibleChatClient(HttpClient http, IOptions<AiOptions> options) : IChatClient
{
    private readonly AiOptions settings = options.Value;
    private const int MaxResponseBytes = 512 * 1024;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new AiException(503, "ai_not_configured", "AI пока не настроен.");
        var wireMessages = new JsonArray();
        foreach (var message in messages)
        {
            // Return the entire tool call unchanged. Do not synthesize/drop Gemini signatures.
            if (message.Role == ChatRole.Assistant && message.RawRepresentation is JsonElement raw)
            {
                wireMessages.Add(JsonNode.Parse(raw.GetRawText()));
                continue;
            }
            if (message.Role == ChatRole.Tool)
            {
                foreach (var result in message.Contents.OfType<FunctionResultContent>())
                    wireMessages.Add(new JsonObject
                    {
                        ["role"] = "tool", ["tool_call_id"] = result.CallId,
                        ["content"] = JsonSerializer.Serialize(result.Result, AiChatService.Json)
                    });
                continue;
            }
            wireMessages.Add(new JsonObject { ["role"] = message.Role.Value, ["content"] = message.Text });
        }
        var body = new JsonObject
        {
            ["model"] = settings.Model, ["messages"] = wireMessages,
            ["max_tokens"] = options?.MaxOutputTokens ?? settings.MaxOutputTokens, ["stream"] = false
        };
        if (options?.Tools is { Count: > 0 } tools)
        {
            var declarations = new JsonArray();
            foreach (var tool in tools.OfType<AIFunction>())
                declarations.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name, ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.JsonSchema.GetRawText())
                    }
                });
            body["tools"] = declarations;
            body["tool_choice"] = options.ToolMode is NoneChatToolMode ? "none" : "auto";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(settings.BaseUrl), "chat/completions"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        request.Content = JsonContent.Create(body);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
                throw new AiException(429, "ai_provider_rate_limit", "Провайдер AI ограничил запросы. Попробуйте позже.");
            if ((int)response.StatusCode >= 500)
                throw new AiException(503, "ai_provider_unavailable", "Провайдер AI временно недоступен.");
            if (!response.IsSuccessStatusCode)
                throw new AiException(502, "ai_provider_error", "Провайдер AI не смог обработать запрос. Проверьте конфигурацию AI.");
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw InvalidResponse();
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (data.Length + read > MaxResponseBytes) throw InvalidResponse();
                data.Write(buffer, 0, read);
            }
            using var document = JsonDocument.Parse(data.ToArray());
            var choice = document.RootElement.GetProperty("choices")[0];
            var messageJson = choice.GetProperty("message");
            var answer = new ChatMessage(ChatRole.Assistant, (string?)null) { RawRepresentation = messageJson.Clone() };
            if (messageJson.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String)
                answer.Contents.Add(new TextContent(text.GetString()!));
            if (messageJson.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                // Reject a batch exceeding the entire question budget before executing anything.
                if (calls.GetArrayLength() > settings.MaxToolCalls)
                    throw new AiException(422, "ai_tool_limit", "Достигнут лимит функций. Уточните вопрос.");
                foreach (var call in calls.EnumerateArray())
                {
                    var function = call.GetProperty("function");
                    var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                        function.GetProperty("arguments").GetString()!, AiChatService.Json) ?? [];
                    answer.Contents.Add(new FunctionCallContent(call.GetProperty("id").GetString()!,
                        function.GetProperty("name").GetString()!, arguments));
                }
            }
            var finish = choice.GetProperty("finish_reason").GetString();
            return new ChatResponse(answer)
            {
                ModelId = settings.Model,
                FinishReason = finish == "length" ? ChatFinishReason.Length
                    : finish == "tool_calls" ? ChatFinishReason.ToolCalls : ChatFinishReason.Stop
            };
        }
        catch (HttpRequestException) { throw new AiException(503, "ai_provider_unavailable", "Не удалось связаться с провайдером AI."); }
        catch (IOException) { throw new AiException(503, "ai_provider_unavailable", "Соединение с провайдером AI прервано."); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        { throw InvalidResponse(); }
    }

    private static AiException InvalidResponse() => new(502, "ai_invalid_response", "Провайдер AI вернул некорректный ответ.");

    // This application deliberately uses independent, non-streaming questions.
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Streaming is not supported by this text/tool adapter.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() => http.Dispose();
}
