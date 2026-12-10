using System.Net.Sockets;
using System.Security.Cryptography;
using Dotwire.Api;
using Dotwire.Nats;
using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using Xunit;

namespace dotwire.Tests;

[Collection("Compose")]
public class PostgresWriterComposeTests : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _appConnectionString;

    public PostgresWriterComposeTests()
    {
        SkipUnlessReachable("127.0.0.1", 5432, "Postgres");
        SkipUnlessReachable("127.0.0.1", 4222, "NATS");

        DotNetEnv.Env.TraversePath().Load();
        var pgPassword = Environment.GetEnvironmentVariable("POSTGRES_PASSWORD")
            ?? throw new InvalidOperationException("POSTGRES_PASSWORD missing from .env");
        var appPassword = Environment.GetEnvironmentVariable("POSTGRES_APP_PASSWORD")!;
        var ownerConnectionString = $"Host=127.0.0.1;Port=5432;Database=dotwire;Username=dotwire;Password={pgPassword}";
        _appConnectionString = $"Host=127.0.0.1;Port=5432;Database=dotwire;Username=dotwire_app;Password={appPassword}";
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.WithoutErasureWorker();
            b.UseSetting("ConnectionStrings:PostgresMigrator", ownerConnectionString);
            b.UseSetting("ConnectionStrings:PostgresWrite", _appConnectionString);
            b.UseSetting("ConnectionStrings:PostgresRead", _appConnectionString);
            b.UseSetting("Postgres:AppRolePassword", appPassword);
            b.UseSetting("Postgres:Migrate", "true");
            b.UseSetting("Nats:Url", "nats://127.0.0.1:4222");
            b.UseSetting("Nats:Enabled", "true");
            b.UseSetting("Auth:Issuer", TestTokens.Issuer);
            b.UseSetting("Auth:Audience", TestTokens.Audience);
            b.UseSetting($"Auth:Keys:{TestKeys.Kid}", TestKeys.PublicPem);
            b.UseSetting("Dotwire:Encryption:ActiveKeyId", "it");
            b.UseSetting("Dotwire:Encryption:Keys:it", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        });
        _ = _factory.Services;
    }

    public void Dispose() => _factory?.Dispose();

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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ArrayInsert_StoresEachRowOnce_AndIsIdempotent()
    {
        var roomId = Guid.NewGuid();
        var time = DateTimeOffset.UtcNow;
        var rows = Enumerable.Range(1, 4)
            .Select(seq => (new RoomMessage(roomId, "u1", time, "k1", [1, 2, 3]), (long)seq))
            .ToList();
        await using var dataSource = NpgsqlDataSource.Create(_appConnectionString);

        await PostgresWriterService.InsertAsync(dataSource, rows.Take(3).ToList(), Ct);
        await PostgresWriterService.InsertAsync(dataSource, rows, Ct);

        await using var conn = await dataSource.OpenConnectionAsync(Ct);
        await using var count = new NpgsqlCommand("SELECT count(*) FROM messages WHERE room_id = $1", conn);
        count.Parameters.AddWithValue(roomId);
        Assert.Equal(4L, (long)(await count.ExecuteScalarAsync(Ct))!);

        await using var row = new NpgsqlCommand("SELECT sender_id, content FROM messages WHERE room_id = $1 AND seq = 2", conn);
        row.Parameters.AddWithValue(roomId);
        await using var reader = await row.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal("u1", reader.GetString(0));
        Assert.Equal(new byte[] { 1, 2, 3 }, (byte[])reader[1]);
    }
}
