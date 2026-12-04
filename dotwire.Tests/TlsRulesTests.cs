using Dotwire.Configuration;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace dotwire.Tests;

public class TlsRulesTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    private const string Secure = "Host=db;Database=dotwire;Username=app;Password=hunter2;SslMode=VerifyFull";

    [Theory]
    [InlineData("Host=db;Password=hunter2")]
    [InlineData("Host=db;Password=hunter2;SslMode=Require")]
    [InlineData("Host=db;Password=hunter2;SslMode=VerifyCA")]
    public void PostgresWithoutVerifyFull_IsRefused_WithoutEchoingTheConnectionString(string write)
    {
        var config = Config(("ConnectionStrings:PostgresRead", Secure), ("ConnectionStrings:PostgresWrite", write));

        var ex = Assert.Throws<InvalidOperationException>(() =>
            TlsRules.ValidateConnection(config, new NatsOptions { Enabled = false }));

        Assert.Contains("ConnectionStrings:PostgresWrite", ex.Message);
        Assert.DoesNotContain("hunter2", ex.Message);
    }

    [Theory]
    [InlineData("Host=db;Password=hunter2;SslMode=VerifyFull")]
    [InlineData("Host=db;Password=hunter2;SslMode=VerifyFull;GSS Encryption Mode=Require")]
    [InlineData("Host=db;Password=hunter2;GssEncryptionMode=Prefer")]
    public void PostgresBuilder_AlwaysDisablesGssEncryption(string connectionString)
    {
        var builder = Dotwire.Data.PostgresDataSources.Builder(connectionString, "read");

        Assert.Equal(GssEncryptionMode.Disable, builder.ConnectionStringBuilder.GssEncryptionMode);
    }

    [Theory]
    [InlineData("nats://nats:4222", true)]
    [InlineData("tls://a:4222,nats://b:4222", true)]
    [InlineData("tls://a:4222, tls://b:4222", false)]
    public void Nats_MustBeTlsForEveryServer(string url, bool refused)
    {
        var config = Config(("ConnectionStrings:PostgresRead", Secure), ("ConnectionStrings:PostgresWrite", Secure));

        var ex = Record.Exception(() => TlsRules.ValidateConnection(config, new NatsOptions { Url = url }));

        Assert.Equal(refused, ex is InvalidOperationException);
    }

    [Fact]
    public void NatsDisabled_IsNotChecked() =>
        TlsRules.ValidateConnection(
            Config(("ConnectionStrings:PostgresRead", Secure)),
            new NatsOptions { Enabled = false, Url = "nats://nats:4222" });
    
    private const string Cert = "/certs/dotwire.pem";

    [Theory]
    [InlineData("http://127.0.0.1:8080;https://+:8443", null)]
    [InlineData("https://+:8443", null)]
    [InlineData("http://[::1]:8080;https://+:8443", null)]
    [InlineData("http://+:8080", "HTTPS endpoint")]
    [InlineData("http://+:8080;https://+:8443", "http://+:8080")]
    [InlineData("http://0.0.0.0:8080;https://+:8443", "http://0.0.0.0:8080")]
    public void Urls_NeedHttps_AndLoopbackOnlyPlainHttp(string urls, string? refusal)
    {
        var ex = Record.Exception(() => TlsRules.ValidateEndpoints(
            Config(("urls", urls), ("Kestrel:Certificates:Default:Path", Cert))));

        if (refusal is null)
            Assert.Null(ex);
        else
            Assert.Contains(refusal, Assert.IsType<InvalidOperationException>(ex).Message);
    }

    [Fact]
    public void HttpPorts_FromTheImage_AreNotLoopback() =>
        Assert.Throws<InvalidOperationException>(() => TlsRules.ValidateEndpoints(
            Config(("http_ports", "8080"), ("https_ports", "8443"), ("Kestrel:Certificates:Default:Path", Cert))));

    [Fact]
    public void KestrelEndpoints_OverrideUrls() =>
        TlsRules.ValidateEndpoints(Config(
            ("urls", "http://+:8080"),
            ("Kestrel:Endpoints:Https:Url", "https://+:8443"),
            ("Kestrel:Endpoints:Https:Certificate:Path", Cert)));

    [Fact]
    public void Https_WithoutACertificate_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            TlsRules.ValidateEndpoints(Config(("urls", "https://+:8443"))));
        Assert.Contains("Kestrel:Endpoints:Https:Certificate:Path", ex.Message);
    }
}