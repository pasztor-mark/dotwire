using System.Security.Cryptography;
using Dotwire.Configuration;
using Dotwire.Nats;

namespace Dotwire.Auth;

public static class TicketSecretRules
{
    public const string Setting = "Auth:TicketSecret";

    public static byte[] Resolve(AuthOptions auth, NodeRole role)
    {
        if (!IsNodeLocal(auth))
            return WebhookEnvelope.DecodeSecret(auth.TicketSecret, Setting);

        if (role == NodeRole.Gateway)
            throw new InvalidOperationException(
                $"{Setting} is required on gateway nodes so every gateway redeems the same tickets; b64 of at least {WebhookEnvelope.MinSecretBytes} random bytes. (openssl rand -base64 32)");

        return RandomNumberGenerator.GetBytes(32);
    }

    public static bool IsNodeLocal(AuthOptions auth) => string.IsNullOrEmpty(auth.TicketSecret);
}
