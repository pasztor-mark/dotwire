using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;

namespace dotwire.Tests;

public static class TestKeys
{
    public const string Kid = "test-key-1";

    private static readonly (string PublicPem, string PrivatePem) Pair = SlhDsaTestKeys.Generate("SLH-DSA-SHA2-128s");

    public static string PublicPem => Pair.PublicPem;

    public static string PrivatePem => Pair.PrivatePem;

    public static string OtherPrivatePem { get; } = SlhDsaTestKeys.Generate("SLH-DSA-SHA2-128s").PrivatePem;
}

public static class TestTokens
{
    public const string Issuer = "test-host";
    public const string Audience = "dotwire";

    public static string Mint(
        string sub,
        string? role = "member",
        string? issuer = Issuer,
        string? audience = Audience,
        TimeSpan? ttl = null,
        string? privateKeyPem = null,
        string kid = TestKeys.Kid,
        bool includeIat = true,
        DateTime? issuedAt = null,
        string? actor = null,
        string? alg = null)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new JsonObject { ["sub"] = sub };
        if (issuer is not null)
            payload["iss"] = issuer;
        if (audience is not null)
            payload["aud"] = audience;
        if (role is not null)
            payload["dw:role"] = role;
        if (actor is not null)
            payload["dw:actor"] = actor;
        payload["nbf"] = now.AddMinutes(-1).ToUnixTimeSeconds();
        if (includeIat)
            payload["iat"] = (issuedAt is { } at ? new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)) : now).ToUnixTimeSeconds();
        payload["exp"] = now.Add(ttl ?? TimeSpan.FromMinutes(15)).ToUnixTimeSeconds();

        var pem = privateKeyPem ?? TestKeys.PrivatePem;
        var header = new JsonObject { ["alg"] = alg ?? SlhDsaTestKeys.AlgorithmOf(pem), ["kid"] = kid, ["typ"] = "JWT" };
        return Jws(header, payload, pem);
    }

    public static string Jws(JsonObject header, JsonObject payload, string privateKeyPem)
    {
        var signingInput = Encode(header) + "." + Encode(payload);
        var signature = SlhDsaTestKeys.Sign(privateKeyPem, Encoding.ASCII.GetBytes(signingInput));
        return signingInput + "." + Base64Url.EncodeToString(signature);
    }

    private static string Encode(JsonObject json) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json.ToJsonString()));
}