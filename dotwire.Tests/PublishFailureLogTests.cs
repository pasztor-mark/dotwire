using Dotwire.Nats;
using Microsoft.Extensions.Logging;
using Xunit;

namespace dotwire.Tests;

public class PublishFailureLogTests
{
    private sealed class CaptureLogger : ILogger<PublishFailureLog>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    [Fact]
    public void Failed_LogsOncePerWindowWithCount()
    {
        var logger = new CaptureLogger();
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var log = new PublishFailureLog(logger, time);
        var room = Guid.NewGuid();

        log.Failed(room, new InvalidOperationException("boom"), false);
        time.Advance(TimeSpan.FromSeconds(1));
        log.Failed(room, new InvalidOperationException("boom"), false);
        time.Advance(TimeSpan.FromSeconds(1));
        log.Failed(room, new InvalidOperationException("boom"), true);

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Contains("1 JetStream publishes failed", entry.Message);

        time.Advance(TimeSpan.FromSeconds(11));
        log.Failed(room, new InvalidOperationException("boom"), false);

        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("3 JetStream publishes failed", logger.Entries[1].Message);
        Assert.All(logger.Entries, e => Assert.Null(e.Exception));
    }
}
