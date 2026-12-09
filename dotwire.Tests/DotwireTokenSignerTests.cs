using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Dotwire.Auth;
using Dotwire.Host;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace dotwire.Tests;

public class DotwireTokenSignerTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DotwireHostOptions Options(string privatePem) => new()
    {
        BaseUrl = new Uri("http://test.local"),
        Issuer = TestTokens.Issuer,
        Audience = TestTokens.Audience,
        KeyId = "sdk",
        PrivateKeyPem = privatePem,
    };

    [Theory]
    [InlineData(SlhDsaKeys.Sha2_256s)]
    [InlineData(SlhDsaKeys.Sha2_128s)]
    public async Task SdkToken_CarriesTheKeysVariant_AndDotwireAcceptsIt(string variant)
    {
        var (publicPem, privatePem) = SlhDsaTestKeys.Generate(variant);
        using var signer = new DotwireTokenSigner(Options(privatePem));
        var token = signer.MintToken("u1", actor: "host-admin");
        var app = OfflineApp.Create(factory, configure: b => b.UseSetting("Auth:Keys:sdk", publicPem));

        using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[0]));
        Assert.Equal(variant, header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("sdk", header.RootElement.GetProperty("kid").GetString());

        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/hub/rooms"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) =>
                {
                    var ws = app.Server.CreateWebSocketClient();
                    ws.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {TestTickets.Exchange(app, token)}";
                    return await ws.ConnectAsync(context.Uri, ct);
                };
            })
            .Build();
        await connection.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public void OtherParameterSet_FailsAtConstruction()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => new DotwireTokenSigner(Options(SlhDsaTestKeys.Generate("SLH-DSA-SHA2-192s").PrivatePem)));
        Assert.Contains("SLH-DSA-SHA2-192s", ex.Message);
    }

    [Fact]
    public void RsaOrPublicKey_FailsAtConstruction()
    {
        using var rsa = RSA.Create(2048);
        Assert.Throws<ArgumentException>(() => new DotwireTokenSigner(Options(rsa.ExportPkcs8PrivateKeyPem())));
        Assert.Throws<ArgumentException>(() => new DotwireTokenSigner(Options(TestKeys.PublicPem)));
    }
}