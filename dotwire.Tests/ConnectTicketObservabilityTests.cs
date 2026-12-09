using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using Dotwire.Auth;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace dotwire.Tests;

public class ConnectTicketObservabilityTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class CaptureLogger : ILogger<ConnectCredentialLog>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
                Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private static HubConnection Hub(WebApplicationFactory<Program> app, string credential) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/hub/rooms"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    var ws = app.Server.CreateWebSocketClient();
                    ws.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {credential}";
                    return await ws.ConnectAsync(context.Uri, ct);
                };
            })
            .Build();

    private static void AllowTokens(Microsoft.AspNetCore.Hosting.IWebHostBuilder b) =>
        b.UseSetting("Auth:AllowTokenConnects", "true");

    private static MetricCapture Capture(WebApplicationFactory<Program> app) =>
        new(app.Services.GetRequiredService<IMeterFactory>());

    [Fact]
    public void Log_FirstRefusalWritesAtOnce()
    {
        var logger = new CaptureLogger();
        var log = new ConnectCredentialLog(logger, new ManualTimeProvider(DateTimeOffset.UnixEpoch));

        log.TokenRefused();

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("1 connections were refused", entry.Message);
    }

    [Fact]
    public void Log_IsThrottledToOncePerMinute()
    {
        var logger = new CaptureLogger();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var log = new ConnectCredentialLog(logger, time);

        for (var i = 0; i < 5; i++)
            log.TokenRefused();
        time.Advance(TimeSpan.FromSeconds(61));
        log.TokenRefused();

        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("5 connections", logger.Entries[1].Message);
    }

    [Fact]
    public void Log_AcceptedHasItsOwnWindow()
    {
        var logger = new CaptureLogger();
        var log = new ConnectCredentialLog(logger, new ManualTimeProvider(DateTimeOffset.UnixEpoch));

        log.TokenRefused();
        log.TokenAccepted();

        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains(logger.Entries, e => e.Message.Contains("were refused in the last minute"));
        Assert.Contains(logger.Entries, e => e.Message.Contains("authenticated with an access token"));
    }

    [Fact]
    public void Log_TicketRefusalsAreCountedPerReason()
    {
        var logger = new CaptureLogger();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var log = new ConnectCredentialLog(logger, time);

        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);
        log.TicketRefused(ConnectCredentialOutcome.TicketExpired);
        log.TicketRefused(ConnectCredentialOutcome.TicketExpired);
        log.TicketRefused(ConnectCredentialOutcome.TicketReplayed);
        log.TicketRefused(ConnectCredentialOutcome.TicketStoreFull);
        time.Advance(TimeSpan.FromSeconds(59));
        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);
        Assert.Single(logger.Entries);
        time.Advance(TimeSpan.FromSeconds(1));
        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);

        Assert.Equal(2, logger.Entries.Count);
        Assert.All(logger.Entries, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Contains("1 connections were refused", logger.Entries[0].Message);
        Assert.Contains("6 connections were refused", logger.Entries[1].Message);
        Assert.Contains("2 invalid, 2 expired, 1 replayed, 1 refused", logger.Entries[1].Message);
    }

    [Fact]
    public void Log_TicketWindowRestartsAfterEachWarning()
    {
        var logger = new CaptureLogger();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var log = new ConnectCredentialLog(logger, time);

        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);
        time.Advance(TimeSpan.FromSeconds(90));
        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);
        time.Advance(TimeSpan.FromSeconds(30));
        log.TicketRefused(ConnectCredentialOutcome.TicketInvalid);

        Assert.Equal(2, logger.Entries.Count);
    }

    [Fact]
    public async Task Log_InvalidTicketConnectWritesAWarning()
    {
        var logger = new CaptureLogger();
        var app = OfflineApp.Create(factory, new FakeAccessStore(),
            b => b.ConfigureTestServices(s => s.AddSingleton(new ConnectCredentialLog(logger, TimeProvider.System))));

        await using var connection = Hub(app, "dwt1.AAAA");
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));

        var entry = Assert.Single(logger.Entries);
        Assert.Contains("1 invalid", entry.Message);
        Assert.DoesNotContain("dwt1.", entry.Message);
    }

    [Fact]
    public async Task Metric_TicketConnect()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        using var capture = Capture(app);
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        await using var connection = Hub(app, ticket);
        await connection.StartAsync(Ct);

        Assert.Equal(1, capture.Sum("dotwire.auth.connects", ("transport", "hub"), ("credential", "ticket")));
    }

    [Fact]
    public async Task Metric_TokenConnect_WhenAllowed()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), AllowTokens);
        using var capture = Capture(app);

        await using var connection = Hub(app, TestTokens.Mint("u1"));
        await connection.StartAsync(Ct);

        Assert.Equal(1, capture.Sum("dotwire.auth.connects", ("transport", "hub"), ("credential", "token")));
    }

    [Fact]
    public async Task Metric_InvalidTokenIsNotCounted()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), AllowTokens);
        using var capture = Capture(app);

        await using var connection = Hub(app, TestTokens.Mint("u1", ttl: TimeSpan.FromMinutes(-30)));
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));

        Assert.Equal(0, capture.Sum("dotwire.auth.connects"));
    }

    [Fact]
    public async Task Metric_TokenRefused()
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, new FakeAccessStore(), b => b.UseSetting("Dotwire:Sse:Enabled", "false"));
        using var capture = Capture(app);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Mint("u1"));

        await client.GetAsync($"/rooms/{room}/events", HttpCompletionOption.ResponseHeadersRead, Ct);

        Assert.Equal(1,
            capture.Sum("dotwire.rejections", ("transport", "sse"), ("reason", "token_connect_refused"), ("operation", "connect")));
    }

    [Fact]
    public async Task Metric_TicketReplayed()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        using var capture = Capture(app);
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        await using var first = Hub(app, ticket);
        await first.StartAsync(Ct);
        await using var second = Hub(app, ticket);
        await Assert.ThrowsAnyAsync<Exception>(() => second.StartAsync(Ct));

        Assert.Equal(1,
            capture.Sum("dotwire.rejections", ("transport", "hub"), ("reason", "ticket_replayed"), ("operation", "connect")));
    }

    [Fact]
    public async Task Metric_TicketInvalid()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        using var capture = Capture(app);

        await using var connection = Hub(app, "dwt1.AAAA");
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));

        Assert.Equal(1,
            capture.Sum("dotwire.rejections", ("transport", "hub"), ("reason", "ticket_invalid"), ("operation", "connect")));
    }

    [Fact]
    public async Task Metrics_CarryOnlyTheDocumentedTags()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), AllowTokens);
        using var listener = new MeterListener();
        var tagSets = new List<string[]>();
        var scope = app.Services.GetRequiredService<IMeterFactory>();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dotwire.auth.connects" && ReferenceEquals(instrument.Meter.Scope, scope))
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var keys = new List<string>();
            foreach (var tag in tags)
                keys.Add(tag.Key);
            lock (tagSets)
                tagSets.Add([.. keys.Order()]);
        });
        listener.Start();

        await using var withToken = Hub(app, TestTokens.Mint("u1"));
        await withToken.StartAsync(Ct);
        await using var withTicket = Hub(app, await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct));
        await withTicket.StartAsync(Ct);

        Assert.Equal(2, tagSets.Count);
        Assert.All(tagSets, keys => Assert.Equal(["credential", "transport"], keys));
    }
}
