using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace InvoiceTracker.IntegrationTests.Infrastructure;

/// <summary>
/// Makes invoice write conflicts deterministic: it runs a test-supplied competing change at the one
/// moment that matters — after the writer under test has read the invoice and modified it, but
/// before its save reaches the database. Inert unless a test arms it. Test classes in the shared
/// collection never run in parallel, so one armed hook at a time is enough.
/// </summary>
public sealed class CompetingWriteInterceptor : SaveChangesInterceptor
{
    private Hook? _hook;
    private DbContext? _conflictAfterSaveOn;
    private UserHook? _userHook;
    private (DbContext Context, Func<Task> Change)? _runAfterSaveOn;

    private sealed record UserHook(Guid UserId, Func<ApplicationUser, bool> When, Func<Task> CompetingChange);

    private sealed record Hook(Guid InvoiceId, Func<Task> CompetingChange, bool EverySave, bool ConflictAfterSave = false);

    /// <summary>
    /// Runs <paramref name="competingChange"/> before the next save that modifies the invoice. It is
    /// disarmed before running, so the competing change may itself be a real API request.
    /// </summary>
    public IDisposable BeforeNextSaveOf(Guid invoiceId, Func<Task> competingChange) =>
        Arm(new Hook(invoiceId, competingChange, EverySave: false));

    /// <summary>
    /// Runs <paramref name="competingChange"/> before every save that modifies the invoice, until the
    /// returned handle is disposed. The competing change must not go through SaveChanges.
    /// </summary>
    public IDisposable BeforeEverySaveOf(Guid invoiceId, Func<Task> competingChange) =>
        Arm(new Hook(invoiceId, competingChange, EverySave: true));

    /// <summary>
    /// Makes the next save (or every save) that modifies the invoice report a conflict after its
    /// statements have run, so that only a rollback can keep them out of the database. For writers
    /// that lock their rows, which no competing write can change.
    /// </summary>
    public IDisposable ConflictAfterSaveOf(Guid invoiceId, bool everySave, Action onConflict) =>
        Arm(new Hook(invoiceId, () =>
        {
            onConflict();
            return Task.CompletedTask;
        }, everySave, ConflictAfterSave: true));

    /// <summary>
    /// Runs <paramref name="competingChange"/> once, immediately after the first save of the
    /// identity matching <paramref name="when"/> — between two writes of a multi-step writer.
    /// </summary>
    public IDisposable AfterNextSaveOfUser(Guid userId, Func<ApplicationUser, bool> when, Func<Task> competingChange)
    {
        _userHook = new UserHook(userId, when, competingChange);
        return new Disarm(this);
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData,
        int result,
        CancellationToken cancellationToken = default)
    {
        if (ReferenceEquals(eventData.Context, _conflictAfterSaveOn))
        {
            _conflictAfterSaveOn = null;
            throw new DbUpdateConcurrencyException("Injected conflict.");
        }

        if (_runAfterSaveOn is { } pending && ReferenceEquals(eventData.Context, pending.Context))
        {
            _runAfterSaveOn = null;
            await pending.Change();
        }

        return result;
    }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        var userHook = _userHook;
        if (userHook is not null && eventData.Context!.ChangeTracker.Entries<ApplicationUser>()
                .Any(e => e.Entity.Id == userHook.UserId && e.State == EntityState.Modified && userHook.When(e.Entity)))
        {
            _userHook = null;
            _runAfterSaveOn = (eventData.Context, userHook.CompetingChange);
        }

        var hook = _hook;
        if (hook is not null && eventData.Context!.ChangeTracker.Entries<Invoice>()
                .Any(e => e.Entity.Id == hook.InvoiceId && e.State == EntityState.Modified))
        {
            if (!hook.EverySave)
            {
                _hook = null;
            }

            if (hook.ConflictAfterSave)
            {
                _conflictAfterSaveOn = eventData.Context;
            }

            await hook.CompetingChange();
        }

        return result;
    }

    private IDisposable Arm(Hook hook)
    {
        _hook = hook;
        return new Disarm(this);
    }

    private sealed class Disarm(CompetingWriteInterceptor owner) : IDisposable
    {
        public void Dispose()
        {
            owner._hook = null;
            owner._userHook = null;
        }
    }
}
