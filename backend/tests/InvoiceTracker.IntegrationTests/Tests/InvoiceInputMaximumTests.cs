using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using InvoiceTracker.Application.Clients.Common;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.IntegrationTests.Infrastructure;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// architecture.md's "Maximum values", against real Postgres: only real numeric(18,2) columns
/// overflow on save.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class InvoiceInputMaximumTests : IntegrationTestBase
{
    public InvoiceInputMaximumTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private static async Task<Guid> CreateClientAsync(HttpClient http)
    {
        var response = await http.PostAsJsonAsync("/api/clients", new
        {
            Name = "Maximum Client",
            Email = UniqueEmail("maximum-client"),
            Phone = "5550000",
            Address = "1 Upper Bound"
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ClientDto>())!.Id;
    }

    // Raw JSON, so numbers reach the API exactly as written, including ones no .NET type can hold.
    private static StringContent Body(Guid clientId, string taxRate, params (string Quantity, string UnitPrice)[] lines)
    {
        var lineItems = string.Join(",", lines.Select(l =>
            $$"""{"description":"Work","quantity":{{l.Quantity}},"unitPrice":{{l.UnitPrice}}}"""));
        var json =
            $$"""{"clientId":"{{clientId}}","dueDate":"{{DateTime.UtcNow.AddDays(30):yyyy-MM-dd}}","taxRate":{{taxRate}},"lineItems":[{{lineItems}}]}""";
        return new StringContent(json, Encoding.UTF8, "application/json");
    }

    [Theory]
    [InlineData("0", "1e17", "1", "LineItems[0].Quantity")]
    [InlineData("0", "1", "1e17", "LineItems[0].UnitPrice")]
    [InlineData("0.1", "1e20", "1e20", "LineItems[0].Quantity,LineItems[0].UnitPrice")]
    [InlineData("1", "79228162514264337593543950335", "79228162514264337593543950335", "LineItems[0].Quantity,LineItems[0].UnitPrice")]
    [InlineData("0", "1000000.01", "1", "LineItems[0].Quantity")]
    [InlineData("0", "1", "1000000000.01", "LineItems[0].UnitPrice")]
    [InlineData("0", "1000", "1000000000", "LineItems")]
    [InlineData("0.000001", "1000", "999999999", "LineItems")]
    [InlineData("1", "1000000", "1000000000", "LineItems")]
    public async Task AboveAMaximum_Returns400WithTheExpectedKey_AndSavesNothing_OnCreateAndUpdate(
        string taxRate, string quantity, string unitPrice, string keys)
    {
        var (http, _) = await RegisterBusinessAsync("maximum-reject");
        var clientId = await CreateClientAsync(http);

        async Task ShouldBeRejectedAsync(HttpResponseMessage response)
        {
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            body.GetProperty("errors").EnumerateObject().Select(e => e.Name)
                .Should().BeEquivalentTo(keys.Split(','));
        }

        await ShouldBeRejectedAsync(
            await http.PostAsync("/api/invoices", Body(clientId, taxRate, (quantity, unitPrice))));
        (await http.GetFromJsonAsync<PaginatedResult<InvoiceDto>>("/api/invoices"))!.Items.Should().BeEmpty();

        var createResponse = await http.PostAsync("/api/invoices", Body(clientId, "0.1", ("2", "50")));
        var created = (await createResponse.Content.ReadFromJsonAsync<InvoiceDto>())!;

        await ShouldBeRejectedAsync(
            await http.PutAsync($"/api/invoices/{created.Id}", Body(clientId, taxRate, (quantity, unitPrice))));
        var read = (await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!;
        read.Total.Should().Be(created.Total);
        read.LineItems.Select(l => (l.Quantity, l.UnitPrice)).Should().Equal((2m, 50m));
    }

    // Beyond the range of decimal the request cannot be deserialized, so model binding rejects it
    // before any validator runs.
    [Theory]
    [InlineData("0", "1e30", "1")]
    [InlineData("0", "1", "1e400")]
    [InlineData("1e30", "1", "1")]
    public async Task BeyondDecimalRange_Returns400_AndSavesNothing_OnCreateAndUpdate(
        string taxRate, string quantity, string unitPrice)
    {
        var (http, _) = await RegisterBusinessAsync("maximum-unreadable");
        var clientId = await CreateClientAsync(http);

        var createRejected = await http.PostAsync("/api/invoices", Body(clientId, taxRate, (quantity, unitPrice)));
        createRejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.GetFromJsonAsync<PaginatedResult<InvoiceDto>>("/api/invoices"))!.Items.Should().BeEmpty();

        var createResponse = await http.PostAsync("/api/invoices", Body(clientId, "0.1", ("2", "50")));
        var created = (await createResponse.Content.ReadFromJsonAsync<InvoiceDto>())!;

        var updateRejected = await http.PutAsync(
            $"/api/invoices/{created.Id}", Body(clientId, taxRate, (quantity, unitPrice)));
        updateRejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!.Total.Should().Be(created.Total);
    }

    [Fact]
    public async Task TotalExactlyAtTheMaximum_SavesAndReadsBackUnchanged_OnCreateAndUpdate()
    {
        const decimal maximum = 999_999_999_999.99m;
        var (http, _) = await RegisterBusinessAsync("maximum-accept");
        var clientId = await CreateClientAsync(http);
        StringContent AtMaximum() => Body(clientId, "0", ("1000", "999999999.99"), ("1", "9.99"));

        var createResponse = await http.PostAsync("/api/invoices", AtMaximum());
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = (await createResponse.Content.ReadFromJsonAsync<InvoiceDto>())!;
        created.Total.Should().Be(maximum);

        var read = (await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!;
        (read.Subtotal, read.TaxAmount, read.Total).Should().Be((maximum, 0m, maximum));
        read.LineItems.Select(l => l.LineTotal).Should().BeEquivalentTo(new[] { 999_999_999_990m, 9.99m });

        var updateResponse = await http.PutAsync($"/api/invoices/{created.Id}", AtMaximum());
        updateResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{created.Id}"))!.Total.Should().Be(maximum);
    }
}
