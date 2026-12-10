using System.Diagnostics;
using System.Globalization;
using Dotwire.Configuration;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Dotwire.Nats;

public sealed class JetStreamGroupCommitter
{
    private readonly INatsConnection nats;
    private readonly INatsJSContext js;
    private readonly DotwireMetrics metrics;
    private readonly ILogger logger;
    private readonly bool enabled;
    private readonly string stream;
    private readonly TimeSpan timeout;
    private readonly TimeSpan latencyTarget;

    public JetStreamGroupCommitter(
        INatsConnection nats,
        INatsJSContext js,
        DotwireMetrics metrics,
        ILogger logger,
        bool enabled,
        string stream,
        TimeSpan timeout,
        TimeSpan latencyTarget = default)
    {
        this.nats = nats;
        this.js = js;
        this.metrics = metrics;
        this.logger = logger;
        this.enabled = enabled;
        this.stream = stream;
        this.timeout = timeout;
        this.latencyTarget = latencyTarget;
        if (latencyTarget > TimeSpan.Zero)
            metrics.ObserveJetStreamPublish(stream, () => InFlight);
    }

    public const string Rooms = "rooms";
    public const string AccessLog = "access_log";
    public const int MaxBatchSize = 256;

    private const int DuplicateRejected = 10201;
    private const int AtomicDisabled = 10174;

    private sealed record Entry(
        string Subject,
        byte[] Payload,
        string? MsgId,
        CancellationToken Ct,
        long QueuedAt,
        TaskCompletionSource<PubAckResponse> Tcs);

    private readonly Lock _gate = new();
    private readonly Queue<List<Entry>> _pending = new();
    private List<Entry>? _tail;
    private bool _inFlight;
    private int _warned;
    private readonly Queue<long> _admitted = new();

    public bool IsOverloaded
    {
        get
        {
            if (latencyTarget <= TimeSpan.Zero)
                return false;
            lock (_admitted)
                return _admitted.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest) > latencyTarget;
        }
    }

    public int InFlight
    {
        get
        {
            lock (_admitted)
                return _admitted.Count;
        }
    }

    public async Task<PubAckResponse> PublishAsync(string subject, byte[] payload, string? msgId, CancellationToken ct)
    {
        if (latencyTarget <= TimeSpan.Zero)
            return await PublishCoreAsync(subject, payload, msgId, ct);
        lock (_admitted)
        {
            if (_admitted.TryPeek(out var oldest) && Stopwatch.GetElapsedTime(oldest) > latencyTarget)
                throw new PublishOverloadedException();
            _admitted.Enqueue(Stopwatch.GetTimestamp());
        }
        try
        {
            return await PublishCoreAsync(subject, payload, msgId, ct);
        }
        finally
        {
            lock (_admitted)
                _admitted.Dequeue();
        }
    }

    private Task<PubAckResponse> PublishCoreAsync(string subject, byte[] payload, string? msgId, CancellationToken ct)
    {
        if (!enabled)
            return PlainAsync(subject, payload, msgId, ct).AsTask();
        var entry = new Entry(subject, payload, msgId, ct, Stopwatch.GetTimestamp(),
            new TaskCompletionSource<PubAckResponse>(TaskCreationOptions.RunContinuationsAsynchronously));
        List<Entry>? toRun;
        lock (_gate)
        {
            if (_tail is null || _tail.Count >= MaxBatchSize)
            {
                _tail = [];
                _pending.Enqueue(_tail);
            }
            _tail.Add(entry);
            toRun = TryTakeNext();
        }
        if (toRun is not null)
            _ = RunAsync(toRun);
        return entry.Tcs.Task.WaitAsync(ct);
    }

    private List<Entry>? TryTakeNext()
    {
        if (_inFlight || !_pending.TryDequeue(out var next))
            return null;
        _inFlight = true;
        if (_pending.Count == 0)
            _tail = null;
        return next;
    }

    private async Task RunAsync(List<Entry> batch)
    {
        List<Entry>? current = batch;
        while (current is not null)
        {
            var live = new List<Entry>(current.Count);
            try
            {
                foreach (var entry in current)
                {
                    if (entry.Ct.IsCancellationRequested)
                        continue;
                    if (Stopwatch.GetElapsedTime(entry.QueuedAt) > timeout)
                        entry.Tcs.TrySetException(new TimeoutException("JetStream publish timed out"));
                    else
                        live.Add(entry);
                }
                if (live.Count > 0)
                    await SendAsync(live);
            }
            catch (Exception ex)
            {
                foreach (var entry in live)
                    entry.Tcs.TrySetException(ex);
            }
            finally
            {
                lock (_gate)
                {
                    _inFlight = false;
                    current = TryTakeNext();
                }
            }
        }
    }

    private async Task SendAsync(List<Entry> live)
    {
        using var cts = new CancellationTokenSource(timeout);
        if (live.Count == 1)
        {
            var entry = live[0];
            try
            {
                var ack = await PlainAsync(entry.Subject, entry.Payload, entry.MsgId, cts.Token);
                metrics.JetStreamBatch(stream, ack.Error is null ? "committed" : "error", 1);
                entry.Tcs.TrySetResult(ack);
            }
            catch (Exception ex)
            {
                metrics.JetStreamBatch(stream, "error", 1);
                entry.Tcs.TrySetException(Map(ex, cts.Token));
            }
            return;
        }

        PubAckResponse commit;
        try
        {
            commit = await CommitAsync(live, cts.Token);
        }
        catch (Exception ex)
        {
            metrics.JetStreamBatch(stream, "error", live.Count);
            var mapped = Map(ex, cts.Token);
            foreach (var entry in live)
                entry.Tcs.TrySetException(mapped);
            return;
        }

        switch (commit.Error?.ErrCode)
        {
            case DuplicateRejected:
                metrics.JetStreamBatch(stream, "fallback", live.Count);
                await DuplicateFallbackAsync(live);
                break;
            case AtomicDisabled:
                metrics.JetStreamBatch(stream, "fallback", live.Count);
                if (Interlocked.Exchange(ref _warned, 1) == 0)
                    logger.LogWarning(
                        "JetStream stream tag {Stream} rejects atomic batches (allow_atomic is off); publishing one by one. Set Nats:GroupCommit:Enabled to the same value on every node.",
                        stream);
                using (var fallback = new CancellationTokenSource(timeout))
                    await Task.WhenAll(live.Select(e => SingleAsync(e, fallback.Token)));
                break;
            default:
                metrics.JetStreamBatch(stream, commit.Error is null ? "committed" : "error", live.Count);
                Complete(live, commit);
                break;
        }
    }

    private async Task DuplicateFallbackAsync(List<Entry> live)
    {
        using var cts = new CancellationTokenSource(timeout);
        var unkeyed = live.Where(e => e.MsgId is null).ToList();
        var sends = live.Where(e => e.MsgId is not null).Select(e => SingleAsync(e, cts.Token)).ToList();
        if (unkeyed.Count == 1)
            sends.Add(SingleAsync(unkeyed[0], cts.Token));
        else if (unkeyed.Count > 1)
            sends.Add(RebatchAsync(unkeyed, cts.Token));
        await Task.WhenAll(sends);
    }

    private async Task SingleAsync(Entry entry, CancellationToken token)
    {
        try
        {
            entry.Tcs.TrySetResult(await PlainAsync(entry.Subject, entry.Payload, entry.MsgId, token));
        }
        catch (Exception ex)
        {
            entry.Tcs.TrySetException(Map(ex, token));
        }
    }

    private async Task RebatchAsync(List<Entry> entries, CancellationToken token)
    {
        try
        {
            Complete(entries, await CommitAsync(entries, token));
        }
        catch (Exception ex)
        {
            var mapped = Map(ex, token);
            foreach (var entry in entries)
                entry.Tcs.TrySetException(mapped);
        }
    }

    private static void Complete(List<Entry> entries, PubAckResponse commit)
    {
        if (commit.Error is not null)
        {
            foreach (var entry in entries)
                entry.Tcs.TrySetResult(commit);
            return;
        }
        var first = commit.Seq - (ulong)entries.Count + 1;
        for (var i = 0; i < entries.Count; i++)
            entries[i].Tcs.TrySetResult(new PubAckResponse { Stream = commit.Stream, Seq = first + (ulong)i });
    }

    private async Task<PubAckResponse> CommitAsync(List<Entry> entries, CancellationToken token)
    {
        var batchId = Guid.NewGuid().ToString("N");
        for (var i = 0; i < entries.Count - 1; i++)
        {
            var entry = entries[i];
            await nats.PublishAsync<byte[]>(entry.Subject, entry.Payload, headers: BatchHeaders(entry, batchId, i + 1), cancellationToken: token);
        }
        var last = entries[^1];
        var headers = BatchHeaders(last, batchId, entries.Count);
        headers["Nats-Batch-Commit"] = "1";
        return await js.PublishAsync<byte[]>(last.Subject, last.Payload, headers: headers,
            opts: new NatsJSPubOpts { RetryAttempts = 1 }, cancellationToken: token);
    }

    private static NatsHeaders BatchHeaders(Entry entry, string batchId, int sequence)
    {
        var headers = new NatsHeaders
        {
            ["Nats-Batch-Id"] = batchId,
            ["Nats-Batch-Sequence"] = sequence.ToString(CultureInfo.InvariantCulture)
        };
        if (entry.MsgId is not null)
            headers["Nats-Msg-Id"] = entry.MsgId;
        return headers;
    }

    private ValueTask<PubAckResponse> PlainAsync(string subject, byte[] payload, string? msgId, CancellationToken token) =>
        js.PublishAsync<byte[]>(subject, payload,
            headers: msgId is null ? null : new NatsHeaders { ["Nats-Msg-Id"] = msgId },
            cancellationToken: token);

    private static Exception Map(Exception ex, CancellationToken token) =>
        ex is OperationCanceledException && token.IsCancellationRequested
            ? new TimeoutException("JetStream publish timed out")
            : ex;
}

public sealed class PublishOverloadedException() : Exception("JetStream publish is over its latency target");
