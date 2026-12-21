using FluentAssertions;
using Fulow.Api.AppStartup;
using Fulow.Application.Utils.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;

namespace Fulow.UnitTests.UtilsTests;

[Trait("Utils Unit Tests", "Forwarded headers.")]
public class ForwardedHeadersTests
{
    // A CDN (Cloudflare 172.64.0.0/13) in front of a reverse proxy (10.0.1.0/24): the client is the first address from the
    // right that is not a listed proxy, and what the client wrote itself further left is ignored.
    [Theory]
    [InlineData(null, "172.70.216.168")]
    [InlineData(2, "203.0.113.9")]
    public async Task ForwardLimit_ShouldReachTheClientBehindTwoProxies(int? forwardLimit, string expected)
    {
        var settings = new Dictionary<string, string>
        {
            ["FulowConfig:ForwardedHeaders:KnownNetworks:0"] = "10.0.1.0/24",
            ["FulowConfig:ForwardedHeaders:KnownNetworks:1"] = "172.64.0.0/13",
        };

        if (forwardLimit != null)
            settings["FulowConfig:ForwardedHeaders:ForwardLimit"] = forwardLimit.ToString();

        var services = new ServiceCollection().AddForwardedHeadersFromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()).BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse("10.0.1.5");
        context.Request.Headers["X-Forwarded-For"] = "198.51.100.1, 203.0.113.9, 172.70.216.168";
        context.Request.Headers["X-Real-IP"] = "172.70.216.168";

        var middleware = new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, services.GetRequiredService<IOptions<ForwardedHeadersOptions>>());
        await middleware.Invoke(context);

        context.GetIpAddress().Should().Be(expected);
    }

    [Fact]
    public void ForwardLimit_ShouldBeChecked()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["FulowConfig:ForwardedHeaders:ForwardLimit"] = "0" }).Build();

        var act = () => new ServiceCollection().AddForwardedHeadersFromConfiguration(configuration);

        act.Should().Throw<InvalidOperationException>();
    }
}
