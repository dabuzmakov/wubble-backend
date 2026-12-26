using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Wubble.Api.Email;
using Wubble.Api.Monitoring;
using Wubble.Api.Auth;

namespace Wubble.MonitoringChecks;

internal sealed class ApiFactory(string connection) : WebApplicationFactory<Wubble.Api.Auth.AuthController>
{
    public FakeExecutor Executor { get; } = new();
    public FakeMailSender Mail { get; } = new();
    public ConcurrentQueue<string> TelegramMessages { get; } = new();
    public bool TelegramFails { get; set; }
    public const string WebhookSecret = "wubble-telegram-tests-only-0123456789";
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = connection,
            ["Auth:FrontendBaseUrl"] = "https://frontend.example.test",
            ["Jwt:SigningKey"] = "wubble-integration-tests-only-64-byte-key-01234567890123456789012345",
            ["Recaptcha:SecretKey"] = "wubble-integration-tests-only",
            ["Monitoring:SchedulerEnabled"] = "false",
            ["Telegram:BotToken"] = "test-token",
            ["Telegram:BotUsername"] = "wubble_test_bot",
            ["Telegram:WebhookSecret"] = WebhookSecret,
            ["Logging:LogLevel:Default"] = "Warning",
        }));
        builder.ConfigureServices(services =>
        {
            foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService)
                && (s.ImplementationType == typeof(MonitoringScheduler) || s.ImplementationType == typeof(IncidentNotificationWorker)
                    || s.ImplementationType == typeof(ResultCleanupWorker))).ToArray())
            {
                services.Remove(service);
            }

            services.RemoveAll<ICheckExecutor>();
            services.AddSingleton<ICheckExecutor>(Executor);
            services.RemoveAll<IMailSender>();
            services.AddSingleton<IMailSender>(Mail);
            services.AddHttpClient<TelegramSender>().ConfigurePrimaryHttpMessageHandler(() => new StubHandler(async (request, ct) =>
            {
                if (request.RequestUri?.AbsolutePath != "/bottest-token/sendMessage" || request.Method != HttpMethod.Post)
                    throw new InvalidOperationException("Unexpected Telegram request");
                if (TelegramFails) return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":false}") };
                TelegramMessages.Enqueue(await request.Content!.ReadAsStringAsync(ct));
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
            }));
            services.RemoveAll<IRecaptchaVerifier>();
            services.AddSingleton<IRecaptchaVerifier, FakeRecaptchaVerifier>();
        });
    }
}

internal sealed class FakeExecutor : ICheckExecutor
{
    public ProbeResult Next { get; set; } = new(CheckOutcome.Up, 200, 12);
    public int Calls;
    public ConcurrentQueue<Guid> Executed { get; } = new();
    public TaskCompletionSource? Started
    {
        get; set;
    }
    public TaskCompletionSource? Release
    {
        get; set;
    }
    public async Task<ProbeResult> ExecuteAsync(Check check, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        Executed.Enqueue(check.Id);
        Started?.TrySetResult();
        if (Release is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        return Next;
    }
}

internal sealed class FakeMailSender : IMailSender
{
    public ConcurrentQueue<OutgoingEmail> Sent { get; } = new();
    public bool Fail
    {
        get; set;
    }
    public async Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        if (Fail)
        {
            throw new IOException("Simulated SMTP failure");
        }

        if (int.TryParse(Environment.GetEnvironmentVariable("WUBBLE_MAILPIT_PORT"), out var port)
            && email.Subject.StartsWith("Wubble:"))
        {
            var smtp = new SmtpMailSender(Microsoft.Extensions.Options.Options.Create(new EmailOptions
            {
                Host = "127.0.0.1", Port = port, Security = MailKit.Security.SecureSocketOptions.None
            }));
            await smtp.SendAsync(email, ct);
        }
        Sent.Enqueue(email);
    }
}
internal sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => send(request, ct);
}


internal sealed class FakeRecaptchaVerifier : IRecaptchaVerifier
{
    public Task<bool> IsValidAsync(string token, CancellationToken ct)
    {
        return Task.FromResult(token == "test-recaptcha-token");
    }
}
