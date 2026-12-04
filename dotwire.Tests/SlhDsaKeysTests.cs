using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using dotwire.Auth;
using Dotwire.Auth;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace dotwire.Tests;

public class SlhDsaKeysTests
{
    [Theory]
    [InlineData(SlhDsaKeys.Sha2_256s)]
    [InlineData(SlhDsaKeys.Sha2_128s)]
    public void Import_AcceptsBothVariants_AndRecordsWhichOne(string variant)
    {
        var (publicPem, _) = SlhDsaTestKeys.Generate(variant);

        var key = SlhDsaKeys.ImportPublicKey("k1", publicPem);

        Assert.Equal(variant, key.Algorithm);
        Assert.Equal("k1", key.KeyId);
        Assert.Equal(PrivateKeyStatus.DoesNotExist, key.PrivateKeyStatus);
    }

    [Theory]
    [InlineData("SLH-DSA-SHA2-192s")]
    [InlineData("SLH-DSA-SHA2-128f")]
    [InlineData("SLH-DSA-SHAKE-128s")]
    public void Import_RejectsOtherParamSets(string variant)
    {
        var (publicPem, _) = SlhDsaTestKeys.Generate(variant);

        var ex = Assert.Throws<InvalidOperationException>(() => SlhDsaKeys.ImportPublicKey("k1", publicPem));
        Assert.Contains(variant, ex.Message);
    }

    [Fact]
    public void Import_RejectsPrivateKey()
    {
        var (_, privatePem) = SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_256s);

        var ex = Assert.Throws<InvalidOperationException>(() => SlhDsaKeys.ImportPublicKey("k1", privatePem));
        Assert.Contains("must be a public key", ex.Message);
    }

    [Fact]
    public void Import_RejectsRsa()
    {
        using var rsa = RSA.Create(2048);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            SlhDsaKeys.ImportPublicKey("k1", rsa.ExportSubjectPublicKeyInfoPem()));
        Assert.Contains("UPGRADING.md", ex.Message);
    }

    [Fact]
    public void Import_RejectsGarbage() =>
        Assert.Throws<InvalidOperationException>(() => SlhDsaKeys.ImportPublicKey("k1", "not a pem"));

    [Fact]
    public void SignatureProvider_VerifiesBothOverloads_RefusesSigning()
    {
        var (publicPem, privatePem) = SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_128s);
        var key = SlhDsaKeys.ImportPublicKey("k1", publicPem);

        var data = "header.payload"u8.ToArray();
        var signature = SlhDsaTestKeys.Sign(privatePem, data);

        using var provider = new SlhDsaSignatureProvider(key, SlhDsaKeys.Sha2_128s);

        Assert.True(provider.Verify(data, signature));

        byte[] padded = [9, .. data, 9];
        byte[] paddedSignature = [7, .. signature, 7];

        Assert.True(provider.Verify(padded, 1, data.Length, paddedSignature, 1, signature.Length));

        signature[100] ^= 1;
        Assert.False(provider.Verify(data, signature));
        Assert.Throws<NotSupportedException>(() => provider.Sign(data));
    }

    [Fact]
    public void CryptoProvider_AcceptsOnlyTheKeysOwnVariant()
    {
        var key256 = SlhDsaKeys.ImportPublicKey("a", SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_256s).PublicPem);
        var key128 = SlhDsaKeys.ImportPublicKey("b", SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_128s).PublicPem);
        var provider = key256.CryptoProviderFactory.CustomCryptoProvider;

        Assert.True(provider.IsSupportedAlgorithm(SlhDsaKeys.Sha2_256s, key256));
        Assert.False(provider.IsSupportedAlgorithm(SlhDsaKeys.Sha2_128s, key256));
        Assert.False(provider.IsSupportedAlgorithm(SlhDsaKeys.Sha2_256s, key128));
        Assert.False(provider.IsSupportedAlgorithm(SecurityAlgorithms.RsaSha256, key256));
        Assert.False(provider.IsSupportedAlgorithm(SlhDsaKeys.Sha2_256s, new SymmetricSecurityKey(new byte[32])));
    }

    [Theory]
    [InlineData(SlhDsaKeys.Sha2_128s, SlhDsaKeys.Sha2_128s, true)]
    [InlineData(SlhDsaKeys.Sha2_256s, SlhDsaKeys.Sha2_256s, true)]
    [InlineData(SlhDsaKeys.Sha2_128s, SlhDsaKeys.Sha2_256s, false)]
    [InlineData(SlhDsaKeys.Sha2_256s, SlhDsaKeys.Sha2_128s, false)]
    public async Task Handler_ValidatesOnlyWhenAlgMatchesTheKey(string keyVariant, string headerAlg, bool valid)
    {
        var (publicPem, privatePem) = SlhDsaTestKeys.Generate(keyVariant);
        var key = SlhDsaKeys.ImportPublicKey("k1", publicPem);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signingInput = Encode($$"""{"alg":"{{headerAlg}}","kid":"k1","typ":"JWT"}""") + "." +
                           Encode($$"""{"iss":"host","aud":"dotwire","sub":"u1","nbf":{{now}},"exp":{{now + 300}}}""");
        var token = signingInput + "." +
                    Base64Url.EncodeToString(SlhDsaTestKeys.Sign(privatePem, Encoding.ASCII.GetBytes(signingInput)));

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = "host",
            ValidAudience = "dotwire",
            ValidAlgorithms = SlhDsaKeys.Algorithms,
            IssuerSigningKey = key,
        });

        Assert.Equal(valid, result.IsValid);
    }

    private static string Encode(string json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json));
}