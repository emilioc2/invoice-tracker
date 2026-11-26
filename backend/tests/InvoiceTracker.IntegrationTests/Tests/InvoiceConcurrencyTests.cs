using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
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
/// Optimistic concurrency on Invoice (see architecture.md), against real Postgres since only it has
/// <c>xmin</c>. Every conflict is forced through <see cref="CompetingWriteInterceptor"/>: the
/// competing change commits between the writer's read and its save, with no reliance on timing.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class InvoiceConcurrencyTests : IntegrationTestBase
{
    private const string ConflictTitle = "This invoice was changed by someone else. Review it and try again.";

    public InvoiceConcurrencyTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed record Setup(HttpClient Http, Guid ClientId, string ClientEmail);

    private async Task<Setup> CreateSetupAsync()
    {
        var (http, _) = await RegisterBusinessAsync("concurrency");
        var email = UniqueEmail("concurrency-client");
        var response = await http.PostAsJsonAsync("/api/clients", new
        {
            Name = "Concurrency Client",
            Email = email,
            Phone = "5550000",
            Address = "1 Race Way"
        });
        response.EnsureSuccessStatusCode();
        var clientId = (await response.Content.ReadFromJsonAsync<ClientDto>())!.Id;
        return new Setup(http, clientId, email);
    }

    private static object InvoiceBody(Guid clientId, string description, string dueDate = "2030-01-01") => new
    {
        ClientId = clientId,
        DueDate = dueDate,
        TaxRate = 0m,
        Notes = description,
        LineItems = new[] { new { Description = description, Quantity = 1m, UnitPrice = 100m } }
    };

    private static async Task<Guid> CreateDraftAsync(Setup setup, string dueDate = "2030-01-01")
    {
        var response = await setup.Http.PostAsJsonAsync("/api/invoices", InvoiceBody(setup.ClientId, "Original", dueDate));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<InvoiceDto>())!.Id;
    }

    private static async Task<Guid> CreateSentAsync(Setup setup, string dueDate = "2030-01-01")
    {
        var id = await CreateDraftAsync(setup, dueDate);
        await PostOkAsync(setup, $"/api/invoices/{id}/send");
        return id;
    }

    private static async Task PostOkAsync(Setup setup, string url) =>
        (await setup.Http.PostAsync(url, null)).EnsureSuccessStatusCode();

    private static async Task<InvoiceDto> GetAsync(Setup setup, Guid id) =>
        (await setup.Http.GetFromJsonAsync<InvoiceDto>($"/api/invoices/{id}"))!;

    private static async Task AssertConflictAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("title").GetString().Should().Be(ConflictTitle);
    }

    private async Task<T> QueryAsync<T>(Func<ApplicationDbContext, Task<T>> query)
    {
        using var scope = Factory.Services.CreateScope();
        return await query(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    [Fact]
    public async Task Update_LosingToSend_Returns409_AndLeavesFieldsAndLineItemsUnchanged()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateDraftAsync(setup);
        var original = await GetAsync(setup, id);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, () => PostOkAsync(setup, $"/api/invoices/{id}/send"));
        var response = await setup.Http.PutAsJsonAsync($"/api/invoices/{id}", InvoiceBody(setup.ClientId, "Stale edit"));

        await AssertConflictAsync(response);
        var current = await GetAsync(setup, id);
        current.Status.Should().Be(InvoiceStatus.Unpaid.ToString());
        current.Notes.Should().Be("Original");
        current.LineItems.Should().BeEquivalentTo(original.LineItems);
    }

    [Fact]
    public async Task Update_LosingToAnotherUpdate_Returns409_AndKeepsTheWinnersLineItems()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateDraftAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(id, async () =>
            (await setup.Http.PutAsJsonAsync($"/api/invoices/{id}", InvoiceBody(setup.ClientId, "Winner")))
                .EnsureSuccessStatusCode());
        var response = await setup.Http.PutAsJsonAsync($"/api/invoices/{id}", InvoiceBody(setup.ClientId, "Loser"));

        await AssertConflictAsync(response);
        var current = await GetAsync(setup, id);
        current.Notes.Should().Be("Winner");
        current.LineItems.Should().ContainSingle().Which.Description.Should().Be("Winner");
    }

    [Fact]
    public async Task Send_LosingToCancel_Returns409_SendsNoEmail_AndCreatesNoNotification()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateDraftAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, () => PostOkAsync(setup, $"/api/invoices/{id}/cancel"));
        var response = await setup.Http.PostAsync($"/api/invoices/{id}/send", null);

        await AssertConflictAsync(response);
        var current = await GetAsync(setup, id);
        current.Status.Should().Be(InvoiceStatus.Cancelled.ToString());
        current.IssueDate.Should().BeNull();
        Factory.EmailSender.SentEmails.Should().NotContain(e => e.To == setup.ClientEmail);
        (await QueryAsync(db => db.Notifications.CountAsync(n => n.InvoiceId == id))).Should().Be(0);
    }

    [Fact]
    public async Task MarkPaid_LosingToCancel_Returns409_AndKeepsTheCancellation()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateSentAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, () => PostOkAsync(setup, $"/api/invoices/{id}/cancel"));
        var response = await setup.Http.PostAsync($"/api/invoices/{id}/mark-paid", null);

        await AssertConflictAsync(response);
        (await GetAsync(setup, id)).Status.Should().Be(InvoiceStatus.Cancelled.ToString());
    }

    [Fact]
    public async Task Cancel_LosingToMarkPaid_Returns409_AndKeepsThePayment()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateSentAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, () => PostOkAsync(setup, $"/api/invoices/{id}/mark-paid"));
        var response = await setup.Http.PostAsync($"/api/invoices/{id}/cancel", null);

        await AssertConflictAsync(response);
        (await GetAsync(setup, id)).Status.Should().Be(InvoiceStatus.Paid.ToString());
    }

    [Fact]
    public async Task Archive_LosingToMarkPaid_Returns409_AndLeavesTheInvoiceUnarchived()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateSentAsync(setup);

        using var competing = Factory.CompetingWrites.BeforeNextSaveOf(
            id, () => PostOkAsync(setup, $"/api/invoices/{id}/mark-paid"));
        var response = await setup.Http.DeleteAsync($"/api/invoices/{id}");

        await AssertConflictAsync(response);
        var current = await GetAsync(setup, id);
        current.Status.Should().Be(InvoiceStatus.Paid.ToString());
        current.ArchivedAt.Should().BeNull();
    }

    private Task ScanAsync(int year)
    {
        var scanner = new OverdueInvoiceScannerService(
            Factory.Services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueInvoiceScannerService>.Instance,
            new FixedTimeProvider(new DateTimeOffset(year, 6, 15, 12, 0, 0, TimeSpan.Zero)));

        return (Task)typeof(OverdueInvoiceScannerService)
            .GetMethod("ScanAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(scanner, new object[] { CancellationToken.None })!;
    }

    private Task<InvoiceStatus> StatusOfAsync(Guid id) =>
        QueryAsync(db => db.Invoices.Where(i => i.Id == id).Select(i => i.Status).SingleAsync());

    private Task<int> OutboxCountForAsync(Guid id) => QueryAsync(async db =>
        (await db.OutboxMessages.Select(m => m.Payload).ToListAsync()).Count(p => p.Contains(id.ToString())));

    [Fact]
    public async Task Scanner_ConflictingBatch_CommitsNothingFromThatAttempt_AndTheRetryFlagsOnce()
    {
        // A clock far in the past keeps the cross-business scan away from other tests' invoices.
        var setup = await CreateSetupAsync();
        var first = await CreateSentAsync(setup, "1990-06-01");
        var second = await CreateSentAsync(setup, "1990-06-01");
        var conflicts = 0;

        InvoiceStatus? statusBeforeRetrySave = null;
        int? outboxCountBeforeRetrySave = null;
        IDisposable? retryProbe = null;
        using (Factory.CompetingWrites.ConflictAfterSaveOf(first, everySave: false, () =>
               {
                   conflicts++;
                   // Armed once the failing save is under way, so it fires on the retry's save.
                   retryProbe = Factory.CompetingWrites.BeforeNextSaveOf(second, async () =>
                   {
                       statusBeforeRetrySave = await StatusOfAsync(second);
                       outboxCountBeforeRetrySave = await OutboxCountForAsync(second);
                   });
               }))
        {
            await ScanAsync(1990);
        }

        retryProbe?.Dispose();

        conflicts.Should().Be(1);
        statusBeforeRetrySave.Should().Be(InvoiceStatus.Unpaid);
        outboxCountBeforeRetrySave.Should().Be(0);
        foreach (var id in new[] { first, second })
        {
            (await StatusOfAsync(id)).Should().Be(InvoiceStatus.Overdue);
            (await OutboxCountForAsync(id)).Should().Be(1);
        }
    }

    [Fact]
    public async Task Scanner_ConflictingOnEveryAttempt_StopsAfterThreeRetries_AndCommitsNothing()
    {
        var setup = await CreateSetupAsync();
        var contested = await CreateSentAsync(setup, "1980-06-01");
        var bystander = await CreateSentAsync(setup, "1980-06-01");
        var attempts = 0;

        using (Factory.CompetingWrites.ConflictAfterSaveOf(contested, everySave: true, () => attempts++))
        {
            await ScanAsync(1980);
        }

        attempts.Should().Be(4, "the first attempt is followed by at most three retries");
        foreach (var id in new[] { contested, bystander })
        {
            (await StatusOfAsync(id)).Should().Be(InvoiceStatus.Unpaid);
            (await OutboxCountForAsync(id)).Should().Be(0);
        }

        // The work is left to the next pass.
        await ScanAsync(1980);
        (await StatusOfAsync(contested)).Should().Be(InvoiceStatus.Overdue);
        (await OutboxCountForAsync(contested)).Should().Be(1);
        (await OutboxCountForAsync(bystander)).Should().Be(1);
    }

    [Fact]
    public async Task WriteToAnInvoiceTheScannerHasClaimed_WaitsForTheBatch_ThenReturns409()
    {
        var setup = await CreateSetupAsync();
        var id = await CreateSentAsync(setup, "1960-06-01");
        Task<HttpResponseMessage>? markPaid = null;

        using (Factory.CompetingWrites.BeforeNextSaveOf(id, async () =>
               {
                   // Not awaited: it cannot finish until the scanner commits.
                   markPaid = setup.Http.PostAsync($"/api/invoices/{id}/mark-paid", null);
                   await WaitForABlockedWriteAsync();
                   markPaid.IsCompleted.Should().BeFalse();
               }))
        {
            await ScanAsync(1960);
        }

        await AssertConflictAsync(await markPaid!.WaitAsync(TimeSpan.FromSeconds(20)));
        (await StatusOfAsync(id)).Should().Be(InvoiceStatus.Overdue);
        (await OutboxCountForAsync(id)).Should().Be(1);
    }

    private async Task WaitForABlockedWriteAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (await QueryAsync(db => db.Database
                   .SqlQuery<int>($"""
                       SELECT count(*)::int AS "Value" FROM pg_stat_activity
                       WHERE datname = current_database() AND wait_event_type = 'Lock'
                       """)
                   .SingleAsync()) == 0)
        {
            await Task.Delay(20, timeout.Token);
        }
    }
}
