using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Dotwire.Host;

public sealed partial class DotwireHostClient
{
    public async Task<ClientSendResult> HandleClientSendAsync(Stream body, string senderUserId,
        CancellationToken ct = default)
    {
        var bytes = await ReadBoundedAsync(body, _options.MaxWebhookBodyBytes, ct);
        if (bytes is null)
            return new ClientSendResult(413, Serialize(new ApiErrorBody("payload_too_large")), null,
                "payload_too_large", null);

        ClientSendRequest? request;
        try
        {
            request = JsonSerializer.Deserialize(bytes, DotwireHostJsonContext.Default.ClientSendRequest);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || string.IsNullOrEmpty(request.Content))
        {
            const string reason = "invalid_content";
            return new ClientSendResult(400, Serialize(new ApiErrorBody(reason)), null, reason, null);
        }

        try
        {
            var ack = await SendAsUserAsync(request.RoomId, senderUserId, request.Content, request.IdempotencyKey, ct);
            return new ClientSendResult(202, Serialize(ack, DotwireHostJsonContext.Default.SendMessageResult), ack,
                null, null);
        }
        catch (PresendRejectedException ex)
        {
            return new ClientSendResult(422, Serialize(new ApiErrorBody("presend_rejected", ex.Reason)), null,
                "presend_rejected", ex.Reason);
        }
        catch (DotwireApiException ex)
        {
            var status = (int)ex.StatusCode;
            return new ClientSendResult(status, Serialize(new ApiErrorBody(ex.ErrorCode ?? "unknown_error", ex.Reason)),
                null, ex.ErrorCode, ex.Reason);
        }
        catch (PostSendException ex)
        {
            return new ClientSendResult(202, Serialize(ex.Sent, DotwireHostJsonContext.Default.SendMessageResult),
                ex.Sent, null, null);
        }
    }

    private const string OctetStream = "application/octet-stream";

    public async Task<WebhookResult> HandlePresendWebhookAsync(Stream body, WebhookHeaders headers,
        CancellationToken ct = default)
    {
        var secret = RequireWebhookSecret();
        var (opened, failure) = await OpenWebhookAsync(body, headers, "presend", secret, ct);
        if (failure is not null)
            return failure;

        var request = JsonSerializer.Deserialize(opened!.Json, DotwireHostJsonContext.Default.PresendWebhookRequestDto)
                      ?? throw new JsonException("empty presend webhook body");

        PresendWebhookResponseDto response;
        if (Presend is null)
        {
            response = new PresendWebhookResponseDto(true);
        }
        else
        {
            var result = await Presend(new PresendContext(request.RoomId, request.Content, request.SenderId), ct);
            response = result.Allow
                ? new PresendWebhookResponseDto(true, result.Content)
                : new PresendWebhookResponseDto(false, Reason: result.RejectionReason);
        }

        var reply = JsonSerializer.SerializeToUtf8Bytes(response,
            DotwireHostJsonContext.Default.PresendWebhookResponseDto);
        return new WebhookResult(200, OctetStream,
            WebhookEnvelope.SealReply(secret, opened.Timestamp, opened.Salt, reply));
    }

    public async Task<WebhookResult> HandlePostSendWebhookAsync(Stream body, WebhookHeaders headers,
        CancellationToken ct = default)
    {
        var secret = RequireWebhookSecret();
        var (opened, failure) = await OpenWebhookAsync(body, headers, "postsend", secret, ct);
        if (failure is not null)
            return failure;

        var request = JsonSerializer.Deserialize(opened!.Json, DotwireHostJsonContext.Default.PostSendWebhookRequestDto)
                      ?? throw new JsonException("empty postsend webhook body");

        if (PostSend is not null)
        {
            try
            {
                await PostSend(
                    new PostSendContext(request.RoomId, request.Seq, request.Time, request.Content, request.SenderId),
                    ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _ = ex;
            }
        }

        return Json(200, "{}");
    }

    public async Task<WebhookResult> HandleErasureWebhookAsync(Stream body, WebhookHeaders headers,
        CancellationToken ct = default)
    {
        var secret = RequireWebhookSecret();
        var (opened, failure) = await OpenWebhookAsync(body, headers, "erasure", secret, ct);
        if (failure is not null)
            return failure;

        var notice = JsonSerializer.Deserialize(opened!.Json, DotwireHostJsonContext.Default.ErasureNotice)
                     ?? throw new JsonException("empty erasure webhook body");

        if (Erasure is not null)
        {
            try
            {
                await Erasure(notice, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Json(500, Serialize(new ApiErrorBody("erasure_handler_failed")));
            }
        }

        return Json(200, "{}");
    }

    private sealed record OpenedWebhook(byte[] Json, long Timestamp, byte[] Salt);

    private async Task<(OpenedWebhook? Opened, WebhookResult? Failure)> OpenWebhookAsync(
        Stream body, WebhookHeaders headers, string eventName, byte[] secret, CancellationToken ct)
    {
        var envelope = await ReadBoundedAsync(body, _options.MaxWebhookBodyBytes, ct);
        if (envelope is null)
            return (null, PayloadTooLarge());

        if (!long.TryParse(headers.Timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp)
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) >
            _options.WebhookTimestampTolerance.TotalSeconds)
            return (null, Unauthorized());

        var json = WebhookEnvelope.OpenRequest(secret, eventName, timestamp, envelope);
        return json is null
            ? (null, Unauthorized())
            : (new OpenedWebhook(json, timestamp, WebhookEnvelope.SaltOf(envelope)), null);
    }

    private byte[] RequireWebhookSecret() =>
        _webhookSecret ?? throw new InvalidOperationException(
            "DotwireHostOptions.WebhookSecret is required to handle webhooks: base64 of at least 32 random bytes " +
            "(openssl rand -base64 32), the same value as dotwire's Dotwire:Webhooks:Secret.");

    private static WebhookResult Json(int status, string json) =>
        new(status, "application/json", Encoding.UTF8.GetBytes(json));

    private static WebhookResult Unauthorized() => Json(401, "{}");

    private static WebhookResult PayloadTooLarge() => Json(413, Serialize(new ApiErrorBody("payload_too_large")));

    private static async Task<byte[]?> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static string Serialize(ApiErrorBody body) => Serialize(body, DotwireHostJsonContext.Default.ApiErrorBody);

    private static string Serialize<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Serialize(value, typeInfo);
}