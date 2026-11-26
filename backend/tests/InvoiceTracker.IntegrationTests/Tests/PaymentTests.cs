using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Application.Auth.Common;
using InvoiceTracker.Application.Clients.Common;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Application.Users.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>Partial payments over the full HTTP pipeline against real Postgres.</summary>
[Collection(IntegrationTestCollection.Name)]
public class PaymentTests : IntegrationTestBase
{
    private const string ConflictTitle = "This invoice was changed by someone else. Review it and try again.";

    public PaymentTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private sealed record Setup(HttpClient Http, Guid BusinessId, Guid ClientId);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static string Today => DateTime.UtcNow.ToString("yyyy-MM-dd");

    private async Task<Setup> CreateSetupAsync(string prefix = "payments")
    {
        var (http, auth) = await RegisterBusinessAsync(prefix);
        var response = await http.PostAsJsonAsync("/api/clients", new
        {
            Name = "Payment Client",
            Email = UniqueEmail("payment-client"),
            Phone = "5550000",
            Address = "1 Ledger Way"
        });
        response.EnsureSuccessStatusCode();
        var clientId = (await response.Content.ReadFromJsonAsync<ClientDto>())!.Id;
        return new Setup(http, auth.BusinessId!.Value, clientId);
    }

    private static async Task<InvoiceDto> CreateDraftAsync(
        Setup setup, decimal unitPrice = 100m, string dueDate = "2030-01-01", decimal quantity = 1m, decimal taxRate = 0m)
    {
        var response = await setup.Http.PostAsJsonAsync("/api/invoices", new
        {
            setup.ClientId,
            DueDate = dueDate,
            TaxRate = taxRate,
            LineItems = new[] { new { Description = "Work", Quantity = quantity, UnitPrice = unitPrice } }
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<InvoiceDto>())!;
    }

    private static async Task<Guid> CreateSentAsync(Setup setup, decimal total = 100m, string dueDate = "2030-01-01")
    {
        var id = (await CreateDraftAsync(setup, total, dueDate)).Id;
        (await setup.Http.PostAsync($"/api/invoices/{id}/send", null)).EnsureSuccessStatusCode();
        return id;
    }

    private static Task<HttpResponseMessage> PayAsync(
        HttpClient http, Guid invoiceId, decimal amount, Guid? key = null, string? paidAt = null) =>
        http.PostAsJsonAsync($"/api/invoices/{invoiceId}/payments", new
        {
            amount,
            paidAt = paidAt ?? Today,
            method = "EFT",
            reference = "REF-1",
            idempotencyKey = key ?? Guid.NewGuid()
        });

    private static Task<HttpResponseMessage> VoidAsync(HttpClient http, Guid invoiceId, Guid paymentId) =>
        http.PostAsJsonAsync($"/api/invoices/{invoiceId}/payments/{paymentId}/void", new { reason = "Mistake" });

    private static async Task<InvoiceDto> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<InvoiceDto>())!;
    }

    private static async Task<InvoiceDto> GetAsync(Setup setup, Guid id) =>
        (await setup.Http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{id}"))!;

    private static async Task AssertConflictAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("title").GetString().Should().Be(ConflictTitle);
    }

    private async Task<T> QueryAsync<T>(Func<ApplicationDbContext, Task<T>> query)
    {
        using var scope = Factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    private Task<int> PaymentRowsAsync(Guid invoiceId) =>
        QueryAsync(db => db.Payments.CountAsync(p => p.InvoiceId == invoiceId));

    private async Task<HttpClient> CreateStaffClientAsync(Setup setup)
    {
        var created = await setup.Http.PostAsJsonAsync("/api/users", new { Email = UniqueEmail("payment-staff") });
        var staff = (await created.Content.ReadFromJsonAsync<UserDto>())!;

        var http = CreateClient();
        await http.PostAsJsonAsync("/api/auth/forgot-password", new { staff.Email });
        var token = Uri.UnescapeDataString(Regex
            .Match(Factory.EmailSender.FindLatestTo(staff.Email)!.Body, @"reset-password\?email=[^&]+&token=(?<t>[^\s]+)")
            .Groups["t"].Value);
        const string password = "StaffP@ssw0rd123!";
        (await http.PostAsJsonAsync("/api/auth/reset-password", new { staff.Email, Token = token, NewPassword = password }))
            .EnsureSuccessStatusCode();
        var login = await http.PostAsJsonAsync("/api/auth/login", new { staff.Email, Password = password });
        var auth = (await login.Content.ReadFromJsonAsync<AuthResultDto>())!;
        auth.Role.Should().Be("Staff");
        return Authorize(http, auth.AccessToken);
    }

    [Fact]
    public async Task RecordThenVoid_RoundTrip_AndTheResponseShape()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateSentAsync(setup);

        var recorded = await ReadAsync(await PayAsync(setup.Http, id, 40.25m));
        recorded.Status.Should().Be("PartiallyPaid");
        recorded.AmountPaid.Should().Be(40.25m);
        recorded.BalanceDue.Should().Be(59.75m);

        var paymentId = recorded.Payments!.Single().Id;
        (await ReadAsync(await VoidAsync(setup.Http, id, paymentId))).Status.Should().Be("Unpaid");

        var json = await setup.Http.GetStringAsync($"/api/invoices/{id}");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        root.GetProperty("amountPaid").GetDecimal().Should().Be(0m);
        root.GetProperty("balanceDue").GetDecimal().Should().Be(100m);
        var payment = root.GetProperty("payments").EnumerateArray().Single();
        payment.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(
            "id", "amount", "paidAt", "method", "reference", "createdAt", "voidedAt", "voidReason");
        payment.GetProperty("paidAt").GetString().Should().Be(Today);
        payment.GetProperty("voidReason").GetString().Should().Be("Mistake");

        (await VoidAsync(setup.Http, id, paymentId)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task List_CarriesAmounts_ButNoPayments_AndFiltersByPartiallyPaid()
    {
        var setup = await CreateSetupAsync("payments-list");
        var id = await CreateSentAsync(setup);
        await CreateSentAsync(setup);
        await ReadAsync(await PayAsync(setup.Http, id, 30m));

        using var document = JsonDocument.Parse(await setup.Http.GetStringAsync("/api/invoices?status=PartiallyPaid"));

        var item = document.RootElement.GetProperty("items").EnumerateArray().Single();
        item.GetProperty("id").GetGuid().Should().Be(id);
        item.GetProperty("amountPaid").GetDecimal().Should().Be(30m);
        item.GetProperty("balanceDue").GetDecimal().Should().Be(70m);
        item.TryGetProperty("payments", out _).Should().BeFalse();
    }

    [Fact]
    public async Task StaffCanRecordButNotVoid_AndAnotherBusinessGets404()
    {
        var setup = await CreateSetupAsync("payments-roles");
        var other = await CreateSetupAsync("payments-other");
        var id = await CreateSentAsync(setup);
        var secondId = await CreateSentAsync(setup);
        var staff = await CreateStaffClientAsync(setup);

        var paymentId = (await ReadAsync(await PayAsync(staff, id, 10m))).Payments!.Single().Id;

        (await VoidAsync(staff, id, paymentId)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await PayAsync(other.Http, id, 10m)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await VoidAsync(other.Http, id, paymentId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await VoidAsync(setup.Http, secondId, paymentId)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await GetAsync(setup, id)).AmountPaid.Should().Be(10m);
    }

    [Fact]
    public async Task InvalidRequests_Return400_AndRecordNothing()
    {
        var setup = await CreateSetupAsync("payments-invalid");
        var id = await CreateSentAsync(setup);
        var url = $"/api/invoices/{id}/payments";
        var key = Guid.NewGuid();
        var bodies = new object[]
        {
            new { amount = 0m, paidAt = Today, idempotencyKey = key },
            new { amount = 1.001m, paidAt = Today, idempotencyKey = key },
            new { amount = 100.01m, paidAt = Today, idempotencyKey = key },
            new { amount = 1m, idempotencyKey = key },
            new { amount = 1m, paidAt = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd"), idempotencyKey = key },
            new { amount = 1m, paidAt = "yesterday", idempotencyKey = key },
            new { amount = 1m, paidAt = Today },
            new { amount = 1m, paidAt = Today, idempotencyKey = Guid.Empty },
            new { amount = 1m, paidAt = Today, idempotencyKey = "abc" },
            new { amount = 1m, paidAt = Today, idempotencyKey = key, method = new string('m', 51) },
            new { amount = 1m, paidAt = Today, idempotencyKey = key, reference = new string('r', 201) }
        };

        foreach (var body in bodies)
        {
            var response = await setup.Http.PostAsJsonAsync(url, body);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, JsonSerializer.Serialize(body));
        }

        (await PaymentRowsAsync(id)).Should().Be(0);
        var tomorrow = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd");
        await ReadAsync(await PayAsync(setup.Http, id, 1m, paidAt: tomorrow));
    }

    [Fact]
    public async Task RepeatedKey_CreatesOneRow_AndADifferentPayloadIs409()
    {
        var setup = await CreateSetupAsync("payments-key");
        var id = await CreateSentAsync(setup);
        var key = Guid.NewGuid();

        await ReadAsync(await PayAsync(setup.Http, id, 100m, key));
        var repeat = await ReadAsync(await PayAsync(setup.Http, id, 100m, key));

        repeat.Status.Should().Be("Paid");
        repeat.Payments.Should().ContainSingle();
        (await PayAsync(setup.Http, id, 99m, key)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await PaymentRowsAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task ADuplicateKeySavedByAnotherRequestFirst_Returns409()
    {
        var setup = await CreateSetupAsync("payments-duplicate");
        var id = await CreateSentAsync(setup);
        var key = Guid.NewGuid();

        // Inserts the row without touching the invoice, so only the unique index can catch it.
        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(id, () => QueryAsync(db => db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO "Payments" ("Id", "BusinessId", "InvoiceId", "Amount", "PaidAt", "IdempotencyKey", "CreatedAt")
             VALUES ({Guid.NewGuid()}, {setup.BusinessId}, {id}, 10, CURRENT_DATE, {key}, now())
             """)));
        var response = await PayAsync(setup.Http, id, 10m, key);

        await AssertConflictAsync(response);
        (await PaymentRowsAsync(id)).Should().Be(1);
        (await GetAsync(setup, id)).AmountPaid.Should().Be(0m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARecordLosingToAnotherPayment_Returns409_AndNeverOverpays(bool sameKey)
    {
        var setup = await CreateSetupAsync("payments-race");
        var id = await CreateSentAsync(setup);
        var key = Guid.NewGuid();

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, async () => await ReadAsync(await PayAsync(setup.Http, id, 80m, key)));
        var response = await PayAsync(setup.Http, id, 80m, sameKey ? key : Guid.NewGuid());

        await AssertConflictAsync(response);
        (await GetAsync(setup, id)).AmountPaid.Should().Be(80m);
        (await PaymentRowsAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task ManyParallelPayments_NeverTakeAmountPaidAboveTotal()
    {
        var setup = await CreateSetupAsync("payments-parallel");
        var id = await CreateSentAsync(setup);

        var responses = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => PayAsync(setup.Http, id, 30m)));

        responses.Select(r => r.StatusCode).Should().OnlyContain(s =>
            s == HttpStatusCode.OK || s == HttpStatusCode.Conflict || s == HttpStatusCode.BadRequest);
        var succeeded = responses.Count(r => r.StatusCode == HttpStatusCode.OK);
        succeeded.Should().BeInRange(1, 3);
        var invoice = await GetAsync(setup, id);
        invoice.AmountPaid.Should().Be(30m * succeeded);
        invoice.Payments.Should().HaveCount(succeeded);
    }

    [Fact]
    public async Task AVoidLosingToAnotherVoid_Returns409_AndSubtractsOnce()
    {
        var setup = await CreateSetupAsync("payments-void-race");
        var id = await CreateSentAsync(setup);
        await ReadAsync(await PayAsync(setup.Http, id, 20m));
        var invoice = await ReadAsync(await PayAsync(setup.Http, id, 30m));
        var paymentId = invoice.Payments!.Single(p => p.Amount == 30m).Id;

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, async () => await ReadAsync(await VoidAsync(setup.Http, id, paymentId)));
        var response = await VoidAsync(setup.Http, id, paymentId);

        await AssertConflictAsync(response);
        (await GetAsync(setup, id)).AmountPaid.Should().Be(20m);
    }

    [Fact]
    public async Task MarkPaidLosingToAPayment_Returns409_AndAddsNoSecondRow()
    {
        var setup = await CreateSetupAsync("payments-markpaid-race");
        var id = await CreateSentAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, async () => await ReadAsync(await PayAsync(setup.Http, id, 25m)));
        var response = await setup.Http.PostAsync($"/api/invoices/{id}/mark-paid", null);

        await AssertConflictAsync(response);
        (await GetAsync(setup, id)).AmountPaid.Should().Be(25m);
        (await PaymentRowsAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task CancelAndSend_AreRejectedWithMoneyRecorded_AndCancelSucceedsAfterVoiding()
    {
        var setup = await CreateSetupAsync("payments-cancel");
        var id = await CreateSentAsync(setup);
        var issuedAt = (await GetAsync(setup, id)).IssueDate;
        var paymentId = (await ReadAsync(await PayAsync(setup.Http, id, 10m))).Payments!.Single().Id;

        (await setup.Http.PostAsync($"/api/invoices/{id}/cancel", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await setup.Http.PostAsync($"/api/invoices/{id}/send", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await GetAsync(setup, id)).IssueDate.Should().Be(issuedAt);

        await ReadAsync(await VoidAsync(setup.Http, id, paymentId));
        (await ReadAsync(await setup.Http.PostAsync($"/api/invoices/{id}/cancel", null))).Status.Should().Be("Cancelled");
    }

    [Fact]
    public async Task ArchivedInvoice_RejectsRecordVoidAndMarkPaid()
    {
        var setup = await CreateSetupAsync("payments-archived");
        var id = await CreateSentAsync(setup);
        var key = Guid.NewGuid();
        var paymentId = (await ReadAsync(await PayAsync(setup.Http, id, 10m, key))).Payments!.Single().Id;
        (await setup.Http.DeleteAsync($"/api/invoices/{id}")).EnsureSuccessStatusCode();

        (await PayAsync(setup.Http, id, 10m)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await VoidAsync(setup.Http, id, paymentId)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await setup.Http.PostAsync($"/api/invoices/{id}/mark-paid", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await PayAsync(setup.Http, id, 10m, key)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await PaymentRowsAsync(id)).Should().Be(1);
    }

    [Fact]
    public async Task TotalsNeedingRounding_AreTheSameOnCreateAndGet_AndCanBePaidToZero()
    {
        var setup = await CreateSetupAsync("payments-rounding");

        var created = await CreateDraftAsync(setup, unitPrice: 0.25m, quantity: 0.5m, taxRate: 0.15m);
        (await setup.Http.PostAsync($"/api/invoices/{created.Id}/send", null)).EnsureSuccessStatusCode();
        var fetched = await GetAsync(setup, created.Id);

        created.Total.Should().Be(0.15m);
        (fetched.Subtotal, fetched.TaxAmount, fetched.Total).Should().Be((created.Subtotal, created.TaxAmount, created.Total));
        var paid = await ReadAsync(await PayAsync(setup.Http, created.Id, fetched.BalanceDue));
        paid.Status.Should().Be("Paid");
        paid.BalanceDue.Should().Be(0m);
    }

    [Fact]
    public async Task PartPaidInvoice_PdfAndResentEmail_Work()
    {
        var setup = await CreateSetupAsync("payments-pdf");
        var id = await CreateSentAsync(setup);
        await ReadAsync(await PayAsync(setup.Http, id, 40m));
        var clientEmail = await QueryAsync(db => db.Clients.Where(c => c.Id == setup.ClientId).Select(c => c.Email).SingleAsync());

        var pdf = await setup.Http.GetByteArrayAsync($"/api/invoices/{id}/pdf");
        (await setup.Http.PostAsync($"/api/invoices/{id}/resend-email", null)).EnsureSuccessStatusCode();

        System.Text.Encoding.ASCII.GetString(pdf, 0, 4).Should().Be("%PDF");
        Factory.EmailSender.FindLatestTo(clientEmail)!.Body.Should()
            .Contain($"Amount paid: {CurrencyFormatter.Format(40m)}")
            .And.Contain($"Balance due: {CurrencyFormatter.Format(60m)}");
    }

    [Fact]
    public async Task Scanner_FlagsAPastDuePartiallyPaidInvoiceOnce_AndVoidingQueuesNothing()
    {
        // A clock far in the past keeps the cross-business scan away from other tests' invoices.
        var setup = await CreateSetupAsync("payments-scan");
        var id = await CreateSentAsync(setup, dueDate: "1940-06-01");
        var paymentId = (await ReadAsync(await PayAsync(setup.Http, id, 10m))).Payments!.Single().Id;

        var scanner = new OverdueInvoiceScannerService(
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueInvoiceScannerService>.Instance,
            new FixedTimeProvider(new DateTimeOffset(1940, 6, 15, 12, 0, 0, TimeSpan.Zero)));
        Task ScanAsync() => (Task)typeof(OverdueInvoiceScannerService)
            .GetMethod("ScanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(scanner, new object[] { CancellationToken.None })!;
        Task<int> OutboxAsync() => QueryAsync(async db =>
            (await db.OutboxMessages.Select(m => m.Payload).ToListAsync()).Count(p => p.Contains(id.ToString())));

        await ScanAsync();
        await ScanAsync();

        (await GetAsync(setup, id)).Status.Should().Be("Overdue");
        (await OutboxAsync()).Should().Be(1);

        // A part payment keeps it Overdue; so does voiding. Neither queues an event.
        (await ReadAsync(await PayAsync(setup.Http, id, 90m))).Status.Should().Be("Paid");
        (await ReadAsync(await VoidAsync(setup.Http, id, paymentId))).Status.Should().Be("Overdue");
        (await OutboxAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ReminderMessage_IsWrittenOnlyForTheCurrentUnsentClaim()
    {
        var setup = await CreateSetupAsync("payments-message");
        var (_, _, notificationId) = await SeedOverdueInvoiceWithNotificationAsync(setup.BusinessId);
        await QueryAsync(db => db.Notifications.Where(n => n.Id == notificationId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(n => n.Status, NotificationStatus.Pending)
                .SetProperty(n => n.AttemptCount, 2)));

        (await QueryAsync(db => db.TryUpdateReminderMessageAsync(notificationId, 1, "stale"))).Should().BeFalse();
        (await QueryAsync(db => db.TryUpdateReminderMessageAsync(notificationId, 2, "current"))).Should().BeTrue();
        await QueryAsync(db => db.Notifications.Where(n => n.Id == notificationId)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.Status, NotificationStatus.Sent)));
        (await QueryAsync(db => db.TryUpdateReminderMessageAsync(notificationId, 2, "after sent"))).Should().BeFalse();

        (await QueryAsync(db => db.Notifications.Where(n => n.Id == notificationId).Select(n => n.Message).SingleAsync()))
            .Should().Be("current");
    }

    [Fact]
    public async Task Migration_BackfillsPaidInvoices_AndLeavesTheRestAtZero()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(Factory.ConnectionString)
        {
            Database = $"migration_{Guid.NewGuid():N}",
            // A session zone ahead of UTC, to show the backfilled date is not taken in local time.
            Timezone = "Pacific/Auckland"
        }.ConnectionString;

        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("EnableLockoutForExistingIdentities");

            var businessId = Guid.NewGuid();
            var clientId = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO "Businesses" ("Id", "Name", "Email") VALUES ({businessId}, 'Old Co', 'old@example.com');
                 INSERT INTO "Clients" ("Id", "BusinessId", "Name", "Email", "Phone", "Address", "CreatedAtDate", "LastModifiedDate", "Status", "StatusChangedAt")
                 VALUES ({clientId}, {businessId}, 'Old Client', 'client@example.com', '5550000', '1 Old Road', now(), now(), 'Active', now());
                 """);

            // Late in the UTC day, to show the date is taken in UTC.
            var modified = new DateTime(2026, 2, 3, 23, 30, 0, DateTimeKind.Utc);
            async Task<Guid> InsertAsync(string number, string status, decimal total, bool archived = false)
            {
                var invoiceId = Guid.NewGuid();
                DateTime? archivedAt = archived ? modified : null;
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO "Invoices" ("Id", "BusinessId", "ClientId", "InvoiceNumber", "CreatedAtDate", "DueDate",
                         "Status", "Subtotal", "TaxRate", "TaxAmount", "Total", "LastModifiedDate", "ArchivedAt")
                     VALUES ({invoiceId}, {businessId}, {clientId}, {number}, {modified}, {modified},
                         {status}, {total}, 0, 0, {total}, {modified}, {archivedAt})
                     """);
                return invoiceId;
            }

            var paid = await InsertAsync("INV-0001", "Paid", 150.75m);
            var archivedPaid = await InsertAsync("INV-0002", "Paid", 20m, archived: true);
            var zeroPaid = await InsertAsync("INV-0003", "Paid", 0m);
            var others = new[]
            {
                await InsertAsync("INV-0004", "Draft", 10m),
                await InsertAsync("INV-0005", "Unpaid", 10m),
                await InsertAsync("INV-0006", "Overdue", 10m),
                await InsertAsync("INV-0007", "Cancelled", 10m)
            };

            await migrator.MigrateAsync();

            var invoices = await db.Invoices.AsNoTracking().ToDictionaryAsync(i => i.Id);
            var payments = await db.Payments.AsNoTracking().ToListAsync();

            payments.Select(p => p.InvoiceId).Should().BeEquivalentTo(new[] { paid, archivedPaid });
            var payment = payments.Single(p => p.InvoiceId == paid);
            payment.Amount.Should().Be(150.75m);
            payment.BusinessId.Should().Be(businessId);
            payment.PaidAt.Should().Be(new DateOnly(2026, 2, 3));
            payment.Method.Should().BeNull();
            payment.Reference.Should().Be("Recorded before payment tracking");
            payment.RecordedByUserId.Should().BeNull();
            payment.VoidedAt.Should().BeNull();
            payments.Select(p => p.IdempotencyKey).Should().OnlyHaveUniqueItems().And.NotContain(Guid.Empty);
            invoices[paid].AmountPaid.Should().Be(150.75m);
            invoices[archivedPaid].AmountPaid.Should().Be(20m);
            invoices[zeroPaid].AmountPaid.Should().Be(0m);
            others.Select(id => invoices[id].AmountPaid).Should().OnlyContain(a => a == 0m);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
