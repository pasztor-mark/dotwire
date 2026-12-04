using System.Net;
using Dotwire.Configuration;

namespace Dotwire.Nats;

public static class WebhookUrlRules
{
    public const string SecretSetting = "Dotwire:Webhooks:Secret";

    public static void Validate(WebhooksOptions options, bool isDevelopment)
    {
        Check(options.Presend.Url, "Dotwire:Webhooks:Presend:Url", options.AllowInsecureUrls, isDevelopment);
        Check(options.PostSend.Url, "Dotwire:Webhooks:PostSend:Url", options.AllowInsecureUrls, isDevelopment);
        Check(options.Erasure.Url, "Dotwire:Webhooks:Erasure:Url", options.AllowInsecureUrls, isDevelopment);

        var anyUrl = !string.IsNullOrEmpty(options.Presend.Url)
                     || !string.IsNullOrEmpty(options.PostSend.Url)
                     || !string.IsNullOrEmpty(options.Erasure.Url);
        if (anyUrl || !string.IsNullOrEmpty(options.Secret))
            WebhookEnvelope.DecodeSecret(options.Secret, SecretSetting);
    }

    private static void Check(string? url, string name, bool allowInsecure, bool isDevelopment)
    {
        if (string.IsNullOrEmpty(url))
            return;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"{name} must be an absolute http(s) URL.");

        if (uri.Scheme == Uri.UriSchemeHttps)
            return;

        var loopback = uri.IsLoopback || (IPAddress.TryParse(uri.DnsSafeHost, out var ip) && IPAddress.IsLoopback(ip));
        if (isDevelopment && (loopback || allowInsecure))
            return;

        throw new InvalidOperationException(isDevelopment
            ? $"{name} must use https (or a loopback host); set Dotwire:Webhooks:AllowInsecureUrls=true to override in Development."
            : $"{name} must use https outside Development; AllowInsecureUrls and the loopback exception apply only in Development.");
    }
}