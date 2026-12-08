using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dotwire.Api;
using Dotwire.Auth;
using Dotwire.Nats;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace dotwire.Tests;

public sealed class FakeAccessStore : IAccessStore
{
    public ConcurrentDictionary<string, string> Roles { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<(Guid RoomId, string UserId), bool> Members { get; } = new();
    public Func<Guid, string, int, bool>? MembershipOverride { get; set; }
    private int _membershipChecks;
    private int _combinedChecks;
    private int _roleChecks;
    private int _batchChecks;

    public int MembershipChecks => _membershipChecks;
    public int CombinedChecks => _combinedChecks;
    public int RoleChecks => _roleChecks;
    public int BatchChecks => _batchChecks;

    public Task<IReadOnlyDictionary<(Guid RoomId, string UserId), (string? Role, bool IsMember)>> GetRolesAndMembershipsAsync(
        IReadOnlyCollection<(Guid RoomId, string UserId)> pairs, CancellationToken ct)
    {
        Interlocked.Increment(ref _batchChecks);
        return Task.FromResult<IReadOnlyDictionary<(Guid, string), (string?, bool)>>(
            pairs.Distinct().ToDictionary(
                p => p,
                p => (Roles.TryGetValue(p.UserId, out var role) ? role : null, Members.ContainsKey(p))));
    }

    public async Task<(string? Role, bool IsMember)> GetRoleAndMembershipAsync(Guid roomId, string userId, CancellationToken ct)
    {
        Interlocked.Increment(ref _combinedChecks);
        return (await GetRoleAsync(userId, ct), await IsMemberAsync(roomId, userId, ct));
    }

    public Task<string?> GetRoleAsync(string userId, CancellationToken ct)
    {
        Interlocked.Increment(ref _roleChecks);
        return Task.FromResult(Roles.TryGetValue(userId, out var role) ? role : null);
    }

    public Task<bool> IsMemberAsync(Guid roomId, string userId, CancellationToken ct)
    {
        var call = Interlocked.Increment(ref _membershipChecks);
        return Task.FromResult(MembershipOverride?.Invoke(roomId, userId, call) ?? Members.ContainsKey((roomId, userId)));
    }

    public Task<IReadOnlyDictionary<string, string>> GetRolesAsync(IReadOnlyCollection<string> userIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(
            userIds.Where(Roles.ContainsKey).ToDictionary(u => u, u => Roles[u], StringComparer.Ordinal));

    public Task<IReadOnlySet<(Guid RoomId, string UserId)>> FilterMembersAsync(
        IReadOnlyCollection<(Guid RoomId, string UserId)> pairs, CancellationToken ct) =>
        Task.FromResult<IReadOnlySet<(Guid, string)>>(pairs.Where(Members.ContainsKey).ToHashSet());
}

public sealed class ThrowingAuditPublisher() : AuditPublisher(null!, Microsoft.Extensions.Options.Options.Create(new Dotwire.Configuration.NatsOptions()))
{
    public int Attempts;

    public override Task PublishAsync(AuditEvent evt, CancellationToken ct)
    {
        Interlocked.Increment(ref Attempts);
        throw new InvalidOperationException("audit stream unavailable");
    }
}

public static class OfflineApp
{
    public static WebApplicationFactory<Program> Create(
        WebApplicationFactory<Program> factory,
        IAccessStore? store = null,
        Action<IWebHostBuilder>? configure = null,
        Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(b =>
        {
            b.WithoutErasureWorker();
            b.UseSetting("Postgres:Migrate", "false");
            b.UseSetting("ConnectionStrings:PostgresRead", "Host=localhost;Database=dotwire");
            b.UseSetting("ConnectionStrings:PostgresWrite", "Host=localhost;Database=dotwire");
            b.UseSetting("Nats:Enabled", "false");
            b.UseSetting("Auth:Issuer", TestTokens.Issuer);
            b.UseSetting("Auth:Audience", TestTokens.Audience);
            b.UseSetting($"Auth:Keys:{TestKeys.Kid}", TestKeys.PublicPem);
            b.UseSetting("Dotwire:Encryption:ActiveKeyId", "t1");
            b.UseSetting("Dotwire:Encryption:Keys:t1", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            configure?.Invoke(b);
            b.ConfigureTestServices(s =>
            {
                if (store is not null)
                    s.AddSingleton(store);
                services?.Invoke(s);
            });
        });
}

public static class TestWebhooks
{
    public const string Secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    public static readonly byte[] SecretBytes = Convert.FromBase64String(Secret);

    public static (byte[] Envelope, Dotwire.Host.WebhookHeaders Headers) Sealed(string eventName, string json, DateTimeOffset? at = null)
    {
        var timestamp = (at ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var envelope = WebhookEnvelope.SealRequest(SecretBytes, eventName, timestamp, Encoding.UTF8.GetBytes(json));
        return (envelope, new Dotwire.Host.WebhookHeaders(timestamp.ToString(CultureInfo.InvariantCulture)));
    }

    public static JsonElement OpenedReply(Dotwire.Host.WebhookResult result, (byte[] Envelope, Dotwire.Host.WebhookHeaders Headers) request)
    {
        var json = WebhookEnvelope.OpenReply(
            SecretBytes, long.Parse(request.Headers.Timestamp!, CultureInfo.InvariantCulture), WebhookEnvelope.SaltOf(request.Envelope), result.Body);
        return JsonDocument.Parse(json!).RootElement.Clone();
    }
}

public sealed class RecordingAccessLogPublisher() : AccessLogPublisher(
    new JetStreamGroupCommitter(
        null!,
        null!,
        TestMetrics.Create().Metrics,
        Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
        false,
        JetStreamGroupCommitter.AccessLog,
        TimeSpan.FromSeconds(5)),
    Microsoft.Extensions.Options.Options.Create(new Dotwire.Configuration.NatsOptions()),
    Microsoft.Extensions.Options.Options.Create(new Dotwire.Configuration.AccessLogOptions()),
    TestMetrics.Create().Metrics,
    Microsoft.Extensions.Logging.Abstractions.NullLogger<AccessLogPublisher>.Instance)
{
    public override bool IsEnabled => true;

    public List<AccessEvent> Recorded { get; } = [];

    public List<AccessEvent> Closes { get; } = [];

    public bool FailRecords { get; set; }

    public int FailFromCall { get; set; }

    public override Task RecordAsync(AccessEvent evt, CancellationToken ct)
    {
        int calls;
        lock (Recorded)
        {
            Recorded.Add(evt);
            calls = Recorded.Count;
        }
        if (!FailRecords && !(FailFromCall > 0 && calls >= FailFromCall))
            return Task.CompletedTask;
        if (evt.Event == AccessEvents.Opened)
            RecordClose(AccessEvents.Close(evt, AccessEvents.Error, DateTimeOffset.UtcNow));
        throw new AccessLogUnavailableException();
    }

    public override void RecordClose(AccessEvent evt)
    {
        lock (Closes)
            Closes.Add(evt);
    }
}

public static class JetStreamFakes
{
    public static (INatsConnection Nats, INatsJSContext Js, Recorder Recorder) Create()
    {
        var recorder = new Recorder();
        var nats = DispatchProxy.Create<INatsConnection, ConnProxy>();
        ((ConnProxy)(object)nats).Recorder = recorder;
        var js = DispatchProxy.Create<INatsJSContext, JsProxy>();
        ((JsProxy)(object)js).Recorder = recorder;
        return (nats, js, recorder);
    }

    public sealed record Sent(string Kind, string Subject, NatsHeaders? Headers, NatsJSPubOpts? Opts)
    {
        public string? Header(string key) => Headers is not null && Headers.TryGetValue(key, out var v) ? v.ToString() : null;
        public bool IsCommit => Kind == "js" && Header("Nats-Batch-Commit") is not null;
    }

    public sealed class Recorder
    {
        private readonly List<Sent> _calls = [];
        private readonly ConcurrentDictionary<int, TaskCompletionSource<PubAckResponse>> _gates = new();
        private int _js;

        public Func<Sent, int, CancellationToken, ValueTask<PubAckResponse>> Js;
        public Func<Sent, ValueTask> Staged = _ => ValueTask.CompletedTask;

        public Recorder() => Js = (_, n, _) => Hold(n);

        public Sent[] Calls
        {
            get
            {
                lock (_calls)
                    return _calls.ToArray();
            }
        }

        public int JsCalls => Volatile.Read(ref _js);

        public ValueTask<PubAckResponse> Hold(int n) =>
            new(_gates.GetOrAdd(n, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task);

        public void Release(int n, PubAckResponse ack) =>
            _gates.GetOrAdd(n, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(ack);

        public async Task WaitForJsCallsAsync(int n)
        {
            for (var i = 0; i < 500 && JsCalls < n; i++)
                await Task.Delay(10, Xunit.TestContext.Current.CancellationToken);
            Xunit.Assert.True(JsCalls >= n, $"expected {n} js calls, saw {JsCalls}");
        }

        public ValueTask OnStaged(Sent sent)
        {
            lock (_calls)
                _calls.Add(sent);
            return Staged(sent);
        }

        public ValueTask<PubAckResponse> OnJs(Sent sent, CancellationToken token)
        {
            int n;
            lock (_calls)
            {
                _calls.Add(sent);
                n = ++_js;
            }
            return Js(sent, n, token);
        }
    }

    public class ConnProxy : DispatchProxy
    {
        internal object Recorder = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != "PublishAsync" || args![0] is not string subject)
                throw new NotSupportedException(targetMethod.Name);
            return ((Recorder)Recorder).OnStaged(new Sent("staged", subject, args.OfType<NatsHeaders>().FirstOrDefault(), null));
        }
    }

    public class JsProxy : DispatchProxy
    {
        internal object Recorder = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name != "PublishAsync")
                throw new NotSupportedException(targetMethod.Name);
            var sent = new Sent("js", (string)args![0]!, args.OfType<NatsHeaders>().FirstOrDefault(), args.OfType<NatsJSPubOpts>().FirstOrDefault());
            return ((Recorder)Recorder).OnJs(sent, args.OfType<CancellationToken>().Last());
        }
    }
}
