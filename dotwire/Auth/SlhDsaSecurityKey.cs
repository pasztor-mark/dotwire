#pragma warning disable SYSLIB5006

using System.Reflection;
using System.Security.Cryptography;
using Dotwire.Crypto;
using Microsoft.IdentityModel.Tokens;

namespace Dotwire.Auth;

public sealed class SlhDsaSecurityKey : AsymmetricSecurityKey
{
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
}