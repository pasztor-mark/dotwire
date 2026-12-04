using System.Security.Cryptography;
using Dotwire.Auth;
using Dotwire.Configuration;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace dotwire.Tests;

public class SigningKeyRingTests
{
private static readonly (string PublicPem, string PrivatePem) Key256 =
        SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_256s);
    private static readonly (string PublicPem, string PrivatePem) Key128 =
        SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_128s);

    private static AuthOptions Options(params (string Kid, string Pem)[] keys) => new()
    {
        Issuer = "host",
        Audience = "dotwire",
        Keys = keys.ToDictionary(k => k.Kid, k => k.Pem),
    };

    [Fact]
    public void Resolve_FindsEachInlineKeyByKid_WithMixedVariants()
    {
        var ring = new SigningKeyRing(Options(("a", Key256.PublicPem), ("b", Key128.PublicPem)));

        Assert.Equal(SlhDsaKeys.Sha2_256s, Assert.IsType<SlhDsaSecurityKey>(Assert.Single(ring.Resolve("a"))).Algorithm);
        Assert.Equal(SlhDsaKeys.Sha2_128s, Assert.IsType<SlhDsaSecurityKey>(Assert.Single(ring.Resolve("b"))).Algorithm);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("A")]
    public void Resolve_UnknownOrMissingKid_ReturnsNothing(string? kid) =>
        Assert.Empty(new SigningKeyRing(Options(("a", Key256.PublicPem))).Resolve(kid));

    [Fact]
    public void NoKeys_FailsStartup()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new SigningKeyRing(Options()));
        Assert.Contains("Auth:Keys", ex.Message);
    }

    [Fact]
    public void MissingIssuer_FailsStartup() =>
        Assert.Throws<InvalidOperationException>(
            () => new SigningKeyRing(new AuthOptions { Audience = "dotwire", Keys = { ["a"] = Key256.PublicPem } }));

    [Fact]
    public void PrivateKey_FailsStartup() =>
        Assert.Throws<InvalidOperationException>(() => new SigningKeyRing(Options(("a", Key256.PrivatePem))));

    [Fact]
    public void RsaKey_FailsStartup()
    {
        using var rsa = RSA.Create(2048);
        Assert.Throws<InvalidOperationException>(
            () => new SigningKeyRing(Options(("a", rsa.ExportSubjectPublicKeyInfoPem()))));
    }

    [Fact]
    public void OtherParameterSet_FailsStartup() =>
        Assert.Throws<InvalidOperationException>(
            () => new SigningKeyRing(Options(("a", SlhDsaTestKeys.Generate("SLH-DSA-SHA2-192s").PublicPem))));

    [Theory]
    [InlineData("JwksUrl", "https://host.example/.well-known/jwks.json")]
    [InlineData("JwksRefreshMinutes", "5")]
    [InlineData("AllowInsecureJwksUrl", "true")]
    public void RemovedJwksSettings_FailStartup_PointingToTheUpgradeGuide(string name, string value)
    {
        var auth = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [name] = value })
            .Build();

        var ex = Assert.Throws<InvalidOperationException>(() => SigningKeyRing.RejectRemovedSettings(auth));

        Assert.Contains($"Auth:{name}", ex.Message);
        Assert.Contains("UPGRADING.md", ex.Message);
    }

    [Fact]
    public void NoRemovedSettings_Passes() =>
        SigningKeyRing.RejectRemovedSettings(new ConfigurationBuilder().Build());
}
