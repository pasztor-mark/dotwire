using Dotwire.Auth;
using Microsoft.IdentityModel.Tokens;

namespace dotwire.Auth;

internal sealed class SlhDsaSignatureProvider(SlhDsaSecurityKey key, string algo) : SignatureProvider(key, algo)
{
    protected override void Dispose(bool _)
    {
    }

    public override byte[] Sign(byte[] input)
    {
        throw new NotSupportedException("dotwire verifies tokens and won't sign any.");
    }

    public override bool Verify(byte[] input, byte[] signature)
        => key.Key.VerifyData(input, signature);

    public override bool Verify(byte[] input, int inputOffset, int inputLength, byte[] signature, int signatureOffset,
        int signatureLength) => key.Key.VerifyData(input.AsSpan(inputOffset, inputLength),
        signature.AsSpan(signatureOffset, signatureLength));
}