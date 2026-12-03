#pragma warning disable SYSLIB5006
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Dotwire.Host;

public sealed class DotwireTokenSigner : IDisposable
{
    private readonly DotwireHostOptions _options;
    private readonly SlhDsa _key;
    private readonly string _encodedHeader;

    public DotwireTokenSigner(DotwireHostOptions options)
    {
        if (!SlhDsa.IsSupported)
            throw new PlatformNotSupportedException(
                "Dotwire.Host signs tokens with SLH-DSA, which needs Linux with OpenSSL 3.5 or later. " +
                "Windows and macOS are not supported; run the host in Docker, or use @dotwire/host on Node 24.8.0 or later.");
        if (!options.PrivateKeyPem.Contains("-----BEGIN PRIVATE KEY-----", StringComparison.Ordinal))
            throw new ArgumentException(
                "PrivateKeyPem must be a PKCS#8 SLH-DSA private key (-----BEGIN PRIVATE KEY-----).", nameof(options));

        SlhDsa key;
        try
        {
            key = SlhDsa.ImportFromPem(options.PrivateKeyPem);
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            throw new ArgumentException(
                "PrivateKeyPem is not an SLH-DSA private key. RSA keys are no longer supported; see UPGRADING.md, v0.6.1.",
                nameof(options), ex);
        }

        var algorithm = key.Algorithm == SlhDsaAlgorithm.SlhDsaSha2_256s ? "SLH-DSA-SHA2-256s"
            : key.Algorithm == SlhDsaAlgorithm.SlhDsaSha2_128s ? "SLH-DSA-SHA2-128s"
            : null;
        if (algorithm is null)
        {
            var name = key.Algorithm.Name;
            key.Dispose();
            throw new ArgumentException(
                $"PrivateKeyPem is {name}; use SLH-DSA-SHA2-256s (recommended) or SLH-DSA-SHA2-128s.", nameof(options));
        }

        Algorithm = algorithm;
        _options = options;
        _key = key;
        _encodedHeader = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(
            new JwsHeaderDto(Algorithm, options.KeyId, "JWT"), DotwireHostJsonContext.Default.JwsHeaderDto));
    }

    public string Algorithm { get; }

    public string MintToken(
        string userId,
        string role = "member",
        string? displayName = null,
        TimeSpan? ttl = null,
        string? actor = null)
    {
        if (role is not ("member" or "auditor" or "admin"))
            throw new ArgumentException($"Unknown dotwire role '{role}'; expected member, auditor or admin.", nameof(role));

        var now = DateTimeOffset.UtcNow;
        var claims = new TokenClaimsDto(
            _options.Issuer,
            userId,
            _options.Audience,
            now.ToUnixTimeSeconds(),
            now.ToUnixTimeSeconds(),
            now.Add(ttl ?? TimeSpan.FromMinutes(15)).ToUnixTimeSeconds(),
            role,
            string.IsNullOrWhiteSpace(displayName) ? null : displayName,
            string.IsNullOrWhiteSpace(actor) ? null : actor);

        var signingInput = _encodedHeader + "." + Base64Url.EncodeToString(
            JsonSerializer.SerializeToUtf8Bytes(claims, DotwireHostJsonContext.Default.TokenClaimsDto));
        var signature = _key.SignData(Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }

    public void Dispose() => _key.Dispose();
}