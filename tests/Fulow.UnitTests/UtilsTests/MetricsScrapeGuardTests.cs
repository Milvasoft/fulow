using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Fulow.Api.Utils;
using System.Net;

namespace Fulow.UnitTests.UtilsTests;

/// <summary>
/// MLV-API-05: the anonymous Prometheus endpoint answers only local and private callers that did not come through a proxy.
/// </summary>
[Trait("Utils Unit Tests", "Metrics scrape guard.")]
public class MetricsScrapeGuardTests
{
    private static HttpContext Request(string address, string forwardingHeader = null)
    {
        var context = new DefaultHttpContext();

        context.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);

        if (forwardingHeader != null)
            context.Request.Headers[forwardingHeader] = "203.0.113.7";

        return context;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("10.42.0.17")]
    [InlineData("172.18.0.5")]
    [InlineData("192.168.1.20")]
    [InlineData("::ffff:10.0.0.1")]
    public void Defaults_ShouldAllowLocalAndPrivateScrapers(string address)
        => MetricsScrapeGuard.IsAllowed(Request(address), MetricsScrapeGuard.ParseNetworks(null)).Should().BeTrue();

    [Theory]
    [InlineData("203.0.113.7")]
    [InlineData("2001:db8::1")]
    [InlineData(null)]
    public void Defaults_ShouldRefusePublicOrUnknownCallers(string address)
        => MetricsScrapeGuard.IsAllowed(Request(address), MetricsScrapeGuard.ParseNetworks(null)).Should().BeFalse();

    [Theory]
    [InlineData("X-Forwarded-For")]
    [InlineData("Forwarded")]
    [InlineData("X-Real-IP")]
    public void Defaults_ShouldRefuseRequestsThatCameThroughAProxy(string header)
        => MetricsScrapeGuard.IsAllowed(Request("10.0.0.5", header), MetricsScrapeGuard.ParseNetworks(null)).Should().BeFalse();

    [Fact]
    public void AllowingEveryone_ShouldRestoreTheOldBehaviour()
    {
        var everyone = MetricsScrapeGuard.ParseNetworks(["0.0.0.0/0", "::/0"]);

        MetricsScrapeGuard.IsAllowed(Request("203.0.113.7", "X-Forwarded-For"), everyone).Should().BeTrue();
        MetricsScrapeGuard.IsAllowed(Request("2001:db8::1"), everyone).Should().BeTrue();
    }

    [Fact]
    public void ParseNetworks_ShouldFailOnAnInvalidCidr()
        => FluentActions.Invoking(() => MetricsScrapeGuard.ParseNetworks(["nope"])).Should().Throw<InvalidOperationException>();

    // GHSA-63mv-vrf4-9cjv: a token, when set, is the only thing that counts.
    [Theory]
    [InlineData("Bearer s3cret-token", true)]
    [InlineData("bearer s3cret-token", true)]
    [InlineData("Bearer wrong", false)]
    [InlineData(null, false)]
    public void Token_ShouldDecideAlone(string authorization, bool allowed)
    {
        var context = Request("203.0.113.50");

        if (authorization != null)
            context.Request.Headers.Authorization = authorization;

        MetricsScrapeGuard.IsAllowed(context, MetricsScrapeGuard.ParseNetworks(null), "s3cret-token").Should().Be(allowed);
    }

    [Fact]
    public void ListedProxy_ShouldBeRefused_EvenWithoutAForwardingHeader()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.OptionsServiceCollectionExtensions.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(services, o => o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse("172.18.0.0/16")));

        var context = Request("172.18.0.9");
        context.RequestServices = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);

        MetricsScrapeGuard.IsAllowed(context, MetricsScrapeGuard.ParseNetworks(null)).Should().BeFalse();
        MetricsScrapeGuard.IsAllowed(Request("172.18.0.9"), MetricsScrapeGuard.ParseNetworks(null)).Should().BeTrue();
    }
}
