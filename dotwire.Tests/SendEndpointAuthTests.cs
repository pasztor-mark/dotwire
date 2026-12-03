using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace dotwire.Tests;

public class SendEndpointAuthTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SendEndpointAuthTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(b =>
        {
            b.WithoutErasureWorker();
            b.UseSetting("Postgres:Migrate", "false");
            b.UseSetting("ConnectionStrings:PostgresRead", "Host=localhost;Database=dotwire");
            b.UseSetting("ConnectionStrings:PostgresWrite", "Host=localhost;Database=dotwire");
            b.UseSetting("Nats:Enabled", "false");
            b.UseSetting("Dotwire:Encryption:ActiveKeyId", "t1");
            b.UseSetting("Dotwire:Encryption:Keys:t1", Convert.ToBase64String(new byte[32]));
            b.UseSetting("Auth:Issuer", TestTokens.Issuer);
            b.UseSetting("Auth:Audience", TestTokens.Audience);
            b.UseSetting($"Auth:Keys:{TestKeys.Kid}", TestKeys.PublicPem);
        });
    }

    private static readonly string Route = $"/rooms/{Guid.NewGuid()}/messages";

    private HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Send(HttpClient client) =>
        client.PostAsJsonAsync(Route, new { content = "hi" });

    [Fact]
    public async Task NoToken_Is401()
    {
        var response = await Send(Client());
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GarbageToken_Is401()
    {
        var response = await Send(Client("not.a.jwt"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ExpiredToken_Is401()
    {
        var token = TestTokens.Mint("user-1", ttl: TimeSpan.FromMinutes(-30));
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongAudience_Is401()
    {
        var token = TestTokens.Mint("user-1", audience: "someone-else");
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task WrongIssuer_Is401()
    {
        var token = TestTokens.Mint("user-1", issuer: "evil-host");
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UnknownKid_Is401()
    {
        var token = TestTokens.Mint("user-1", privateKeyPem:TestKeys.OtherPrivatePem, kid: "unknown-kid");
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MissingRole_Is401()
    {
        var token = TestTokens.Mint("user-1", role: null);
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task MissingKid_Is401()
    {

        var token = TestTokens.Jws(
            new JsonObject { ["alg"] = "SLH-DSA-SHA2-128s", ["typ"] = "JWT" }, Claims(), TestKeys.PrivatePem);
        
        var response = await Send(Client(token));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Hs256Token_Is401()
    {
        var signingInput = Encode(new JsonObject { ["alg"] = "HS256", ["kid"] = TestKeys.Kid, ["typ"] = "JWT" }) +
                           "." + Encode(Claims());
        var mac = HMACSHA256.HashData(RandomNumberGenerator.GetBytes(32), Encoding.ASCII.GetBytes(signingInput));

        var response = await Send(Client(signingInput + "." + Base64Url.EncodeToString(mac)));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
    
    private static JsonObject Claims() => new()
    {
        ["iss"] = TestTokens.Issuer,
        ["aud"] = TestTokens.Audience,
        ["sub"] = "user-1",
        ["dw:role"] = "member",
        ["exp"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds(),
    };

    private static string Encode(JsonObject json) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(json.ToJsonString()));
}
