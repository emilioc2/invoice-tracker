using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// Behaviour that depends on how a host is composed: shared Data Protection keys, startup without
/// Kafka, and forwarded headers ahead of the rate limiter. Each test builds its own host(s) over the
/// shared database.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class MultiInstanceHostingTests : IntegrationTestBase
{
    public MultiInstanceHostingTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private WebApplicationFactory<Program> NewHost() => Factory.WithWebHostBuilder(_ => { });

    [Fact]
    public async Task ResetTokenIssuedByOneHost_IsAcceptedByAnother_AfterTheFirstIsGone()
    {
        var (_, auth) = await RegisterBusinessAsync("data-protection");
        string token;

        using (var first = NewHost())
        {
            using var client = first.CreateClient();
            (await client.PostAsJsonAsync("/api/auth/forgot-password", new { auth.Email })).EnsureSuccessStatusCode();
            var body = Factory.EmailSender.FindLatestTo(auth.Email)!.Body;
            token = Uri.UnescapeDataString(Regex.Match(body, @"&token=(?<token>[^\s]+)").Groups["token"].Value);
        }

        using var second = NewHost();
        using var secondClient = second.CreateClient();
        var response = await secondClient.PostAsJsonAsync("/api/auth/reset-password", new
        {
            auth.Email,
            Token = token,
            NewPassword = "NewP@ssw0rd456!"
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = second.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        (await db.DataProtectionKeys.CountAsync()).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task WithKafkaUnreachable_TheApiStartsAndServesRequests()
    {
        using var host = Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Kafka:BootstrapServers"] = "127.0.0.1:1" }));
            // The shared factory removes every hosted service; put the Kafka-facing ones back.
            builder.ConfigureTestServices(services =>
            {
                services.AddHostedService<KafkaTopicProvisioner>();
                services.AddHostedService<OverdueNotificationConsumer>();
                services.AddHostedService<OutboxRelayService>();
            });
        });
        using var client = host.CreateClient();

        var response = await client
            .PostAsJsonAsync("/api/auth/forgot-password", new { Email = UniqueEmail("nobody") })
            .WaitAsync(TimeSpan.FromSeconds(20));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Services.GetRequiredService<OverdueTopicReadiness>()
            .WaitAsync(CancellationToken.None).IsCompleted.Should().BeFalse();
    }

    private sealed class RemoteAddress(string address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(address);
                return nextMiddleware();
            });
            next(app);
        };
    }

    // The status of a second client IP's first request, after a first client IP used up its limit.
    private async Task<HttpStatusCode> SecondClientStatusAsync(string remoteAddress, string? knownNetwork)
    {
        using var host = Factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["RateLimiting:Auth:PermitLimit"] = "1",
                    ["ForwardedHeaders:KnownNetworks:0"] = knownNetwork
                }));
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IStartupFilter>(new RemoteAddress(remoteAddress)));
        });
        using var client = host.CreateClient();

        async Task<HttpStatusCode> SendAsync(string forwardedFor)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/forgot-password")
            {
                Content = JsonContent.Create(new { Email = "nobody@example.com" })
            };
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            return (await client.SendAsync(request)).StatusCode;
        }

        (await SendAsync("203.0.113.1")).Should().Be(HttpStatusCode.OK);
        (await SendAsync("203.0.113.1")).Should().Be(HttpStatusCode.TooManyRequests);
        return await SendAsync("203.0.113.2");
    }

    [Fact]
    public async Task BehindATrustedProxy_EachForwardedClientHasItsOwnRateLimit() =>
        (await SecondClientStatusAsync("172.18.0.5", "172.16.0.0/12")).Should().Be(HttpStatusCode.OK);

    [Theory]
    [InlineData("172.18.0.5", null)]
    [InlineData("198.51.100.9", "172.16.0.0/12")]
    public async Task WithoutATrustedProxy_ForwardedClientAddressesShareTheSendersLimit(
        string remoteAddress, string? knownNetwork) =>
        (await SecondClientStatusAsync(remoteAddress, knownNetwork)).Should().Be(HttpStatusCode.TooManyRequests);
}
