using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Wubble.Api.AI;

public sealed class AiChatService(IChatClient client, MonitorAnalysisService analysis,
    IOptions<AiOptions> options, TimeProvider time)
{
    private readonly AiOptions limits = options.Value;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public async Task<AiChatResponse> AskAsync(Guid monitorId, Guid actorId, AiChatRequest request, CancellationToken ct)
    {
        var message = request.Message;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZone ?? "UTC", out var zone))
            throw new AiException(400, "invalid_time_zone", "Укажите часовой пояс, например Asia/Yekaterinburg.");
        if (string.IsNullOrWhiteSpace(message) || message.Length > limits.MaxMessageLength)
            throw new AiException(400, "validation_error", $"Сообщение должно содержать от 1 до {limits.MaxMessageLength} символов.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(limits.TimeoutSeconds));
        try
        {
            if (!await analysis.CanViewAsync(monitorId, actorId, deadline.Token))
                throw new AiException(404, "not_found", "Монитор не найден.");
            if (request.CheckId is Guid selected && !await analysis.HasCheckAsync(monitorId, selected, deadline.Token))
                throw new AiException(404, "not_found", "Проверка не найдена в этом мониторе.");

            // Per-question closure: IDs, DbContext, counter and tools are never shared across requests.
            var calls = 0;
            DateTimeOffset? earliest = null, latest = null;
            AiException? toolFailure = null;
            var pipeline = client.AsBuilder().UseFunctionInvocation(configure: invoking =>
            {
                invoking.AllowConcurrentInvocation = false; // EF DbContext is not thread-safe.
                invoking.IncludeDetailedErrors = false;
                invoking.MaximumIterationsPerRequest = limits.MaxIterations;
                invoking.FunctionInvoker = async (context, token) =>
                {
                    if (++calls > limits.MaxToolCalls)
                    {
                        context.Terminate = true;
                        toolFailure = new AiException(422, "ai_tool_limit", "Достигнут лимит функций. Уточните вопрос.");
                        return new { error = "tool_limit" };
                    }
                    try
                    {
                        var properties = context.Function.JsonSchema.GetProperty("properties");
                        if (context.Arguments.Keys.Any(key => !properties.TryGetProperty(key, out _)))
                            throw new AnalysisInputException("Only the declared function arguments are allowed.");
                        var dates = new Dictionary<string, DateTimeOffset>();
                        foreach (var key in new[] { "from", "to" })
                        {
                            context.Arguments.TryGetValue(key, out var value);
                            var date = value switch
                            {
                                JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
                                string text => text,
                                DateTimeOffset timestamp => timestamp.ToString("O"),
                                _ => null
                            };
                            if (date is null || !System.Text.RegularExpressions.Regex.IsMatch(date, @"(Z|[+-]\d{2}:\d{2})$"))
                                throw new AnalysisInputException("from and to must be ISO 8601 timestamps with Z or an explicit UTC offset.");
                            if (!DateTimeOffset.TryParse(date, System.Globalization.CultureInfo.InvariantCulture,
                                    System.Globalization.DateTimeStyles.None, out var parsed))
                                throw new AnalysisInputException("Invalid timestamp.");
                            dates[key] = parsed.ToUniversalTime();
                        }
                        var comparison = context.Function.Name == "CompareCheckPerformance";
                        var period = analysis.ValidatePeriod(dates["from"], dates["to"], comparison);
                        var start = comparison ? period.From - (period.To - period.From) : period.From;
                        var nextEarliest = earliest is { } first && first < start ? first : start;
                        var nextLatest = latest is { } last && last > period.To ? last : period.To;
                        if ((nextLatest - nextEarliest).TotalDays > limits.MaxAnalysisDays)
                            throw new AnalysisInputException("The combined analysis window for one question exceeds the allowed period.");
                        earliest = nextEarliest;
                        latest = nextLatest;
                        var raw = await context.Function.InvokeAsync(context.Arguments, token);
                        var result = AiPrompts.Localize(raw, zone);
                        var json = JsonSerializer.SerializeToUtf8Bytes(result, Json);
                        if (json.Length > limits.MaxToolResultBytes)
                            return new { error = "result_too_large", message = "Narrow the period or select one check. No data returned." };
                        return result;
                    }
                    catch (AnalysisInputException ex) { return new { error = "invalid_arguments", message = ex.Message }; }
                    catch (Exception ex) when (ex is ArgumentException or JsonException or FormatException)
                    { return new { error = "invalid_arguments", message = "Use declared arguments, valid checkId and ISO 8601 dates with UTC offset." }; }
                    catch (OperationCanceledException) { throw; }
                    catch (AiException ex) { toolFailure = ex; context.Terminate = true; return new { error = "not_available" }; }
                    catch (Exception)
                    {
                        toolFailure = new AiException(503, "ai_analysis_unavailable", "Данные мониторинга временно недоступны.");
                        context.Terminate = true;
                        return new { error = "analysis_unavailable" };
                    }
                };
            }).Build();
            // The DI container owns the base client. Do not dispose this per-request wrapper (it cascades).
            var response = await pipeline.GetResponseAsync(
                [new(ChatRole.System, AiPrompts.System(time.GetUtcNow(), limits, zone, request.CheckId)), new(ChatRole.User, message)],
                new ChatOptions { Tools = CreateTools(monitorId, actorId), MaxOutputTokens = limits.MaxOutputTokens }, deadline.Token);
            if (toolFailure is not null) throw toolFailure;
            var last = response.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
            if (last is null || last.Contents.OfType<FunctionCallContent>().Any()
                || string.IsNullOrWhiteSpace(last.Text) || response.FinishReason == ChatFinishReason.Length)
                throw new AiException(502, "ai_incomplete_response", "Не удалось завершить ответ. Уточните вопрос и повторите запрос.");
            return new(last.Text);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new AiException(504, "ai_timeout", "Время ожидания AI истекло. Попробуйте ещё раз."); }
    }

    private List<AITool> CreateTools(Guid monitorId, Guid actorId) =>
    [
        AIFunctionFactory.Create((DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetMonitorSummary(monitorId, actorId, from, to, ct), "GetMonitorSummary",
            "Summary, current check states, run statistics and incident counts for [from,to). Dates: ISO 8601 UTC."),
        AIFunctionFactory.Create((DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetCheckStatistics(monitorId, actorId, from, to, ct), "GetCheckStatistics",
            "All check IDs/names, success and failure counts, latency and grouped HTTP/error codes for [from,to)."),
        AIFunctionFactory.Create((DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetIncidents(monitorId, actorId, from, to, ct), "GetIncidents",
            "Incidents overlapping [from,to), observed and clipped durations; limited list with full counts."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.CompareCheckPerformance(monitorId, actorId, checkId, from, to, ct), "CompareCheckPerformance",
            "Compare one check in [from,to) to the preceding equally long period. Both periods together must fit the analysis limit."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetCheckResults(monitorId, actorId, checkId, from, to, ct), "GetCheckResults",
            "Latest bounded sample of runs of one check in [from,to), with HTTP status, duration, error code/message. Reports truncation."),
        AIFunctionFactory.Create((DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetSchedule(monitorId, actorId, from, to, ct), "GetSchedule",
            "Current names, IDs, schedule, pause, thresholds, HTTP method, timeouts and next run. Dates specify the question window."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetCheckIncidents(monitorId, actorId, checkId, from, to, ct), "GetCheckIncidents",
            "Incidents for one check, including full counts and clipped durations."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetSlowestRuns(monitorId, actorId, checkId, from, to, ct), "GetSlowestRuns",
            "Slowest measured attempts of one check ordered by response time, excluding internal errors."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetFailures(monitorId, actorId, checkId, from, to, ct), "GetFailures",
            "Latest unsuccessful runs and execution errors, including HTTP status and error codes."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetHttpDistribution(monitorId, actorId, checkId, from, to, ct), "GetHttpDistribution",
            "Count all responses grouped by HTTP status and outcome, including missing HTTP codes."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetTriggerStatistics(monitorId, actorId, checkId, from, to, ct), "GetTriggerStatistics",
            "Compare manual and scheduled runs, counts, failures and mean latency."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetTimeline(monitorId, actorId, checkId, from, to, ct), "GetTimeline",
            "Trend of runs, failures, latency and errors in hourly UTC buckets for up to 48 hours, otherwise daily UTC buckets."),
        AIFunctionFactory.Create((Guid checkId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            analysis.GetIncidentTotals(monitorId, actorId, checkId, from, to, ct), "GetIncidentTotals",
            "Total and longest observed downtime within window, incident count and recovery count for one check.")
    ];
}
