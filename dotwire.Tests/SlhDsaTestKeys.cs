#pragma warning disable SYSLIB5006

using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace dotwire.Tests;

public static class SlhDsaTestKeys
{
    private static readonly ConcurrentDictionary<string, SlhDsa> Loaded = new(StringComparer.Ordinal);

    public static (string PublicPem, string PrivatePem) Generate(string algo)
    {
        using var key = SlhDsa.GenerateKey(Parse(algo));
        return (key.ExportSubjectPublicKeyInfoPem(), key.ExportPkcs8PrivateKeyPem());
        
    }

    public static string? AlgorithmOf(string pem) => Load(pem).Algorithm.Name;

    private static SlhDsa Load(string pem) => Loaded.GetOrAdd(pem, static p => SlhDsa.ImportFromPem(p));
    public static byte[] Sign(string privatePem, byte[] data) => Load(privatePem).SignData(data);

    private static SlhDsaAlgorithm Parse(string name) => name switch
    {
        "SLH-DSA-SHA2-128s" => SlhDsaAlgorithm.SlhDsaSha2_128s,
        "SLH-DSA-SHA2-256s" => SlhDsaAlgorithm.SlhDsaSha2_256s,
        "SLH-DSA-SHA2-192s" => SlhDsaAlgorithm.SlhDsaSha2_192s,
        "SLH-DSA-SHA2-128f" => SlhDsaAlgorithm.SlhDsaSha2_128f,
        "SLH-DSA-SHAKE-128s" => SlhDsaAlgorithm.SlhDsaShake128s,
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown SLH-DSA parameter set"),
    };
}