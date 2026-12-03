using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dotwire.Api;
using Dotwire.Auth;
using Dotwire.Host;
using Dotwire.Nats;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace dotwire.Tests;

public class GoldenVectorTests
{
    private const long Timestamp = 1_800_000_000;

    private static JsonElement Load(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name))).RootElement;

    [Fact]
    public void WriteServerVectors()
    {
        var dir = Environment.GetEnvironmentVariable("DOTWIRE_WRITE_VECTORS");
        Assert.SkipWhen(string.IsNullOrEmpty(dir), "set DOTWIRE_WRITE_VECTORS=<dir> to regenerate pq-vectors.server.json");

        var secret = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var plaintext = JsonSerializer.Serialize(
            new PresendWebhookRequest(Guid.Parse("55555555-5555-4555-8555-555555555555"), "golden-server", "golden",
                DateTimeOffset.Parse("2027-01-15T08:00:00Z", CultureInfo.InvariantCulture), "member"),
            DotwireJsonContext.Default.PresendWebhookRequest);
        const string replyPlaintext = """{"allow":true,"content":"golden!"}""";
        var request = WebhookEnvelope.SealRequest(secret, "presend", Timestamp, Encoding.UTF8.GetBytes(plaintext));
        var reply = WebhookEnvelope.SealReply(secret, Timestamp, WebhookEnvelope.SaltOf(request), Encoding.UTF8.GetBytes(replyPlaintext));

        var vectors = new JsonObject
        {
            ["secret"] = Convert.ToBase64String(secret),
            ["timestamp"] = Timestamp,
            ["plaintext"] = plaintext,
            ["request"] = Convert.ToBase64String(request),
            ["replyPlaintext"] = replyPlaintext,
            ["reply"] = Convert.ToBase64String(reply),
        };
        File.WriteAllText(Path.Combine(dir!, "pq-vectors.server.json"), vectors.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task NodeMintedTokens_VerifyInDotwire(int index)
    {
        var vector = Load("pq-vectors.node.json").GetProperty("tokens")[index];
        var key = SlhDsaKeys.ImportPublicKey(vector.GetProperty("kid").GetString()!, vector.GetProperty("publicPem").GetString()!);

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(vector.GetProperty("token").GetString(), new TokenValidationParameters
        {
            ValidIssuer = "golden-host",
            ValidAudience = "dotwire",
            ValidAlgorithms = SlhDsaKeys.Algorithms,
            IssuerSigningKeyResolver = (_, _, kid, _) => kid == key.KeyId ? [key] : [],
            ValidateLifetime = false,
        });

        Assert.True(result.IsValid, result.Exception?.Message);
    }

    [Fact]
    public void NodeSealedRequestAndReply_OpenInDotwire()
    {
        var v = Load("pq-vectors.node.json");
        var secret = Convert.FromBase64String(v.GetProperty("secret").GetString()!);
        var timestamp = v.GetProperty("timestamp").GetInt64();
        var request = Convert.FromBase64String(v.GetProperty("request").GetString()!);
        var reply = Convert.FromBase64String(v.GetProperty("reply").GetString()!);

        Assert.Equal(v.GetProperty("plaintext").GetString(),
            Encoding.UTF8.GetString(WebhookEnvelope.OpenRequest(secret, "presend", timestamp, request)!));
        Assert.Equal(v.GetProperty("replyPlaintext").GetString(),
            Encoding.UTF8.GetString(WebhookEnvelope.OpenReply(secret, timestamp, WebhookEnvelope.SaltOf(request), reply)!));
    }

    [Theory]
    [InlineData("pq-vectors.node.json")]
    [InlineData("pq-vectors.server.json")]
    public async Task SealedRequests_FromEitherSide_AreAnsweredByDotwireHost(string file)
    {
        var v = Load(file);
        var secretText = v.GetProperty("secret").GetString()!;
        var timestamp = v.GetProperty("timestamp").GetInt64();
        var request = Convert.FromBase64String(v.GetProperty("request").GetString()!);
        var options = new DotwireHostOptions
        {
            BaseUrl = new Uri("http://test.local"),
            Issuer = "golden-host",
            KeyId = "k",
            PrivateKeyPem = TestKeys.PrivatePem,
            WebhookSecret = secretText,
            WebhookTimestampTolerance = TimeSpan.FromDays(36500),
        };
        using var signer = new DotwireTokenSigner(options);
        var client = new DotwireHostClient(new HttpClient(), signer, options);

        var result = await client.HandlePresendWebhookAsync(
            new MemoryStream(request), new WebhookHeaders(timestamp.ToString(CultureInfo.InvariantCulture)),
            TestContext.Current.CancellationToken);

        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(WebhookEnvelope.OpenReply(Convert.FromBase64String(secretText), timestamp, WebhookEnvelope.SaltOf(request), result.Body));
    }
}