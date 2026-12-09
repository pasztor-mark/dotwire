#pragma warning disable SYSLIB5006

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Dotwire.Crypto;
using Microsoft.IdentityModel.Tokens;

namespace Dotwire.Auth;

public sealed class SlhDsaSecurityKey : AsymmetricSecurityKey
{
    internal const int MaxVerifiedSignatures = 200_000;
    private static readonly long VerifiedTtl = 10 * 60 * Stopwatch.Frequency;

    private readonly VerifiedSignatureCache _verified = new(MaxVerifiedSignatures);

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
        if (_verified.Contains(id, now))
            return true;

        if (!Key.VerifyData(input, signature))
            return false;

        _verified.Add(id, now, VerifiedTtl);
        return true;
    }
}

internal sealed class VerifiedSignatureCache(int capacity)
{
    private readonly ConcurrentDictionary<string, long> _entries = new(StringComparer.Ordinal);
    private int _pruning;

    public int Count => _entries.Count;

    public bool Contains(string id, long now) => _entries.TryGetValue(id, out var expiresAt) && now < expiresAt;

    public void Add(string id, long now, long ttl)
    {
        if (_entries.Count >= capacity)
        {
            if (Interlocked.Exchange(ref _pruning, 1) != 0)
                return;
            try
            {
                Prune(now);
            }
            finally
            {
                Volatile.Write(ref _pruning, 0);
            }
        }
        _entries[id] = now + ttl;
    }

    private void Prune(long now)
    {
        foreach (var entry in _entries)
            if (now >= entry.Value)
                _entries.TryRemove(entry);

        var target = capacity - Math.Max(1, capacity / 10);
        foreach (var entry in _entries)
        {
            if (_entries.Count <= target)
                break;
            _entries.TryRemove(entry.Key, out _);
        }
    }
}
