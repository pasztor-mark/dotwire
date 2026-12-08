using System.Diagnostics;
using Dotwire.Configuration;
using Dotwire.Data;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Npgsql;

namespace Dotwire.Readiness;

public sealed record ReadinessCheck(string Name, Func<CancellationToken, Task<string?>> RunAsync);


public static class ReadinessChecks
{
    public const string PostgresRead = "postgres-read";
    public const string PostgresWrite = "postgres-write";
    public const string Nats = "nats";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    public static IReadOnlyList<string> For(NodeRole role, bool natsEnabled)
    {
        var checks = new List<string> { PostgresRead, };
        if (role is NodeRole.All or NodeRole.Api)
        {
            checks.Add(PostgresWrite);
        }

        if (natsEnabled)
        {
            checks.Add(Nats);
        }
        
        return checks;
    }

    public static async Task<string?> PostgresAsync(NpgsqlDataSource source, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Timeout);

        try
        {
            await using var cmd = source.CreateCommand("SELECT 1");
            await cmd.ExecuteNonQueryAsync(budget.Token);
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return nameof(TimeoutException);
        }
        catch (Exception e)
        {
            return e.GetType().Name;
        }
    }

    public static string? NatsError(NatsConnectionState state) =>
        state == NatsConnectionState.Open ? null : state.ToString();

    private static ReadinessCheck Postgres(string name, NpgsqlDataSource source) => new(name, ct => PostgresAsync(source, ct));

    private static ReadinessCheck NatsCheck(INatsConnection nats) =>
        new(Nats, _ => Task.FromResult(NatsError(nats.ConnectionState)));
    public static IReadOnlyList<ReadinessCheck> Build(IServiceProvider services)
    {
        var role = services.GetRequiredService<IOptions<DotwireOptions>>().Value.Role;
        var natsEnabled = services.GetRequiredService<IOptions<NatsOptions>>().Value.Enabled;

        return For(role, natsEnabled).Select(x => x switch
        {
            PostgresRead => Postgres(x,
                services.GetRequiredKeyedService<NpgsqlDataSource>(PostgresDataSources.ProbeRead)),
            PostgresWrite => Postgres(x,
                services.GetRequiredKeyedService<NpgsqlDataSource>(PostgresDataSources.ProbeWrite)),
            Nats => NatsCheck(services.GetRequiredService<INatsConnection>()), _ => throw new UnreachableException(x)
        }).ToList();
    }
}