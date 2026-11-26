using System.Net;
using FluentAssertions;
using InvoiceTracker.Api.Startup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace InvoiceTracker.UnitTests.Startup;

public class ForwardedHeadersSetupTests
{
    private static async Task<(string? Ip, string Scheme)> SendAsync(string remoteIp, params string[] knownNetworks)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(knownNetworks.Select((n, i) =>
                new KeyValuePair<string, string?>($"ForwardedHeaders:KnownNetworks:{i}", n)))
            .Build();
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var app = new ApplicationBuilder(services);
        app.UseTrustedForwardedHeaders(configuration);
        var pipeline = app.Build();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        context.Request.Headers["X-Forwarded-Proto"] = "https";

        await pipeline(context);

        return (context.Connection.RemoteIpAddress?.ToString(), context.Request.Scheme);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("172.18.0.5")]
    public async Task WithNoKnownNetworks_HeadersAreIgnored(string remoteIp) =>
        (await SendAsync(remoteIp)).Should().Be((remoteIp, "http"));

    [Theory]
    [InlineData("172.18.0.5")]
    [InlineData("192.168.32.2")]
    [InlineData("::ffff:172.18.0.5")] // how a dual-stack socket reports an IPv4 peer
    public async Task FromATrustedNetwork_HeadersAreApplied(string remoteIp) =>
        (await SendAsync(remoteIp, "172.16.0.0/12", "192.168.0.0/16")).Should().Be(("203.0.113.7", "https"));

    [Theory]
    [InlineData("198.51.100.1")]
    [InlineData("127.0.0.1")] // the framework's loopback default is replaced, not extended
    public async Task FromAnUntrustedAddress_HeadersAreIgnored(string remoteIp) =>
        (await SendAsync(remoteIp, "172.16.0.0/12")).Should().Be((remoteIp, "http"));
}
