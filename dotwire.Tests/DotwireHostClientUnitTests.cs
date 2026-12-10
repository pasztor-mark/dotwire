using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dotwire.Host;
using Dotwire.Host.Moderation;
using Dotwire.Nats;
using Xunit;
using static dotwire.Tests.TestWebhooks;

namespace dotwire.Tests;

/// <summary>
/// Pure SDK-side coverage for <see cref="DotwireHostClient"/> that needs no running dotwire
/// server: error mapping, role-resolution retry-once, hooks (in-process and inside the
/// webhook handlers), <see cref="DotwireHostClient.HandleClientSendAsync"/> result shapes,
/// sealed webhook handling, and the SSE parser against a hand-written wire stream.
/// Server routing/auth-gate coverage against a real dotwire lives in
/// <see cref="DotwireHostClientComposeTests"/>.
/// </summary>
public class DotwireHostClientUnitTests
{
    private static (DotwireHostClient Client, StubHandler Handler) MakeClient(
        string? webhookSecret = TestWebhooks.Secret, Uri? realtimeUrl = null)
    {
        var handler = new StubHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://test.local") };
        var options = new DotwireHostOptions
        {
            BaseUrl = http.BaseAddress,
            RealtimeUrl = realtimeUrl,
            Issuer = TestTokens.Issuer,
            Audience = TestTokens.Audience,
            KeyId = TestKeys.Kid,
            PrivateKeyPem = TestKeys.PrivatePem,
            WebhookSecret = webhookSecret,
            RoleCacheTtl = TimeSpan.FromMinutes(5),
        };
        var signer = new DotwireTokenSigner(options);
        return (new DotwireHostClient(http, signer, options), handler);
    }

    // ---- error mapping -------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, DotwireErrorKind.BadRequest, null)]
    [InlineData(HttpStatusCode.Unauthorized, DotwireErrorKind.Unauthorized, null)]
    [InlineData(HttpStatusCode.Forbidden, DotwireErrorKind.Forbidden, null)]
    [InlineData(HttpStatusCode.NotFound, DotwireErrorKind.NotFound, null)]
    [InlineData(HttpStatusCode.ServiceUnavailable, DotwireErrorKind.Unavailable, "stream_unavailable")]
    [InlineData(HttpStatusCode.Conflict, DotwireErrorKind.Conflict, "legal_hold")]
    public async Task RedactMessageAsync_MapsBareAndCodedErrors(HttpStatusCode status, DotwireErrorKind expectedKind, string? errorCode)
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ =>
        {
            var body = errorCode is null ? null : $$"""{"error":"{{errorCode}}"}""";
            return MakeResponse(status, body);
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.RedactMessageAsync(Guid.NewGuid(), 1, TestContext.Current.CancellationToken));

        Assert.Equal(expectedKind, ex.Kind);
        Assert.Equal(status, ex.StatusCode);
        if (errorCode is not null)
            Assert.Equal(errorCode, ex.ErrorCode);
    }
    
    [Fact]
    public async Task MemberCallTokens_AreCachedPerUserAndRole()
    {
        var (client, handler) = MakeClient();
        var tokens = new List<string>();
        handler.Respond(req =>
        {
            lock (tokens)
                tokens.Add(req.Headers.Authorization!.Parameter!);
            return MakeResponse(HttpStatusCode.OK, "[]");
        });
        var room = Guid.NewGuid();

        await client.GetRoomParticipantsAsync(room, "user-1", TestContext.Current.CancellationToken);
        await client.GetRoomParticipantsAsync(room, "user-1", TestContext.Current.CancellationToken);
        await client.GetRoomParticipantsAsync(room, "user-2", TestContext.Current.CancellationToken);

        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(tokens[0], tokens[2]);
    }
    [Theory]
    [InlineData(null, "test.local")]
    [InlineData("https://rt.example", "rt.example")]
    public async Task SseStream_GoesToRealtimeUrl_WhenSet(string? realtimeUrl, string expectedHost)
    {
        var (client, handler) = MakeClient(realtimeUrl: realtimeUrl is null ? null : new Uri(realtimeUrl));
        string? host = null;
        handler.Respond(req =>
        {
            host = req.RequestUri!.Host;
            return MakeResponse(HttpStatusCode.NotFound, null);
        });

        await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions { AutoResume = false }, TestContext.Current.CancellationToken)) { }
        });

        Assert.Equal(expectedHost, host);
    }
    [Fact]
    public async Task RedactMessageAsync_PresendRejected_MapsToPresendRejectedKind()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.UnprocessableEntity, """{"error":"presend_rejected","reason":"blocked term"}"""));

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.RedactMessageAsync(Guid.NewGuid(), 1, TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.PresendRejected, ex.Kind);
        Assert.Equal("presend_rejected", ex.ErrorCode);
        Assert.Equal("blocked term", ex.Reason);
    }

    [Fact]
    public async Task RedactMessageAsync_RateLimited_ParsesRetryAfter()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ =>
        {
            var response = MakeResponse(HttpStatusCode.TooManyRequests, """{"error":"rate_limited"}""");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.RedactMessageAsync(Guid.NewGuid(), 1, TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryAfter);
    }

    [Fact]
    public async Task SendAsUserAsync_RateLimited_SurfacesRetryAfterWithoutRetry()
    {
        var (client, handler) = MakeClient();
        var calls = 0;
        handler.Respond(_ =>
        {
            calls++;
            var response = MakeResponse(HttpStatusCode.TooManyRequests, """{"error":"rate_limited"}""");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
            return response;
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.SendAsUserAsync(Guid.NewGuid(), "user-1", "hi", "k1", TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.RateLimited, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(3), ex.RetryAfter);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SendAsUserAsync_StreamUnavailable_SurfacesRetryAfterWithoutRetry()
    {
        var (client, handler) = MakeClient();
        var calls = 0;
        handler.Respond(_ =>
        {
            calls++;
            var response = MakeResponse(HttpStatusCode.ServiceUnavailable, """{"error":"stream_unavailable"}""");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
            return response;
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.SendAsUserAsync(Guid.NewGuid(), "user-1", "hi", "k1", TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.Unavailable, ex.Kind);
        Assert.Equal(TimeSpan.FromSeconds(1), ex.RetryAfter);
        Assert.Equal(1, calls);
    }

    // ---- role resolution -------------------------------------------------------

    [Fact]
    public async Task GetRoomParticipantsAsync_UsesMemberTokenAndReturnsIds()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        string? requestPath = null;
        string? tokenSubject = null;

        handler.Respond(req =>
        {
            requestPath = req.RequestUri!.AbsolutePath;
            var token = req.Headers.Authorization!.Parameter!;
            var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[1]);
            using var json = JsonDocument.Parse(payload);
            tokenSubject = json.RootElement.GetProperty("sub").GetString();
            return MakeResponse(HttpStatusCode.OK, """["user-1","user-2"]""");
        });

        var userIds = await client.GetRoomParticipantsAsync(roomId, "user-1", TestContext.Current.CancellationToken);

        Assert.Equal($"/rooms/{roomId}/participants", requestPath);
        Assert.Equal("user-1", tokenSubject);
        Assert.Equal(["user-1", "user-2"], userIds);
    }

    private static JsonElement DecodeClaims(HttpRequestMessage req)
    {
        var token = req.Headers.Authorization!.Parameter!;
        var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[1]);
        return JsonDocument.Parse(payload).RootElement.Clone();
    }

    private static string ExportJson(string? accessLogProperty) => $$"""
        {"userId":"dave","exportedAt":"2026-11-20T08:00:00+00:00","role":"member","roomIds":[],"messages":[],"auditEvents":[]{{accessLogProperty}}}
        """;

    [Fact]
    public async Task ExportUserAsync_ParsesAccessLogEntries()
    {
        var (client, handler) = MakeClient();
        var room = Guid.Parse("22222222-2222-4222-8222-222222222222");
        var window = Guid.Parse("33333333-3333-4333-8333-333333333333");
        var full = $$"""
            {"time":"2026-11-01T10:00:00.123+00:00","event":"live.opened","roomId":"{{room}}","userId":"dave","actorId":"host-admin","role":"member","via":"sse","windowId":"{{window}}","expiresAt":"2026-11-01T10:15:00+00:00","reason":"expired","fromSeq":5000000000,"toSeq":18446744073709551615,"count":7}
            """;
        var nulls = $$"""
            {"time":"2026-11-02T10:00:00+00:00","event":"history.read","roomId":"{{room}}","userId":"dave","actorId":null,"role":"auditor","via":"rest","windowId":null,"expiresAt":null,"reason":null,"fromSeq":null,"toSeq":null,"count":null}
            """;
        handler.Respond(_ => MakeResponse(HttpStatusCode.OK, ExportJson($",\"accessLog\":[{full},{nulls}]")));

        var export = await client.ExportUserAsync("dave", TestContext.Current.CancellationToken);

        Assert.Equal(2, export.AccessLog.Count);
        var a = export.AccessLog[0];
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T10:00:00.123+00:00"), a.Time);
        Assert.Equal("live.opened", a.Event);
        Assert.Equal(room, a.RoomId);
        Assert.Equal("dave", a.UserId);
        Assert.Equal("host-admin", a.ActorId);
        Assert.Equal("member", a.Role);
        Assert.Equal("sse", a.Via);
        Assert.Equal(window, a.WindowId);
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T10:15:00+00:00"), a.ExpiresAt);
        Assert.Equal("expired", a.Reason);
        Assert.Equal(5000000000UL, a.FromSeq);
        Assert.Equal(ulong.MaxValue, a.ToSeq);
        Assert.Equal(7, a.Count);
        var b = export.AccessLog[1];
        Assert.Equal("history.read", b.Event);
        Assert.Equal("auditor", b.Role);
        Assert.Null(b.ActorId);
        Assert.Null(b.WindowId);
        Assert.Null(b.ExpiresAt);
        Assert.Null(b.Reason);
        Assert.Null(b.FromSeq);
        Assert.Null(b.ToSeq);
        Assert.Null(b.Count);
    }

    [Fact]
    public async Task ExportUserAsync_WithoutAccessLogProperty_YieldsEmptyList()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.OK, ExportJson(null)));

        var export = await client.ExportUserAsync("dave", TestContext.Current.CancellationToken);

        Assert.Empty(export.AccessLog);
    }

    [Fact]
    public async Task MemberCallToken_CarriesActor()
    {
        var (client, handler) = MakeClient();
        JsonElement claims = default;
        handler.Respond(req =>
        {
            claims = DecodeClaims(req);
            return MakeResponse(HttpStatusCode.OK, """{"roomId":"00000000-0000-0000-0000-000000000000","messages":[],"hasMore":false}""");
        });

        await client.GetMessagesAsync(Guid.NewGuid(), "user-1", ct: TestContext.Current.CancellationToken);

        Assert.Equal("user-1", claims.GetProperty("sub").GetString());
        Assert.Equal(DotwireHostOptions.DefaultAdminUserId, claims.GetProperty("dw:actor").GetString());
    }

    [Fact]
    public async Task ParticipantsToken_CarriesActor()
    {
        var (client, handler) = MakeClient();
        JsonElement claims = default;
        handler.Respond(req =>
        {
            claims = DecodeClaims(req);
            return MakeResponse(HttpStatusCode.OK, "[]");
        });

        await client.GetRoomParticipantsAsync(Guid.NewGuid(), "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(DotwireHostOptions.DefaultAdminUserId, claims.GetProperty("dw:actor").GetString());
    }

    [Fact]
    public void PublicMintToken_HasNoActor()
    {
        var (client, _) = MakeClient();
        var token = client.MintToken("user-1");
        var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[1]);
        using var json = JsonDocument.Parse(payload);
        Assert.False(json.RootElement.TryGetProperty("dw:actor", out _));
    }

    [Fact]
    public void PublicMintToken_WithActor_SetsClaim()
    {
        var (client, _) = MakeClient();
        var token = client.MintToken("user-1", actor: "svc-1");
        var payload = Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token.Split('.')[1]);
        using var json = JsonDocument.Parse(payload);
        Assert.Equal("svc-1", json.RootElement.GetProperty("dw:actor").GetString());
    }

    [Fact]
    public async Task SseToken_CarriesActor()
    {
        var (client, handler) = MakeClient();
        JsonElement claims = default;
        handler.Respond(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/events"))
                claims = DecodeClaims(req);
            return MakeResponse(HttpStatusCode.NotFound, null);
        });

        await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions { AutoResume = false }, TestContext.Current.CancellationToken)) { }
        });

        Assert.Equal(DotwireHostOptions.DefaultAdminUserId, claims.GetProperty("dw:actor").GetString());
    }

    internal static bool IsTicketRequest(HttpRequestMessage req) => req.RequestUri!.AbsolutePath == "/realtime/ticket";

    internal static HttpResponseMessage TicketResponse() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"ticket":"dwt1.test"}""", Encoding.UTF8, "application/json"),
    };

    private static async Task<List<(HttpMethod Method, string Path, string Auth)>> StreamOnce(
        DotwireHostClient client, StubHandler handler, Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var calls = new List<(HttpMethod Method, string Path, string Auth)>();
        handler.Respond(req =>
        {
            calls.Add((req.Method, req.RequestUri!.AbsolutePath, req.Headers.Authorization!.ToString()));
            return respond(req);
        });

        await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions { AutoResume = false }, Ct)) { }
        });

        return calls;
    }

    [Fact]
    public async Task CreateConnectTicket_ReturnsTheTicket()
    {
        var (client, handler) = MakeClient();
        HttpRequestMessage? seen = null;
        handler.Respond(req =>
        {
            seen = req;
            return MakeResponse(HttpStatusCode.OK, """{"ticket":"dwt1.abc"}""");
        });

        var ticket = await client.CreateConnectTicketAsync("user-1", ct: Ct);

        Assert.Equal("dwt1.abc", ticket);
        Assert.Equal(HttpMethod.Post, seen!.Method);
        Assert.Equal("/realtime/ticket", seen.RequestUri!.AbsolutePath);
        Assert.StartsWith("Bearer eyJ", seen.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task CreateConnectTicket_GoesToRealtimeUrl()
    {
        var (client, handler) = MakeClient(realtimeUrl: new Uri("https://rt.example"));
        string? host = null;
        handler.Respond(req =>
        {
            host = req.RequestUri!.Host;
            return TicketResponse();
        });

        await client.CreateConnectTicketAsync("user-1", ct: Ct);

        Assert.Equal("rt.example", host);
    }

    [Fact]
    public async Task CreateConnectTicket_ThrowsOn404()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.NotFound, null));

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() => client.CreateConnectTicketAsync("user-1", ct: Ct));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task SseStream_SendsATicket()
    {
        var (client, handler) = MakeClient();

        var calls = await StreamOnce(client, handler, req => IsTicketRequest(req) ? TicketResponse() : MakeResponse(HttpStatusCode.NotFound, null));

        Assert.Collection(calls,
            c =>
            {
                Assert.Equal(HttpMethod.Post, c.Method);
                Assert.Equal("/realtime/ticket", c.Path);
            },
            c =>
            {
                Assert.Equal(HttpMethod.Get, c.Method);
                Assert.EndsWith("/events", c.Path);
                Assert.Equal("Bearer dwt1.test", c.Auth);
            });
    }

    [Fact]
    public async Task SseStream_FallsBackToTheToken_On404()
    {
        var (client, handler) = MakeClient();

        var calls = await StreamOnce(client, handler, _ => MakeResponse(HttpStatusCode.NotFound, null));

        var get = Assert.Single(calls, c => c.Path.EndsWith("/events"));
        Assert.Equal(HttpMethod.Get, get.Method);
        Assert.StartsWith("Bearer eyJ", get.Auth);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SseStream_DoesNotFallBack_On401(HttpStatusCode status)
    {
        var (client, handler) = MakeClient();
        var calls = new List<string>();
        handler.Respond(req =>
        {
            calls.Add(req.RequestUri!.AbsolutePath);
            return IsTicketRequest(req) ? MakeResponse(status, null) : TicketResponse();
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions { AutoResume = false }, Ct)) { }
        });

        Assert.Equal(status, ex.StatusCode);
        Assert.DoesNotContain(calls, p => p.EndsWith("/events"));
    }

    [Fact]
    public async Task SseStream_RoleRetry_RequestsANewTicket()
    {
        var (client, handler) = MakeClient();

        var calls = await StreamOnce(client, handler, req =>
        {
            if (IsTicketRequest(req))
                return TicketResponse();
            if (req.RequestUri!.AbsolutePath.StartsWith("/admin/"))
                return MakeResponse(HttpStatusCode.OK, """{"userId":"user-1","role":"auditor"}""");
            return MakeResponse(HttpStatusCode.Forbidden, null);
        });

        Assert.Equal(2, calls.Count(c => c.Method == HttpMethod.Post && c.Path == "/realtime/ticket"));
        Assert.Equal(2, calls.Count(c => c.Method == HttpMethod.Get && c.Path.EndsWith("/events")));
    }

    [Fact]
    public async Task CreateConnectTicket_ThrowsOnAnEmptyTicket()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.OK, """{"ticket":""}"""));

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() => client.CreateConnectTicketAsync("user-1", ct: Ct));

        Assert.Equal("empty_response", ex.ErrorCode);
    }

    [Fact]
    public async Task SseStream_Retries401OnceWithAFreshTicket()
    {
        var (client, handler) = MakeClient();

        var calls = await StreamOnce(client, handler, req =>
            IsTicketRequest(req) ? TicketResponse() : MakeResponse(HttpStatusCode.Unauthorized, null));

        Assert.Equal(2, calls.Count(c => c.Method == HttpMethod.Post && c.Path == "/realtime/ticket"));
        Assert.Equal(2, calls.Count(c => c.Method == HttpMethod.Get && c.Path.EndsWith("/events")));
    }

    [Fact]
    public async Task SseStream_ConnectsAfterOne401()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var gets = 0;
        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return TicketResponse();
            return ++gets == 1
                ? MakeResponse(HttpStatusCode.Unauthorized, null)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"event: revoked\ndata: {{\"roomId\":\"{roomId}\"}}\n\n") };
        });

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", new StreamOptions { AutoResume = false }, Ct))
            events.Add(evt);

        Assert.IsType<RevokedEvent>(Assert.Single(events));
        Assert.Equal(2, gets);
    }

    [Fact]
    public async Task SseStream_DoesNotRetry401_OnTheTokenFallback()
    {
        var (client, handler) = MakeClient();

        var calls = await StreamOnce(client, handler, req =>
            MakeResponse(IsTicketRequest(req) ? HttpStatusCode.NotFound : HttpStatusCode.Unauthorized, null));

        Assert.Single(calls, c => c.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task SseStream_RoleRetry_SecondTicketCarriesTheResolvedRole()
    {
        var (client, handler) = MakeClient();
        var ticketRoles = new List<string?>();
        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
            {
                ticketRoles.Add(DecodeClaims(req).GetProperty("dw:role").GetString());
                return TicketResponse();
            }
            if (req.RequestUri!.AbsolutePath.StartsWith("/admin/"))
                return MakeResponse(HttpStatusCode.OK, """{"userId":"user-1","role":"auditor"}""");
            return MakeResponse(HttpStatusCode.Forbidden, null);
        });

        await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions { AutoResume = false }, Ct)) { }
        });

        Assert.Equal(["member", "auditor"], ticketRoles);
    }

    private static HttpResponseMessage Sse(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
    };

    [Fact]
    public async Task SseStream_AutoResume_RequestsAFreshTicketPerPass()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var tickets = 0;
        var getAuths = new List<string>();
        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return MakeResponse(HttpStatusCode.OK, $$"""{"ticket":"dwt1.t{{++tickets}}"}""");
            getAuths.Add(req.Headers.Authorization!.ToString());
            return Sse(getAuths.Count == 1 ? "" : $"event: revoked\ndata: {{\"roomId\":\"{roomId}\"}}\n\n");
        });

        await foreach (var _ in client.StreamEventsAsync(roomId, "user-1", ct: Ct)) { }

        Assert.Equal(["Bearer dwt1.t1", "Bearer dwt1.t2"], getAuths);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task SseStream_AutoResume_RetriesATicketFailure_WithoutSendingTheToken(HttpStatusCode status)
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var tickets = 0;
        var getAuths = new List<string>();
        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return ++tickets == 1 ? MakeResponse(status, null) : TicketResponse();
            getAuths.Add(req.Headers.Authorization!.ToString());
            return Sse($"event: revoked\ndata: {{\"roomId\":\"{roomId}\"}}\n\n");
        });

        await foreach (var _ in client.StreamEventsAsync(roomId, "user-1", ct: Ct)) { }

        Assert.Equal(2, tickets);
        Assert.Equal(["Bearer dwt1.test"], getAuths);
    }

    [Fact]
    public async Task ExportRoomHistory_KeepsUndecryptableMessagesAsPlaceholders()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        handler.Respond(_ => MakeResponse(HttpStatusCode.OK, $$"""
            {"roomId":"{{roomId}}","hasMore":false,"messages":[
              {"seq":1,"time":"2026-01-01T00:00:00Z","senderId":"a","content":"hi"},
              {"seq":2,"time":"2026-01-01T00:00:01Z","senderId":"a","content":null,"undecryptable":true}]}
            """));
        using var output = new MemoryStream();

        var count = await client.ExportRoomHistoryAsync(roomId, "user-1", output, Ct);

        Assert.Equal(2, count);
        var lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("""{"seq":1,"time":"2026-01-01T00:00:00+00:00","senderId":"a","content":"hi"}""", lines[0]);
        Assert.Equal("""{"seq":2,"time":"2026-01-01T00:00:01+00:00","senderId":"a","content":null,"undecryptable":true}""", lines[1]);
    }

    [Fact]
    public async Task SseStream_ParsesAnUndecryptableReplayedMessage()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        handler.Respond(req => IsTicketRequest(req)
            ? TicketResponse()
            : Sse($"event: message\ndata: {{\"roomId\":\"{roomId}\",\"seq\":4,\"senderId\":\"a\",\"time\":\"2026-01-01T00:00:00Z\",\"content\":null,\"replayed\":true,\"undecryptable\":true}}\n\n" +
                  $"event: revoked\ndata: {{\"roomId\":\"{roomId}\"}}\n\n"));

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", ct: Ct))
            events.Add(evt);

        var message = Assert.IsType<MessageEvent>(events[0]);
        Assert.True(message.Undecryptable);
        Assert.Null(message.Content);
        Assert.Equal(4UL, message.Seq);
    }

    [Fact]
    public async Task GetAccessLogAsync_BuildsQueryAndUsesAuditorToken()
    {
        var (client, handler) = MakeClient();
        HttpRequestMessage? seen = null;
        string? path = null;
        JsonElement claims = default;
        handler.Respond(req =>
        {
            seen = req;
            path = req.RequestUri!.PathAndQuery;
            claims = DecodeClaims(req);
            return MakeResponse(HttpStatusCode.OK, """
                {"entries":[{"kind":"history","roomId":"11111111-1111-4111-8111-111111111111","userId":"dave","actorId":"host-admin","role":"member","via":"rest","start":"2026-11-01T10:00:00+00:00","windowId":null,"end":null,"endReason":null,"expiresAt":null,"fromSeq":3,"toSeq":9,"count":7}],"next":"abc"}
                """);
        });
        var roomId = Guid.Parse("11111111-1111-4111-8111-111111111111");
        var from = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var to = new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.Zero);

        var page = await client.GetAccessLogAsync(
            new AccessLogQuery(from, to, roomId, "a b&c", 50, "cur+sor/="), TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Get, seen!.Method);
        Assert.StartsWith("/audit/access?", path);
        var query = System.Web.HttpUtility.ParseQueryString(seen.RequestUri!.Query);
        Assert.Equal(from.ToString("O"), query["from"]);
        Assert.Equal(to.ToString("O"), query["to"]);
        Assert.Equal(roomId.ToString(), query["roomId"]);
        Assert.Equal("a b&c", query["userId"]);
        Assert.Equal("50", query["limit"]);
        Assert.Equal("cur+sor/=", query["cursor"]);
        Assert.Contains("userId=a%20b%26c", path);
        Assert.Equal(DotwireHostOptions.DefaultAuditorUserId, claims.GetProperty("sub").GetString());
        Assert.Equal("auditor", claims.GetProperty("dw:role").GetString());
        Assert.False(claims.TryGetProperty("dw:actor", out _));
        Assert.Equal("abc", page.Next);
        var entry = Assert.Single(page.Entries);
        Assert.Equal("history", entry.Kind);
        Assert.Equal("host-admin", entry.ActorId);
        Assert.Equal(3UL, entry.FromSeq);
        Assert.Equal(9UL, entry.ToSeq);
        Assert.Equal(7, entry.Count);
    }

    [Fact]
    public async Task GetAccessLogAsync_OmitsUnsetOptionalParameters()
    {
        var (client, handler) = MakeClient();
        string? path = null;
        handler.Respond(req =>
        {
            path = req.RequestUri!.PathAndQuery;
            return MakeResponse(HttpStatusCode.OK, """{"entries":[],"next":null}""");
        });

        var page = await client.GetAccessLogAsync(new AccessLogQuery(DateTimeOffset.UnixEpoch), TestContext.Current.CancellationToken);

        Assert.StartsWith("/audit/access?from=", path);
        Assert.DoesNotContain("to=", path);
        Assert.DoesNotContain("roomId=", path);
        Assert.DoesNotContain("userId=", path);
        Assert.DoesNotContain("limit=", path);
        Assert.DoesNotContain("cursor=", path);
        Assert.Empty(page.Entries);
        Assert.Null(page.Next);
    }

    [Fact]
    public async Task GetAccessLog_503_MapsUnavailable()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.ServiceUnavailable, """{"error":"access_log_unavailable"}"""));

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.GetAccessLogAsync(new AccessLogQuery(DateTimeOffset.UnixEpoch), TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.Unavailable, ex.Kind);
    }

    [Fact]
    public async Task SendAsUserAsync_ResolvesRoleAfter403_ThenSucceeds()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var calls = new List<(HttpMethod Method, string Path)>();

        handler.Respond(req =>
        {
            calls.Add((req.Method!, req.RequestUri!.AbsolutePath));
            if (req.RequestUri.AbsolutePath == $"/rooms/{roomId}/messages" && calls.Count(c => c.Path.Contains("/messages")) == 1)
                return MakeResponse(HttpStatusCode.Forbidden, null);

            if (req.RequestUri.AbsolutePath == "/admin/users/user-1/role")
                return MakeResponse(HttpStatusCode.OK, """{"userId":"user-1","role":"admin"}""");

            return MakeResponse(HttpStatusCode.Accepted, """{"seq":1,"time":"2026-01-01T00:00:00Z"}""");
        });

        var ack = await client.SendAsUserAsync(roomId, "user-1", "hello", TestContext.Current.CancellationToken);

        Assert.Equal(1UL, ack.Seq);
        Assert.Equal(3, calls.Count); // 403, role lookup, retry
    }

    [Fact]
    public async Task SendAsUserAsync_SecondForbidden_SurfacesAsForbidden()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();

        handler.Respond(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/admin/users/user-1/role")
                return MakeResponse(HttpStatusCode.OK, """{"userId":"user-1","role":"admin"}""");

            return MakeResponse(HttpStatusCode.Forbidden, null);
        });

        var ex = await Assert.ThrowsAsync<DotwireApiException>(() =>
            client.SendAsUserAsync(roomId, "user-1", "hello", TestContext.Current.CancellationToken));

        Assert.Equal(DotwireErrorKind.Forbidden, ex.Kind);
    }

    // ---- hooks -------------------------------------------------------

    [Fact]
    public async Task SendAsUserAsync_PresendReject_ThrowsWithoutHittingWire()
    {
        var (client, handler) = MakeClient();
        var called = false;
        handler.Respond(_ => { called = true; return MakeResponse(HttpStatusCode.Accepted, """{"seq":1,"time":"2026-01-01T00:00:00Z"}"""); });
        client.Presend = (_, _) => Task.FromResult(PresendResult.Reject("blocked"));

        var ex = await Assert.ThrowsAsync<PresendRejectedException>(() =>
            client.SendAsUserAsync(Guid.NewGuid(), "user-1", "bad word", TestContext.Current.CancellationToken));

        Assert.Equal("blocked", ex.Reason);
        Assert.False(called);
    }

    [Fact]
    public async Task SendAsUserAsync_PresendRewrite_ForwardsRewrittenContent()
    {
        var (client, handler) = MakeClient();
        string? sentContent = null;
        handler.Respond(async req =>
        {
            var json = await req.Content!.ReadAsStringAsync();
            sentContent = JsonDocument.Parse(json).RootElement.GetProperty("content").GetString();
            return MakeResponse(HttpStatusCode.Accepted, """{"seq":1,"time":"2026-01-01T00:00:00Z"}""");
        });
        client.Presend = (_, _) => Task.FromResult(PresendResult.Accept("REDACTED"));

        await client.SendAsUserAsync(Guid.NewGuid(), "user-1", "bad word", TestContext.Current.CancellationToken);

        Assert.Equal("REDACTED", sentContent);
    }

    [Fact]
    public async Task SendAsUserAsync_PostSendThrows_SurfacesPostSendExceptionWithAck()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.Accepted, """{"seq":42,"time":"2026-01-01T00:00:00Z"}"""));
        client.PostSend = (_, _) => throw new InvalidOperationException("moderation service down");

        var ex = await Assert.ThrowsAsync<PostSendException>(() =>
            client.SendAsUserAsync(Guid.NewGuid(), "user-1", "hello", TestContext.Current.CancellationToken));

        Assert.Equal(42UL, ex.Sent.Seq);
        Assert.IsType<InvalidOperationException>(ex.InnerException);
    }

    [Fact]
    public async Task SendSystemMessageAsync_NeverRunsHooks()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.Accepted, """{"seq":1,"time":"2026-01-01T00:00:00Z"}"""));
        var presendCalled = false;
        var postSendCalled = false;
        client.Presend = (_, _) => { presendCalled = true; return Task.FromResult(PresendResult.Accept()); };
        client.PostSend = (_, _) => { postSendCalled = true; return Task.CompletedTask; };

        await client.SendSystemMessageAsync(Guid.NewGuid(), "announcement", ct: TestContext.Current.CancellationToken);

        Assert.False(presendCalled);
        Assert.False(postSendCalled);
    }

    // ---- HandleClientSendAsync -------------------------------------------------------

    [Fact]
    public async Task HandleClientSendAsync_Success_ReturnsAckJson()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.Accepted, """{"seq":7,"time":"2026-01-01T00:00:00Z"}"""));

        var roomId = Guid.NewGuid();
        await using var body = JsonBody($$"""{"roomId":"{{roomId}}","content":"hi"}""");
        var result = await client.HandleClientSendAsync(body, "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(202, result.StatusCode);
        Assert.NotNull(result.Ack);
        Assert.Equal(7UL, result.Ack!.Seq);
        Assert.Contains("\"seq\":7", result.Json);
    }

    [Fact]
    public async Task HandleClientSendAsync_EmptyContent_Returns400()
    {
        var (client, _) = MakeClient();
        await using var body = JsonBody("""{"roomId":"11111111-1111-1111-1111-111111111111","content":""}""");

        var result = await client.HandleClientSendAsync(body, "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal("invalid_content", result.ErrorCode);
    }

    [Fact]
    public async Task HandleClientSendAsync_PresendRejected_Returns422WithReason()
    {
        var (client, _) = MakeClient();
        client.Presend = (_, _) => Task.FromResult(PresendResult.Reject("blocked term"));
        var roomId = Guid.NewGuid();
        await using var body = JsonBody($$"""{"roomId":"{{roomId}}","content":"bad"}""");

        var result = await client.HandleClientSendAsync(body, "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(422, result.StatusCode);
        Assert.Equal("presend_rejected", result.ErrorCode);
        Assert.Equal("blocked term", result.Reason);
    }

    [Fact]
    public async Task HandleClientSendAsync_ServerRateLimited_MapsStatusCode()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ =>
        {
            var response = MakeResponse(HttpStatusCode.TooManyRequests, """{"error":"rate_limited"}""");
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(2));
            return response;
        });
        var roomId = Guid.NewGuid();
        await using var body = JsonBody($$"""{"roomId":"{{roomId}}","content":"hi"}""");

        var result = await client.HandleClientSendAsync(body, "user-1", TestContext.Current.CancellationToken);

        Assert.Equal(429, result.StatusCode);
        Assert.Equal("rate_limited", result.ErrorCode);
    }

    // ---- webhook handlers -------------------------------------------------------

    [Fact]
    public async Task HandlePresendWebhookAsync_DefaultAllowsWhenNoHook()
    {
        var (client, _) = MakeClient();
        var roomId = Guid.NewGuid();
        var request = Sealed("presend", $$"""{"roomId":"{{roomId}}","senderId":"user-1","content":"hi","time":"2026-01-01T00:00:00Z","source":"member"}""");

        var result = await client.HandlePresendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, TestContext.Current.CancellationToken);

        Assert.Equal(200, result.StatusCode);
        Assert.True(OpenedReply(result, request).GetProperty("allow").GetBoolean());
    }

    [Fact]
    public async Task HandlePresendWebhookAsync_RunsPresendHook_RewriteAndReject()
    {
        var (client, _) = MakeClient();
        client.Presend = (ctx, _) => Task.FromResult(
            ctx.Content == "bad" ? PresendResult.Reject("blocked") : PresendResult.Accept("rewritten"));
        var roomId = Guid.NewGuid();

        var ok = Sealed("presend", $$"""{"roomId":"{{roomId}}","senderId":"user-1","content":"ok","time":"2026-01-01T00:00:00Z","source":"member"}""");
        var allowed = OpenedReply(await client.HandlePresendWebhookAsync(new MemoryStream(ok.Envelope), ok.Headers, TestContext.Current.CancellationToken), ok);
        Assert.True(allowed.GetProperty("allow").GetBoolean());
        Assert.Equal("rewritten", allowed.GetProperty("content").GetString());

        var bad = Sealed("presend", $$"""{"roomId":"{{roomId}}","senderId":"user-1","content":"bad","time":"2026-01-01T00:00:00Z","source":"member"}""");
        var rejected = OpenedReply(await client.HandlePresendWebhookAsync(new MemoryStream(bad.Envelope), bad.Headers, TestContext.Current.CancellationToken), bad);
        Assert.False(rejected.GetProperty("allow").GetBoolean());
        Assert.Equal("blocked", rejected.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task HandlePostSendWebhookAsync_RunsPostSendHook()
    {
        var (client, _) = MakeClient();
        PostSendContext? seen = null;
        client.PostSend = (ctx, _) => { seen = ctx; return Task.CompletedTask; };
        var roomId = Guid.NewGuid();
        var request = Sealed("postsend", $$"""{"roomId":"{{roomId}}","seq":9,"senderId":"user-1","content":"hi","time":"2026-01-01T00:00:00Z","source":"member"}""");

        var result = await client.HandlePostSendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, TestContext.Current.CancellationToken);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("{}"u8.ToArray(), result.Body);
        Assert.NotNull(seen);
        Assert.Equal(9UL, seen!.Seq);
        Assert.Equal(roomId, seen.RoomId);
    }

    [Fact]
    public async Task PostSendWebhook_And_ClientSend_ShareOnePostSendDelegate_ModerationQueueSeesBoth()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => MakeResponse(HttpStatusCode.Accepted, """{"seq":1,"time":"2026-01-01T00:00:00Z"}"""));
        var queue = new ModerationQueue();
        client.PostSend = queue.PostSendHook;

        var roomId = Guid.NewGuid();
        await using (var body = JsonBody($$"""{"roomId":"{{roomId}}","content":"hi"}"""))
            await client.HandleClientSendAsync(body, "user-1", TestContext.Current.CancellationToken);

        var webhook = Sealed("postsend", $$"""{"roomId":"{{roomId}}","seq":2,"senderId":"user-2","content":"hi","time":"2026-01-01T00:00:00Z","source":"member"}""");
        await client.HandlePostSendWebhookAsync(new MemoryStream(webhook.Envelope), webhook.Headers, TestContext.Current.CancellationToken);

        Assert.True(queue.Reader.TryRead(out var first));
        Assert.Equal(1UL, first.Seq);
        Assert.True(queue.Reader.TryRead(out var second));
        Assert.Equal(2UL, second.Seq);
    }

    // ---- SSE parser -------------------------------------------------------

    [Fact]
    public async Task StreamEventsAsync_ParsesAllEventTypes_AndStopsOnRevoked()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sse =
            "id: 1\n" +
            "event: message\n" +
            $"data: {{\"roomId\":\"{roomId}\",\"seq\":1,\"senderId\":\"a\",\"time\":\"2026-01-01T00:00:00Z\",\"content\":\"hi\",\"replayed\":false}}\n\n" +
            "event: typing\n" +
            $"data: {{\"roomId\":\"{roomId}\",\"userId\":\"a\",\"isTyping\":true}}\n\n" +
            "event: presence\n" +
            $"data: {{\"roomId\":\"{roomId}\",\"joined\":[\"a\"],\"left\":[]}}\n\n" +
            "id: 2\n" +
            "event: retracted\n" +
            $"data: {{\"roomId\":\"{roomId}\",\"seq\":2}}\n\n" +
            "event: revoked\n" +
            $"data: {{\"roomId\":\"{roomId}\"}}\n\n";

        var callCount = 0;
        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return TicketResponse();
            callCount++;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        });

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", ct: TestContext.Current.CancellationToken))
            events.Add(evt);

        Assert.Equal(1, callCount); // never reconnects after revoked
        Assert.Collection(events,
            e => Assert.IsType<MessageEvent>(e),
            e => Assert.IsType<TypingEvent>(e),
            e => Assert.IsType<PresenceEvent>(e),
            e => Assert.IsType<RetractedEvent>(e),
            e => Assert.IsType<RevokedEvent>(e));

        var message = Assert.IsType<MessageEvent>(events[0]);
        Assert.Equal(1UL, message.Seq);
        Assert.Equal("hi", message.Content);
    }

    [Fact]
    public async Task StreamEventsAsync_ParsesErasedFrame()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sse =
            "event: erased\n" +
            $"data: {{\"roomId\":\"{roomId}\",\"mode\":\"anonymize\",\"seqs\":[5,6]}}\n\n" +
            "event: revoked\n" +
            $"data: {{\"roomId\":\"{roomId}\"}}\n\n";

        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return TicketResponse();
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        });

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", ct: TestContext.Current.CancellationToken))
            events.Add(evt);

        var erased = Assert.IsType<ErasedEvent>(events[0]);
        Assert.Equal(roomId, erased.RoomId);
        Assert.Equal("anonymize", erased.Mode);
        Assert.Equal([5UL, 6UL], erased.Seqs);
    }

    [Fact]
    public async Task StreamEventsAsync_ResumesWithLastEventId_AfterDrop()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var attempts = new List<string?>();

        handler.Respond(req =>
        {
            if (IsTicketRequest(req))
                return TicketResponse();
            attempts.Add(req.Headers.TryGetValues("Last-Event-ID", out var v) ? v.First() : null);
            string sse;
            if (attempts.Count == 1)
            {
                sse = "event: message\n" +
                      $"data: {{\"roomId\":\"{roomId}\",\"seq\":5,\"senderId\":\"a\",\"time\":\"2026-01-01T00:00:00Z\",\"content\":\"hi\",\"replayed\":false}}\n\n";
                // Stream ends abruptly here (EOF) - simulates a dropped connection.
            }
            else
            {
                sse = "event: revoked\n" + $"data: {{\"roomId\":\"{roomId}\"}}\n\n";
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(sse))),
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return response;
        });

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", ct: TestContext.Current.CancellationToken))
            events.Add(evt);

        Assert.Equal(2, attempts.Count);
        Assert.Null(attempts[0]);
        Assert.Equal("5", attempts[1]); // resumed with the last seen seq
        Assert.IsType<MessageEvent>(events[0]);
        Assert.IsType<RevokedEvent>(events[1]);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Captured Capture(StubHandler handler, HttpStatusCode status, string? json)
    {
        var captured = new Captured();
        handler.Respond(async req =>
        {
            captured.Method = req.Method;
            captured.Path = req.RequestUri!.PathAndQuery;
            captured.Body = req.Content is null ? null : await req.Content.ReadAsStringAsync();
            return MakeResponse(status, json);
        });
        return captured;
    }

    [Fact]
    public async Task GetComplianceSettingsAsync_GetsAdminComplianceAndParses()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.OK, """{"allowChanges":true,"minimumKeepDays":30,"erasureMode":"anonymize","activeHolds":2,"retentionPaused":true,"accessLogEnabled":true,"accessLogRetentionDays":2190}""");

        var settings = await client.GetComplianceSettingsAsync(Ct);

        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("/admin/compliance", sent.Path);
        Assert.Equal(new ComplianceSettings(true, 30, "anonymize", 2, true, true, 2190), settings);
    }

    [Fact]
    public async Task PlaceRoomLegalHoldAsync_PostsRoomScopedHold()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sent = Capture(handler, HttpStatusCode.Created,
            $$"""{"id":7,"scope":"room","roomId":"{{roomId}}","userId":null,"matterRef":"CASE-1","placedBy":"admin","placedAt":"2026-01-01T00:00:00Z","releasedAt":null,"releasedBy":null}""");

        var hold = await client.PlaceRoomLegalHoldAsync(roomId, "CASE-1", Ct);

        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/admin/holds", sent.Path);
        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal(roomId, body.RootElement.GetProperty("roomId").GetGuid());
        Assert.Equal("CASE-1", body.RootElement.GetProperty("matterRef").GetString());
        Assert.Equal(7L, hold.Id);
        Assert.Equal("room", hold.Scope);
        Assert.Equal(roomId, hold.RoomId);
        Assert.Null(hold.ReleasedAt);
    }

    [Fact]
    public async Task PlaceUserLegalHoldAsync_PostsUserScopedHold()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.Created,
            """{"id":8,"scope":"user","roomId":null,"userId":"user-1","matterRef":"CASE-2","placedBy":"admin","placedAt":"2026-01-01T00:00:00Z","releasedAt":null,"releasedBy":null}""");

        var hold = await client.PlaceUserLegalHoldAsync("user-1", "CASE-2", Ct);

        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/admin/holds", sent.Path);
        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal("user-1", body.RootElement.GetProperty("userId").GetString());
        Assert.Equal("CASE-2", body.RootElement.GetProperty("matterRef").GetString());
        Assert.Equal("user", hold.Scope);
        Assert.Equal("user-1", hold.UserId);
    }

    [Fact]
    public async Task ReleaseLegalHoldAsync_DeletesHoldById()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.NoContent, null);

        await client.ReleaseLegalHoldAsync(7, Ct);

        Assert.Equal(HttpMethod.Delete, sent.Method);
        Assert.Equal("/admin/holds/7", sent.Path);
    }

    [Theory]
    [InlineData(true, "/admin/holds?active=true")]
    [InlineData(false, "/admin/holds?active=false")]
    public async Task ListLegalHoldsAsync_PassesActiveFilter(bool activeOnly, string expectedPath)
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.OK, "[]");

        var holds = await client.ListLegalHoldsAsync(activeOnly, Ct);

        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal(expectedPath, sent.Path);
        Assert.Empty(holds);
    }

    [Theory]
    [InlineData(EmergencyDeletionReason.IllegalContent, "illegal_content")]
    [InlineData(EmergencyDeletionReason.CourtOrder, "court_order")]
    public async Task EmergencyDeleteMessageAsync_PostsReasonWire(EmergencyDeletionReason reason, string expectedWire)
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sent = Capture(handler, HttpStatusCode.OK,
            $$"""{"roomId":"{{roomId}}","seq":5,"removedFromHistory":true,"removedFromStream":true}""");

        var result = await client.EmergencyDeleteMessageAsync(roomId, 5, reason, Ct);

        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal($"/admin/rooms/{roomId}/messages/5/emergency-delete", sent.Path);
        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal(expectedWire, body.RootElement.GetProperty("reason").GetString());
        Assert.True(result.RemovedFromHistory);
    }

    [Fact]
    public async Task EraseUserAsync_SendsModeWire()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.Accepted,
            """{"id":3,"userId":"user-1","mode":"delete","requestedAt":"2026-01-01T00:00:00Z","status":"in_progress","remaining":0,"blockedBy":[],"completedAt":null}""");

        var status = await client.EraseUserAsync("user-1", ErasureMode.Delete, Ct);

        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("/admin/users/user-1/erase", sent.Path);
        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal("delete", body.RootElement.GetProperty("mode").GetString());
        Assert.Equal(3L, status.Id);
        Assert.Equal("in_progress", status.Status);
    }

    [Fact]
    public async Task EraseUserAsync_NullMode_SendsNullSoServerDefaultApplies()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.Accepted,
            """{"id":4,"userId":"user-1","mode":"anonymize","requestedAt":"2026-01-01T00:00:00Z","status":"in_progress","remaining":0,"blockedBy":[],"completedAt":null}""");

        await client.EraseUserAsync("user-1", null, Ct);

        using var body = JsonDocument.Parse(sent.Body!);
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("mode").ValueKind);
    }

    [Fact]
    public async Task GetErasureAsync_GetsStatusById()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.OK,
            """{"id":9,"userId":"user-1","mode":"anonymize","requestedAt":"2026-01-01T00:00:00Z","status":"completed","remaining":0,"blockedBy":["hold"],"completedAt":"2026-01-01T00:01:00Z"}""");

        var status = await client.GetErasureAsync(9, Ct);

        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("/admin/erasures/9", sent.Path);
        Assert.Equal("completed", status.Status);
        Assert.Equal(["hold"], status.BlockedBy);
        Assert.NotNull(status.CompletedAt);
    }

    [Fact]
    public async Task ListUserErasuresAsync_GetsUserErasures()
    {
        var (client, handler) = MakeClient();
        var sent = Capture(handler, HttpStatusCode.OK,
            """[{"id":9,"userId":"user-1","mode":"anonymize","requestedAt":"2026-01-01T00:00:00Z","status":"completed","remaining":0,"blockedBy":[],"completedAt":null}]""");

        var list = await client.ListUserErasuresAsync("user-1", Ct);

        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.Equal("/admin/users/user-1/erasures", sent.Path);
        Assert.Single(list);
    }

    [Fact]
    public async Task RoomEmergencyDeleteAsync_DelegatesToClient()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sent = Capture(handler, HttpStatusCode.OK,
            $$"""{"roomId":"{{roomId}}","seq":11,"removedFromHistory":true,"removedFromStream":false}""");

        var result = await client.Room(roomId).EmergencyDeleteAsync(11, EmergencyDeletionReason.CourtOrder, Ct);

        Assert.Equal($"/admin/rooms/{roomId}/messages/11/emergency-delete", sent.Path);
        Assert.Equal(11UL, result.Seq);
    }

    private sealed class Captured
    {
        public HttpMethod? Method { get; set; }
        public string? Path { get; set; }
        public string? Body { get; set; }
    }

    // ---- helpers -------------------------------------------------------

    private static HttpResponseMessage MakeResponse(HttpStatusCode status, string? json)
    {
        var response = new HttpResponseMessage(status);
        if (json is not null)
            response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return response;
    }

    private static MemoryStream JsonBody(string json) => new(Encoding.UTF8.GetBytes(json));

    private sealed class StubHandler : HttpMessageHandler
    {
        private Func<HttpRequestMessage, Task<HttpResponseMessage>>? _handler;

        public void Respond(Func<HttpRequestMessage, HttpResponseMessage> handler) =>
            _handler = req => Task.FromResult(handler(req));

        public void Respond(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler is null
                ? throw new InvalidOperationException("No stub response configured.")
                : _handler(request);
    }
}

public class DotwireHostClientSecurityTests
{
    
    [Theory]
    [InlineData("test-secret")]
    [InlineData("AAAA")]
    public void Constructor_RejectsAWeakWebhookSecret(string secret) =>
        Assert.Throws<InvalidOperationException>(() => MakeClient(webhookSecret: secret));
    private const string Secret = TestWebhooks.Secret;

    private static (DotwireHostClient Client, RecordingHandler Handler) MakeClient(
        string? webhookSecret = Secret, int maxBody = 1024 * 1024)
    {
        var handler = new RecordingHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://test.local") };
        var options = new DotwireHostOptions
        {
            BaseUrl = http.BaseAddress,
            Issuer = TestTokens.Issuer,
            Audience = TestTokens.Audience,
            KeyId = TestKeys.Kid,
            PrivateKeyPem = TestKeys.PrivatePem,
            WebhookSecret = webhookSecret,
            MaxWebhookBodyBytes = maxBody,
        };
        return (new DotwireHostClient(http, new DotwireTokenSigner(options), options), handler);
    }

    private static string PresendJson() =>
        $$"""{"roomId":"{{Guid.NewGuid()}}","senderId":"user-1","content":"hi","time":"2026-01-01T00:00:00Z","source":"member"}""";

    private static byte[] PresendBody() => Encoding.UTF8.GetBytes(PresendJson());

    private const string PostSendJson =
        """{"roomId":"00000000-0000-0000-0000-000000000000","seq":1,"senderId":"u","content":"c","time":"2026-01-01T00:00:00Z","source":"member"}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Webhooks_WithoutSecret_RefuseToRun()
    {
        var (client, _) = MakeClient(webhookSecret: null);
        var request = Sealed("presend", PresendJson());

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.HandlePresendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.HandlePostSendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct));
    }

    [Fact]
    public async Task HandlePresendWebhookAsync_SealsTheVerdict_ForThisRequestOnly()
    {
        var (client, _) = MakeClient();
        var request = Sealed("presend", PresendJson());
        var other = Sealed("presend", """{"roomId":"00000000-0000-0000-0000-000000000000","senderId":"x","content":"x","time":"2026-01-01T00:00:00Z","source":"member"}""");

        var result = await client.HandlePresendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(200, result.StatusCode);
        Assert.Equal("application/octet-stream", result.ContentType);
        Assert.True(OpenedReply(result, request).GetProperty("allow").GetBoolean());
        Assert.Null(WebhookEnvelope.OpenReply(
            TestWebhooks.SecretBytes, long.Parse(other.Headers.Timestamp!), WebhookEnvelope.SaltOf(other.Envelope), result.Body));
    }

    [Fact]
    public async Task Webhooks_EnvelopeForAnotherEvent_Is401()
    {
        var (client, _) = MakeClient();
        var postsend = Sealed("postsend", PostSendJson);

        var result = await client.HandlePresendWebhookAsync(new MemoryStream(postsend.Envelope), postsend.Headers, Ct);

        Assert.Equal(401, result.StatusCode);
        Assert.Equal("{}"u8.ToArray(), result.Body);
    }

    [Theory]
    [InlineData(-310)]
    [InlineData(310)]
    public async Task Webhooks_TimestampOutsideTolerance_Is401(int offsetSeconds)
    {
        var (client, _) = MakeClient();
        var request = Sealed("postsend", PostSendJson, DateTimeOffset.UtcNow.AddSeconds(offsetSeconds));

        var result = await client.HandlePostSendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public async Task Webhooks_TamperedTimestamp_IsRejected()
    {
        var (client, _) = MakeClient();
        var request = Sealed("presend", PresendJson(), DateTimeOffset.UtcNow.AddMinutes(-10));
        var headers = request.Headers with { Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) };

        var result = await client.HandlePresendWebhookAsync(new MemoryStream(request.Envelope), headers, Ct);

        Assert.Equal(401, result.StatusCode);
    }

    [Fact]
    public async Task Webhooks_OneFlippedByte_Is401_AndTheHookNeverRuns()
    {
        var (client, _) = MakeClient();
        var ran = false;
        client.PostSend = (_, _) => { ran = true; return Task.CompletedTask; };
        var request = Sealed("postsend", PostSendJson);
        request.Envelope[40] ^= 1;

        var result = await client.HandlePostSendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(401, result.StatusCode);
        Assert.False(ran);
    }

    [Fact]
    public async Task Webhooks_OversizedBody_Is413()
    {
        var (client, _) = MakeClient(maxBody: 64);
        var request = Sealed("postsend", PresendJson());

        var result = await client.HandlePostSendWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(413, result.StatusCode);
    }

    [Fact]
    public async Task ClientSend_OversizedBody_Is413()
    {
        var (client, handler) = MakeClient(maxBody: 16);

        var result = await client.HandleClientSendAsync(new MemoryStream(PresendBody()), "user-1", Ct);

        Assert.Equal(413, result.StatusCode);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task SendAsUser_ForwardsIdempotencyKey()
    {
        var (client, handler) = MakeClient();
        handler.Respond(_ => new HttpResponseMessage(HttpStatusCode.Accepted)
        {
            Content = new StringContent("""{"seq":1,"time":"2026-01-01T00:00:00Z"}""", Encoding.UTF8, "application/json"),
        });

        await client.SendAsUserAsync(Guid.NewGuid(), "user-1", "hi", "retry-key-1", Ct);

        Assert.Equal("retry-key-1", handler.Calls.Single().IdempotencyKey);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task StreamEvents_StopsOnTerminalStatus(HttpStatusCode status)
    {
        var (client, handler) = MakeClient();
        handler.Respond(req => req.RequestUri!.AbsolutePath.Contains("/admin/")
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(status));

        await Assert.ThrowsAsync<DotwireApiException>(async () =>
        {
            await foreach (var _ in client.StreamEventsAsync(Guid.NewGuid(), "user-1", new StreamOptions(), Ct))
            {
            }
        });

        Assert.True(handler.Calls.Count <= 2);
    }

    [Fact]
    public async Task StreamEvents_SkipsMalformedEvents()
    {
        var (client, handler) = MakeClient();
        var roomId = Guid.NewGuid();
        var sse =
            "event: message\ndata: {not json\n\n" +
            $"event: message\ndata: {{\"roomId\":\"{roomId}\",\"seq\":2,\"senderId\":\"a\",\"time\":\"2026-01-01T00:00:00Z\",\"content\":\"ok\",\"replayed\":false}}\n\n" +
            $"event: revoked\ndata: {{\"roomId\":\"{roomId}\"}}\n\n";
        handler.Respond(req => DotwireHostClientUnitTests.IsTicketRequest(req)
            ? DotwireHostClientUnitTests.TicketResponse()
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse) });

        var events = new List<RoomEvent>();
        await foreach (var evt in client.StreamEventsAsync(roomId, "user-1", new StreamOptions(), Ct))
            events.Add(evt);

        Assert.Collection(events,
            e => Assert.Equal(2UL, Assert.IsType<MessageEvent>(e).Seq),
            e => Assert.IsType<RevokedEvent>(e));
    }

    [Fact]
    public async Task ErasureWebhook_ValidSignature_InvokesErasureWithMessages()
    {
        var (client, _) = MakeClient();
        var roomId = Guid.NewGuid();
        ErasureNotice? seen = null;
        client.Erasure = (notice, _) => { seen = notice; return Task.CompletedTask; };
        var request = Sealed("erasure", $$"""{"event":"user.erased","time":"2026-01-01T00:00:00Z","userId":"user-1","mode":"anonymize","erasureId":3,"status":"partial","messages":[{"roomId":"{{roomId}}","seq":4}]}""");

        var result = await client.HandleErasureWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(200, result.StatusCode);
        Assert.NotNull(seen);
        Assert.Equal("user.erased", seen!.Event);
        Assert.Equal("partial", seen.Status);
        Assert.Equal(3L, seen.ErasureId);
        var message = Assert.Single(seen.Messages!);
        Assert.Equal(roomId, message.RoomId);
        Assert.Equal(4UL, message.Seq);
    }

    [Fact]
    public async Task ErasureWebhook_BadSignature_Is401AndNotInvoked()
    {
        var (client, _) = MakeClient();
        var invoked = false;
        client.Erasure = (_, _) => { invoked = true; return Task.CompletedTask; };
        var request = Sealed("postsend", "{}");

        var result = await client.HandleErasureWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(401, result.StatusCode);
        Assert.False(invoked);
    }

    [Fact]
    public async Task ErasureWebhook_WithoutSecret_IsRefused()
    {
        var (client, _) = MakeClient(webhookSecret: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.HandleErasureWebhookAsync(new MemoryStream(ErasureBody()), new WebhookHeaders(null), Ct));
    }

    [Fact]
    public async Task ErasureWebhook_DelegateThrows_Is500SoDotwireRetries()
    {
        var (client, _) = MakeClient();
        client.Erasure = (_, _) => throw new InvalidOperationException("store down");
        var request = Sealed("erasure", Encoding.UTF8.GetString(ErasureBody()));

        var result = await client.HandleErasureWebhookAsync(new MemoryStream(request.Envelope), request.Headers, Ct);

        Assert.Equal(500, result.StatusCode);
    }

    private static byte[] ErasureBody() =>
        Encoding.UTF8.GetBytes($$"""{"event":"user.erased","time":"2026-01-01T00:00:00Z","userId":"user-1","mode":"anonymize","erasureId":3,"status":"completed"}""");

    [Fact]
    public void MintToken_RejectsUnknownRoles()
    {
        var (client, _) = MakeClient();

        Assert.Throws<ArgumentException>(() => client.MintToken("user-1", "root"));
    }

    [Fact]
    public void Options_ToStringRedactsSecrets()
    {
        var options = new DotwireHostOptions
        {
            BaseUrl = new Uri("http://test.local"),
            Issuer = "i",
            KeyId = "k",
            PrivateKeyPem = "-----BEGIN PRIVATE KEY-----secret",
            WebhookSecret = "hook-secret",
        };

        var text = options.ToString();

        Assert.DoesNotContain("hook-secret", text);
        Assert.DoesNotContain("PRIVATE KEY", text);
        Assert.Contains("[redacted]", text);
    }

    [Fact]
    public async Task ModerationQueue_FullQueue_TimesOutInsteadOfBlockingForever()
    {
        var queue = new ModerationQueue(capacity: 1, enqueueTimeout: TimeSpan.FromMilliseconds(50));
        var item = new PendingModeration(Guid.NewGuid(), 1, DateTimeOffset.UtcNow, "u1", "hi");
        await queue.EnqueueAsync(item, Ct);

        await Assert.ThrowsAsync<TimeoutException>(async () => await queue.EnqueueAsync(item, Ct));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private Func<HttpRequestMessage, HttpResponseMessage> _respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        public List<(string Path, string? IdempotencyKey)> Calls { get; } = [];

        public void Respond(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add((request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null));
            return Task.FromResult(_respond(request));
        }
    }
}
