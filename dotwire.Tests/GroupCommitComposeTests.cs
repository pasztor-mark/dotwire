using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Dotwire.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Npgsql;
using Xunit;

namespace dotwire.Tests;

[Collection("Compose")]
public class GroupCommitComposeTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _ownerConnectionString;

    public GroupCommitComposeTests(WebApplicationFactory<Program> factory)
    {
        SkipUnlessReachable("127.0.0.1", 5432, "Postgres");
        SkipUnlessReachable("127.0.0.1", 4222, "NATS");

        DotNetEnv.Env.TraversePath().Load();
        var pgPassword = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD")
            ?? throw new InvalidOperationException("POSTGRES_PASSWORD missing from .env");
        var appPassword = Environment.GetEnvironmentVariable("POSTGRES_APP_PASSWORD")!;
        _ownerConnectionString = $"Host=127.0.0.1;Port=5432;Database=dotwire;Username=dotwire;Password={pgPassword}";

        _factory = factory.WithWebHostBuilder(b =>
        {
            b.WithoutErasureWorker();
            b.UseSetting("ConnectionStrings:PostgresMigrator", _ownerConnectionString);
            b.UseSetting("ConnectionStrings:PostgresWrite",
                $"Host=127.0.0.1;Port=5432;Database=dotwire;Username=dotwire_app;Password={appPassword}");
            b.UseSetting("ConnectionStrings:PostgresRead",
                $"Host=127.0.0.1;Port=5432;Database=dotwire;Username=dotwire_app;Password={appPassword}");
            b.UseSetting("Postgres:Migrate", "true");
            b.UseSetting("Nats:Url", "nats://127.0.0.1:4222");
            b.UseSetting("Nats:Enabled", "true");
            b.UseSetting("Nats:GroupCommit:Enabled", "true");
            b.UseSetting("Dotwire:AccessLog:Enabled", "true");
            b.UseSetting("Auth:Issuer", TestTokens.Issuer);
            b.UseSetting("Auth:Audience", TestTokens.Audience);
            b.UseSetting($"Auth:Keys:{TestKeys.Kid}", TestKeys.PublicPem);
            b.UseSetting("Dotwire:Encryption:ActiveKeyId", "it");
            b.UseSetting("Dotwire:Encryption:Keys:it",
                Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        });

        _ = _factory.Services;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void SkipUnlessReachable(string host, int port, string name)
    {
        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(1)))
                Assert.Skip($"{name} not reachable on {host}:{port} . run: docker compose up -d postgres nats");
        }
        catch (Exception)
        {
            Assert.Skip($"{name} not reachable on {host}:{port} . run: docker compose up -d postgres nats");
        }
    }

    private async Task<NpgsqlConnection> OpenOwnerConnectionAsync()
    {
        var conn = new NpgsqlConnection(_ownerConnectionString);
        await conn.OpenAsync(Ct);
        return conn;
    }

    private async Task SeedUserAsync(string sub, Guid roomId)
    {
        await using var conn = await OpenOwnerConnectionAsync();
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO user_roles (user_id, role) VALUES ($1, 'member') ON CONFLICT (user_id) DO UPDATE SET role = EXCLUDED.role", conn))
        {
            cmd.Parameters.AddWithValue(sub);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
        await using (var cmd = new NpgsqlCommand(
            "INSERT INTO room_members (room_id, user_id) VALUES ($1, $2) ON CONFLICT DO NOTHING", conn))
        {
            cmd.Parameters.AddWithValue(roomId);
            cmd.Parameters.AddWithValue(sub);
            await cmd.ExecuteNonQueryAsync(Ct);
        }
    }

    private HttpClient Client(string sub)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.Mint(sub));
        return client;
    }

    private sealed record Sent(Guid RoomId, string Sender, string Content, HttpStatusCode Status, ulong Seq);

    private static async Task<Sent> SendAsync(HttpClient client, Guid roomId, string sender, string content, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/rooms/{roomId}/messages")
        {
            Content = JsonContent.Create(new { content }),
        };
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        using var response = await client.SendAsync(request, Ct);
        if (response.StatusCode != HttpStatusCode.Accepted)
            return new Sent(roomId, sender, content, response.StatusCode, 0);
        var ack = (await response.Content.ReadFromJsonAsync<SendMessageResponse>(Ct))!;
        return new Sent(roomId, sender, content, response.StatusCode, ack.Seq);
    }

    private async Task<Dictionary<ulong, string>> RowsAsync(Guid roomId)
    {
        await using var conn = await OpenOwnerConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT seq, sender_id FROM messages WHERE room_id = $1", conn);
        cmd.Parameters.AddWithValue(roomId);
        await using var reader = await cmd.ExecuteReaderAsync(Ct);
        var rows = new Dictionary<ulong, string>();
        while (await reader.ReadAsync(Ct))
            rows[(ulong)reader.GetInt64(0)] = reader.GetString(1);
        return rows;
    }

    private static async Task<bool> WaitAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return true;
            await Task.Delay(250, Ct);
        }
        return await condition();
    }

    private async Task<bool> HasBatchHeaderAsync(INatsJSStream stream, ulong seq)
    {
        var stored = await stream.GetAsync(new StreamMsgGetRequest { Seq = seq }, Ct);
        var hdrs = stored.Message.Hdrs;
        return hdrs is not null && Encoding.UTF8.GetString(Convert.FromBase64String(hdrs)).Contains("Nats-Batch-Id");
    }

    private MetricCapture Capture() => new(_factory.Services.GetRequiredService<IMeterFactory>());

    private static void Note(string line) => TestContext.Current.TestOutputHelper?.WriteLine(line);

    [Fact]
    public async Task ConcurrentSends_GetDistinctSeqs_LandInPostgres_AndAreBatched()
    {
        using var capture = Capture();
        var stream = await _factory.Services.GetRequiredService<INatsJSContext>().GetStreamAsync("ROOMS", cancellationToken: Ct);

        for (var round = 1; round <= 5; round++)
        {
            var rooms = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
            var users = Enumerable.Range(0, 10).Select(i => (Sub: $"it-gc-{Guid.NewGuid():N}", Room: rooms[i % 5])).ToArray();
            foreach (var (sub, room) in users)
                await SeedUserAsync(sub, room);
            var clients = users.Select(u => Client(u.Sub)).ToArray();

            var sends = users.SelectMany((u, i) => Enumerable.Range(0, 5)
                .Select(n => SendAsync(clients[i], u.Room, u.Sub, $"gc {u.Sub} {n}"))).ToArray();
            var sent = await Task.WhenAll(sends);

            Assert.All(sent, s => Assert.Equal(HttpStatusCode.Accepted, s.Status));
            foreach (var group in sent.GroupBy(s => s.RoomId))
                Assert.Equal(group.Count(), group.Select(s => s.Seq).Distinct().Count());

            Assert.True(await WaitAsync(async () =>
            {
                var total = 0;
                foreach (var room in rooms)
                    total += (await RowsAsync(room)).Count;
                return total == 50;
            }, TimeSpan.FromSeconds(10)), "50 rows did not reach Postgres within 10s");

            foreach (var room in rooms)
            {
                var rows = await RowsAsync(room);
                var expected = sent.Where(s => s.RoomId == room).ToDictionary(s => s.Seq, s => s.Sender);
                Assert.Equal(expected.OrderBy(p => p.Key), rows.OrderBy(p => p.Key));

                var history = (await clients[Array.FindIndex(users, u => u.Room == room)]
                    .GetFromJsonAsync<RoomHistoryResponse>($"/rooms/{room}/messages?limit=100", Ct))!;
                Assert.Equal(
                    sent.Where(s => s.RoomId == room).Select(s => (s.Seq, s.Content)).OrderBy(p => p.Seq),
                    history.Messages.Select(m => (m.Seq, m.Content!)).OrderBy(p => p.Seq));
            }

            var batched = 0;
            foreach (var s in sent)
                if (await HasBatchHeaderAsync(stream, s.Seq))
                    batched++;
            Note($"round {round}: {batched}/50 stored messages carry Nats-Batch-Id; " +
                 $"committed batches observed {capture.Count("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "committed"))}, " +
                 $"fallbacks {capture.Count("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "fallback"))}");
            if (batched > 0)
                return;
        }

        Assert.Fail("no stored message carried a Nats-Batch-Id header in 5 rounds of 50 concurrent sends");
    }

    [Fact]
    public async Task IdempotentRetry_ReturnsTheSameSeq_AndStoresOnce()
    {
        using var capture = Capture();
        var room = Guid.NewGuid();
        var sender = $"it-gc-{Guid.NewGuid():N}";
        await SeedUserAsync(sender, room);
        var others = Enumerable.Range(0, 10).Select(_ => $"it-gc-{Guid.NewGuid():N}").ToArray();
        foreach (var other in others)
            await SeedUserAsync(other, room);
        var client = Client(sender);

        var firstKey = Guid.NewGuid().ToString("N");
        var first = await SendAsync(client, room, sender, "retry me", firstKey);
        var retry = await SendAsync(client, room, sender, "retry me", firstKey);
        Assert.Equal(HttpStatusCode.Accepted, first.Status);
        Assert.Equal(HttpStatusCode.Accepted, retry.Status);
        Assert.Equal(first.Seq, retry.Seq);

        var secondKey = Guid.NewGuid().ToString("N");
        var otherClients = others.Select(Client).ToArray();
        var pair = new[]
        {
            SendAsync(client, room, sender, "concurrent retry", secondKey),
            SendAsync(client, room, sender, "concurrent retry", secondKey),
        };
        var rest = others.Select((o, i) => SendAsync(otherClients[i], room, o, $"bystander {o}")).ToArray();
        var pairResults = await Task.WhenAll(pair);
        var restResults = await Task.WhenAll(rest);

        Assert.All(pairResults, r => Assert.Equal(HttpStatusCode.Accepted, r.Status));
        Assert.Equal(pairResults[0].Seq, pairResults[1].Seq);
        Assert.All(restResults, r => Assert.Equal(HttpStatusCode.Accepted, r.Status));

        var expected = new Dictionary<ulong, string> { [first.Seq] = sender, [pairResults[0].Seq] = sender };
        foreach (var r in restResults)
            expected.Add(r.Seq, r.Sender);
        Assert.True(await WaitAsync(async () => (await RowsAsync(room)).Count >= expected.Count, TimeSpan.FromSeconds(10)),
            "rows did not reach Postgres within 10s");
        await Task.Delay(1500, Ct);
        Assert.Equal(expected.OrderBy(p => p.Key), (await RowsAsync(room)).OrderBy(p => p.Key));

        var history = (await client.GetFromJsonAsync<RoomHistoryResponse>($"/rooms/{room}/messages?limit=100", Ct))!;
        Assert.Equal(
            restResults.Select(r => (r.Seq, r.Content))
                .Append((first.Seq, "retry me"))
                .Append((pairResults[0].Seq, "concurrent retry"))
                .OrderBy(p => p.Seq),
            history.Messages.Select(m => (m.Seq, m.Content!)).OrderBy(p => p.Seq));

        Note($"fallback batches {capture.Count("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "fallback"))}, " +
             $"committed {capture.Count("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "committed"))}, " +
             $"errors {capture.Count("dotwire.jetstream.batch.size", ("stream", "rooms"), ("outcome", "error"))}");
    }

    private HubConnection BuildHubConnection(string token)
    {
        return new HubConnectionBuilder()
            .WithUrl(new Uri(_factory.Server.BaseAddress, "/hub/rooms"), options =>
            {
                options.HttpMessageHandlerFactory = _ => _factory.Server.CreateHandler();
                options.WebSocketFactory = async (context, ct) =>
                {
                    var wsClient = _factory.Server.CreateWebSocketClient();
                    wsClient.ConfigureRequest = request => request.Headers.Authorization = $"Bearer {TestTickets.Exchange(_factory, token)}";
                    return await wsClient.ConnectAsync(context.Uri, ct);
                };
                options.AccessTokenProvider = async () => await TestTickets.ExchangeAsync(_factory, token);
            })
            .Build();
    }

    [Fact]
    public async Task LiveFanout_CarriesTheBatchedSeqs()
    {
        var room = Guid.NewGuid();
        var subscriber = $"it-gc-{Guid.NewGuid():N}";
        var senders = new[] { $"it-gc-{Guid.NewGuid():N}", $"it-gc-{Guid.NewGuid():N}" };
        await SeedUserAsync(subscriber, room);
        foreach (var s in senders)
            await SeedUserAsync(s, room);

        await using var connection = BuildHubConnection(TestTokens.Mint(subscriber));
        var received = new List<RoomMessageDelivery>();
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<RoomMessageDelivery>("ReceiveMessage", m =>
        {
            lock (received)
            {
                received.Add(m);
                if (received.Count >= 10)
                    all.TrySetResult();
            }
        });
        await connection.StartAsync(Ct);
        await connection.InvokeAsync("Subscribe", room, Ct);
        await Task.Delay(200, Ct);

        var clients = senders.Select(Client).ToArray();
        var sent = await Task.WhenAll(senders.SelectMany((s, i) => Enumerable.Range(0, 5)
            .Select(n => SendAsync(clients[i], room, s, $"live {s} {n}"))));
        Assert.All(sent, s => Assert.Equal(HttpStatusCode.Accepted, s.Status));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, Ct);
        await all.Task.WaitAsync(linked.Token);
        await Task.Delay(300, Ct);

        RoomMessageDelivery[] got;
        lock (received)
            got = received.ToArray();
        Assert.Equal(10, got.Length);
        Assert.Equal(
            sent.Select(s => (s.Seq, s.Sender, s.Content)).OrderBy(p => p.Seq),
            got.Select(m => (m.Seq, m.SenderId, m.Content)).OrderBy(p => p.Seq));

        await connection.StopAsync(Ct);
    }

    [Fact]
    public async Task Streams_AllowAtomic_FollowsTheSetting()
    {
        var js = _factory.Services.GetRequiredService<INatsJSContext>();
        Assert.True((await js.GetStreamAsync("ROOMS", cancellationToken: Ct)).Info.Config.AllowAtomicPublish);
        Assert.True((await js.GetStreamAsync("ACCESS", cancellationToken: Ct)).Info.Config.AllowAtomicPublish);
        Assert.False((await js.GetStreamAsync("AUDIT", cancellationToken: Ct)).Info.Config.AllowAtomicPublish);
    }

    [Fact]
    public async Task AtomicBatch_StaysContiguous_WhenASinglePublishLandsBeforeCommit()
    {
        var nats = _factory.Services.GetRequiredService<INatsConnection>();
        var js = _factory.Services.GetRequiredService<INatsJSContext>();
        var id = Guid.NewGuid().ToString("N");
        var name = $"T_GC_{id}";
        var subject = $"t{id}.gc";
        var stream = await js.CreateStreamAsync(new StreamConfig(name, [subject])
        {
            Storage = StreamConfigStorage.File,
            AllowAtomicPublish = true,
        }, Ct);
        try
        {
            var batchId = Guid.NewGuid().ToString("N");
            NatsHeaders Staged(int sequence) => new()
            {
                ["Nats-Batch-Id"] = batchId,
                ["Nats-Batch-Sequence"] = sequence.ToString(),
            };
            await nats.PublishAsync<byte[]>(subject, "b1"u8.ToArray(), headers: Staged(1), cancellationToken: Ct);
            await nats.PublishAsync<byte[]>(subject, "b2"u8.ToArray(), headers: Staged(2), cancellationToken: Ct);
            var single = await js.PublishAsync<byte[]>(subject, "single"u8.ToArray(), cancellationToken: Ct);
            var commitHeaders = Staged(3);
            commitHeaders["Nats-Batch-Commit"] = "1";
            var commit = await js.PublishAsync<byte[]>(subject, "b3"u8.ToArray(), headers: commitHeaders,
                opts: new NatsJSPubOpts { RetryAttempts = 1 }, cancellationToken: Ct);

            Assert.Null(single.Error);
            Assert.Null(commit.Error);
            Note($"single seq {single.Seq}, commit seq {commit.Seq}");
            Assert.True(single.Seq < commit.Seq - 2 || single.Seq > commit.Seq);
            for (var i = 0; i < 3; i++)
            {
                var stored = await stream.GetAsync(new StreamMsgGetRequest { Seq = commit.Seq - 2 + (ulong)i }, Ct);
                Assert.Equal($"b{i + 1}", Encoding.UTF8.GetString(stored.Message.Data.Span));
            }
        }
        finally
        {
            await js.DeleteStreamAsync(name, CancellationToken.None);
        }
    }

    private static NatsHeaders Staged(string batchId, int sequence, string? msgId = null, bool commit = false)
    {
        var headers = new NatsHeaders
        {
            ["Nats-Batch-Id"] = batchId,
            ["Nats-Batch-Sequence"] = sequence.ToString(),
        };
        if (msgId is not null)
            headers["Nats-Msg-Id"] = msgId;
        if (commit)
            headers["Nats-Batch-Commit"] = "1";
        return headers;
    }

    private async Task ProbeStreamAsync(bool allowAtomic, Func<INatsConnection, INatsJSContext, INatsJSStream, string, Task> probe)
    {
        var nats = _factory.Services.GetRequiredService<INatsConnection>();
        var js = _factory.Services.GetRequiredService<INatsJSContext>();
        var id = Guid.NewGuid().ToString("N");
        var name = $"T_GC_{id}";
        var stream = await js.CreateStreamAsync(new StreamConfig(name, [$"t{id}.gc"])
        {
            Storage = StreamConfigStorage.File,
            AllowAtomicPublish = allowAtomic,
        }, Ct);
        try
        {
            await probe(nats, js, stream, $"t{id}.gc");
        }
        finally
        {
            await js.DeleteStreamAsync(name, CancellationToken.None);
        }
    }

    [Fact]
    public Task DuplicateRejectedBatch_DoesNotRecordItsFreshIds_SoTheSingleResendIsStored() =>
        ProbeStreamAsync(true, async (nats, js, stream, subject) =>
        {
            var stored = await js.PublishAsync<byte[]>(subject, "k0"u8.ToArray(),
                headers: new NatsHeaders { ["Nats-Msg-Id"] = "k0" }, cancellationToken: Ct);
            Assert.Null(stored.Error);

            var batchId = Guid.NewGuid().ToString("N");
            await nats.PublishAsync<byte[]>(subject, "k1"u8.ToArray(), headers: Staged(batchId, 1, "k1"), cancellationToken: Ct);
            await nats.PublishAsync<byte[]>(subject, "k0"u8.ToArray(), headers: Staged(batchId, 2, "k0"), cancellationToken: Ct);
            var commit = await js.PublishAsync<byte[]>(subject, "c"u8.ToArray(), headers: Staged(batchId, 3, commit: true),
                opts: new NatsJSPubOpts { RetryAttempts = 1 }, cancellationToken: Ct);
            Note($"commit error {commit.Error?.ErrCode} {commit.Error?.Description}");
            Assert.Equal(10201, commit.Error?.ErrCode);

            var resend = await js.PublishAsync<byte[]>(subject, "k1"u8.ToArray(),
                headers: new NatsHeaders { ["Nats-Msg-Id"] = "k1" }, cancellationToken: Ct);
            Note($"resend seq {resend.Seq} duplicate {resend.Duplicate}");
            Assert.Null(resend.Error);
            Assert.False(resend.Duplicate);
            var got = await stream.GetAsync(new StreamMsgGetRequest { Seq = resend.Seq }, Ct);
            Assert.Equal("k1", Encoding.UTF8.GetString(got.Message.Data.Span));
            await stream.RefreshAsync(Ct);
            Assert.Equal(2, stream.Info.State.Messages);
        });

    [Fact]
    public Task AtomicDisabledStream_RejectsTheCommit_AndStoresNoStagedMessage() =>
        ProbeStreamAsync(false, async (nats, js, stream, subject) =>
        {
            var batchId = Guid.NewGuid().ToString("N");
            await nats.PublishAsync<byte[]>(subject, "b1"u8.ToArray(), headers: Staged(batchId, 1), cancellationToken: Ct);
            var commit = await js.PublishAsync<byte[]>(subject, "b2"u8.ToArray(), headers: Staged(batchId, 2, commit: true),
                opts: new NatsJSPubOpts { RetryAttempts = 1 }, cancellationToken: Ct);
            Note($"commit error {commit.Error?.ErrCode} {commit.Error?.Description}");
            Assert.Equal(10174, commit.Error?.ErrCode);

            await Task.Delay(500, Ct);
            await stream.RefreshAsync(Ct);
            Assert.Equal(0, stream.Info.State.Messages);
        });

    [Fact]
    public async Task AccessLog_HistoryRead_IsRecorded()
    {
        var room = Guid.NewGuid();
        var sub = $"it-gc-{Guid.NewGuid():N}";
        await SeedUserAsync(sub, room);

        var response = await Client(sub).GetAsync($"/rooms/{room}/messages", Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.True(await WaitAsync(async () =>
        {
            await using var conn = await OpenOwnerConnectionAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM access_log WHERE event = 'history.read' AND room_id = $1 AND user_id = $2", conn);
            cmd.Parameters.AddWithValue(room);
            cmd.Parameters.AddWithValue(sub);
            return (long)(await cmd.ExecuteScalarAsync(Ct))! == 1;
        }, TimeSpan.FromSeconds(10)), "history.read access-log row did not appear within 10s");
    }
}
