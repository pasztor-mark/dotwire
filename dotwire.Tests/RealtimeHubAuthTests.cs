using System.Buffers.Text;
using System.Security.Cryptography;
using Dotwire.Auth;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace dotwire.Tests;

public class RealtimeHubAuthTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RealtimeHubAuthTests(WebApplicationFactory<Program> factory)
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

    [Fact]
    public async Task NoToken_ConnectionFails()
    {
        await using var connection = BuildConnection();
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ExpiredToken_ConnectionFails()
    {
        var token = TestTokens.Mint("user-1", ttl: TimeSpan.FromMinutes(-30));
        await using var connection = BuildConnection(token);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task InvalidRole_ConnectionFails()
    {
        var token = TestTokens.Mint("user-1", role: "superadmin");
        await using var connection = BuildConnection(token);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task UnknownKid_ConnectionFails()
    {
        var token = TestTokens.Mint("user-1", privateKeyPem: TestKeys.OtherPrivatePem, kid: "unknown-kid");
        await using var connection = BuildConnection(token);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ValidToken_ConnectsSuccessfully()
    {
        var token = TestTokens.Mint("user-1");
        await using var connection = BuildConnection(token);
        await connection.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HubConnectionState.Connected, connection.State);
        await connection.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LongPollingTransport_IsRejected()
    {
        var token = TestTokens.Mint("user-1");
        await using var connection = BuildConnection(token, HttpTransportType.LongPolling);
        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    private HubConnection BuildConnection(string? token = null, HttpTransportType transports = HttpTransportType.WebSockets) =>
        BuildConnection(_factory, token, transports);

    private static HubConnection BuildConnection(
        WebApplicationFactory<Program> factory, string? token,
        HttpTransportType transports = HttpTransportType.WebSockets)
    {
        return new HubConnectionBuilder()
            .WithUrl(new Uri(factory.Server.BaseAddress, "/hub/rooms"), options =>
            {
                options.Transports = transports;
                options.HttpMessageHandlerFactory = _ => factory.Server.CreateHandler();
                options.WebSocketFactory = async (context, ct) =>
                {
                    var wsClient = factory.Server.CreateWebSocketClient();
                    if (token is not null)
                        wsClient.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {TestTickets.Exchange(factory, token)}";
                    return await wsClient.ConnectAsync(context.Uri, ct);
                };
                if (token is not null)
                {
                    options.AccessTokenProvider = async () => await TestTickets.ExchangeAsync(factory, token);
                }
            })
            .Build();
    }
    
    private static readonly (string PublicPem, string PrivatePem) Key256 = SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_256s);

    private WebApplicationFactory<Program> WithKey256() =>
        _factory.WithWebHostBuilder(b => b.UseSetting("Auth:Keys:k256", Key256.PublicPem));

    [Fact]
    public async Task Token256_WithItsOwnKey_Connects()
    {
        var token = TestTokens.Mint("user-1", privateKeyPem: Key256.PrivatePem, kid: "k256");
        await using var connection = BuildConnection(WithKey256(), token);

        await connection.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Theory]
    [InlineData(SlhDsaKeys.Sha2_128s)]
    [InlineData("RS256")]
    public async Task Token256_LabelledWithAnotherAlg_IsRefused(string alg)
    {
        var token = TestTokens.Mint("user-1", privateKeyPem: Key256.PrivatePem, kid: "k256", alg: alg);
        await using var connection = BuildConnection(WithKey256(), token);

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Token128_PresentedUnderThe256sKid_IsRefused()
    {
        var token = TestTokens.Mint("user-1", kid: "k256");
        await using var connection = BuildConnection(WithKey256(), token);

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task BitFlippedSignature_IsRefused()
    {
        var parts = TestTokens.Mint("user-1").Split('.');
        var signature = Base64Url.DecodeFromChars(parts[2]);
        signature[signature.Length / 2] ^= 1;
        await using var connection = BuildConnection($"{parts[0]}.{parts[1]}.{Base64Url.EncodeToString(signature)}");

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(TestContext.Current.CancellationToken));
    }
}
