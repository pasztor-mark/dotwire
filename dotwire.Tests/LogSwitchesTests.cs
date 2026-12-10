using Dotwire.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace dotwire.Tests;

public class LogSwitchesTests
{
    private sealed class CaptureProvider(List<LogLevel> seen) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(seen);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(List<LogLevel> seen) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (seen) seen.Add(logLevel);
            }
        }
    }

    private static List<LogLevel> Emit(bool disableDebug, bool disableAll)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Information",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Warning",
            })
            .Build();
        var seen = new List<LogLevel>();
        using var provider = new ServiceCollection()
            .AddLogging(b =>
            {
                b.AddConfiguration(config.GetSection("Logging"));
                LogSwitches.Apply(b, new DotwireOptions { DisableDebugLogging = disableDebug, DisableAllLogging = disableAll }, config);
                b.AddProvider(new CaptureProvider(seen));
            })
            .BuildServiceProvider();

        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Dotwire.Test");
        logger.LogTrace("t");
        logger.LogDebug("d");
        logger.LogInformation("i");
        logger.LogWarning("w");
        logger.LogError("e");
        logger.LogCritical("c");
        return seen;
    }

    [Fact]
    public void Defaults_KeepConfiguredLevels()
    {
        Assert.Equal([LogLevel.Information, LogLevel.Warning, LogLevel.Error, LogLevel.Critical], Emit(false, false));
    }

    [Fact]
    public void DisableDebugLogging_KeepsWarningAndAbove()
    {
        Assert.Equal([LogLevel.Warning, LogLevel.Error, LogLevel.Critical], Emit(true, false));
    }

    [Fact]
    public void DisableAllLogging_EmitsNothing()
    {
        Assert.Empty(Emit(false, true));
    }

    [Fact]
    public void DisableAllLogging_WinsOverDisableDebugLogging()
    {
        Assert.Empty(Emit(true, true));
    }

    [Fact]
    public void HubDispatcherCategory_IsSilentByDefault() =>
        Assert.False(Enabled(LogSwitches.HubDispatcherCategory, LogLevel.Critical));

    [Fact]
    public void HubDispatcherCategory_IsLeftAloneWhenTheOperatorSetsIt() =>
        Assert.True(Enabled(LogSwitches.HubDispatcherCategory, LogLevel.Error,
            ($"Logging:LogLevel:{LogSwitches.HubDispatcherCategory}", "Error")));

    private static bool Enabled(string category, LogLevel level, params (string Key, string Value)[] settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value))
            .Build();
        using var provider = new ServiceCollection()
            .AddLogging(b =>
            {
                b.AddConfiguration(config.GetSection("Logging"));
                b.AddConsole();
                LogSwitches.Apply(b, new DotwireOptions(), config);
            })
            .BuildServiceProvider();

        return provider.GetRequiredService<ILoggerFactory>().CreateLogger(category).IsEnabled(level);
    }

    [Fact]
    public void AspNetCore_DefaultsToWarning_WhenNotConfigured()
    {
        Assert.False(Enabled("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Information));
        Assert.True(Enabled("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Warning));
        Assert.True(Enabled("Dotwire.Test", LogLevel.Information));
    }

    [Fact]
    public void AspNetCore_ConfiguredLevelWins()
    {
        Assert.True(Enabled("Microsoft.AspNetCore.Routing.EndpointMiddleware", LogLevel.Information,
            ("Logging:LogLevel:Microsoft.AspNetCore", "Information")));
    }

    [Theory]
    [InlineData("Logging:LogLevel:Default", "Trace")]
    [InlineData("Logging:LogLevel:Microsoft.AspNetCore", "Information")]
    [InlineData("Logging:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics", "Information")]
    [InlineData("Logging:Console:LogLevel:Default", "Trace")]
    [InlineData("Logging:Console:LogLevel:Microsoft.AspNetCore.Hosting.Diagnostics", "Information")]
    public void RequestUrlLogs_StayOff_WhateverIsConfigured(string key, string value)
    {
        Assert.False(Enabled(LogSwitches.RequestUrlCategory, LogLevel.Information, (key, value)));
        Assert.True(Enabled(LogSwitches.RequestUrlCategory, LogLevel.Warning, (key, value)));
    }

    [Fact]
    public void Defaults_BothFlagsOff()
    {
        var options = new DotwireOptions();

        Assert.False(options.DisableDebugLogging);
        Assert.False(options.DisableAllLogging);
    }
}
