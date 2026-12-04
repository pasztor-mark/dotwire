using System.Security.Cryptography;

#pragma warning disable SYSLIB5006
namespace Dotwire.Auth;

public class SlhDsaKeys
{

    public const string Sha2_256s = "SLH-DSA-SHA2-256s";
    public const string Sha2_128s = "SLH-DSA-SHA2-128s";

    public static readonly string[] Algorithms = [Sha2_256s, Sha2_128s];

    public const string UnsupportedPlatform = "SLH-DSA requires Linux with OpenSSL 3.5 or later (e.g. dotwire image). "
                                              + "macOS and Windows are not supported. Run dotwire in Docker.";

    public static SlhDsaSecurityKey ImportPublicKey(string kid, string pem)
    {
        if (!SlhDsa.IsSupported)
        {
            throw new InvalidOperationException(UnsupportedPlatform);
        }

        if (pem.Contains("PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"kid must be a public key, not a private key.");
        }

        SlhDsa key;
        try
        {
            key = SlhDsa.ImportFromPem(pem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new InvalidOperationException($"Auth:Keys:kid is not an SLH-DSA public key. " +
                                                "RSA keys are no longer accepted. See UPGRADING.md.");
        }

        var algo = AlgorithmOf(key.Algorithm);
        if (algo is null)
        {
            var name = key.Algorithm.Name;
            key.Dispose();
            throw new InvalidOperationException(
                $"Auth:Keys:kid is {name}. Only {Sha2_256s} (recommended) and {Sha2_128s} are supported.");
        }

        return new SlhDsaSecurityKey(key, algo)
        {
            KeyId = kid
        };
    }

    private static string? AlgorithmOf(SlhDsaAlgorithm algo) => algo == SlhDsaAlgorithm.SlhDsaSha2_256s ? Sha2_256s :
        algo == SlhDsaAlgorithm.SlhDsaSha2_128s ? Sha2_128s : null;
}