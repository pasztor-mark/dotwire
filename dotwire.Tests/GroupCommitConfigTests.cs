using System.Reflection;
using Dotwire.Configuration;
using Dotwire.Nats;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace dotwire.Tests;

public class GroupCommitConfigTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public class EchoStream : DispatchProxy
    {
        public StreamInfo Info = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == "get_Info" ? Info : throw new NotSupportedException(targetMethod.Name);
    }

    public class CaptureJs : DispatchProxy
    {
        public readonly Dictionary<string, StreamConfig> Streams = [];
        public string[] DropsAtomicOn = [];
        public int StreamCalls;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod!.Name)
            {
                case "CreateOrUpdateStreamAsync":
                    var config = (StreamConfig)args![0]!;
                    Streams[config.Name!] = config;
                    StreamCalls++;
                    var stream = DispatchProxy.Create<INatsJSStream, EchoStream>();
                    ((EchoStream)(object)stream).Info = new StreamInfo
                    {
                        Config = config with { AllowAtomicPublish = config.AllowAtomicPublish && !DropsAtomicOn.Contains(config.Name) },
                        Created = DateTimeOffset.UtcNow,
                        State = new StreamState(),
                    };
                    return new ValueTask<INatsJSStream>(stream);
                case "CreateOrUpdateConsumerAsync":
                    return new ValueTask<INatsJSConsumer>((INatsJSConsumer)null!);
                default:
                    throw new NotSupportedException(targetMethod.Name);
            }
        }
    }

    [Fact]
    public void GroupCommit_IsOffByDefault() =>
        Assert.False(new NatsOptions().GroupCommit.Enabled);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provisioner_SetsAllowAtomic_OnRoomsAndAccessLogOnly(bool enabled)
    {
        var js = DispatchProxy.Create<INatsJSContext, CaptureJs>();
        var options = new NatsOptions { GroupCommit = new GroupCommitSection { Enabled = enabled } };

        await JetStreamProvisioner.ProvisionAsync(js, options, NullLogger.Instance, Ct, null, new AccessLogOptions { Enabled = true });

        var streams = ((CaptureJs)(object)js).Streams;
        Assert.Equal(enabled, streams["ROOMS"].AllowAtomicPublish);
        Assert.Equal(enabled, streams["ACCESS"].AllowAtomicPublish);
        Assert.False(streams["AUDIT"].AllowAtomicPublish);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provisioner_RefusesToStart_WhenTheServerDropsAllowAtomicOnRooms(bool accessLog)
    {
        var js = DispatchProxy.Create<INatsJSContext, CaptureJs>();
        var capture = (CaptureJs)(object)js;
        capture.DropsAtomicOn = ["ROOMS", "ACCESS"];
        var options = new NatsOptions { GroupCommit = new GroupCommitSection { Enabled = true } };

        var ex = await Assert.ThrowsAsync<StartupRefusedException>(() =>
            JetStreamProvisioner.ProvisionAsync(js, options, NullLogger.Instance, Ct, null, new AccessLogOptions { Enabled = accessLog }));

        Assert.Contains("ROOMS", ex.Message);
        Assert.Contains("atomic batch publish", ex.Message);
        Assert.Contains("2.15.3", ex.Message);
        Assert.Equal(1, capture.StreamCalls);
    }

    [Fact]
    public async Task Provisioner_RefusesToStart_WhenTheServerDropsAllowAtomicOnAccess()
    {
        var js = DispatchProxy.Create<INatsJSContext, CaptureJs>();
        var capture = (CaptureJs)(object)js;
        capture.DropsAtomicOn = ["ACCESS"];
        var options = new NatsOptions { GroupCommit = new GroupCommitSection { Enabled = true } };

        var ex = await Assert.ThrowsAsync<StartupRefusedException>(() =>
            JetStreamProvisioner.ProvisionAsync(js, options, NullLogger.Instance, Ct, null, new AccessLogOptions { Enabled = true }));

        Assert.Contains("ACCESS", ex.Message);
        Assert.Equal(3, capture.StreamCalls);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Provisioner_Proceeds_WhenAllowAtomicIsEchoed_OrGroupCommitIsOff(bool enabled, bool drops)
    {
        var js = DispatchProxy.Create<INatsJSContext, CaptureJs>();
        var capture = (CaptureJs)(object)js;
        capture.DropsAtomicOn = drops ? ["ROOMS", "ACCESS"] : [];
        var options = new NatsOptions { GroupCommit = new GroupCommitSection { Enabled = enabled } };

        await JetStreamProvisioner.ProvisionAsync(js, options, NullLogger.Instance, Ct, null, new AccessLogOptions { Enabled = true });

        Assert.Equal(3, capture.StreamCalls);
    }

    [Fact]
    public void JetStreamBatch_RecordsSizeWithStreamAndOutcome()
    {
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);

        metrics.JetStreamBatch("rooms", "committed", 7);

        Assert.Equal(7, capture.Sum("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "committed")));
    }
}
