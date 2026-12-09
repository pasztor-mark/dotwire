using Dotwire.Api;
using Dotwire.Configuration;
using Dotwire.Nats;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream.Models;
using Xunit;

namespace dotwire.Tests;

public class GroupCommitWiringTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void OfflineApp_ResolvesBothCommitters()
    {
        var services = OfflineApp.Create(factory).Services;

        var rooms = services.GetRequiredKeyedService<JetStreamGroupCommitter>(JetStreamGroupCommitter.Rooms);
        var accessLog = services.GetRequiredKeyedService<JetStreamGroupCommitter>(JetStreamGroupCommitter.AccessLog);

        Assert.NotSame(rooms, accessLog);
        Assert.NotNull(services.GetRequiredService<MessageSend>());
        Assert.NotNull(services.GetRequiredService<AccessLogPublisher>());
    }

    [Fact]
    public async Task AccessLogDrain_AfterStop_PublishesThroughAnEnabledCommitter()
    {
        var (nats, js, recorder) = JetStreamFakes.Create();
        recorder.Js = (_, n, _) => new(new PubAckResponse { Stream = "ACCESS", Seq = (ulong)n });
        var natsOptions = new NatsOptions { Enabled = true };
        var metrics = TestMetrics.Create().Metrics;
        var committer = new JetStreamGroupCommitter(
            nats, js, metrics, NullLogger.Instance, true, JetStreamGroupCommitter.AccessLog, TimeSpan.FromSeconds(5));
        var publisher = new StoppedAccessLogPublisher(committer, natsOptions, metrics);
        var windows = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var window in windows)
            publisher.RecordClose(new AccessEvent(
                AccessEvents.Closed, DateTimeOffset.UtcNow, Guid.NewGuid(), "u1", null, "member", AccessEvents.Hub,
                window, null, AccessEvents.Left));

        await publisher.DrainAfterStopAsync();

        await recorder.WaitForJsCallsAsync(3);
        var calls = recorder.Calls;
        Assert.Equal(3, calls.Length);
        Assert.All(calls, c => Assert.Equal(natsOptions.AccessLogSubject, c.Subject));
        Assert.Equal(
            windows.Select(w => $"{w}.closed").Order(),
            calls.Select(c => c.Header("Nats-Msg-Id")!).Order());
    }

    private sealed class StoppedAccessLogPublisher(JetStreamGroupCommitter committer, NatsOptions natsOptions, DotwireMetrics metrics)
        : AccessLogPublisher(
            committer,
            Options.Create(natsOptions),
            Options.Create(new AccessLogOptions { Enabled = true }),
            metrics,
            NullLogger<AccessLogPublisher>.Instance)
    {
        public Task DrainAfterStopAsync() => ExecuteAsync(new CancellationToken(true));
    }
}
