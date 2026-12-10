using Dotwire.Nats;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;
using static dotwire.Tests.JetStreamFakes;

namespace dotwire.Tests;

public class JetStreamGroupCommitterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] P = [1, 2, 3];
    private const string Batch = "dotwire.jetstream.batch.size";

    private sealed class CountingLogger : ILogger
    {
        public int Warnings;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
                Interlocked.Increment(ref Warnings);
        }
    }

    private sealed record Harness(JetStreamGroupCommitter Committer, Recorder Fake, MetricCapture Capture, CountingLogger Logger) : IDisposable
    {
        public void Dispose() => Capture.Dispose();
    }

    private static Harness New(bool enabled = true, TimeSpan? timeout = null, TimeSpan? latencyTarget = null)
    {
        var (nats, js, recorder) = JetStreamFakes.Create();
        var (metrics, scope) = TestMetrics.Create();
        var capture = new MetricCapture(scope);
        var logger = new CountingLogger();
        var committer = new JetStreamGroupCommitter(nats, js, metrics, logger, enabled, JetStreamGroupCommitter.Rooms, timeout ?? TimeSpan.FromSeconds(5), latencyTarget ?? default);
        return new Harness(committer, recorder, capture, logger);
    }

    private static PubAckResponse Err(int code) => new() { Error = new ApiError { Code = 400, ErrCode = code } };

    private static ValueTask<PubAckResponse> Ack(ulong seq) => new(new PubAckResponse { Stream = "ROOMS", Seq = seq });

    [Fact]
    public async Task Disabled_IsOnePlainPublishWithCallerToken()
    {
        using var h = New(enabled: false);
        using var cts = new CancellationTokenSource();
        var tokens = new List<CancellationToken>();
        h.Fake.Js = (_, n, token) =>
        {
            tokens.Add(token);
            return Ack((ulong)n);
        };

        await h.Committer.PublishAsync("room.a", P, "k", cts.Token);
        await h.Committer.PublishAsync("room.b", P, null, cts.Token);

        var calls = h.Fake.Calls;
        Assert.All(calls, c => Assert.Equal("js", c.Kind));
        Assert.Equal(2, calls.Length);
        Assert.Equal("k", calls[0].Header("Nats-Msg-Id"));
        Assert.Single(calls[0].Headers!);
        Assert.Null(calls[0].Opts);
        Assert.Null(calls[1].Headers);
        Assert.Null(calls[1].Opts);
        Assert.All(tokens, t => Assert.Equal(cts.Token, t));
        Assert.Equal(0, h.Capture.Count(Batch));
    }

    [Fact]
    public async Task Enabled_LonePublish_IsPlain_AndRecordsSizeOne()
    {
        using var h = New();
        h.Fake.Js = (_, _, _) => Ack(1);

        var ack = await h.Committer.PublishAsync("room.a", P, "k", Ct);

        Assert.Equal(1UL, ack.Seq);
        var call = Assert.Single(h.Fake.Calls);
        Assert.Equal("js", call.Kind);
        Assert.DoesNotContain(call.Headers!.Keys, k => k.StartsWith("Nats-Batch-", StringComparison.Ordinal));
        Assert.Null(call.Opts);
        Assert.Equal(1, h.Capture.Sum(Batch, ("stream", "rooms"), ("outcome", "committed")));
    }

    [Fact]
    public async Task PublishesDuringACommit_FormOneBatch_WithContiguousSeqs()
    {
        using var h = New();
        var committer = h.Committer;
        var fake = h.Fake;

        var first = committer.PublishAsync("room.a", P, null, Ct);
        await fake.WaitForJsCallsAsync(1);
        var tasks = Enumerable.Range(0, 5)
            .Select(i => committer.PublishAsync($"room.{i}", P, i == 2 ? "k" : null, Ct)).ToArray();
        fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 10 });
        await fake.WaitForJsCallsAsync(2);
        fake.Release(2, new PubAckResponse { Stream = "ROOMS", Seq = 15 });

        Assert.Equal(10UL, (await first).Seq);
        Assert.Equal(new ulong[] { 11, 12, 13, 14, 15 }, (await Task.WhenAll(tasks)).Select(a => a.Seq));
        var batch = fake.Calls.Skip(1).ToArray();
        Assert.Equal(new[] { "staged", "staged", "staged", "staged", "js" }, batch.Select(c => c.Kind));
        Assert.Equal(new[] { "room.0", "room.1", "room.2", "room.3", "room.4" }, batch.Select(c => c.Subject));
        Assert.Single(batch.Select(c => c.Headers!["Nats-Batch-Id"].ToString()).Distinct());
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, batch.Select(c => c.Headers!["Nats-Batch-Sequence"].ToString()));
        Assert.Equal("k", batch[2].Headers!["Nats-Msg-Id"].ToString());
        Assert.Equal("1", batch[4].Headers!["Nats-Batch-Commit"].ToString());
        Assert.All(batch.Take(4), c => Assert.False(c.Headers!.ContainsKey("Nats-Batch-Commit")));
        Assert.Equal(1, batch[4].Opts!.RetryAttempts);
        Assert.All(await Task.WhenAll(tasks), a => Assert.False(a.Duplicate));
    }

    [Fact]
    public async Task DuplicateRejection_KeyedGoSingle_UnkeyedAreRebatched()
    {
        using var h = New();
        var commits = 0;
        h.Fake.Js = (s, n, _) =>
        {
            if (n == 1)
                return h.Fake.Hold(1);
            if (s.IsCommit)
                return Interlocked.Increment(ref commits) == 1
                    ? new(Err(10201))
                    : Ack(50);
            return s.Header("Nats-Msg-Id") == "k2"
                ? new(new PubAckResponse { Stream = "ROOMS", Seq = 4, Duplicate = true })
                : Ack(100 + (ulong)n);
        };

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var k1 = h.Committer.PublishAsync("room.k1", P, "k1", Ct);
        var u1 = h.Committer.PublishAsync("room.u1", P, null, Ct);
        var k2 = h.Committer.PublishAsync("room.k2", P, "k2", Ct);
        var u2 = h.Committer.PublishAsync("room.u2", P, null, Ct);
        var k3 = h.Committer.PublishAsync("room.k3", P, "k3", Ct);
        var u3 = h.Committer.PublishAsync("room.u3", P, null, Ct);
        var u4 = h.Committer.PublishAsync("room.u4", P, null, Ct);
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });

        await first;
        var keyed = await Task.WhenAll(k1, k2, k3);
        var unkeyed = await Task.WhenAll(u1, u2, u3, u4);

        var calls = h.Fake.Calls;
        var rejected = calls.First(c => c.IsCommit);
        var rejectedId = rejected.Header("Nats-Batch-Id");
        var after = calls.SkipWhile(c => !ReferenceEquals(c, rejected)).Skip(1).ToArray();
        var singles = after.Where(c => c.Kind == "js" && c.Header("Nats-Batch-Id") is null).ToArray();
        Assert.Equal(3, singles.Length);
        Assert.Equal(new[] { "k1", "k2", "k3" }, singles.Select(c => c.Header("Nats-Msg-Id")).Order());
        var rebatch = after.Where(c => c.Header("Nats-Batch-Id") is not null).ToArray();
        Assert.Equal(new[] { "staged", "staged", "staged", "js" }, rebatch.Select(c => c.Kind));
        Assert.Single(rebatch.Select(c => c.Header("Nats-Batch-Id")).Distinct());
        Assert.NotEqual(rejectedId, rebatch[0].Header("Nats-Batch-Id"));
        Assert.Equal(new[] { "1", "2", "3", "4" }, rebatch.Select(c => c.Header("Nats-Batch-Sequence")));
        Assert.Equal(new[] { "room.u1", "room.u2", "room.u3", "room.u4" }, rebatch.Select(c => c.Subject));
        Assert.Equal(4UL, keyed[1].Seq);
        Assert.True(keyed[1].Duplicate);
        Assert.All(keyed, a => Assert.Null(a.Error));
        Assert.Equal(new ulong[] { 47, 48, 49, 50 }, unkeyed.Select(a => a.Seq));
        Assert.Equal(1, h.Capture.Count(Batch, ("outcome", "fallback")));
        Assert.Equal(7, h.Capture.Sum(Batch, ("stream", "rooms"), ("outcome", "fallback")));
    }

    [Fact]
    public async Task AtomicDisabled_FallsBackToSingles_AndWarnsOnce()
    {
        using var h = New();
        h.Fake.Js = (s, n, _) => n is 1 or 5
            ? h.Fake.Hold(n)
            : s.IsCommit ? new(Err(10174)) : Ack(100 + (ulong)n);

        foreach (var gate in new[] { 1, 5 })
        {
            var lead = h.Committer.PublishAsync("room.lead", P, null, Ct);
            await h.Fake.WaitForJsCallsAsync(gate);
            var x1 = h.Committer.PublishAsync("room.x1", P, "x1", Ct);
            var x2 = h.Committer.PublishAsync("room.x2", P, null, Ct);
            h.Fake.Release(gate, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
            await lead;

            var acks = await Task.WhenAll(x1, x2);

            Assert.All(acks, a => Assert.Null(a.Error));
            Assert.Equal(2, acks.Select(a => a.Seq).Distinct().Count());
            Assert.All(acks, a => Assert.InRange(a.Seq, 100UL + (ulong)gate + 2, 100UL + (ulong)gate + 3));
        }

        var calls = h.Fake.Calls;
        Assert.Equal(2, calls.Count(c => c.IsCommit));
        var singles = calls.Where(c => c.Kind == "js" && c.Subject != "room.lead" && !c.IsCommit).ToArray();
        Assert.Equal(4, singles.Length);
        Assert.All(singles, c => Assert.DoesNotContain(c.Headers?.Keys ?? [], k => k.StartsWith("Nats-Batch-", StringComparison.Ordinal)));
        Assert.Equal(2, singles.Count(c => c.Subject == "room.x1" && c.Header("Nats-Msg-Id") == "x1"));
        Assert.All(singles.Where(c => c.Subject == "room.x2"), c => Assert.Null(c.Headers));
        Assert.Equal(1, h.Logger.Warnings);
        Assert.Equal(4, h.Capture.Sum(Batch, ("outcome", "fallback")));
    }

    [Fact]
    public async Task IncompleteBatch_GivesEveryEntryTheErrorAck_AndResendsNothing()
    {
        using var h = New();
        h.Fake.Js = (s, n, _) => n == 1 ? h.Fake.Hold(1) : new(Err(10176));

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var tasks = Enumerable.Range(0, 3).Select(i => h.Committer.PublishAsync($"room.{i}", P, i == 0 ? "k" : null, Ct)).ToArray();
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await first;

        var acks = await Task.WhenAll(tasks);

        Assert.All(acks, a => Assert.Equal(10176, a.Error!.ErrCode));
        Assert.True(h.Fake.Calls[^1].IsCommit);
        Assert.Equal(4, h.Fake.Calls.Length);
        Assert.Equal(3, h.Capture.Sum(Batch, ("outcome", "error")));
    }

    [Fact]
    public async Task Exception_GoesToEveryEntry_AndTheNextBatchStillRuns()
    {
        using var h = New();
        h.Fake.Js = (_, n, _) => n == 1 ? h.Fake.Hold(1) : Ack(20);
        h.Fake.Staged = _ => throw new NatsException("down");

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var b = h.Committer.PublishAsync("room.b", P, null, Ct);
        var c = h.Committer.PublishAsync("room.c", P, null, Ct);
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await first;

        await Assert.ThrowsAsync<NatsException>(() => b);
        await Assert.ThrowsAsync<NatsException>(() => c);
        Assert.Equal(1, h.Fake.JsCalls);
        Assert.Equal(2, h.Capture.Sum(Batch, ("outcome", "error")));

        var d = await h.Committer.PublishAsync("room.d", P, null, Ct);

        Assert.Equal(20UL, d.Seq);
    }

    [Fact]
    public async Task SendTimeout_GivesTimeoutException_AndFreesTheSlot()
    {
        using var h = New(timeout: TimeSpan.FromMilliseconds(200));
        h.Fake.Js = async (_, n, token) =>
        {
            if (n == 1)
                await Task.Delay(Timeout.Infinite, token);
            return new PubAckResponse { Stream = "ROOMS", Seq = 7 };
        };

        await Assert.ThrowsAsync<TimeoutException>(() => h.Committer.PublishAsync("room.a", P, null, Ct));
        var later = await h.Committer.PublishAsync("room.b", P, null, Ct);

        Assert.Equal(7UL, later.Seq);
        Assert.Equal(1, h.Capture.Sum(Batch, ("outcome", "error")));
    }

    [Fact]
    public async Task CallerCancelledBeforeItsBatchIsTaken_IsNeverPublished()
    {
        using var h = New();
        using var cts = new CancellationTokenSource();

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var b = h.Committer.PublishAsync("room.b", P, null, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await first;
        var c = h.Committer.PublishAsync("room.c", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(2);
        h.Fake.Release(2, new PubAckResponse { Stream = "ROOMS", Seq = 2 });

        Assert.Equal(2UL, (await c).Seq);
        Assert.DoesNotContain(h.Fake.Calls, call => call.Subject == "room.b");
    }

    [Fact]
    public async Task EntryOlderThanTheTimeout_GetsTimeoutException_AndIsNeverPublished()
    {
        using var h = New(timeout: TimeSpan.FromMilliseconds(200));

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var b = h.Committer.PublishAsync("room.b", P, null, Ct);
        await Task.Delay(500, Ct);
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await first;

        await Assert.ThrowsAsync<TimeoutException>(() => b);
        Assert.DoesNotContain(h.Fake.Calls, call => call.Subject == "room.b");
        Assert.Equal(0, h.Capture.Count(Batch, ("outcome", "error")));
    }

    [Fact]
    public async Task MoreThanMaxBatchSize_SplitsAt256()
    {
        using var h = New();

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await h.Fake.WaitForJsCallsAsync(1);
        var tasks = Enumerable.Range(0, 257).Select(i => h.Committer.PublishAsync($"room.{i}", P, null, Ct)).ToArray();
        h.Fake.Release(1, new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await h.Fake.WaitForJsCallsAsync(2);
        h.Fake.Release(2, new PubAckResponse { Stream = "ROOMS", Seq = 257 });
        await h.Fake.WaitForJsCallsAsync(3);
        h.Fake.Release(3, new PubAckResponse { Stream = "ROOMS", Seq = 258 });
        await first;
        var acks = await Task.WhenAll(tasks);

        var after = h.Fake.Calls.Skip(1).ToArray();
        Assert.Equal(257, after.Length);
        Assert.All(after.Take(255), c => Assert.Equal("staged", c.Kind));
        Assert.True(after[255].IsCommit);
        Assert.Equal("256", after[255].Header("Nats-Batch-Sequence"));
        Assert.Equal("js", after[256].Kind);
        Assert.Null(after[256].Headers);
        Assert.Equal(Enumerable.Range(2, 257).Select(i => (ulong)i), acks.Select(a => a.Seq));
    }

    [Fact]
    public async Task ManyConcurrentPublishers_EachGetExactlyOneResult()
    {
        using var h = New();
        long counter = 0;
        h.Fake.Js = (s, _, _) =>
        {
            var size = s.IsCommit ? long.Parse(s.Header("Nats-Batch-Sequence")!) : 1;
            return Ack((ulong)Interlocked.Add(ref counter, size));
        };

        var workers = Enumerable.Range(0, 16).Select(w => Task.Run(() =>
            Task.WhenAll(Enumerable.Range(0, 500).Select(i => h.Committer.PublishAsync($"room.{w}.{i}", P, null, Ct))), Ct)).ToArray();
        var acks = (await Task.WhenAll(workers)).SelectMany(a => a).ToArray();

        Assert.Equal(8000, acks.Length);
        Assert.Equal(8000, acks.Select(a => a.Seq).Distinct().Count());
        Assert.Equal(8000L, Interlocked.Read(ref counter));
        string? open = null;
        var size = 0;
        foreach (var call in h.Fake.Calls)
        {
            var id = call.Header("Nats-Batch-Id");
            if (call.Kind == "staged")
            {
                Assert.NotNull(id);
                Assert.True(open is null || open == id, "batches interleaved");
                size = open is null ? 1 : size + 1;
                open = id;
            }
            else if (id is not null)
            {
                Assert.Equal(open, id);
                Assert.InRange(size + 1, 2, JetStreamGroupCommitter.MaxBatchSize);
                Assert.Equal((size + 1).ToString(), call.Header("Nats-Batch-Sequence"));
                open = null;
                size = 0;
            }
            else
            {
                Assert.Null(open);
            }
        }
        Assert.Null(open);
    }

    [Fact]
    public async Task PublishDurable_WhenGateRefuses_RecordsNoPublishError()
    {
        using var h = New(latencyTarget: TimeSpan.FromMilliseconds(80));
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var options = new Dotwire.Configuration.EncryptionOptions { ActiveKeyId = "k1" };
        options.Keys["k1"] = Convert.ToBase64String(new byte[32]);
        var cipher = new Dotwire.Crypto.MessageCipher(Microsoft.Extensions.Options.Options.Create(options));
        _ = h.Committer.PublishAsync("room.a", P, null, Ct);
        await Task.Delay(150, Ct);

        await Assert.ThrowsAsync<PublishOverloadedException>(() => Dotwire.Api.MessagePublisher.PublishDurableAsync(
            Guid.NewGuid(), "u1", P, cipher, h.Committer, new Dotwire.Configuration.NatsOptions(), metrics, Ct));

        Assert.Equal(0, capture.Count("dotwire.jetstream.publish.duration"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Gate_RefusesWhileOldestPublishIsOverTarget_ThenRecovers(bool enabled)
    {
        using var h = New(enabled, latencyTarget: TimeSpan.FromMilliseconds(80));
        var release = new TaskCompletionSource<PubAckResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Fake.Js = (_, n, _) => Interlocked.Increment(ref calls) == 1 ? new ValueTask<PubAckResponse>(release.Task) : Ack((ulong)n);

        var stuck = h.Committer.PublishAsync("room.a", P, null, Ct);
        Assert.False(h.Committer.IsOverloaded);
        await Task.Delay(150, Ct);
        Assert.True(h.Committer.IsOverloaded);
        Assert.Equal(1, h.Committer.InFlight);
        var before = calls;
        await Assert.ThrowsAsync<PublishOverloadedException>(() => h.Committer.PublishAsync("room.a", P, null, Ct));
        Assert.Equal(before, calls);

        release.SetResult(new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await stuck;
        Assert.False(h.Committer.IsOverloaded);
        Assert.Null((await h.Committer.PublishAsync("room.a", P, null, Ct)).Error);
    }

    [Fact]
    public async Task Gate_AdmitsAgainAfterTheStuckPublishFails()
    {
        using var h = New(enabled: false, latencyTarget: TimeSpan.FromMilliseconds(80));
        var release = new TaskCompletionSource<PubAckResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        h.Fake.Js = (_, n, _) => Interlocked.Increment(ref calls) == 1 ? new ValueTask<PubAckResponse>(release.Task) : Ack((ulong)n);

        var stuck = h.Committer.PublishAsync("room.a", P, null, Ct);
        await Task.Delay(150, Ct);
        release.SetException(new TimeoutException("no response"));
        await Assert.ThrowsAsync<TimeoutException>(() => stuck);
        Assert.Equal(0, h.Committer.InFlight);
        Assert.Null((await h.Committer.PublishAsync("room.a", P, null, Ct)).Error);
    }

    [Fact]
    public async Task Gate_CancelledPublishFreesItsSlot()
    {
        using var h = New(enabled: false, latencyTarget: TimeSpan.FromMilliseconds(80));
        using var cts = new CancellationTokenSource();
        h.Fake.Js = async (_, _, token) => { await Task.Delay(Timeout.Infinite, token); return new PubAckResponse(); };

        var stuck = h.Committer.PublishAsync("room.a", P, null, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stuck);
        Assert.Equal(0, h.Committer.InFlight);
    }

    [Fact]
    public async Task Gate_Off_NeverRefuses()
    {
        using var h = New(enabled: false);
        var release = new TaskCompletionSource<PubAckResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Fake.Js = (_, _, _) => new ValueTask<PubAckResponse>(release.Task);

        var first = h.Committer.PublishAsync("room.a", P, null, Ct);
        await Task.Delay(150, Ct);
        var second = h.Committer.PublishAsync("room.a", P, null, Ct);
        Assert.False(h.Committer.IsOverloaded);
        Assert.Equal(0, h.Committer.InFlight);
        release.SetResult(new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await Task.WhenAll(first, second);
    }

    [Fact]
    public async Task Gate_ReportsInFlightGauge()
    {
        using var h = New(enabled: false, latencyTarget: TimeSpan.FromSeconds(1));
        var release = new TaskCompletionSource<PubAckResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Fake.Js = (_, _, _) => new ValueTask<PubAckResponse>(release.Task);
        var pending = h.Committer.PublishAsync("room.a", P, null, Ct);
        Assert.Equal(1, h.Capture.Last("dotwire.jetstream.publish.in_flight", ("stream", "rooms")));
        release.SetResult(new PubAckResponse { Stream = "ROOMS", Seq = 1 });
        await pending;
    }
}
