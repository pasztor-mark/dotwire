using System.Net;
using Dotwire.Readiness;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace dotwire.Tests;

public class ReadyzEndpointTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private WebApplicationFactory<Program> Unreachable() => OfflineApp.Create(factory, configure: b =>
    {
        b.UseSetting("ConnectionStrings:PostgresRead", "Host=127.0.0.1;Port=1;Database=dotwire;Password=topsecret");
        b.UseSetting("ConnectionStrings:PostgresWrite", "Host=127.0.0.1;Port=1;Database=dotwire;Password=topsecret");
    });

    [Fact]
    public async Task PostgresUnreachable_Is503_WithEmptyBodyAndNoStore()
    {
        var app = Unreachable();

        var response = await app.CreateClient().GetAsync("/readyz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("", await response.Content.ReadAsStringAsync(Ct));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task Draining_Is503_EvenWhenChecksPass()
    {
        var app = Unreachable();
        var state = app.Services.GetRequiredService<ReadinessState>();
        state.BeginDraining();
        state.Record([new ReadinessResult(ReadinessChecks.PostgresRead, null)]);

        var response = await app.CreateClient().GetAsync("/readyz", Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Healthz_StaysOk_WhenNotReady()
    {
        var response = await Unreachable().CreateClient().GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
