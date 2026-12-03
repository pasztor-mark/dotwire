using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace dotwire.Tests;

public class ProductionGuardTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Production(params (string Key, string Value)[] overrides) =>
        OfflineApp.Create(factory, configure: b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("ConnectionStrings:PostgresRead", "Host=db;Database=dotwire;SslMode=VerifyFull");
            b.UseSetting("ConnectionStrings:PostgresWrite", "Host=db;Database=dotwire;SslMode=VerifyFull");
            b.UseSetting("ConnectionStrings:PostgresMigrator", "Host=db;Database=dotwire;SslMode=VerifyFull");
            b.UseSetting("urls", "http://127.0.0.1:8080;https://+:8443");
            b.UseSetting("Kestrel:Certificates:Default:Path", "/certs/dotwire.pem");
            foreach (var (key, value) in overrides)
                b.UseSetting(key, value);
        });

    [Fact]
    public async Task Production_WithTlsEverywhere_Starts()
    {
        var response = await Production().CreateClient().GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("ConnectionStrings:PostgresWrite", "Host=db;Database=dotwire;SslMode=Require", "ConnectionStrings:PostgresWrite")]
    [InlineData("Nats:Enabled", "true", "Nats:Url")]
    [InlineData("urls", "http://+:8080", "HTTPS endpoint")]
    [InlineData("urls", "http://+:8080;https://+:8443", "http://+:8080")]
    [InlineData("Dotwire:Webhooks:PostSend:Url", "http://127.0.0.1:9000/hook", "outside Development")]
    public void Production_WithoutTls_RefusesToStart_NamingTheSetting(string key, string value, string expected)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Production((key, value)).Services);

        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task Development_KeepsPlainLoopbackDefaults()
    {
        var response = await OfflineApp.Create(factory).CreateClient().GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}