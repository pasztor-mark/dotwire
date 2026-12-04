using Npgsql;

namespace Dotwire.Configuration;

public static class TlsRules
{
    private static readonly string[] PostgresConnections = ["PostgresRead", "PostgresWrite", "PostgresMigrator"];

    public static void ValidateConnection(IConfiguration configuration, NatsOptions nats)
    {
        foreach (var name in PostgresConnections)
        {
            var connectionString = configuration.GetConnectionString(name);
            if (string.IsNullOrEmpty(connectionString))
                continue;
            if (new NpgsqlConnectionStringBuilder(connectionString).SslMode != SslMode.VerifyFull)
                throw new InvalidOperationException(
                    $"ConnectionStrings:{name} must use SslMode=VerifyFull outside Development " +
                    "(PostgreSQL 18+ with ssl_groups=X25519MLKEM768).");
        }

        if (nats.Enabled && nats.Url.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(url => !url.StartsWith("tls://", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Nats:Url must use tls:// for every server outside Development.");
    }
    
        public static void ValidateEndpoints(IConfiguration configuration)
    {
        var urls = EndpointUrls(configuration);
        if (!urls.Any(u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(
                "dotwire needs an HTTPS endpoint outside Development, e.g. Kestrel__Endpoints__Https__Url=https://+:8443 " +
                "with Kestrel__Endpoints__Https__Certificate__Path and __KeyPath, plus Kestrel__Endpoints__Http__Url=http://127.0.0.1:8080 for the health probe.");

        var exposed = urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !IsLoopback(u));
        if (exposed is not null)
            throw new InvalidOperationException(
                $"Plain-HTTP endpoint {exposed} must be bound to 127.0.0.1, [::1] or localhost outside Development.");

        var hasCertificate = !string.IsNullOrEmpty(configuration["Kestrel:Certificates:Default:Path"])
            || configuration.GetSection("Kestrel:Endpoints").GetChildren().Any(e => !string.IsNullOrEmpty(e["Certificate:Path"]));
        if (!hasCertificate)
            throw new InvalidOperationException(
                "The HTTPS endpoint needs a certificate: set Kestrel:Endpoints:Https:Certificate:Path and :KeyPath, which reload on change " +
                "(PEM files; ECDSA P-384 recommended).");
    }

    internal static IReadOnlyList<string> EndpointUrls(IConfiguration configuration)
    {
        var configured = configuration.GetSection("Kestrel:Endpoints").GetChildren()
            .Select(e => e["Url"]).OfType<string>().ToList();
        if (configured.Count > 0)
            return configured;

        if (configuration["urls"] is { Length: > 0 } urls)
            return urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var fromPorts = Ports(configuration["http_ports"]).Select(p => $"http://*:{p}")
            .Concat(Ports(configuration["https_ports"]).Select(p => $"https://*:{p}"))
            .ToList();
        return fromPorts.Count > 0 ? fromPorts : ["http://localhost:5000"];
    }

    private static IEnumerable<string> Ports(string? value) =>
        (value ?? "").Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsLoopback(string url)
    {
        var rest = url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var host = rest.StartsWith('[') ? rest[..(rest.IndexOf(']') + 1)] : rest.Split(':', '/')[0];
        return host is "localhost" or "127.0.0.1" or "[::1]";
    }
}