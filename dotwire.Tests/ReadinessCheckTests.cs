using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Dotwire.Configuration;
using Dotwire.Data;
using Dotwire.Readiness;
using NATS.Client.Core;
using Npgsql;
using Xunit;

namespace dotwire.Tests;

public class ReadinessCheckTests
{
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=d;Username=u;Password=topsecret";

    [Fact]
    public void ProbeSource_HasOneConnection_AndNoFloor()
    {
        using var source = PostgresDataSources.CreateProbe(
            "Host=localhost;Database=dotwire;Minimum Pool Size=20;Maximum Pool Size=100",
            PostgresDataSources.ProbeRead);
        var settings = new NpgsqlConnectionStringBuilder(source.ConnectionString);
        Assert.Equal(1, settings.MaxPoolSize);
        Assert.Equal(0, settings.MinPoolSize);
        Assert.Equal(-1, settings.CancellationTimeout);
    }
    
    [Theory]
    [InlineData(NodeRole.All, true, "postgres-read,postgres-write,nats")]
    [InlineData(NodeRole.All, false, "postgres-read,postgres-write")]
    [InlineData(NodeRole.Api, true, "postgres-read,postgres-write,nats")]
    [InlineData(NodeRole.Api, false, "postgres-read,postgres-write")]
    [InlineData(NodeRole.Gateway, true, "postgres-read,nats")]
    [InlineData(NodeRole.Gateway, false, "postgres-read")]
    public void Checks_FollowedTheRoleTable(NodeRole role, bool natsEnabled, string expected) {
        Assert.Equal(expected.Split(","), ReadinessChecks.For(role, natsEnabled));
    }

    [Fact]
    public async Task PostgresCheck_ReportsOnlyATypeName()
    {
        await using var source = PostgresDataSources.CreateProbe(Unreachable, PostgresDataSources.ProbeRead);
        
        var error = await ReadinessChecks.PostgresAsync(source, TestContext.Current.CancellationToken);

        Assert.NotNull(error);
        Assert.DoesNotContain("Password=", error);
        Assert.DoesNotContain("topsecret", error);
        Assert.DoesNotContain(" ", error);
    }

    [Fact]
    public async Task PostgresCheck_GivesUpAfterAboutOneSecond()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        await using var source = PostgresDataSources.CreateProbe(
            $"Host=127.0.0.1;Port={port};Database=d;Username=u;Password=SECRET-pw;Timeout=30",
            PostgresDataSources.ProbeRead);

        var clock = Stopwatch.StartNew();
        var error = await ReadinessChecks.PostgresAsync(source, TestContext.Current.CancellationToken);

        Assert.NotNull(error);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(1.5));
    }
    [Theory]
    [InlineData(NatsConnectionState.Open, null)]
    [InlineData(NatsConnectionState.Reconnecting, "Reconnecting")]
    [InlineData(NatsConnectionState.Connecting, "Connecting")]
    public void NatsCheck_PassesOnlyWhenOpen(NatsConnectionState state, string? expected)
    {
        Assert.Equal(expected, ReadinessChecks.NatsError(state));
    }

}