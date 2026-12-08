using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotwire.Api;
using Dotwire.Auth;
using Dotwire.Configuration;
using Dotwire.Data;
using Dotwire.Nats;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace dotwire.Tests;

public class ServerUnitSecurityTests
{
    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void TokenRules_AcceptAWellFormedToken()
    {
        var principal = Principal(("sub", "u1"), ("dw:role", "member"), ("iat", "1800000000"), ("exp", "1800000900"));

        Assert.Null(TokenRules.Validate(principal, new AuthOptions(), Now));
    }

    [Theory]
    [InlineData("u\n1", "member", "1800000000", "1800000900")]
    [InlineData("u1", "root", "1800000000", "1800000900")]
    [InlineData("u1", "member", null, "1800000900")]
    [InlineData("u1", "member", "1800000100", "1800000900")]
    [InlineData("u1", "member", "1800000000", "1800007200")]
    public void TokenRules_RejectMalformedTokens(string sub, string role, string? iat, string exp)
    {
        var claims = new List<(string, string)> { ("sub", sub), ("dw:role", role), ("exp", exp) };
        if (iat is not null)
            claims.Add(("iat", iat));

        Assert.NotNull(TokenRules.Validate(Principal([.. claims]), new AuthOptions(), Now));
    }

    [Fact]
    public void InvalidActorClaim_Rejected()
    {
        var principal = Principal(("sub", "u1"), ("dw:role", "member"), ("iat", "1800000000"), ("exp", "1800000900"), ("dw:actor", "bad\nid"));

        Assert.Equal("Token dw:actor claim is not a valid id.", TokenRules.Validate(principal, new AuthOptions(), Now));
    }

    [Fact]
    public void ValidActorClaim_Accepted()
    {
        var principal = Principal(("sub", "u1"), ("dw:role", "member"), ("iat", "1800000000"), ("exp", "1800000900"), ("dw:actor", "support-7"));

        Assert.Null(TokenRules.Validate(principal, new AuthOptions(), Now));
    }

    [Fact]
    public void TokenRules_LifetimeCapZeroDisablesTheCheck()
    {
        var principal = Principal(("sub", "u1"), ("dw:role", "member"), ("iat", "1800000000"), ("exp", "1900000000"));

        Assert.Null(TokenRules.Validate(principal, new AuthOptions { MaxTokenLifetimeMinutes = 0 }, Now));
    }

    [Theory]
    [InlineData("GET", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events", true)]
    [InlineData("GET", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events/", true)]
    [InlineData("GET", "/hub/rooms", true)]
    [InlineData("POST", "/hub/rooms/negotiate", false)]
    [InlineData("DELETE", "/admin/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/members/events", false)]
    [InlineData("GET", "/admin/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/members/events", false)]
    [InlineData("GET", "/rooms/not-a-guid/events", false)]
    [InlineData("POST", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events", false)]
    public void TokenRules_QueryTokenOnlyOnSseAndHub(string method, string path, bool expected)
    {
        Assert.Equal(expected, TokenRules.AcceptsQueryToken(method, new PathString(path)));
    }

    [Theory]
    [InlineData("GET", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events", true)]
    [InlineData("GET", "/Rooms/0B6A3C7E-2F8D-4F5B-9A51-3A9D1C2E4F60/Events", true)]
    [InlineData("GET", "/ROOMS/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/EVENTS", true)]
    [InlineData("GET", "/rooms/0b6a3c7e2f8d4f5b9a513a9d1c2e4f60/events", true)]
    [InlineData("GET", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events/", true)]
    [InlineData("GET", "/hub/rooms", true)]
    [InlineData("POST", "/hub/rooms/negotiate", true)]
    [InlineData("GET", "/Hub/Rooms", true)]
    [InlineData("POST", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/events", false)]
    [InlineData("GET", "/rooms/not-a-guid/events", false)]
    [InlineData("GET", "/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/messages", false)]
    [InlineData("GET", "/admin/rooms/0b6a3c7e-2f8d-4f5b-9a51-3a9d1c2e4f60/members/events", false)]
    [InlineData("POST", "/realtime/ticket", false)]
    public void TokenRules_ConnectRoutesMatchRouting(string method, string path, bool expected)
    {
        Assert.Equal(expected, TokenRules.IsConnectRoute(method, new PathString(path)));
    }
    [Theory]
    [InlineData("https://hooks.example/presend", false, true, false)]
    [InlineData("http://localhost:9000/presend", false, true, false)]
    [InlineData("http://127.0.0.1:9000/presend", false, true, false)]
    [InlineData("http://hooks.example/presend", false, true, true)]
    [InlineData("http://hooks.example/presend", true, true, false)]
    [InlineData("file:///etc/passwd", true, true, true)]
    [InlineData("https://hooks.example/presend", false, false, false)]
    [InlineData("http://localhost:9000/presend", false, false, true)]
    [InlineData("http://hooks.example/presend", true, false, true)]
    public void WebhookUrls_MustBeHttps_LoopbackAndOverrideOnlyInDevelopment(
        string url, bool allowInsecure, bool isDevelopment, bool throws)
    {
        var options = new WebhooksOptions { AllowInsecureUrls = allowInsecure, Secret = TestWebhooks.Secret };
        options.PostSend.Url = url;

        var exception = Record.Exception(() => WebhookUrlRules.Validate(options, isDevelopment));

        Assert.Equal(throws, exception is InvalidOperationException);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("s3cret")]
    [InlineData("AAAA")]
    public void WebhookSecret_MustBeBase64Of32Bytes_WhenAWebhookIsConfigured(string? secret)
    {
        var options = new WebhooksOptions { Secret = secret };
        options.PostSend.Url = "https://hooks.example/postsend";

        var ex = Assert.Throws<InvalidOperationException>(() => WebhookUrlRules.Validate(options, isDevelopment: true));

        Assert.Contains("Dotwire:Webhooks:Secret", ex.Message);
    }
    [Fact]
    public async Task SealedRequest_CarriesEventAndTimestamp_AndOpensOnlyWithThem()
    {
        var secret = RandomNumberGenerator.GetBytes(32);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_123);
        using var request = PresendWebhookClient.BuildSealedRequest(
            "https://hooks.example", "postsend", """{"content":"secret words"}"""u8, secret, now, out var salt, out var timestamp);

        var envelope = await request.Content!.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

        Assert.Equal("postsend", request.Headers.GetValues("X-Dotwire-Event").Single());
        Assert.Equal("1800000123", request.Headers.GetValues("X-Dotwire-Timestamp").Single());
        Assert.Equal("application/octet-stream", request.Content.Headers.ContentType!.MediaType);
        Assert.False(request.Headers.Contains("X-Dotwire-Signature-V2"));
        Assert.Equal(salt, WebhookEnvelope.SaltOf(envelope));
        Assert.DoesNotContain("secret words", Encoding.UTF8.GetString(envelope));
        Assert.NotNull(WebhookEnvelope.OpenRequest(secret, "postsend", timestamp, envelope));
        Assert.Null(WebhookEnvelope.OpenRequest(secret, "presend", timestamp, envelope));
    }
    [Fact]
    public void PostSendQueue_IsBoundedByBytes()
    {
        var options = new WebhooksOptions();
        options.PostSend.Url = "https://hooks.example/postsend";
        options.PostSend.MaxQueueBytes = 1000;
        var service = new PostSendWebhookService(new NoHttp(), Options.Create(options), NullLogger<PostSendWebhookService>.Instance, TestMetrics.Create().Metrics);
        var request = new PostSendWebhookRequest(Guid.NewGuid(), 1, "u1", new string('x', 300), DateTimeOffset.UtcNow, "member");

        service.Enqueue(request);
        service.Enqueue(request);

        Assert.Equal(PostSendWebhookService.EstimateBytes(request), service.QueuedBytes);
    }

    [Theory]
    [InlineData("{\"allow\":false}", 200, PresendFailPolicy.Closed, "rejected")]
    [InlineData("{\"allow\":true,\"content\":\"other\"}", 200, PresendFailPolicy.Closed, "allowed_with_rewrite")]
    [InlineData("{\"allow\":true}", 200, PresendFailPolicy.Closed, "allowed")]
    [InlineData("", 500, PresendFailPolicy.Closed, "unavailable")]
    [InlineData("", 500, PresendFailPolicy.Open, "failed_open")]
    public async Task Presend_RecordsOutcome(string json, int status, PresendFailPolicy policy, string outcome)
    {
        var options = new WebhooksOptions { Secret = TestWebhooks.Secret };
        options.Presend.Url = "https://hooks.example/presend";
        options.Presend.FailPolicy = policy;
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var factory = new ScriptedHttp(request => SealedReply(request, status, json));
        var client = new PresendWebhookClient(factory, Options.Create(options), NullLogger<PresendWebhookClient>.Instance, metrics);

        await client.EvaluateAsync(Guid.NewGuid(), "u1", "original", DateTimeOffset.UtcNow, "member", CancellationToken.None);

        Assert.Equal(1, capture.Sum("dotwire.webhook.presend.results", ("outcome", outcome)));
        Assert.Equal(1, capture.Sum("dotwire.webhook.presend.results"));
    }

    [Fact]
    public async Task Presend_NotConfigured_RecordsNothing()
    {
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var client = new PresendWebhookClient(new NoHttp(), Options.Create(new WebhooksOptions()), NullLogger<PresendWebhookClient>.Instance, metrics);

        await client.EvaluateAsync(Guid.NewGuid(), "u1", "original", DateTimeOffset.UtcNow, "member", CancellationToken.None);

        Assert.Equal(0, capture.Sum("dotwire.webhook.presend.results"));
    }

    [Fact]
    public void Postsend_QueueFull_RecordsDrop()
    {
        var options = new WebhooksOptions();
        options.PostSend.Url = "https://hooks.example/postsend";
        options.PostSend.QueueCapacity = 1;
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var service = new PostSendWebhookService(new NoHttp(), Options.Create(options), NullLogger<PostSendWebhookService>.Instance, metrics);
        var request = new PostSendWebhookRequest(Guid.NewGuid(), 1, "u1", "content", DateTimeOffset.UtcNow, "member");

        service.Enqueue(request);
        service.Enqueue(request);

        Assert.Equal(1, capture.Sum("dotwire.webhook.postsend.dropped", ("reason", "queue_full")));
    }

    [Fact]
    public void Postsend_ByteCap_RecordsDrop()
    {
        var options = new WebhooksOptions();
        options.PostSend.Url = "https://hooks.example/postsend";
        options.PostSend.MaxQueueBytes = 1;
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var service = new PostSendWebhookService(new NoHttp(), Options.Create(options), NullLogger<PostSendWebhookService>.Instance, metrics);
        var request = new PostSendWebhookRequest(Guid.NewGuid(), 1, "u1", "content", DateTimeOffset.UtcNow, "member");

        service.Enqueue(request);

        Assert.Equal(1, capture.Sum("dotwire.webhook.postsend.dropped", ("reason", "queue_bytes")));
    }

    [Fact]
    public async Task Postsend_MaxAttempts_RecordsDrop()
    {
        var options = new WebhooksOptions { Secret = TestWebhooks.Secret };
        options.PostSend.Url = "https://hooks.example/postsend";
        options.PostSend.MaxAttempts = 1;
        var (metrics, scope) = TestMetrics.Create();
        using var capture = new MetricCapture(scope);
        var factory = new ScriptedHttp(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var service = new PostSendWebhookService(factory, Options.Create(options), NullLogger<PostSendWebhookService>.Instance, metrics);
        var request = new PostSendWebhookRequest(Guid.NewGuid(), 1, "u1", "content", DateTimeOffset.UtcNow, "member");

        await service.StartAsync(CancellationToken.None);
        service.Enqueue(request);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (capture.Sum("dotwire.webhook.postsend.dropped", ("reason", "max_attempts")) == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(1, capture.Sum("dotwire.webhook.postsend.dropped", ("reason", "max_attempts")));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }

    private sealed class ScriptedHttp(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new ScriptedHandler(respond));
    }

    private sealed class ScriptedHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }

    private static async Task<HttpResponseMessage> SealedReply(HttpRequestMessage request, int status, string json)
    {
        var envelope = await request.Content!.ReadAsByteArrayAsync();
        var timestamp = long.Parse(request.Headers.GetValues(PresendWebhookClient.TimestampHeader).Single());
        var body = json.Length == 0
            ? []
            : WebhookEnvelope.SealReply(TestWebhooks.SecretBytes, timestamp, WebhookEnvelope.SaltOf(envelope), Encoding.UTF8.GetBytes(json));
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new ByteArrayContent(body) };
    }

    [Fact]
    public void PostgresWriter_RejectsMalformedPayloads()
    {
        var valid = JsonSerializer.SerializeToUtf8Bytes(
            new RoomMessage(Guid.NewGuid(), "u1", DateTimeOffset.UtcNow, "k1", [1, 2, 3]), DotwireJsonContext.Default.RoomMessage);
        var badSender = JsonSerializer.SerializeToUtf8Bytes(
            new RoomMessage(Guid.NewGuid(), "u\01", DateTimeOffset.UtcNow, "k1", [1]), DotwireJsonContext.Default.RoomMessage);

        Assert.NotNull(PostgresWriterService.TryParse(valid));
        Assert.Null(PostgresWriterService.TryParse("{not json"u8.ToArray()));
        Assert.Null(PostgresWriterService.TryParse("null"u8.ToArray()));
        Assert.Null(PostgresWriterService.TryParse([]));
        Assert.Null(PostgresWriterService.TryParse(null));
        Assert.Null(PostgresWriterService.TryParse(badSender));
    }

    [Theory]
    [InlineData("22P02", true)]
    [InlineData("23502", true)]
    [InlineData("08006", false)]
    [InlineData("53300", false)]
    [InlineData("40001", false)]
    public void PostgresWriter_OnlyDataErrorsArePermanent(string sqlState, bool permanent)
    {
        var ex = new PostgresException("boom", "ERROR", "ERROR", sqlState);

        Assert.Equal(permanent, PostgresWriterService.IsPermanent(ex));
    }

    [Fact]
    public void AuditWriter_MalformedEventsBecomePlaceholders()
    {
        var time = DateTimeOffset.UtcNow;
        var good = JsonSerializer.SerializeToUtf8Bytes(
            new AuditEvent("member.added", Guid.NewGuid(), null, "a1", "u1", null, time), DotwireJsonContext.Default.AuditEvent);
        var forged = JsonSerializer.SerializeToUtf8Bytes(
            new AuditEvent("member.added", null, null, "a\nb", null, null, time), DotwireJsonContext.Default.AuditEvent);

        Assert.Equal("member.added", AuditWriterService.ParseOrPlaceholder(good, time).EventType);
        Assert.Equal(AuditWriterService.MalformedEventType, AuditWriterService.ParseOrPlaceholder("{"u8.ToArray(), time).EventType);
        Assert.Equal(AuditWriterService.MalformedEventType, AuditWriterService.ParseOrPlaceholder("null"u8.ToArray(), time).EventType);
        Assert.Equal(AuditWriterService.MalformedEventType, AuditWriterService.ParseOrPlaceholder(null, time).EventType);
        Assert.Equal(AuditWriterService.MalformedEventType, AuditWriterService.ParseOrPlaceholder(forged, time).EventType);
    }

    [Fact]
    public void AuditVerify_AnchorMustMatchTheAuditRow()
    {
        var hash = RandomNumberGenerator.GetBytes(32);

        Assert.True(Audit.AnchorMatches(hash, (byte[])hash.Clone()));
        Assert.False(Audit.AnchorMatches(hash, null));
        Assert.False(Audit.AnchorMatches(hash, RandomNumberGenerator.GetBytes(32)));
    }

    [Fact]
    public void Migrations_ModifiedAppliedScriptsAreDetected()
    {
        var scripts = new[] { ("0001_a.sql", "SELECT 1;"), ("0002_b.sql", "SELECT 2;") };
        var applied = new Dictionary<string, string?>
        {
            ["0001_a.sql"] = MigrationRunner.Checksum("SELECT 1;"),
            ["0002_b.sql"] = MigrationRunner.Checksum("SELECT 2; -- edited"),
        };

        Assert.Equal(["0002_b.sql"], MigrationRunner.ModifiedScripts(applied, scripts));
    }

    [Fact]
    public void Migrations_LegacyRowsWithoutChecksumAreNotModified()
    {
        var applied = new Dictionary<string, string?> { ["0001_a.sql"] = null };

        Assert.Empty(MigrationRunner.ModifiedScripts(applied, [("0001_a.sql", "SELECT 1;")]));
    }

    [Fact]
    public void Migrations_ChecksumIgnoresLineEndings()
    {
        Assert.Equal(MigrationRunner.Checksum("a\nb\n"), MigrationRunner.Checksum("a\r\nb\r\n"));
    }

    [Fact]
    public void Migrations_EmbeddedScriptsMatchTheirCommittedChecksums()
    {
        var scripts = MigrationRunner.LoadScripts().ToList();
        var applied = scripts.ToDictionary(s => s.Name, s => (string?)MigrationRunner.Checksum(s.Sql));

        Assert.Empty(MigrationRunner.ModifiedScripts(applied, scripts));
    }

    [Fact]
    public void Migration0009_HardensTheAuditChain()
    {
        var script = MigrationRunner.LoadScripts().Single(s => s.Name.StartsWith("0009_")).Sql;

        Assert.Matches(new Regex(@"CREATE\s+UNIQUE\s+INDEX\s+\w+\s+ON\s+audit_log\s*\(\s*prev_hash\s*\)", RegexOptions.IgnoreCase), script);
        Assert.Matches(new Regex(@"BEFORE\s+INSERT\s+ON\s+audit_checkpoints", RegexOptions.IgnoreCase), script);
        Assert.Matches(new Regex(@"ALTER\s+TABLE\s+audit_log\s+ADD\s+COLUMN\s+stream_time\s+timestamptz", RegexOptions.IgnoreCase), script);
        Assert.Matches(new Regex(@"NEW\.day\s*>", RegexOptions.IgnoreCase), script);
        Assert.Matches(new Regex(@"FROM\s+audit_log\s+WHERE\s+id\s*=\s*NEW\.last_id\s+AND\s+hash\s*=\s*NEW\.hash", RegexOptions.IgnoreCase), script);
        Assert.DoesNotMatch(new Regex(@"\b(UPDATE|DELETE)\s+(FROM\s+)?audit_", RegexOptions.IgnoreCase), script);
    }

    [Fact]
    public async Task Revocation_RetriesUntilDelivered()
    {
        var calls = 0;
        var failures = new List<int>();

        var delivered = await Admin.PublishWithRetryAsync(
            _ => ++calls < 3 ? throw new InvalidOperationException("nats down") : ValueTask.CompletedTask,
            3, TimeSpan.FromSeconds(1), (attempt, _) => failures.Add(attempt));

        Assert.True(delivered);
        Assert.Equal(3, calls);
        Assert.Equal([1, 2], failures);
    }

    [Fact]
    public async Task Revocation_ReportsFailureAfterAllAttempts()
    {
        var calls = 0;

        var delivered = await Admin.PublishWithRetryAsync(
            _ => { calls++; throw new InvalidOperationException("nats down"); }, 3, TimeSpan.FromSeconds(1));

        Assert.False(delivered);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Revocation_AttemptsAreTimeBoxed()
    {
        var delivered = await Admin.PublishWithRetryAsync(
            async ct => await Task.Delay(Timeout.Infinite, ct), 2, TimeSpan.FromMilliseconds(50));

        Assert.False(delivered);
    }

    [Theory]
    [InlineData(101, true, 202)]
    [InlineData(101, false, 101)]
    public void HistoryTail_ReadBudgetIsBounded(int limit, bool keepNewest, int expected)
    {
        Assert.Equal(expected, Messages.TailReadBudget(limit, keepNewest));
    }

    [Fact]
    public void Presend_RewriteIsRevalidated()
    {
        var (error, content) = Messages.ApplyPresend(new PresendVerdict(PresendOutcome.AllowedWithRewrite, Content: new string('x', 20)), "orig", 10);
        var (okError, okContent) = Messages.ApplyPresend(new PresendVerdict(PresendOutcome.AllowedWithRewrite, Content: "short"), "orig", 10);

        Assert.NotNull(error);
        Assert.Equal("orig", content);
        Assert.Null(okError);
        Assert.Equal("short", okContent);
    }
    private static PresendWebhookClient Presend(IHttpClientFactory http, DotwireMetrics metrics)
    {
        var options = new WebhooksOptions { Secret = TestWebhooks.Secret };
        options.Presend.Url = "https://hooks.example/presend";
        return new PresendWebhookClient(http, Options.Create(options), NullLogger<PresendWebhookClient>.Instance, metrics);
    }

    [Fact]
    public async Task Presend_ReplySealedForAnotherRequest_IsUnavailable()
    {
        var recorded = RandomNumberGenerator.GetBytes(32);
        var http = new ScriptedHttp(request =>
        {
            var timestamp = long.Parse(request.Headers.GetValues(PresendWebhookClient.TimestampHeader).Single());
            var reply = WebhookEnvelope.SealReply(TestWebhooks.SecretBytes, timestamp, recorded, """{"allow":true}"""u8);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(reply) });
        });

        var verdict = await Presend(http, TestMetrics.Create().Metrics)
            .EvaluateAsync(Guid.NewGuid(), "u1", "hi", DateTimeOffset.UtcNow, "member", CancellationToken.None);

        Assert.Equal(PresendOutcome.Unavailable, verdict.Outcome);
    }

    [Fact]
    public async Task Presend_PlaintextReply_IsUnavailable()
    {
        var http = new ScriptedHttp(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"allow":true}""") }));

        var verdict = await Presend(http, TestMetrics.Create().Metrics)
            .EvaluateAsync(Guid.NewGuid(), "u1", "hi", DateTimeOffset.UtcNow, "member", CancellationToken.None);

        Assert.Equal(PresendOutcome.Unavailable, verdict.Outcome);
    }
}
