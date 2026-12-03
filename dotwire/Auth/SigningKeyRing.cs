using System.Net;
using System.Security.Cryptography;
using Dotwire.Configuration;
using Microsoft.IdentityModel.Tokens;

namespace Dotwire.Auth;

public sealed class SigningKeyRing
{
    private static readonly string[] RemovedSettings = ["JwksUrl", "JwksRefreshMinutes", "AllowInsecureJwksUrl"];
    private readonly Dictionary<string, SecurityKey> _keys = new(StringComparer.Ordinal);

    public SigningKeyRing(AuthOptions opt)
    {
        if (string.IsNullOrEmpty(opt.Issuer) || string.IsNullOrEmpty(opt.Audience))
        {
            throw new InvalidOperationException("Auth:Issuer and Auth:Audience must be configured.");
        }

        if (opt.Keys.Count == 0)
        {
            throw new InvalidOperationException(
                "Configure at least one, ideally more verification keys: Auth:Keys:{kid} = an SLH-DSA-SHA2-256s or " +
                "SLH-DSA-SHA2-128s public key (SPKI PEM).");
        }

        foreach (var (kid, pem) in opt.Keys)
        {
            _keys[kid] = SlhDsaKeys.ImportPublicKey(kid, pem);
        }
    }
    
    public IEnumerable<SecurityKey> Resolve(string? kid) => kid is not null && _keys.TryGetValue(kid, out var key) ? [key] : Array.Empty<SecurityKey>();

    public static void RejectRemovedSettings(IConfiguration auth)
    {
        foreach (var name in RemovedSettings)
        {
            if (!string.IsNullOrEmpty(auth[name]))
                throw new InvalidOperationException(
                    $"Auth:{name} was removed in v0.6.1: verification keys are inline only. See UPGRADING.md."
                );
        }
    }
}
