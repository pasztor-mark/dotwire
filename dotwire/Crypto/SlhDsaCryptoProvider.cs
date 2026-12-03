using dotwire.Auth;
using Dotwire.Auth;
using Microsoft.IdentityModel.Tokens;

namespace Dotwire.Crypto;

internal sealed class SlhDsaCryptoProvider : ICryptoProvider 
{
    public static readonly SlhDsaCryptoProvider Instance = new();

    public bool IsSupportedAlgorithm(string algorithm, params object[] args) => 
        args is [SlhDsaSecurityKey key, ..] && key.Algorithm == algorithm;

    public object Create(string algorithm, params object[] args) =>
        IsSupportedAlgorithm(algorithm, args)
            ? new SlhDsaSignatureProvider((SlhDsaSecurityKey)args[0], algorithm)
            : throw new NotSupportedException($"{algorithm} does not match the key's SLH-DSA variant");

    public void Release(object cryptoInstance)
    {
        if (cryptoInstance is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}