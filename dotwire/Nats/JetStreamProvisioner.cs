using Dotwire.Configuration;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Dotwire.Nats;

/// <summary>
/// Idempotently converges JetStream streams/consumers at startup
/// (docs/pre-implementation.md §1.6). CreateOrUpdate semantics make re-runs boring;
/// compose healthchecks make the server reachable, but a retry loop still guards the
/// bare-metal case (mirrors MigrationRunner.OpenWithRetryAsync).
/// </summary>
public static class JetStreamProvisioner
{
    public static async Task ProvisionAsync(
        INatsJSContext js,
        NatsOptions options,
        ILogger logger,
        CancellationToken ct = default,
        WebhooksOptions? webhooks = null,
        AccessLogOptions? accessLog = null)
    {
        const int maxAttempts = 15;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await ProvisionOnceAsync(js, options, webhooks, accessLog, ct);
                logger.LogInformation(
                    "JetStream provisioned: streams {Rooms}/{Audit}, consumer {Consumer}",
                    options.RoomsStream, options.AuditStream, options.PostgresWriterConsumer);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StartupRefusedException && attempt < maxAttempts)
            {
                logger.LogWarning("NATS not ready (attempt {Attempt}/{Max}): {Message}",
                    attempt, maxAttempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }
    }

    private static async Task ProvisionOnceAsync(
        INatsJSContext js, Dotwire.Configuration.NatsOptions options, WebhooksOptions? webhooks, AccessLogOptions? accessLog, CancellationToken ct)
    {
        RequireAtomic(options, await js.CreateOrUpdateStreamAsync(
            new StreamConfig(options.RoomsStream, [options.RoomsSubjectFilter])
            {
                Storage = StreamConfigStorage.File,
                MaxAge = TimeSpan.FromHours(options.RoomsMaxAgeHours),
                AllowAtomicPublish = options.GroupCommit.Enabled,
            }, ct));

        await js.CreateOrUpdateStreamAsync(
            new StreamConfig(options.AuditStream, [options.AuditSubject])
            {
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Interest,
                Discard = StreamConfigDiscard.New,
                MaxBytes = options.AuditMaxBytes,
            }, ct);

        await js.CreateOrUpdateConsumerAsync(
            options.RoomsStream,
            new ConsumerConfig
            {
                Name = options.PostgresWriterConsumer,
                DurableName = options.PostgresWriterConsumer,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
            }, ct);

        // Single-writer hash chain: the durable pull consumer AuditWriterService fetches
        // from, guarded by a Postgres advisory lock so every API node can compete but only
        // one drains it at a time (spec §3.6).
        await js.CreateOrUpdateConsumerAsync(
            options.AuditStream,
            new ConsumerConfig
            {
                Name = options.AuditWriterConsumer,
                DurableName = options.AuditWriterConsumer,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
            }, ct);

        if (accessLog?.Enabled == true)
        {
            RequireAtomic(options, await js.CreateOrUpdateStreamAsync(
                new StreamConfig(options.AccessLogStream, [options.AccessLogSubject])
                {
                    Storage = StreamConfigStorage.File,
                    Retention = StreamConfigRetention.Interest,
                    Discard = StreamConfigDiscard.New,
                    MaxBytes = options.AccessLogMaxBytes,
                    AllowAtomicPublish = options.GroupCommit.Enabled,
                }, ct));

            await js.CreateOrUpdateConsumerAsync(
                options.AccessLogStream,
                new ConsumerConfig
                {
                    Name = options.AccessLogWriterConsumer,
                    DurableName = options.AccessLogWriterConsumer,
                    AckPolicy = ConsumerConfigAckPolicy.Explicit,
                }, ct);
        }

        if (string.IsNullOrEmpty(webhooks?.Erasure.Url))
            return;

        await js.CreateOrUpdateStreamAsync(
            new StreamConfig(options.ErasureNoticesStream, [options.ErasureNoticesSubject])
            {
                Storage = StreamConfigStorage.File,
                Retention = StreamConfigRetention.Workqueue,
                MaxAge = TimeSpan.FromHours(options.ErasureNoticesMaxAgeHours),
            }, ct);

        await js.CreateOrUpdateConsumerAsync(
            options.ErasureNoticesStream,
            new ConsumerConfig
            {
                Name = options.ErasureNoticesConsumer,
                DurableName = options.ErasureNoticesConsumer,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                AckWait = TimeSpan.FromMilliseconds(Math.Max(30_000, 2L * webhooks.Erasure.TimeoutMs)),
                MaxDeliver = -1,
                Backoff = ErasureNotifierService.Backoff,
            }, ct);
    }

    private static void RequireAtomic(NatsOptions options, INatsJSStream stream)
    {
        if (options.GroupCommit.Enabled && !stream.Info.Config.AllowAtomicPublish)
            throw new StartupRefusedException(
                $"Nats:GroupCommit:Enabled is true, but JetStream stream {stream.Info.Config.Name} came back without allow_atomic. " +
                "The NATS server does not support atomic batch publish (it needs NATS 2.15.3 or later). Upgrade NATS or set Nats:GroupCommit:Enabled=false.");
    }
}
