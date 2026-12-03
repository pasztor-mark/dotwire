using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Dotwire.Host;

internal static class WebhookEnvelope
{
    public const int MinSecretBytes = 32;

    private const byte Version = 0x01;
    private const int SaltSize = 32;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static ReadOnlySpan<byte> RequestInfo => "dotwire/webhook/v1/request"u8;
    private static ReadOnlySpan<byte> ReplyInfo => "dotwire/webhook/v1/reply"u8;

    public static byte[] DecodeSecret(string? base64, string setting)
    {
        if (string.IsNullOrEmpty(base64))
            throw new InvalidOperationException(
                $"{setting} is required: base64 of at least {MinSecretBytes} random bytes (openssl rand -base64 32).");

        byte[] secret;
        try
        {
            secret = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"{setting} is not valid base64 (openssl rand -base64 32).");
        }

        if (secret.Length < MinSecretBytes)
            throw new InvalidOperationException(
                $"{setting} must decode to at least {MinSecretBytes} bytes (got {secret.Length}); use openssl rand -base64 32.");

        return secret;
    }

    public static byte[] SealRequest(byte[] secret, string eventName, long timestamp, ReadOnlySpan<byte> json) =>
        Seal(secret, RequestInfo, RequestAad(eventName, timestamp), json);

    public static byte[]? OpenRequest(byte[] secret, string eventName, long timestamp, ReadOnlySpan<byte> envelope) =>
        Open(secret, RequestInfo, RequestAad(eventName, timestamp), envelope);

    public static byte[] SealReply(byte[] secret, long timestamp, byte[] requestSalt, ReadOnlySpan<byte> json) =>
        Seal(secret, ReplyInfo, ReplyAad(timestamp, requestSalt), json);

    public static byte[]? OpenReply(byte[] secret, long timestamp, byte[] requestSalt, ReadOnlySpan<byte> envelope) =>
        Open(secret, ReplyInfo, ReplyAad(timestamp, requestSalt), envelope);

    public static byte[] SaltOf(ReadOnlySpan<byte> envelope) => envelope.Slice(1, SaltSize).ToArray();

    private static byte[] RequestAad(string eventName, long timestamp) =>
        Encoding.ASCII.GetBytes($"dotwire-webhook-v1\n{eventName}\n{timestamp.ToString(CultureInfo.InvariantCulture)}");

    private static byte[] ReplyAad(long timestamp, byte[] requestSalt) =>
        Encoding.ASCII.GetBytes(
            $"dotwire-webhook-v1-reply\n{timestamp.ToString(CultureInfo.InvariantCulture)}\n{Base64Url.EncodeToString(requestSalt)}");

    private static byte[] Seal(byte[] secret, ReadOnlySpan<byte> info, byte[] aad, ReadOnlySpan<byte> plaintext)
    {
        var envelope = new byte[1 + SaltSize + plaintext.Length + TagSize];
        envelope[0] = Version;
        var salt = envelope.AsSpan(1, SaltSize);
        RandomNumberGenerator.Fill(salt);

        Span<byte> derived = stackalloc byte[KeySize + NonceSize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, derived, salt, info);
        try
        {
            using var aes = new AesGcm(derived[..KeySize], TagSize);
            aes.Encrypt(
                derived[KeySize..],
                plaintext,
                envelope.AsSpan(1 + SaltSize, plaintext.Length),
                envelope.AsSpan(1 + SaltSize + plaintext.Length, TagSize),
                aad);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }

        return envelope;
    }

    private static byte[]? Open(byte[] secret, ReadOnlySpan<byte> info, byte[] aad, ReadOnlySpan<byte> envelope)
    {
        if (envelope.Length < 1 + SaltSize + TagSize || envelope[0] != Version)
            return null;

        var ciphertext = envelope[(1 + SaltSize)..^TagSize];
        var plaintext = new byte[ciphertext.Length];
        Span<byte> derived = stackalloc byte[KeySize + NonceSize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, derived, envelope.Slice(1, SaltSize), info);
        try
        {
            using var aes = new AesGcm(derived[..KeySize], TagSize);
            aes.Decrypt(derived[KeySize..], ciphertext, envelope[^TagSize..], plaintext, aad);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }
}