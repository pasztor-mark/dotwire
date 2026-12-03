using System.Security.Authentication;
using Dotwire.Configuration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using Xunit;

namespace dotwire.Tests;

public class StartupRefusalTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private sealed class Capture : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(Entries);

        public void Dispose()
        {
        }

        private sealed class Logger(List<(LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (entries)
                    entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public void Guard_LogsTheRefusalAtCritical_ThenRethrows()
    {
        var capture = new Capture();
        var loggers = LoggerFactory.Create(b => b.AddProvider(capture));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            StartupRefusal.Guard(loggers, () => throw new InvalidOperationException("Auth:Keys:k is SLH-DSA-SHA2-192s")));

        var (level, message) = Assert.Single(capture.Entries);
        Assert.Equal(LogLevel.Critical, level);
        Assert.Contains(ex.Message, message);
    }

    [Fact]
    public void TlsHandshakeFailure_IsFoundAnywhereInTheChain()
    {
        var wrapped = new InvalidOperationException("outer", new IOException("io", new AuthenticationException("no shared group")));

        Assert.True(StartupRefusal.IsTlsHandshakeFailure(wrapped));
        Assert.False(StartupRefusal.IsTlsHandshakeFailure(new InvalidOperationException("password authentication failed")));
    }

    [Fact]
    public void JwksUrlInConfig_StopsTheApp_PointingToTheUpgradeGuide()
    {
        var app = OfflineApp.Create(factory, configure: b => b.UseSetting("Auth:JwksUrl", "https://host.example/jwks"));

        var ex = Assert.Throws<InvalidOperationException>(() => app.Services);

        Assert.Contains("UPGRADING.md", ex.Message);
    }
}