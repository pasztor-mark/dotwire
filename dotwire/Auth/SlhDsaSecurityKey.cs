#pragma warning disable SYSLIB5006

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Dotwire.Crypto;
using Microsoft.IdentityModel.Tokens;

namespace Dotwire.Auth;

public sealed class SlhDsaSecurityKey : AsymmetricSecurityKey
{
    internal const int MaxVerifiedSignatures = 100_000;
    private static readonly long VerifiedTtl = 10 * 60 * Stopwatch.Frequency;

    private readonly ConcurrentDictionary<string, long> _verified = new(StringComparer.Ordinal);

    internal SlhDsaSecurityKey(SlhDsa key, string algorithm)
    {
        Key = key;
        Algorithm = algorithm;
        CryptoProviderFactory = new CryptoProviderFactory
        {
            CustomCryptoProvider = SlhDsaCryptoProvider.Instance
        };
    }

    internal SlhDsa Key { get; }
    public string Algorithm { get; }

    public override int KeySize => Algorithm == SlhDsaKeys.Sha2_256s ? 256 : 128;
    [Obsolete("Use PrivateKeyStatus instead.")]
    public override bool HasPrivateKey => false;

    public override PrivateKeyStatus PrivateKeyStatus => PrivateKeyStatus.DoesNotExist;

    internal int VerifiedCount => _verified.Count;

    internal bool Verify(ReadOnlySpan<byte> input, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != Key.Algorithm.SignatureSizeInBytes)
            return false;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(input);
        hash.AppendData(signature);
        var id = Convert.ToBase64String(hash.GetHashAndReset());

        var now = Stopwatch.GetTimestamp();
        if (_verified.TryGetValue(id, out var expiresAt) && now < expiresAt)
            return true;

        if (!Key.VerifyData(input, signature))
            return false;

        if (_verified.Count >= MaxVerifiedSignatures)
            _verified.Clear();
        _verified[id] = now + VerifiedTtl;
        return true;
    }
}
