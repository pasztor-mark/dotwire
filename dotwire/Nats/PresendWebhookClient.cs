using System.Text.Json;
using Dotwire.Api;
using Dotwire.Configuration;
using Microsoft.Extensions.Options;

namespace Dotwire.Nats;

/// <summary>Outcome of a presend webhook call (spec §3.8), including "no webhook configured".</summary>
public enum PresendOutcome
{
    /// <summary>No `Presend:Url` configured - the caller should proceed unmodified.</summary>
    NotConfigured,
    Allowed,
    AllowedWithRewrite,
    Rejected,
    Unavailable,
}

public sealed record PresendVerdict(PresendOutcome Outcome, string? Content = null, string? Reason = null);

/// <summary>
/// Calls the operator's presend webhook (spec §3.8) before a message is encrypted and
/// published. One shared, pooled <see cref="HttpClient"/> (via <see cref="IHttpClientFactory"/>)
/// for both presend and postsend.
/// </summary>
public sealed class PresendWebhookClient(IHttpClientFactory httpClientFactory, IOptions<WebhooksOptions> options, ILogger<PresendWebhookClient> logger, DotwireMetrics metrics)
{
    public const string HttpClientName = "dotwire-webhooks";
    public const long MaxResponseBytes = 1024 * 1024;
    public const string EventHeader = "X-Dotwire-Event";
    public const string TimestampHeader = "X-Dotwire-Timestamp";

    public bool IsConfigured => !string.IsNullOrEmpty(options.Value.Presend.Url);

    public async Task<PresendVerdict> EvaluateAsync(Guid roomId, string senderId, string content, DateTimeOffset time, string source, CancellationToken ct)
    {
        var presend = options.Value.Presend;
        if (string.IsNullOrEmpty(presend.Url))
            return new PresendVerdict(PresendOutcome.NotConfigured);

        var request = new PresendWebhookRequest(roomId, senderId, content, time, source);
        var body = JsonSerializer.SerializeToUtf8Bytes(request, DotwireJsonContext.Default.PresendWebhookRequest);
        var secret = WebhookEnvelope.DecodeSecret(options.Value.Secret, WebhookUrlRules.SecretSetting);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(presend.TimeoutMs));

            using var httpRequest = BuildSealedRequest(
                presend.Url, "presend", body, secret, DateTimeOffset.UtcNow, out var salt, out var timestamp);
            var client = httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(httpRequest, cts.Token);

            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                return Unavailable(presend, "non-200 response from presend webhook", content);

            var sealedReply = await response.Content.ReadAsByteArrayAsync(cts.Token);
            var json = WebhookEnvelope.OpenReply(secret, timestamp, salt, sealedReply);
            if (json is null)
                return Unavailable(presend, "presend webhook reply is not sealed for this request", content);

            PresendWebhookResponse? responseBody;
            try
            {
                responseBody = JsonSerializer.Deserialize(json, DotwireJsonContext.Default.PresendWebhookResponse);
            }
            catch (JsonException)
            {
                responseBody = null;
            }
            if (responseBody is null)
                return Unavailable(presend, "unparseable presend webhook response", content);
            if (!responseBody.Allow)
            {
                metrics.PresendResult("rejected");
                return new PresendVerdict(PresendOutcome.Rejected, Reason: responseBody.Reason);
            }

            if (responseBody.Content is not null && responseBody.Content != content)
            {
                metrics.PresendResult("allowed_with_rewrite");
                return new PresendVerdict(PresendOutcome.AllowedWithRewrite, Content: responseBody.Content);
            }

            metrics.PresendResult("allowed");
            return new PresendVerdict(PresendOutcome.Allowed, Content: content);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning("Presend webhook call failed: {Error}", ex.Message);
            return Unavailable(presend, ex.Message, content);
        }
    }

    private PresendVerdict Unavailable(PresendOptions presend, string reason, string originalContent)
    {
        if (presend.FailPolicy == PresendFailPolicy.Open)
        {
            metrics.PresendResult("failed_open");
            logger.LogWarning("Presend webhook unavailable ({Reason}); FailPolicy=Open, publishing original content", reason);
            return new PresendVerdict(PresendOutcome.Allowed, Content: originalContent);
        }

        metrics.PresendResult("unavailable");
        return new PresendVerdict(PresendOutcome.Unavailable, Reason: reason);
    }

    internal static HttpRequestMessage BuildSealedRequest(
        string url, string eventName, ReadOnlySpan<byte> json, byte[] secret, DateTimeOffset now,
        out byte[] salt, out long timestamp)
    {
        timestamp = now.ToUnixTimeSeconds();
        var envelope = WebhookEnvelope.SealRequest(secret, eventName, timestamp, json);
        salt = WebhookEnvelope.SaltOf(envelope);

        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(envelope) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add(EventHeader, eventName);
        request.Headers.Add(TimestampHeader, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return request;
    }
}
