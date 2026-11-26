using System.Net.Http.Json;
using System.Reflection;
using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Application.Clients.Common;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// Runs <see cref="OverdueInvoiceScannerService"/>'s overdue cutoff (00:00 UTC on the current UTC
/// date) against real Postgres, for date-only due dates submitted through the API. The unit tests
/// use EF Core's in-memory provider, which cannot show how those dates are stored in
/// <c>timestamp with time zone</c> columns, nor that Npgsql accepts the cutoff parameter.
/// The scanner is not hosted in this suite, so one pass is invoked directly via reflection.
/// The clock is fixed far in the past so the cross-business scan cannot touch other tests' invoices.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class OverdueScannerCutoffTests : IntegrationTestBase
{
    public OverdueScannerCutoffTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private sealed class SettableTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    [Fact]
    public async Task Scan_FlagsOnlyInvoicesWhoseDateOnlyDueDateIsBeforeTheCurrentUtcDate()
    {
        var (client, _) = await RegisterBusinessAsync("overdue-cutoff");

        var clientResponse = await client.PostAsJsonAsync("/api/clients", new
        {
            Name = "Cutoff Client",
            Email = UniqueEmail("cutoff-client"),
            Phone = "5550000",
            Address = "1 Cutoff Way"
        });
        clientResponse.EnsureSuccessStatusCode();
        var clientId = (await clientResponse.Content.ReadFromJsonAsync<ClientDto>())!.Id;

        async Task<Guid> CreateSentInvoiceAsync(string dueDate)
        {
            var created = await client.PostAsJsonAsync("/api/invoices", new
            {
                ClientId = clientId,
                DueDate = dueDate,
                TaxRate = 0m,
                LineItems = new[] { new { Description = "Work", Quantity = 1m, UnitPrice = 100m } }
            });
            created.EnsureSuccessStatusCode();
            var id = (await created.Content.ReadFromJsonAsync<InvoiceDto>())!.Id;

            var sent = await client.PostAsync($"/api/invoices/{id}/send", null);
            sent.EnsureSuccessStatusCode();
            return id;
        }

        var yesterday = await CreateSentInvoiceAsync("2001-03-14");
        var today = await CreateSentInvoiceAsync("2001-03-15");
        var tomorrow = await CreateSentInvoiceAsync("2001-03-16");
        var ids = new[] { yesterday, today, tomorrow };

        var clock = new SettableTimeProvider { UtcNow = new DateTimeOffset(2001, 3, 15, 14, 30, 0, TimeSpan.Zero) };
        var scanner = new OverdueInvoiceScannerService(
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueInvoiceScannerService>.Instance,
            clock);

        Task ScanAsync() => (Task)typeof(OverdueInvoiceScannerService)
            .GetMethod("ScanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(scanner, new object[] { CancellationToken.None })!;

        // One entry per outbox row belonging to these invoices, so duplicates would show up.
        async Task AssertStateAsync(InvoiceStatus[] expectedStatuses, params Guid[] expectedOutbox)
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var statuses = await db.Invoices
                .Where(i => ids.Contains(i.Id))
                .ToDictionaryAsync(i => i.Id, i => i.Status);
            ids.Select(id => statuses[id]).Should().Equal(expectedStatuses);

            var payloads = await db.OutboxMessages.Select(m => m.Payload).ToListAsync();
            payloads
                .SelectMany(p => ids.Where(id => p.Contains(id.ToString())))
                .Should().BeEquivalentTo(expectedOutbox);
        }

        await ScanAsync();
        await AssertStateAsync(
            new[] { InvoiceStatus.Overdue, InvoiceStatus.Unpaid, InvoiceStatus.Unpaid },
            yesterday);

        // 00:00 UTC the following day: the invoice that was due "today" is now eligible.
        clock.UtcNow = new DateTimeOffset(2001, 3, 16, 0, 0, 0, TimeSpan.Zero);
        await ScanAsync();
        await AssertStateAsync(
            new[] { InvoiceStatus.Overdue, InvoiceStatus.Overdue, InvoiceStatus.Unpaid },
            yesterday, today);
    }
}
