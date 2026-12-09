using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Dotwire;
using Dotwire.Api;
using Dotwire.Nats;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace dotwire.Tests;

public class HttpPipelineSecurityTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static readonly Guid Room = Guid.NewGuid();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HttpClient WithToken(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private (WebApplicationFactory<Program> App, FakeAccessStore Store) App(
        Action<Microsoft.AspNetCore.Hosting.IWebHostBuilder>? configure = null,
        Action<IServiceCollection>? services = null)
    {
        var store = new FakeAccessStore();
        return (OfflineApp.Create(factory, store, configure, services), store);
    }

    [Fact]
    public async Task Startup_ReadPoolWarmupFails_AppStillHealthy()
    {
        var (app, _) = App(b => b.UseSetting("ConnectionStrings:PostgresRead", "Host=127.0.0.1;Port=1;Database=dotwire;Minimum Pool Size=2;Timeout=1"));
        var started = System.Diagnostics.Stopwatch.StartNew();
        var response = await app.CreateClient().GetAsync("/healthz", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RoleCrossCheck_TokenAdminButTableMember_Is403()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1", role: "admin"))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(1, store.CombinedChecks);
    }

    [Fact]
    public async Task RoleCrossCheck_NoRoleRow_Is403()
    {
        var (app, store) = App();
        store.Members[(Room, "u1")] = true;

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1"))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RoomMembership_NonUuidRoom_Is404_And_NonMember_Is403()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var nonUuid = await client.GetAsync("/rooms/not-a-uuid/participants", Ct);
        var nonMember = await client.GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.NotFound, nonUuid.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, nonMember.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/rooms/{0}/messages")]
    [InlineData("GET", "/rooms/{0}/messages")]
    [InlineData("GET", "/rooms/{0}/events")]
    [InlineData("GET", "/rooms/{0}/participants")]
    public async Task RoomAccess_DenialOutcomesAreUnchanged(string method, string route)
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));
        var badRole = WithToken(app.CreateClient(), TestTokens.Mint("u1", role: "admin"));

        Task<HttpResponseMessage> Send(HttpClient c, string room)
        {
            var request = new HttpRequestMessage(new HttpMethod(method), string.Format(route, room));
            if (method == "POST")
                request.Content = JsonContent.Create(new { content = "hi" });
            if (route.EndsWith("/events") && Guid.TryParse(room, out _))
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer", TestTickets.Exchange(app, c.DefaultRequestHeaders.Authorization!.Parameter!));
            return c.SendAsync(request, Ct);
        }

        var badRoleUnparseableRoom = await Send(badRole, "not-a-uuid");
        var goodRoleUnparseableRoom = await Send(client, "not-a-uuid");
        var goodRoleNonMember = await Send(client, Room.ToString());

        Assert.Equal(HttpStatusCode.Forbidden, badRoleUnparseableRoom.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, goodRoleUnparseableRoom.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, goodRoleNonMember.StatusCode);
    }

    [Fact]
    public async Task RoomAccess_MemberPasses_WithOneCombinedCall()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1"))
            .PostAsJsonAsync($"/rooms/{Room}/messages", new { content = "" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(1, store.CombinedChecks);
        Assert.Equal(1, store.MembershipChecks);
    }

    [Theory]
    [InlineData("admin", "/admin/users/someone/role")]
    [InlineData("auditor", "/audit")]
    public async Task PrivilegedRoute_RoleRevokedInTable_Is403(string role, string path)
    {
        var (app, store) = App();
        store.Roles["p1"] = "member";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("p1", role: role)).GetAsync(path, Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
    }

    [Fact]
    public async Task AdminResponses_AreNotCacheable()
    {
        var (app, store) = App();
        store.Roles["a1"] = "admin";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin"))
            .GetAsync($"/admin/users/{new string('x', 300)}/role", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.Contains("no-cache", response.Headers.Pragma.ToString());
    }

    [Fact]
    public async Task AddMembers_OverCap_Is400BeforeTouchingTheDatabase()
    {
        var (app, store) = App();
        store.Roles["a1"] = "admin";
        var ids = Enumerable.Range(0, Admin.MaxMembersPerRequest + 1).Select(i => $"u{i}").ToArray();

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin"))
            .PostAsJsonAsync($"/admin/rooms/{Room}/members", new { userIds = ids }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_request", await response.Content.ReadAsStringAsync(Ct));
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task Admin_CannotChangeOwnRole(string method)
    {
        var (app, store) = App();
        store.Roles["a1"] = "admin";
        var request = new HttpRequestMessage(new HttpMethod(method), "/admin/users/a1/role");
        if (method == "PUT")
            request.Content = JsonContent.Create(new { role = "member" });

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin")).SendAsync(request, Ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("self_role_change", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Redact_SeqBeyondInt64_Is400()
    {
        var (app, store) = App();
        store.Roles["a1"] = "admin";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin"))
            .DeleteAsync($"/admin/rooms/{Room}/messages/{(ulong)long.MaxValue + 1}", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Send_MultibyteContentOverLimit_Is400()
    {
        var (app, store) = App(b => b.UseSetting("Dotwire:MaxContentBytes", "10"));
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1"))
            .PostAsJsonAsync($"/rooms/{Room}/messages", new { content = new string('é', 6) }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_content", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Send_InvalidIdempotencyKey_Is400()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));
        client.DefaultRequestHeaders.Add("Idempotency-Key", new string('k', Messages.MaxIdempotencyKeyLength + 1));

        var response = await client.PostAsJsonAsync($"/rooms/{Room}/messages", new { content = "hi" }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_request", await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task OversizedBody_Is413_BeforeAuthentication()
    {
        var (app, _) = App(b => b.UseSetting("Dotwire:MaxRequestBodyBytes", "1024"));
        var content = new StringContent(new string('a', 2048), System.Text.Encoding.UTF8, "application/json");

        var response = await app.CreateClient().PostAsync($"/rooms/{Room}/messages", content, Ct);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task QueryToken_IsIgnoredOutsideSseAndHubRoutes()
    {
        var (app, store) = App();
        store.Roles["a1"] = "admin";
        var token = TestTokens.Mint("a1", role: "admin");

        var response = await app.CreateClient()
            .DeleteAsync($"/admin/rooms/{Room}/members/events?access_token={token}", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task QueryToken_IsAcceptedOnSseRoute()
    {
        var (app, store) = App(b => b.UseSetting("Dotwire:Sse:Enabled", "false"));
        store.Roles["u1"] = "member";
        store.Members[(Room, "u1")] = true;

        var response = await app.CreateClient()
            .GetAsync($"/rooms/{Room}/events?access_token={await TestTickets.ExchangeAsync(app, TestTokens.Mint("u1"), Ct)}", Ct);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithoutIat_Is401()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1", includeIat: false))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenLifetimeOverCap_Is401()
    {
        var (app, store) = App();
        store.Roles["u1"] = "member";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1", ttl: TimeSpan.FromHours(2)))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenLifetimeCap_CanBeRaised()
    {
        var (app, store) = App(b => b.UseSetting("Auth:MaxTokenLifetimeMinutes", "180"));
        store.Roles["u1"] = "member";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("u1", ttl: TimeSpan.FromHours(2)))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithControlCharacterSub_Is401()
    {
        var (app, store) = App();
        store.Roles["a\nb"] = "member";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a\nb"))
            .GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Cors_AllowlistRejectsOtherOrigins_AndNeverAllowsCredentials()
    {
        var (app, _) = App(b => b.UseSetting("Cors:AllowedOrigins:0", "https://app.example"));
        var client = app.CreateClient();

        HttpRequestMessage Preflight(string origin)
        {
            var request = new HttpRequestMessage(HttpMethod.Options, $"/rooms/{Room}/messages");
            request.Headers.Add("Origin", origin);
            request.Headers.Add("Access-Control-Request-Method", "POST");
            return request;
        }

        var allowed = await client.SendAsync(Preflight("https://app.example"), Ct);
        var denied = await client.SendAsync(Preflight("https://evil.example"), Ct);

        Assert.Equal("https://app.example", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(allowed.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task Cors_DefaultIsWildcardWithoutCredentials()
    {
        var (app, _) = App();
        var request = new HttpRequestMessage(HttpMethod.Options, $"/rooms/{Room}/messages");
        request.Headers.Add("Origin", "https://any.example");
        request.Headers.Add("Access-Control-Request-Method", "POST");

        var response = await app.CreateClient().SendAsync(request, Ct);

        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task UnauthenticatedTraffic_IsRateLimited()
    {
        var (app, _) = App(b =>
        {
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:PermitLimit", "2");
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:TokensPerPeriod", "1");
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:PeriodSeconds", "3600");
        });
        var client = WithToken(app.CreateClient(), "not.a.jwt");

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
            statuses.Add((await client.GetAsync($"/rooms/{Room}/participants", Ct)).StatusCode);

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task Healthz_IsNotStarvedByUnauthenticatedFlood()
    {
        var (app, _) = App(b =>
        {
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:PermitLimit", "2");
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:TokensPerPeriod", "1");
            b.UseSetting("Dotwire:RateLimits:Unauthenticated:PeriodSeconds", "3600");
        });
        var flood = WithToken(app.CreateClient(), "not.a.jwt");
        for (var i = 0; i < 3; i++)
            await flood.GetAsync($"/rooms/{Room}/participants", Ct);

        var response = await app.CreateClient().GetAsync("/healthz", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static void TinyRouteBuckets(Microsoft.AspNetCore.Hosting.IWebHostBuilder b)
    {
        foreach (var bucket in new[] { "Read", "Send" })
        {
            b.UseSetting($"Dotwire:RateLimits:{bucket}:PermitLimit", "1");
            b.UseSetting($"Dotwire:RateLimits:{bucket}:TokensPerPeriod", "1");
            b.UseSetting($"Dotwire:RateLimits:{bucket}:PeriodSeconds", "3600");
        }
    }

    [Theory]
    [InlineData("GET", null)]
    [InlineData("POST", null)]
    [InlineData("GET", "not.a.jwt")]
    [InlineData("POST", "not.a.jwt")]
    public async Task UnauthenticatedTraffic_DoesNotSpendAnyRouteBucket(string method, string? token)
    {
        var (app, _) = App(TinyRouteBuckets);
        var client = app.CreateClient();
        if (token is not null)
            WithToken(client, token);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), $"/rooms/{Room}/messages");
            if (method == "POST")
                request.Content = JsonContent.Create(new { content = "hi" });
            statuses.Add((await client.SendAsync(request, Ct)).StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized], statuses);
    }

    [Fact]
    public async Task AuthenticatedUser_IsStillLimitedByTheRouteBucket()
    {
        var (app, _) = App(TinyRouteBuckets);
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var first = await client.GetAsync($"/rooms/{Room}/participants", Ct);
        var second = await client.GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public async Task RestSend_RateLimitedBeforeAccessCheck_Is429()
    {
        var (app, _) = App(b =>
        {
            TinyRouteBuckets(b);
            b.UseSetting("Dotwire:HubSend:Enabled", "true");
        });
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 2; i++)
        {
            last = await client.PostAsJsonAsync($"/rooms/{Room}/messages", new { content = "hi" }, Ct);
            statuses.Add(last.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests], statuses);
        Assert.True(last.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task RestSend_FlagOff_RateLimitedBeforeAccessCheck_Is429()
    {
        var (app, _) = App(TinyRouteBuckets);
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage last = null!;
        for (var i = 0; i < 2; i++)
        {
            last = await client.PostAsJsonAsync($"/rooms/{Room}/messages", new { content = "hi" }, Ct);
            statuses.Add(last.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Forbidden, HttpStatusCode.TooManyRequests], statuses);
        Assert.True(last.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task RestSend_FlagOff_ExhaustedBucketWithMalformedBody_Is429Not400()
    {
        var (app, _) = App(b =>
        {
            TinyRouteBuckets(b);
            b.UseSetting("Dotwire:HubSend:Enabled", "false");
        });
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 2; i++)
        {
            using var body = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json");
            statuses.Add((await client.PostAsync($"/rooms/{Room}/messages", body, Ct)).StatusCode);
        }

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.TooManyRequests], statuses);
    }

    [Fact]
    public async Task RestSend_FlagOn_ExhaustedBucketWithMalformedBody_Is400BeforeRateLimit()
    {
        var (app, _) = App(b =>
        {
            TinyRouteBuckets(b);
            b.UseSetting("Dotwire:HubSend:Enabled", "true");
        });
        var client = WithToken(app.CreateClient(), TestTokens.Mint("u1"));

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 2; i++)
        {
            using var body = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json");
            statuses.Add((await client.PostAsync($"/rooms/{Room}/messages", body, Ct)).StatusCode);
        }

        Assert.Equal([HttpStatusCode.BadRequest, HttpStatusCode.BadRequest], statuses);
    }

    [Theory]
    [InlineData(false, "send")]
    [InlineData(true, null)]
    public void RestSend_BuiltInSendPolicy_IsAppliedOnlyWhenTheFlagIsOff(bool enabled, string? policy)
    {
        var (app, _) = App(b => b.UseSetting("Dotwire:HubSend:Enabled", enabled ? "true" : "false"));
        var endpoint = Assert.Single(app.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>(),
            e => e.RoutePattern.RawText == "/rooms/{roomId}/messages/"
                 && e.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.IHttpMethodMetadata>()!.HttpMethods.Contains("POST"));

        Assert.Equal(policy, endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.RateLimiting.EnableRateLimitingAttribute>()?.PolicyName);
    }

    [Fact]
    public async Task UserNamedAnonymous_DoesNotShareAPartitionWithUnauthenticatedTraffic()
    {
        var (app, _) = App(TinyRouteBuckets);
        await app.CreateClient().GetAsync($"/rooms/{Room}/participants", Ct);
        var client = WithToken(app.CreateClient(), TestTokens.Mint("anonymous"));

        var first = await client.GetAsync($"/rooms/{Room}/participants", Ct);
        var second = await client.GetAsync($"/rooms/{Room}/participants", Ct);

        Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
    }

    [Fact]
    public void HubClientTimeout_IsTwiceTheKeepAlive()
    {
        var (app, _) = App();
        var hubOptions = app.Services.GetRequiredService<IOptions<HubOptions>>().Value;

        Assert.Equal(TimeSpan.FromSeconds(60), hubOptions.ClientTimeoutInterval);
        Assert.Equal(TimeSpan.FromSeconds(30), hubOptions.KeepAliveInterval);
    }

    [Fact]
    public void WebhookHttpClient_CapsResponseBodies()
    {
        var (app, _) = App();
        var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(PresendWebhookClient.HttpClientName);

        Assert.Equal(PresendWebhookClient.MaxResponseBytes, client.MaxResponseContentBufferSize);
    }

    [Fact]
    public void InsecureWebhookUrl_FailsStartup()
    {
        var (app, _) = App(b =>
        {
            b.UseSetting("Dotwire:Webhooks:Presend:Url", "http://hooks.example/presend");
            b.UseSetting("Dotwire:Webhooks:Secret", TestWebhooks.Secret);
        });

        Assert.Throws<InvalidOperationException>(() => app.Services);
    }

    [Fact]
    public async Task HealthProbe_ReportsHealthAndFailure()
    {
        var (app, _) = App();

        var healthy = await HealthProbe.RunAsync(app.CreateClient(), new Uri(app.Server.BaseAddress, "/healthz"));
        var missing = await HealthProbe.RunAsync(app.CreateClient(), new Uri(app.Server.BaseAddress, "/nope"));

        Assert.Equal(0, healthy);
        Assert.Equal(1, missing);
    }

    [Fact]
    public async Task Dsar_AuditPublishFails_Is503WithoutExportData()
    {
        var publisher = new ThrowingAuditPublisher();
        var (app, store) = App(services: s => s.AddSingleton<AuditPublisher>(publisher));
        store.Roles["a1"] = "admin";

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin"))
            .GetAsync("/admin/users/u2/export", Ct);
        var body = await response.Content.ReadAsStringAsync(Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("audit_unavailable", body);
        Assert.DoesNotContain("messages", body);
        Assert.Equal(1, publisher.Attempts);
    }

    [Fact]
    public async Task FullAuditVerify_IsSingleFlight()
    {
        var (app, store) = App();
        store.Roles["au1"] = "auditor";
        var client = WithToken(app.CreateClient(), TestTokens.Mint("au1", role: "auditor"));

        Assert.True(Audit.FullVerifyGate.Wait(0, TestContext.Current.CancellationToken));
        HttpResponseMessage response;
        try
        {
            response = await client.GetAsync("/audit/verify?full=true", Ct);
        }
        finally
        {
            Audit.FullVerifyGate.Release();
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    }

    [Theory]
    [InlineData("a%2Fb", "member")]
    [InlineData("a%2fb", "member")]
    [InlineData("a%252Fb", "auditor")]
    [InlineData("tenant%2Fteam%2Fuser", "admin")]
    public async Task UserIdRouteValue_DecodesEncodedSlashUnambiguously(string segment, string expectedRole)
    {
        var (app, store) = App(b => b.UseSetting("urls", "http://127.0.0.1:0"));
        store.Roles["a1"] = "admin";
        store.Roles["a/b"] = "member";
        store.Roles["a%2Fb"] = "auditor";
        store.Roles["tenant/team/user"] = "admin";
        app.UseKestrel();

        var response = await WithToken(app.CreateClient(), TestTokens.Mint("a1", role: "admin"))
            .GetAsync($"/admin/users/{segment}/role", Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserRoleResponse>(Ct);
        Assert.Equal(expectedRole, body!.Role);
    }
}
