using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using InvoiceTracker.Application.Clients.Common;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// architecture.md's "Input precision and totals", against real Postgres: only real numeric columns
/// round on save, which is what made totals drift.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class InvoiceInputPrecisionTests : IntegrationTestBase
{
    public InvoiceInputPrecisionTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private static async Task<Guid> CreateClientAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync("/api/clients", new
        {
            Name = "Precision Client",
            Email = UniqueEmail("precision-client"),
            Phone = "5550000",
            Address = "1 Decimal Place"
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ClientDto>())!.Id;
    }

    private static object InvoiceBody(Guid clientId, decimal taxRate, decimal quantity, decimal unitPrice) => new
    {
        ClientId = clientId,
        DueDate = DateTime.UtcNow.AddDays(30),
        TaxRate = taxRate,
        LineItems = new[] { new { Description = "Work", Quantity = quantity, UnitPrice = unitPrice } }
    };

    private static void ShouldHaveSameAmounts(InvoiceDto actual, InvoiceDto expected)
    {
        actual.TaxRate.Should().Be(expected.TaxRate);
        actual.Subtotal.Should().Be(expected.Subtotal);
        actual.TaxAmount.Should().Be(expected.TaxAmount);
        actual.Total.Should().Be(expected.Total);
        actual.LineItems.Select(l => (l.Quantity, l.UnitPrice, l.LineTotal))
            .Should().Equal(expected.LineItems.Select(l => (l.Quantity, l.UnitPrice, l.LineTotal)));
    }

    [Theory]
    // 100,000 x 7.125% = 7,125.00; a rate rounded to 0.0713 would give 7,130.00 on re-save.
    [InlineData("0.07125", "7125.00")]
    [InlineData("0.14975", "14975.00")]
    [InlineData("0.123456", "12345.60")]
    public async Task TaxRate_IsStoredExactly_AndTotalsAreIdenticalAfterReadAndResave(string rate, string tax)
    {
        var taxRate = decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture);
        var expectedTax = decimal.Parse(tax, System.Globalization.CultureInfo.InvariantCulture);
        var (http, _) = await RegisterBusinessAsync("precision-rate");
        var clientId = await CreateClientAsync(http);

        var createResponse = await http.PostAsJsonAsync("/api/invoices", InvoiceBody(clientId, taxRate, 1000m, 100m));
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await createResponse.Content.ReadFromJsonAsync<InvoiceDto>())!;
        created.TaxAmount.Should().Be(expectedTax);

        var read = (await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!;
        ShouldHaveSameAmounts(read, created);

        var line = read.LineItems.Single();
        var updateResponse = await http.PutAsJsonAsync(
            $"/api/invoices/{created.Id}", InvoiceBody(clientId, read.TaxRate, line.Quantity, line.UnitPrice));
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        ShouldHaveSameAmounts((await updateResponse.Content.ReadFromJsonAsync<InvoiceDto>())!, created);
        ShouldHaveSameAmounts((await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!, created);
    }

    [Theory]
    // 3 x 0.335 totalled 1.01 on create, but 0.34 was stored, so a re-save gave 1.02.
    [InlineData("0.1", "3", "0.335", "LineItems[0].UnitPrice")]
    [InlineData("0.1", "0.335", "3", "LineItems[0].Quantity")]
    [InlineData("0.0712345", "1", "100", "TaxRate")]
    public async Task TooManyDecimals_Returns400NamingTheField_AndSavesNothing_OnCreateAndUpdate(
        string rate, string quantity, string unitPrice, string field)
    {
        static decimal Dec(string v) => decimal.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
        var (http, _) = await RegisterBusinessAsync("precision-reject");
        var clientId = await CreateClientAsync(http);
        var bad = InvoiceBody(clientId, Dec(rate), Dec(quantity), Dec(unitPrice));

        async Task ShouldBeRejectedAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("errors").EnumerateObject().Select(e => e.Name).Should().Equal(field);
        }

        await ShouldBeRejectedAsync(await http.PostAsJsonAsync("/api/invoices", bad));
        (await http.GetFromJsonAsync<PaginatedResult<InvoiceDto>>("/api/invoices"))!.Items.Should().BeEmpty();

        var createResponse = await http.PostAsJsonAsync("/api/invoices", InvoiceBody(clientId, 0.1m, 2m, 50m));
        var created = (await createResponse.Content.ReadFromJsonAsync<InvoiceDto>())!;

        await ShouldBeRejectedAsync(await http.PutAsJsonAsync($"/api/invoices/{created.Id}", bad));
        ShouldHaveSameAmounts((await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!, created);
    }

    [Fact]
    public async Task Migration_WidensTaxRate_AndLeavesExistingRatesAndTotalsUnchanged()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(Factory.ConnectionString)
        {
            Database = $"migration_{Guid.NewGuid():N}"
        }.ConnectionString;

        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("AddPayments");

            var businessId = Guid.NewGuid();
            var clientId = Guid.NewGuid();
            var invoiceId = Guid.NewGuid();
            // Totals deliberately computed from more precision than was stored (3 x 0.335 at
            // 7.125%): the migration must not recalculate them.
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO "Businesses" ("Id", "Name", "Email") VALUES ({businessId}, 'Old Co', 'old@example.com');
                 INSERT INTO "Clients" ("Id", "BusinessId", "Name", "Email", "Phone", "Address", "CreatedAtDate", "LastModifiedDate", "Status", "StatusChangedAt")
                 VALUES ({clientId}, {businessId}, 'Old Client', 'client@example.com', '5550000', '1 Old Road', now(), now(), 'Active', now());
                 INSERT INTO "Invoices" ("Id", "BusinessId", "ClientId", "InvoiceNumber", "CreatedAtDate", "DueDate",
                     "Status", "Subtotal", "TaxRate", "TaxAmount", "Total", "LastModifiedDate")
                 VALUES ({invoiceId}, {businessId}, {clientId}, 'INV-0001', now(), now(),
                     'Draft', 1.01, 0.0713, 0.07, 1.08, now());
                 INSERT INTO "InvoiceLineItems" ("Id", "InvoiceId", "Description", "Quantity", "UnitPrice", "LineTotal")
                 VALUES ({Guid.NewGuid()}, {invoiceId}, 'Old line', 3, 0.34, 1.01);
                 """);

            await migrator.MigrateAsync();

            var invoice = await db.Invoices.AsNoTracking().Include(i => i.LineItems).SingleAsync();
            invoice.TaxRate.Should().Be(0.0713m);
            invoice.Subtotal.Should().Be(1.01m);
            invoice.TaxAmount.Should().Be(0.07m);
            invoice.Total.Should().Be(1.08m);
            var line = invoice.LineItems.Single();
            (line.Quantity, line.UnitPrice, line.LineTotal).Should().Be((3m, 0.34m, 1.01m));

            var columnType = await db.Database
                .SqlQuery<string>(
                    $"""
                     SELECT numeric_precision || ',' || numeric_scale AS "Value" FROM information_schema.columns
                     WHERE table_name = 'Invoices' AND column_name = 'TaxRate'
                     """)
                .SingleAsync();
            columnType.Should().Be("7,6");
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
