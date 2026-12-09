using Dotwire.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace dotwire.Tests;

public class KestrelSchedulingTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private static SocketTransportOptions Transport(WebApplicationFactory<Program> app) =>
        app.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value;

    [Fact]
    public void Default_IsOff()
    {
        var transport = Transport(OfflineApp.Create(factory));

        Assert.False(new DotwireOptions().Kestrel.PreferInlineScheduling);
        Assert.False(transport.UnsafePreferInlineScheduling);
        Assert.Equal(65535, transport.Backlog);
    }

    [Fact]
    public void SettingOn_SetsTheTransportOption()
    {
        var transport = Transport(OfflineApp.Create(factory,
            configure: b => b.UseSetting("Dotwire:Kestrel:PreferInlineScheduling", "true")));

        Assert.True(transport.UnsafePreferInlineScheduling);
        Assert.Equal(65535, transport.Backlog);
    }

    [Fact]
    public void InvalidValue_StopsStartup()
    {
        var app = OfflineApp.Create(factory,
            configure: b => b.UseSetting("Dotwire:Kestrel:PreferInlineScheduling", "maybe"));

        var ex = Assert.Throws<InvalidOperationException>(() => app.Services);

        Assert.Contains("Dotwire:Kestrel:PreferInlineScheduling", ex.Message);
    }
}
