using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Dotwire.Api;
using Dotwire.Nats;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace dotwire.Tests;

public class ConnectTicketPipelineTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HubConnection Hub(WebApplicationFactory<Program> app, string credential, bool inQuery) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/hub/rooms"), options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.SkipNegotiation = true;
                options.WebSocketFactory = async (context, ct) =>
                {
                    var ws = app.Server.CreateWebSocketClient();
                    if (inQuery)
                        return await ws.ConnectAsync(new UriBuilder(context.Uri) { Query = $"access_token={credential}" }.Uri, ct);
                    ws.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {credential}";
                    return await ws.ConnectAsync(context.Uri, ct);
                };
            })
            .Build();

    private static FakeAccessStore MemberStore(Guid room, string user = "u1", string role = "member")
    {
        var store = new FakeAccessStore();
        store.Roles[user] = role;
        store.Members[(room, user)] = true;
        return store;
    }

    private static async Task<HttpResponseMessage> PostTicket(WebApplicationFactory<Program> app, string? credential)
    {
        var client = app.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, "/realtime/ticket");
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return await client.SendAsync(request, Ct);
    }

    private static Task<HttpResponseMessage> GetSse(WebApplicationFactory<Program> app, Guid room, string credential, bool inQuery)
    {
        var client = app.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Get,
            inQuery ? $"/rooms/{room}/events?access_token={credential}" : $"/rooms/{room}/events");
        if (!inQuery)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
    }

    private static void SseOff(Microsoft.AspNetCore.Hosting.IWebHostBuilder b) =>
        b.UseSetting("Dotwire:Sse:Enabled", "false");

    private static void AllowTokens(Microsoft.AspNetCore.Hosting.IWebHostBuilder b) =>
        b.UseSetting("Auth:AllowTokenConnects", "true");

    private static void SharedSecret(Microsoft.AspNetCore.Hosting.IWebHostBuilder b) =>
        b.UseSetting("Auth:TicketSecret", TestTickets.Secret);

    [Fact]
    public async Task Ticket_IsIssuedToAValidToken()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        var response = await PostTicket(app, TestTokens.Mint("u1"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        Assert.StartsWith("dwt1.", body.GetProperty("ticket").GetString());
    }

    [Fact]
    public async Task Ticket_RequiresACredential()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        var response = await PostTicket(app, null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Ticket_RefusesAnExpiredToken()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        var response = await PostTicket(app, TestTokens.Mint("u1", ttl: TimeSpan.FromMinutes(-30)));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Ticket_CannotMintATicket()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        var response = await PostTicket(app, ticket);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Ticket_IsRateLimitedOnTheReadBucket()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), b =>
        {
            b.UseSetting("Dotwire:RateLimits:Read:PermitLimit", "2");
            b.UseSetting("Dotwire:RateLimits:Read:TokensPerPeriod", "1");
            b.UseSetting("Dotwire:RateLimits:Read:PeriodSeconds", "3600");
        });
        var token = TestTokens.Mint("u1");

        Assert.Equal(HttpStatusCode.OK, (await PostTicket(app, token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PostTicket(app, token)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostTicket(app, token)).StatusCode);
    }

    private async Task AcceptsATicket(bool inQuery)
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        await using var connection = Hub(app, ticket, inQuery);
        await connection.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public Task Hub_AcceptsATicketInTheHeader() => AcceptsATicket(false);

    [Fact]
    public Task Hub_AcceptsATicketInTheQuery() => AcceptsATicket(true);

    private static Task<HttpResponseMessage> ConnectHub(WebApplicationFactory<Program> app, string credential) =>
        app.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Connect, $"/hub/rooms?access_token={credential}"), Ct);

    [Fact]
    public async Task Hub_AcceptsATicketInTheQuery_OnAnHttp2Connect()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        var response = await ConnectHub(app, ticket);

        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Hub_RefusesARawTokenInTheQuery_OnAnHttp2Connect()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        var response = await ConnectHub(app, TestTokens.Mint("u1"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public void QueryCredential_IsAcceptedOnlyOnConnectRoutes()
    {
        var sse = $"/rooms/{Guid.NewGuid()}/events";

        Assert.True(Dotwire.Auth.TokenRules.AcceptsQueryToken("GET", "/hub/rooms"));
        Assert.True(Dotwire.Auth.TokenRules.AcceptsQueryToken("CONNECT", "/hub/rooms"));
        Assert.True(Dotwire.Auth.TokenRules.AcceptsQueryToken("GET", sse));
        Assert.False(Dotwire.Auth.TokenRules.AcceptsQueryToken("CONNECT", sse));
        Assert.False(Dotwire.Auth.TokenRules.AcceptsQueryToken("POST", "/hub/rooms"));
        Assert.False(Dotwire.Auth.TokenRules.AcceptsQueryToken("GET", "/rooms"));
    }

    [Fact]
    public async Task Hub_RefusesARawTokenInTheHeader()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        await using var connection = Hub(app, TestTokens.Mint("u1"), inQuery: false);

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));
    }

    [Fact]
    public async Task Hub_RefusesARawTokenInTheQuery()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());

        await using var connection = Hub(app, TestTokens.Mint("u1"), inQuery: true);

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hub_AllowsRawTokens_WhenTheSwitchIsOn(bool inQuery)
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), AllowTokens);

        await using var connection = Hub(app, TestTokens.Mint("u1"), inQuery);
        await connection.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task Hub_TicketIsSingleUse()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        await using var first = Hub(app, ticket, inQuery: false);
        await first.StartAsync(Ct);
        await using var second = Hub(app, ticket, inQuery: false);

        await Assert.ThrowsAnyAsync<Exception>(() => second.StartAsync(Ct));
    }

    [Fact]
    public async Task Hub_TicketCarriesTheRole()
    {
        var room = Guid.NewGuid();
        var store = MemberStore(room);
        store.Roles["u2"] = "auditor";
        store.Members[(room, "u2")] = true;
        var app = OfflineApp.Create(factory, store);

        await using var member = Hub(app, await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct), inQuery: false);
        await member.StartAsync(Ct);
        await member.InvokeAsync("Subscribe", room, Ct);

        await using var mismatched = Hub(app, await TestTickets.ExchangeAsync(app, TestTokens.Mint("u2"), Ct), inQuery: false);
        await mismatched.StartAsync(Ct);
        var ex = await Assert.ThrowsAsync<HubException>(() => mismatched.InvokeAsync("Subscribe", room, Ct));
        Assert.Contains("Forbidden", ex.Message);
    }

    [Fact]
    public async Task Hub_ClosesWhenTheTokenExpires()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1", ttl: TimeSpan.FromSeconds(4)), Ct);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var connection = Hub(app, ticket, inQuery: false);
        connection.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await connection.StartAsync(Ct);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(12), Ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sse_AcceptsATicket(bool inQuery)
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, MemberStore(room), SseOff);
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);

        var response = await GetSse(app, room, ticket, inQuery);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sse_RefusesARawToken(bool inQuery)
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, MemberStore(room), SseOff);

        var response = await GetSse(app, room, TestTokens.Mint("u1"), inQuery);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("/Rooms/{0}/events")]
    [InlineData("/rooms/{0}/Events")]
    [InlineData("/rooms/{0:N}/events")]
    public async Task Sse_RefusesARawToken_OnAnyRouteSpelling(string route)
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, MemberStore(room), SseOff);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Mint("u1"));

        var response = await client.GetAsync(string.Format(route, room), HttpCompletionOption.ResponseHeadersRead, Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Sse_AllowsRawTokens_WhenTheSwitchIsOn()
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, MemberStore(room), b =>
        {
            SseOff(b);
            AllowTokens(b);
        });

        var response = await GetSse(app, room, TestTokens.Mint("u1"), inQuery: false);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Rest_RefusesATicket()
    {
        var room = Guid.NewGuid();
        var app = OfflineApp.Create(factory, MemberStore(room));
        var ticket = await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct);
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ticket);

        var response = await client.GetAsync($"/rooms/{room}/messages", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AccessLog_OpenEventCarriesActorAndExpiry()
    {
        var room = Guid.NewGuid();
        var log = new RecordingAccessLogPublisher();
        var app = OfflineApp.Create(factory, MemberStore(room), services: s => s.AddSingleton<AccessLogPublisher>(log));
        var token = TestTokens.Mint("u1", actor: "a1");
        var exp = long.Parse(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(token).GetClaim("exp").Value);

        await using var connection = Hub(app, await TestTickets.ExchangeAsync(app, token, Ct), inQuery: false);
        await connection.StartAsync(Ct);
        await connection.InvokeAsync("Subscribe", room, Ct);

        Assert.Equal("a1", log.Recorded[0].ActorId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(exp), log.Recorded[0].ExpiresAt);
    }

    [Fact]
    public async Task TwoNodes_ShareTickets_WithTheSameSecret()
    {
        var a = OfflineApp.Create(factory, new FakeAccessStore(), SharedSecret);
        var b = OfflineApp.Create(factory, new FakeAccessStore(), SharedSecret);
        var ticket = await TestTickets.ExchangeAsync(a, TestTokens.Mint("u1"), Ct);

        await using var connection = Hub(b, ticket, inQuery: false);
        await connection.StartAsync(Ct);

        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task TwoNodes_DoNotShareTickets_WithoutASecret()
    {
        var a = OfflineApp.Create(factory, new FakeAccessStore());
        var b = OfflineApp.Create(factory, new FakeAccessStore());
        var ticket = await TestTickets.ExchangeAsync(a, TestTokens.Mint("u1"), Ct);

        await using var connection = Hub(b, ticket, inQuery: false);

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync(Ct));
    }

    [Fact]
    public void Gateway_RefusesToStart_WithoutASecret()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), b => b.UseSetting("Dotwire:Role", "Gateway"));

        var ex = Assert.Throws<InvalidOperationException>(() => app.Services);

        Assert.Contains("Auth:TicketSecret", ex.Message);
    }

    [Fact]
    public async Task Gateway_Starts_WithASecret()
    {
        var app = OfflineApp.Create(factory, new FakeAccessStore(), b =>
        {
            b.UseSetting("Dotwire:Role", "Gateway");
            SharedSecret(b);
        });

        Assert.NotNull(app.Services);
        Assert.Equal(HttpStatusCode.OK, (await PostTicket(app, TestTokens.Mint("u1"))).StatusCode);
    }
}
