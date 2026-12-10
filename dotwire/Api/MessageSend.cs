using System.Diagnostics;
using System.Text;
using Dotwire.Auth;
using Dotwire.Configuration;
using Dotwire.Crypto;
using Dotwire.Nats;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace Dotwire.Api;

public sealed record SendRejection(string Code, string? Reason = null);

public sealed class MessageSend(
    MessageCipher cipher,
    [FromKeyedServices(JetStreamGroupCommitter.Rooms)] JetStreamGroupCommitter committer,
    INatsConnection nats,
    IOptions<DotwireOptions> dotwireOptions,
    IOptions<NatsOptions> natsOptions,
    PresendWebhookClient presend,
    PostSendWebhookService postSend,
    DotwireMetrics metrics,
    PublishFailureLog publishFailures,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger _logger = loggerFactory.CreateLogger("Dotwire.Api.Messages");

    public async Task<(SendMessageResponse? Response, SendRejection? Rejection)> SendAsync(
        Guid roomId, string senderId, string? content, string? idempotencyKey, string transport, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await SendCoreAsync(roomId, senderId, content, idempotencyKey, transport, ct);
        var outcome = result.Rejection is null ? "accepted" : result.Rejection.Code is "stream_unavailable" or "presend_unavailable" ? "unavailable" : "rejected";
        metrics.MessageSend(transport, outcome, Stopwatch.GetElapsedTime(started));
        return result;
    }

    private async Task<(SendMessageResponse? Response, SendRejection? Rejection)> SendCoreAsync(
        Guid roomId, string senderId, string? content, string? idempotencyKey, string transport, CancellationToken ct)
    {
        var maxBytes = dotwireOptions.Value.MaxContentBytes;

        if (Messages.ValidateContent(content, maxBytes) is { } invalid)
            return (null, invalid);

        if (!IdValidation.IsValid(senderId))
            return (null, new SendRejection("invalid_user_id"));

        var hasKey = !string.IsNullOrEmpty(idempotencyKey);
        if (hasKey && (idempotencyKey!.Length > Messages.MaxIdempotencyKeyLength || !IdValidation.IsValid(idempotencyKey)))
            return (null, new SendRejection("invalid_request", "Idempotency-Key must be 1-128 printable characters"));

        if (committer.IsOverloaded)
            return Overloaded(transport);

        var time = DateTimeOffset.UtcNow;

        var verdict = await presend.EvaluateAsync(roomId, senderId, content!, time, "member", ct);
        var (presendError, finalContent) = Messages.ApplyPresend(verdict, content!, maxBytes);
        if (presendError is not null)
            return (null, presendError);

        var plaintext = Encoding.UTF8.GetBytes(finalContent);

        MessagePublisher.PublishResult result;
        try
        {
            result = await MessagePublisher.PublishAsync(
                roomId, senderId, plaintext, cipher, committer, nats, natsOptions.Value, _logger, metrics, ct,
                hasKey ? $"{roomId:N}:{senderId}:{idempotencyKey}" : null);
        }
        catch (PublishOverloadedException)
        {
            return Overloaded(transport);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            publishFailures.Failed(roomId, ex, injected: false);
            return (null, new SendRejection("stream_unavailable"));
        }

        if (!result.Duplicate)
            postSend.Enqueue(new PostSendWebhookRequest(roomId, result.Seq, senderId, finalContent, result.Time, "member"));

        return (new SendMessageResponse(result.Seq, result.Time), null);
    }

    private (SendMessageResponse? Response, SendRejection? Rejection) Overloaded(string transport)
    {
        metrics.Rejection(transport, "overloaded", "send");
        return (null, new SendRejection("stream_unavailable"));
    }
}
