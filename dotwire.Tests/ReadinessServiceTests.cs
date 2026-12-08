using Dotwire.Data;
using Dotwire.Readiness;
using Microsoft.Extensions.Logging;
using Xunit;

namespace dotwire.Tests;

public sealed class ReadinessServiceTests
{
    private sealed class CaptureLogger : ILogger<ReadinessService>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    [Fact]
    public async Task LogsOnceOnTransition_WithoutConnectionString()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var source = PostgresDataSources.CreateProbe(
            "Host=127.0.0.1;Port=1;Database=d;Username=u;Password=SECRET-pw", PostgresDataSources.ProbeRead);
        var state = new ReadinessState(TimeProvider.System);
        var logger = new CaptureLogger();
        var service = new ReadinessService(state,
            [new ReadinessCheck(ReadinessChecks.PostgresRead, c => ReadinessChecks.PostgresAsync(source, c))], logger);

        await service.RunRoundAsync(ct);
        await service.RunRoundAsync(ct);
        
        Assert.False(state.IsReady);
        var line = Assert.Single(logger.Lines);
        Assert.StartsWith("Readiness: not ready (postgres-read: ", line);
        Assert.DoesNotContain("Password=", line);
        Assert.DoesNotContain("SECRET-pw", line);
    }
    
    [Fact]
    public async Task LogsReady_AfterRecovery()
    {
        var ct = TestContext.Current.CancellationToken;
        var failing = true;
        var logger = new CaptureLogger();
        var service = new ReadinessService(new ReadinessState(TimeProvider.System),
            [new ReadinessCheck(ReadinessChecks.Nats, _ => Task.FromResult<string?>(failing ? "Reconnecting" : null))],
            logger);

        await service.RunRoundAsync(ct);
        failing = false;
        await service.RunRoundAsync(ct);

        Assert.Equal(new[] { "Readiness: not ready (nats: Reconnecting)", "Readiness: ready" }, logger.Lines);
    }

}