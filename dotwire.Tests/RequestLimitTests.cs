using Dotwire.Auth;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace dotwire.Tests;

public class RequestLimitTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Kestrel_AllowsA64KiBRequestLineAndHeaders()
    {
        var limits = OfflineApp.Create(factory).Services
            .GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        Assert.True(limits.MaxRequestLineSize >= 64 * 1024);
        Assert.True(limits.MaxRequestHeadersTotalSize >= 64 * 1024);
        Assert.True(limits.Http2.MaxRequestHeaderFieldSize >= 64 * 1024);
    }

    [Fact]
    public async Task A256sToken_InTheAccessTokenQuery_ConnectsTheHub()
    {
        var (publicPem, privatePem) = SlhDsaTestKeys.Generate(SlhDsaKeys.Sha2_256s);
        var app = OfflineApp.Create(factory, configure: b =>
        {
            b.UseSetting("Auth:Keys:k256", publicPem);
            b.UseSetting("Auth:AllowTokenConnects", "true");
        });
        var token = TestTokens.Mint("u1", privateKeyPem: privatePem, kid: "k256");
        Assert.True(token.Length > 39_000);

        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/hub/rooms"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) => await app.Server.CreateWebSocketClient()
                    .ConnectAsync(new UriBuilder(context.Uri) { Query = $"access_token={token}" }.Uri, ct);
            })
            .Build();
        await connection.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }
}