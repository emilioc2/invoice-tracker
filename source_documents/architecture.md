# Eternity Invoicing — Architecture Document

Companion to `requirements.md`. Captures internal structure and API design decisions.

## Backend solution layout

Clean/layered architecture: each layer only depends inward (API → Infrastructure → Application → Domain never the reverse).

```
backend/
├── src/
│   ├── InvoiceTracker.Domain/              # Entities, enums, domain logic — zero external dependencies
│   │   ├── Entities/                       # Business, UserBusinessMembership, Client, Invoice, InvoiceLineItem, Payment, Notification — UserBusinessMembership replaces the former 1:1 User entity; see "Multi-business membership" below. Business and Invoice each gain a nullable `PaymentDetails` string column — see "Business payment details" below. Notification carries `AttemptCount`, `NextAttemptAt`, `LockedUntil` — see "Kafka: overdue-notification pipeline" below
│   │   ├── Enums/                          # InvoiceStatus (Draft/Unpaid/PartiallyPaid/Paid/Overdue/Cancelled), ClientStatus (Active/Removed), UserStatus (Active/Deactivated), UserRole (Owner/Staff), NotificationType (OverdueReminder/InvoiceSent)
│   │   └── Events/                         # InvoiceOverdueEvent (the Kafka payload's domain-side shape)
│   ├── InvoiceTracker.Application/          # Use cases + ports (interfaces), DTOs, validation
│   │   ├── Common/
│   │   │   ├── Interfaces/                 # IEmailSender, IEventPublisher, IPdfGenerator, IInvoicePdfService, ICurrentUserService
│   │   │   ├── Behaviors/
│   │   │   │   └── ValidationBehavior.cs   # runs the matching FluentValidation validator before any handler executes
│   │   │   ├── Models/                     # EmailAttachment (FileName, Content: byte[], ContentType) — passed to IEmailSender.SendAsync
│   │   │   └── Services/                   # InvoicePdfService : IInvoicePdfService — assembles Invoice+LineItems+Client+Business then calls IPdfGenerator; shared by GetInvoicePdfQueryHandler, SendInvoiceCommandHandler, ResendInvoiceEmailCommandHandler
│   │   ├── Clients/
│   │   │   ├── Commands/
│   │   │   │   ├── CreateClient/           # CreateClientCommand.cs, CreateClientCommandHandler.cs, CreateClientCommandValidator.cs
│   │   │   │   ├── UpdateClient/
│   │   │   │   └── RemoveClient/
│   │   │   └── Queries/
│   │   │       ├── GetClientById/
│   │   │       └── ListClients/
│   │   ├── Invoices/
│   │   │   ├── Commands/
│   │   │   │   ├── CreateInvoice/
│   │   │   │   ├── UpdateInvoice/
│   │   │   │   ├── SendInvoice/            # Draft → Unpaid
│   │   │   │   ├── ResendInvoiceEmail/        # re-sends the invoice email, no status transition
│   │   │   │   ├── MarkInvoicePaid/
│   │   │   │   ├── RecordPayment/
│   │   │   │   ├── VoidPayment/
│   │   │   │   ├── CancelInvoice/
│   │   │   │   └── ArchiveInvoice/
│   │   │   └── Queries/
│   │   │       ├── GetInvoiceById/
│   │   │       ├── ListInvoices/
│   │   │       └── GetDashboardSummary/
│   │   ├── Notifications/
│   │   │   └── Queries/ListNotifications/
│   │   ├── Business/                       # the business's own profile/settings — scoped to the caller's current business
│   │   │   ├── Commands/ UpdatePaymentDetails/
│   │   │   └── Queries/ GetBusinessProfile/
│   │   ├── Users/                          # operates on UserBusinessMembership rows, scoped to the caller's current business
│   │   │   ├── Commands/ CreateStaffUser/, DeactivateUser/, ReactivateUser/
│   │   │   └── Queries/ListUsers/
│   │   └── Auth/
│   │       └── Commands/ Register/, Login/, SelectBusiness/, SwitchBusiness/, AddBusiness/, ForgotPassword/, ResetPassword/
│   ├── InvoiceTracker.Infrastructure/        # EF Core, Identity, Kafka, Resend, QuestPDF — the adapters
│   │   ├── Persistence/                    # ApplicationDbContext, EF entity configs, Migrations
│   │   ├── Identity/                       # ASP.NET Core Identity wiring, JWT token generation
│   │   ├── Messaging/                      # KafkaEventPublisher; KafkaTopicProvisioner, OverdueNotificationConsumer and OverdueReminderDispatcher (hosted services)
│   │   ├── Email/                          # ResendEmailSender : IEmailSender (JSON POST with base64-encoded attachments, not multipart/form-data), NoOpEmailSender : IEmailSender (logs attachment filename/size) — ResendEmailSender is used when a real Resend API key is configured (any environment); NoOpEmailSender is the fallback otherwise, including Development without a key configured
│   │   └── Pdf/                            # QuestPdfInvoiceGenerator : IPdfGenerator
│   └── InvoiceTracker.Api/                  # Controllers, composition root, Program.cs
│       ├── Controllers/                    # AuthController, UsersController, ClientsController, InvoicesController, NotificationsController, DashboardController, BusinessController
│       ├── BackgroundServices/             # OverdueInvoiceScannerService — periodic scan, flips Unpaid/PartiallyPaid→Overdue, writes outbox event
│       └── Program.cs
├── tests/
│   ├── InvoiceTracker.UnitTests/           # Domain rules: status transitions, overdue calc, totals
│   └── InvoiceTracker.IntegrationTests/    # API endpoints against a real Postgres (Testcontainers)
├── Dockerfile
└── InvoiceTracker.sln
```

**UI display note:** the `UserRole.Owner` enum value shown above (and the `"Owner"` string persisted in the `Users.Role` column) is unchanged. The frontend now displays this role to end users as "Admin" — a presentation-layer label only, implemented entirely in frontend display strings. Every other reference to "Owner" in this document (API routes, role checks, test plan, etc.) refers to this same internal/persisted value.

**Indexing:** given the deliberately tight hosting budget (a single `t3.micro`), `Invoices` should carry a composite index on `(BusinessId, Status, DueDate)` — it's hit by the filtered invoice list endpoint and the dashboard summary. The overdue scanner's query spans all businesses, so it has its own partial index: `Invoices (DueDate) WHERE "Status" IN ('Unpaid', 'PartiallyPaid') AND "ArchivedAt" IS NULL`. `Payments` has an index on `(InvoiceId)` and a unique index on `(InvoiceId, IdempotencyKey)`. `Clients` should index `(BusinessId, Status)` since every client list query filters on both. `Invoices` should additionally index `(BusinessId, ArchivedAt)` — Invoice's `ArchivedAt` remains separate from its `Status` workflow (see the domain invariants section below), so it needs its own index rather than being covered by the `(BusinessId, Status, DueDate)` index above.

## Domain invariants: centralized status transitions

Every entity with a lifecycle — `Invoice`, `Client`, and `User` — owns its own status machine via a single guarded domain method, `TransitionTo(TStatus target)`, that internally checks which transitions are legal from the entity's current status and rejects the rest. This is a project-wide convention, not an Invoice-specific one: command handlers and background services call this one method on the relevant entity rather than each independently re-implementing "is this transition legal" checks, which keeps each workflow's rules in exactly one place instead of hand-duplicated across every caller, where they could otherwise silently drift out of sync. Each entity's `Status` property setter is private — the only way to change it is through `TransitionTo`.

- **`Invoice.TransitionTo(InvoiceStatus target)`** — status changes (`Draft→Unpaid`; `Unpaid→PartiallyPaid/Overdue/Paid/Cancelled`; `PartiallyPaid→Unpaid/Overdue/Paid`; `Overdue→Paid/Cancelled`; `Paid→Unpaid/PartiallyPaid/Overdue`; `Draft→Cancelled` — per `requirements.md`'s status workflow; `Cancelled` is terminal) are called from `SendInvoiceCommandHandler`, `MarkInvoicePaidCommandHandler`, `RecordPaymentCommandHandler`, `VoidPaymentCommandHandler`, `CancelInvoiceCommandHandler`, and `OverdueInvoiceScannerService`. A transition to the current status is still illegal, so a caller whose status does not change (e.g. a part payment on an `Overdue` invoice) does not call it. `TransitionTo(Cancelled)` also rejects an invoice whose `AmountPaid` is greater than zero. Because several statuses can now lead to `Unpaid` and `Overdue`, the transition table no longer implies which operation is allowed: `SendInvoiceCommandHandler` must itself require `Draft` (otherwise it could "send" a `Paid` or `PartiallyPaid` invoice), only the `Draft→Unpaid` send sets `IssueDate`, and the `Paid→...` transitions are reached only by voiding a payment. Invoice's `ArchivedAt` (nullable timestamp) remains a separate, orthogonal concept from `Status` — archiving an invoice doesn't change where it sits in the status workflow, so it is deliberately *not* folded into this transition machinery.
- **`Client.TransitionTo(ClientStatus target)`** — `ClientStatus` is `{ Active, Removed }`. The only legal transition is `Active → Removed` (user-facing "Remove"); there is no reverse transition — a removed client cannot currently be restored. Called from `RemoveClientCommandHandler`, replacing the former bare `client.ArchivedAt ??= DateTime.UtcNow` assignment.
- **`User.TransitionTo(UserStatus target)`** — `UserStatus` is `{ Active, Deactivated }`. Both directions are legal: `Active → Deactivated` (deactivate) and `Deactivated → Active` (reactivate). Called from `DeactivateUserCommandHandler` and the new `ReactivateUserCommandHandler`, replacing the former bare boolean flip on `IsActive`.

`Client` and `User` each also gain a `StatusChangedAt` column (`DateTime`, non-nullable), set by `TransitionTo` on every transition — kept separate from `LastModifiedDate`, which already exists on `Client` and bumps on any field edit, not specifically a status change, so it can't be relied on to answer "when did this entity's status last change."

## Request handling pattern: CQRS via MediatR

Every use case is a small, single-purpose command or query:

- A **command** (e.g. `CreateInvoiceCommand`) represents an action that changes data. A **query** (e.g. `ListInvoicesQuery`) represents a read. Each is just a data-holding class.
- Each command/query has exactly one **handler** class (e.g. `CreateInvoiceCommandHandler`) that contains the actual logic — touching the database, building entities, returning a result.
- Controllers never call application logic directly. They build a command/query object and hand it to MediatR:

```csharp
// InvoicesController
[HttpPost]
public async Task<IActionResult> Create(CreateInvoiceRequest request)
{
    var result = await _mediator.Send(new CreateInvoiceCommand(request.ClientId, request.LineItems, ...));
    return Ok(result);
}

// CreateInvoiceCommand.cs — just data
public record CreateInvoiceCommand(Guid ClientId, List<LineItemDto> LineItems, ...) : IRequest<InvoiceDto>;

// CreateInvoiceCommandHandler.cs — the actual work
public class CreateInvoiceCommandHandler : IRequestHandler<CreateInvoiceCommand, InvoiceDto>
{
    public async Task<InvoiceDto> Handle(CreateInvoiceCommand command, CancellationToken ct)
    {
        // validate, build the Invoice entity, save via DbContext, return a DTO
    }
}
```

MediatR finds the one handler registered for the command type and runs it — the controller stays thin and never references application services directly.

## Validation: FluentValidation as a MediatR pipeline behavior

Every command/query type can have a matching validator (e.g. `CreateInvoiceCommandValidator : AbstractValidator<CreateInvoiceCommand>`). A `ValidationBehavior` sits in MediatR's pipeline and runs the matching validator automatically before the handler executes — handlers never need to check "is this input valid," they only ever see validated input.

**Shared rules across validators:** when a validation rule is used by more than one validator, it belongs in one shared extension/rule set, not copy-pasted into each validator. Two concrete cases: password-strength rules (shared by `RegisterCommandValidator` and `ResetPasswordCommandValidator`) and pagination bounds — `PageNumber`/`PageSize` — (shared by `ListClientsQueryValidator`, `ListInvoicesQueryValidator`, and `ListUsersQueryValidator`) must each come from a single shared FluentValidation extension method (e.g. `RuleBuilderExtensions.PasswordRules()`, `.PaginationRules()`) applied by every validator that needs it, so the policy can't silently diverge between entry points.

Wiring (`Program.cs`):

```csharp
services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(CreateInvoiceCommand).Assembly));
services.AddValidatorsFromAssembly(typeof(CreateInvoiceCommandValidator).Assembly);
services.AddTransient(typeof(IPipelineBehavior<,>), typeof(ValidationBehavior<,>));
```

## Multi-tenancy & authorization

Every query/command handler filters by the caller's `BusinessId`, resolved server-side from the JWT via `ICurrentUserService` — never taken from the request. If a client/invoice ID exists but belongs to a different business, the handler returns `404 Not Found`, not `403 Forbidden`, so a cross-tenant request can't even confirm the record exists.

Handlers that fetch a single entity by id for the current business (the `GetXById`/`UpdateX`/status-change pattern repeated across Clients, Invoices, Users, etc.) should use one shared helper for the "get by id scoped to `BusinessId`, or throw not-found" lookup, rather than each handler restating `.FirstOrDefaultAsync(x => x.Id == id && x.BusinessId == businessId)` plus its own null-check-and-throw inline. A shared helper makes the multi-tenancy filter structurally consistent everywhere it's used instead of copy-pasted, directly serving the "never trust a client-supplied business ID" rule above.

Role checks (`Owner` vs `Staff`) are enforced per-endpoint for user-management operations and for voiding a payment — see the Users and Invoices routes below. **Membership resolution:** every handler that used to resolve "the current user" as a single `Domain.User` row now resolves it as "the `UserBusinessMembership` for `ICurrentUserService.UserId` + `ICurrentUserService.BusinessId`" — both still come straight from the JWT's claims exactly as today, so `ICurrentUserService` itself requires no interface or implementation change. A route's `{id}` path parameter for user-management endpoints (`GET/DELETE/POST /api/users/{id}`) now identifies a `UserBusinessMembership.Id`, not a global identity id — a person with memberships in two businesses has two distinct ids, one per business, and each business only ever sees its own.

## REST API routes

All routes require a JWT bearer token except `register`, `login`, `forgot-password`, and `reset-password`.

### Auth
| Method | Route | Notes |
|---|---|---|
| POST | `/api/auth/register` | Creates a new identity (if the email has none yet) + a new Business + an Owner membership. `409 Conflict` if the email already has an identity — directs the caller to log in and use "Add a business" instead. See "Multi-business membership" |
| POST | `/api/auth/login` | `{ email, password }`. Exactly one active membership → returns a JWT + `MustChangePassword`, unchanged from before. More than one active membership → returns `{ requiresBusinessSelection: true, preAuthToken, memberships[] }` instead, no usable token yet. Zero active memberships → `401`, identical to bad credentials. A locked identity → the same `401`, even with the correct password — see "Account lockout" |
| POST | `/api/auth/select-business` | `{ preAuthToken, businessId }`. Completes a login that returned `requiresBusinessSelection: true` — re-validates the membership server-side, then returns the normal JWT response |
| POST | `/api/auth/switch-business` | Requires a valid JWT. `{ businessId }`. Re-validates the caller's identity holds an `Active` membership in the target business (`404` otherwise — never trusts the client-supplied id), then issues a brand-new JWT scoped to it. The previous token is not revoked |
| POST | `/api/auth/businesses` | Requires a valid JWT ("Add a business"). Creates a new Business + an Owner membership for the caller's existing identity (no new identity/password), then behaves like `switch-business` into it |
| GET | `/api/auth/memberships` | Requires a valid JWT. Returns the caller's own active memberships (`businessId`, `businessName`, `role`) — lets the frontend's business switcher do a real lazy fetch on open, rather than relying only on whatever `memberships` list a prior multi-membership login happened to return in this session |
| POST | `/api/auth/forgot-password` | Triggers reset email via `IEmailSender` |
| POST | `/api/auth/reset-password` | Consumes the reset token, sets new password. On success, also clears the failed-attempt count and any lockout |
| POST | `/api/auth/change-password` | Requires a valid JWT. Takes `{ newPassword }` — no `currentPassword` required, since the caller already holds a valid JWT issued at the moment they authenticated with the temp password; clears `MustChangePassword` on the caller's identity (not any one membership — see "Multi-business membership"). See "Forced password change" below |

**JWT claims, worked example:** a token issued for a person who is Owner of Business A and also Staff of Business B always carries exactly one `businessId` + one `role` claim — whichever business the token was issued for:
```json
// token issued via login or select-business for Business A
{ "sub": "4f1e...", "businessId": "a3c9...", "role": "Owner", "email": "sam@example.com", "jti": "..." }
// after switch-business to Business B — a brand-new token, not a mutation of the one above
{ "sub": "4f1e...", "businessId": "f02b...", "role": "Staff", "email": "sam@example.com", "jti": "..." }
```
`sub` is the person's identity id and never changes across a switch; `businessId`/`role` always describe exactly the one business this particular token is scoped to. There is no claim listing all of a person's memberships — that list is only ever returned in the `select-business`/login-selection response body and the explicit switch-business UI's own lookup, never baked into a bearer token.

### Business
| Method | Route | Notes |
|---|---|---|
| GET | `/api/business` | Returns the caller's current business profile (`Id, Name, Email, PaymentDetails`) — any authenticated user, no role restriction (same any-authenticated-user precedent as `GET /api/users`) |
| PUT | `/api/business/payment-details` | `{ paymentDetails }` (nullable string). Updates `Business.PaymentDetails` for the caller's business — any authenticated user (Owner or Staff), no `RequireRole` guard. A singular, non-plural route (`/api/business`, not `/api/businesses`) since a token is always scoped to exactly one business, matching the existing singular `Dashboard` pattern rather than introducing a separate `BusinessSettings` concept for what is currently a single field |

### Users (team management — Owner only except where noted)
| Method | Route | Notes |
|---|---|---|
| GET | `/api/users` | List users in the caller's business — any authenticated user (the frontend hides the Users nav tab/page from non-Owners, but this endpoint itself stays open to any authenticated user — a deliberate UI-only restriction, not a backend one) |
| POST | `/api/users` | Owner creates a Staff user (emails a temp password) |
| DELETE | `/api/users/{id}` | Owner deactivates a Staff user — calls `User.TransitionTo(UserStatus.Deactivated)`, blocking future logins. An Owner cannot deactivate their own account — rejected with `400`. Note: this does not revoke a JWT already issued to the deactivated user — see `requirements.md`'s Auth row for this accepted limitation |
| POST | `/api/users/{id}/reactivate` | Owner reactivates a previously deactivated Staff user — calls `User.TransitionTo(UserStatus.Active)`, restoring their ability to log in |

### Clients
| Method | Route | Notes |
|---|---|---|
| GET | `/api/clients` | List, with `?search=&pageNumber=&pageSize=` |
| GET | `/api/clients/{id}` | Single client |
| POST | `/api/clients` | Create |
| PUT | `/api/clients/{id}` | Update |
| DELETE | `/api/clients/{id}` | Removes the client — calls `Client.TransitionTo(ClientStatus.Removed)`, not a hard delete. Keeping `DELETE` as the verb matches Invoice's existing archive-via-`DELETE` pattern, even though neither is a literal hard delete |

### Invoices
| Method | Route | Notes |
|---|---|---|
| GET | `/api/invoices` | List, with `?status=&clientId=&dateFrom=&dateTo=&pageNumber=&pageSize=` |
| GET | `/api/invoices/{id}` | Single invoice incl. line items and payments (list responses carry `amountPaid`/`balanceDue` but no `payments`) |
| POST | `/api/invoices` | Create (always starts as `Draft`, with line items). `IssueDate` is not part of the create payload — it doesn't exist yet |
| PUT | `/api/invoices/{id}` | Update — only while `Draft`. Once sent, line items/due date/client are locked (mirrors a real invoice being a fixed record once issued); changes after sending mean `Cancel` + create a new one |
| POST | `/api/invoices/{id}/send` | `Draft → Unpaid`; sets `IssueDate = now` server-side (immutable from this point on). Also attempts to email the client the invoice PDF + details. The status transition always succeeds independently of email outcome — response is `SendInvoiceResult` reporting `EmailDelivery.Status` (`Sent`/`Failed`) separately from the (unconditional, given valid input) status change |
| POST | `/api/invoices/{id}/resend-email` | Re-sends the invoice PDF + details email, no status transition. Valid for any status except `Draft` (`400` otherwise). Response is `ResendInvoiceEmailResult` reporting only the email delivery outcome |
| POST | `/api/invoices/{id}/mark-paid` | `Unpaid/PartiallyPaid/Overdue → Paid`; records a payment for the whole balance due (none if the balance is zero); `400` if archived |
| POST | `/api/invoices/{id}/payments` | `{ amount, paidAt, method?, reference?, idempotencyKey }`. Any member. Allowed for `Unpaid`, `PartiallyPaid`, `Overdue`. Returns the invoice; `400` if archived. A repeated key with the same amount and `paidAt` records nothing and returns the current invoice; with a different amount or `paidAt`, `409` |
| POST | `/api/invoices/{id}/payments/{paymentId}/void` | `{ reason }` (required). Owner only (`403` for Staff); `404` cross-tenant; `400` if already voided or the invoice is archived. Returns the invoice |
| POST | `/api/invoices/{id}/cancel` | `Draft/Unpaid/Overdue → Cancelled`; `400` while non-voided payments exist |
| DELETE | `/api/invoices/{id}` | Archives (sets `ArchivedAt`) |
| GET | `/api/invoices/{id}/pdf` | Generates and streams back the invoice PDF |

Every route above that writes an existing invoice (`PUT`, `send`, `mark-paid`, `payments`, `void`, `cancel`, `DELETE`) returns `409 Conflict` when it loses a concurrent-write conflict — see "Optimistic concurrency on `Invoice`" below.

### Notifications
| Method | Route | Notes |
|---|---|---|
| GET | `/api/notifications` | List, with optional `?invoiceId=` |

### Dashboard
| Method | Route | Notes |
|---|---|---|
| GET | `/api/dashboard/summary` | Outstanding total (sum of balance due over `Unpaid`, `PartiallyPaid`, `Overdue`; archived excluded), overdue count, counts by status (incl. `PartiallyPaid`) |

## API implementation notes

**Date/time handling (UTC):** every `DateTime` value exchanged with the API — in request bodies and in query parameters (e.g. `ListInvoices`'s `dateFrom`/`dateTo`) — must represent a true UTC instant. Where an incoming value carries an explicit UTC offset (anything other than `Z`), the API must convert it to UTC via `ToUniversalTime()`, not merely relabel its `Kind` as `Utc` via `SpecifyKind` — relabeling without converting silently shifts the represented instant whenever the offset is non-zero. This applies equally to the JSON converter used for request/response bodies (`UtcDateTimeJsonConverter`) and to query-string date binding (e.g. in `ListInvoicesQueryHandler`).

**List DTO shape — denormalized display fields:** `GET /api/invoices` and `GET /api/notifications` must return list DTOs that already include the fields the UI needs per row — client name on the invoice list DTO, invoice number on the notification list DTO — rather than only IDs that would force the frontend to fetch each related entity separately per row.

**PDF generation — single query:** `GET /api/invoices/{id}/pdf` should assemble the invoice (with line items), client, and business data needed for the template via one query with the necessary joins/projections (scoped by the current business), not three sequential round trips — the business lookup in particular has no dependency on the invoice query's result and shouldn't wait on it.

**Security hardening (startup guard, rate limiting, HSTS):** three operational hardening measures, added following an external code review, sit in `Program.cs` alongside the pipeline above. (1) A startup guard (`JwtSecretGuard`) refuses to let the app start in any non-Development environment if the configured `Jwt:Secret` is missing or exactly matches the Development-only placeholder committed in `appsettings.Development.json` — otherwise every JWT in that environment would be signed with a secret that's public in this repo's history. (2) The brute-force-sensitive auth actions (`login`, `register`, `forgot-password`, `reset-password`, `change-password`) carry `[EnableRateLimiting("auth")]`, backed by a fixed-window limiter partitioned per client IP and configured via `RateLimiting:Auth:PermitLimit`/`WindowSeconds` — 10 requests/60 seconds in `appsettings.json`'s production default, rejecting the excess with a plain `429` (no queueing). This limit is per client IP; the per-identity limit is described under "Account lockout". `appsettings.Development.json` overrides this with a much higher limit so local dev and the integration test suite's many rapid register/login calls never trip it; the dedicated rate-limiter integration test builds its own short-lived `WithWebHostBuilder` host with a tiny limit instead of relying on that shared config. (3) `UseHsts()` runs before `UseHttpsRedirection()` whenever the environment isn't Development, matching ASP.NET Core's documented ordering. Behind a reverse proxy, the client IP and protocol these measures rely on come from forwarded headers — see "Running multiple API instances and behind a proxy" below.

## Account lockout

Implements `requirements.md`'s "Account lockout". It uses ASP.NET Core Identity's existing `AspNetUsers` columns (`AccessFailedCount`, `LockoutEnd`, `LockoutEnabled`); no column is added. Everything stays in Infrastructure behind `IIdentityService`: its contract, `LoginCommandHandler`, the API surface and the frontend do not change. Because the state is in PostgreSQL, it is shared by all API instances and survives restarts.

**Options** (set in `AddIdentity`, fixed rather than configurable): `Lockout.MaxFailedAccessAttempts = 5`, `Lockout.DefaultLockoutTimeSpan = 15 minutes`, `Lockout.AllowedForNewUsers = true`.

**Migration:** a data-only EF Core migration sets `LockoutEnabled = true` on every existing identity where it is not already true.

**Do not use `UserManager.AccessFailedAsync` to count failures.** It reads the count, increments it in memory and saves under the `ConcurrencyStamp` check, so of several parallel failures all but one can return a concurrency failure and go uncounted. `CheckPasswordAsync` alone, which login used before this feature, does no lockout handling at all. Instead, an `ILoginAttemptStore` (Infrastructure) makes each change in a single SQL `UPDATE`, so PostgreSQL's row lock serializes concurrent writers:

| Operation | Applies when | Effect |
|---|---|---|
| Record a failure | lockout enabled and not currently locked | `AccessFailedCount + 1`; if that reaches 5, set `LockoutEnd = now + 15 minutes` and reset the count to 0 |
| Clear on accepted password | not currently locked | count to 0, `LockoutEnd` to null; reports whether a row was updated |
| Clear on password reset | always | count to 0, `LockoutEnd` to null |

"Currently locked" means `LockoutEnd` is later than now. Each statement that changes a row also writes a new `ConcurrencyStamp`, so a stale `UserManager` update of the same identity fails instead of overwriting the count or lockout.

**`ValidateCredentialsAsync`** returns null (which `LoginCommandHandler` already turns into the generic `401`) or the identity:
1. Find the identity by email. None → null, as before.
2. Read whether it is locked, then verify the password with `CheckPasswordAsync`. The password is verified even when locked, so that a locked account does not respond noticeably faster than a wrong password.
3. Locked → null, with nothing recorded.
4. Wrong password → record a failure, return null.
5. Correct password → clear on accepted password. If no row was updated, a concurrent attempt locked the identity after step 2: return null. Otherwise return the identity.

The count is cleared once the password is accepted, including when the login then continues to business selection or is rejected for having no active membership.

**`ResetPasswordAsync`:** after `UserManager.ResetPasswordAsync` succeeds, clear on password reset. A failed reset changes nothing.

**Unaffected:** `select-business` (including with a `preAuthToken` issued before the lockout), `switch-business`, `change-password` and already-issued JWTs do not check lockout. The per-IP `auth` rate limiter stays as described under "Security hardening".

**Known limits:**
- Someone who knows an email address can deliberately lock that account; a password reset unlocks it.
- Attempts already being verified in parallel when the fifth failure is recorded can still test a password. A correct one is rejected by step 5 if the lockout has been written by then, but the lockout is not a strict cap of 5 guesses under heavy parallelism.

## Partial payments

Implements `requirements.md`'s "Partial payments".

**Data model.** `Payment`: `Id, BusinessId, InvoiceId, Amount (numeric(18,2)), PaidAt (date), Method (nullable, max 50), Reference (nullable, max 200), IdempotencyKey (uuid), RecordedByUserId (nullable), CreatedAt, VoidedAt (nullable), VoidedByUserId (nullable), VoidReason (nullable, max 500)`. It is tenant-scoped and is never deleted. `Invoice.AmountPaid` (`numeric(18,2)`, non-null, default 0) is a stored sum of the non-voided payments. `PaidAt` is a calendar date (`yyyy-MM-dd` in JSON), not an instant, so the UTC `DateTime` conversion rules above do not apply to it.

**One transaction, one concurrency token.** Each handler loads the invoice (`BusinessId`-scoped, shared lookup helper) with its payments, adds or voids the payment, updates `AmountPaid`, `LastModifiedDate` and, where needed, the status, then saves once. The invoice row is therefore always written, so the `xmin` check protects the balance: of two concurrent writers, the loser applies nothing and gets `409`. A violation of the `(InvoiceId, IdempotencyKey)` unique index by a concurrent duplicate request is also returned as `409`; repeating the request then returns the current invoice.

**`RecordPaymentCommandHandler`**, in this order:
1. Load the invoice (`404` if not the caller's business).
2. If a payment with this `IdempotencyKey` exists for the invoice (voided or not): when its `Amount` and `PaidAt` equal the request's, return the current invoice and change nothing; otherwise return `409` (`ConflictException`, with a `title` saying the key was already used for a different payment). `method` and `reference` are not compared. This check comes before the archived, status and balance checks, so a retry of the payment that settled the invoice succeeds.
3. Reject with `400` unless the invoice is not archived, the status is `Unpaid`, `PartiallyPaid` or `Overdue`, and `amount <= Total − AmountPaid` (stored values).
4. Add the payment (`BusinessId` and `RecordedByUserId` from `ICurrentUserService`) and increase `AmountPaid`.
5. Zero balance: `TransitionTo(Paid)`. Otherwise `TransitionTo(PartiallyPaid)` only if the status is `Unpaid`.

`RecordPaymentCommandValidator`: `amount > 0` with at most 2 decimal places; `paidAt` present and no later than the current UTC date plus one day (no lower bound); `idempotencyKey` a non-empty GUID; `method` at most 50 and `reference` at most 200 characters. The one-day allowance covers users ahead of UTC. The client generates one GUID key per payment the user intends to record and reuses it when retrying that submission.

**`VoidPaymentCommandHandler`.** The endpoint carries `[Authorize(Roles = "Owner")]`. Load the invoice and the payment belonging to it (`404` otherwise); `400` if the invoice is archived or the payment is already voided. Set the `Void...` fields, reduce `AmountPaid`. An `Overdue` invoice stays `Overdue` (there is no `Overdue → Unpaid/PartiallyPaid` transition). For a `Paid` or `PartiallyPaid` invoice, work out the target status: `Overdue` if `DueDate` is before 00:00 UTC today, else `PartiallyPaid` if `AmountPaid > 0`, else `Unpaid`. Call `TransitionTo` only if the target differs from the current status. The handler writes no `OutboxMessage`, so no automatic reminder follows. The cutoff is the same one the scanner uses; keep it in one place. `VoidPaymentCommandValidator`: `reason` not empty and at most 500 characters.

**`MarkInvoicePaidCommandHandler`.** Requires a non-archived invoice in `Unpaid`, `PartiallyPaid` or `Overdue` (`400` otherwise). If the balance is above zero, add a payment for it (`PaidAt` = current UTC date, `Method` and `Reference` null, server-generated `IdempotencyKey`, `RecordedByUserId` = caller) and set `AmountPaid = Total`. Then `TransitionTo(Paid)`. The route and response are unchanged.

**DTO.** Every invoice response carries `amountPaid` and `balanceDue` (`Total − AmountPaid`), including `GET /api/invoices`. Single-invoice responses also carry `payments`, voided ones included; list responses do not, and the list query does not load payments. Each item is `{ id, amount, paidAt, method, reference, createdAt, voidedAt, voidReason }`; user ids, `IdempotencyKey` and `BusinessId` are not exposed.

**Totals rounding.** `InvoiceTotalsCalculator` rounds with `MidpointRounding.AwayFromZero` to 2 decimals at each step: each `LineTotal`; `Subtotal` as the sum of the rounded line totals; `TaxAmount = round(Subtotal × TaxRate)`; `Total = Subtotal + TaxAmount`. Returned values therefore match the stored ones. Balance checks use the stored values. Existing invoices are not recalculated.

**PDF and email.** While `AmountPaid > 0`, `QuestPdfInvoiceGenerator` shows "Amount paid" and "Balance due" under the total, and `InvoiceEmailContentBuilder` replaces the `Amount due:` line with `Total:`, `Amount paid:` and `Balance due:` lines. While `AmountPaid = 0`, both are unchanged. The PDF does not list individual payments.

**Migration.** Adds the `Payments` table and `Invoices.AmountPaid`, and replaces the scanner's partial index. For every `Paid` invoice with `Total > 0` (archived ones included) it inserts one payment: `Amount = Total`, `PaidAt` = the date of the invoice's `LastModifiedDate` (the closest available record of when it was paid), `Method` null, `Reference = "Recorded before payment tracking"`, a generated `IdempotencyKey`, `RecordedByUserId` null; and sets `AmountPaid = Total`.

## Input precision and totals

Implements `requirements.md`'s "Invoice amounts and precision".

**Storage.** `InvoiceLineItems.Quantity` and `UnitPrice` stay `numeric(18,2)`. `Invoices.TaxRate` is widened from `numeric(5,4)` to `numeric(7,6)`, so a percentage with 4 decimals (a fraction with 6) is stored exactly. An EF Core migration changes only the column type; it updates no value and recalculates no total.

**API validation.** `InvoiceLineItemRequestValidator` (used by create and update) rejects a `Quantity` or `UnitPrice` for which `value != Math.Round(value, 2)`. `CreateInvoiceCommandValidator` and `UpdateInvoiceCommandValidator` reject a `TaxRate` for which `value != Math.Round(value, 6)`, in addition to the existing 0 to 1 range; the two share this rule through `RuleBuilderExtensions`. Failures use the existing validation error shape, keyed `TaxRate`, `LineItems[i].Quantity` and `LineItems[i].UnitPrice`. Because no accepted value is rounded on save, the handlers compute totals from exactly the values that are stored.

**Maximum values.** All maximums are inclusive: `Quantity` 1,000,000; `UnitPrice` 1,000,000,000; invoice `Total` (including tax) 999,999,999,999.99. `InvoiceLineItemRequestValidator` enforces the two field maximums. `CreateInvoiceCommandValidator` and `UpdateInvoiceCommandValidator` enforce the total maximum through one shared rule in `RuleBuilderExtensions`, computing the total with `InvoiceTotalsCalculator` so that it equals the value that would be stored. The total rule runs only when every line item and the tax rate have passed their own range checks; otherwise multiplying unbounded values could throw `OverflowException` and return `500`. Field failures are keyed `LineItems[i].Quantity` and `LineItems[i].UnitPrice`; the total failure is keyed `LineItems`. Both use the existing validation error shape with `400`. No column type changes, no migration is needed for these maximums, and no existing row is updated. The maximums apply only to create and update requests, not to reading or acting on existing invoices.

**Form.** `invoiceSchema` applies the same limits to the parsed numbers (`quantity` and `unitPrice` at most 2 decimals, `taxRatePercent` at most 4), counted without floating-point arithmetic such as `x * 100 % 1`. It also applies the same maximums: `quantity` and `unitPrice` errors appear on their fields, and a total above the maximum, computed with `calculateInvoiceTotals`, shows one error with the line items and totals. Either blocks submission.

**Percentage and fraction.** Plain `percent / 100` can produce a value with more than 6 decimals, which the API would now reject. One shared helper converts in each direction: to the fraction, `Math.round(percent * 10000) / 1000000`; to the percentage, `Math.round(fraction * 1000000) / 10000`. The submitted `taxRate` and the totals preview (`calculateInvoiceTotals`) use the same converted value. The edit form's pre-fill uses the second conversion.

**Display.** The invoice detail page and `QuestPdfInvoiceGenerator` show the tax percentage with up to 4 decimals, without trailing zeros (the PDF format `0.####`).

## Optimistic concurrency on `Invoice`

`Invoice` uses PostgreSQL's `xmin` system column as its EF Core concurrency token. PostgreSQL changes `xmin` whenever the row is updated, so no data column is added. Each save of an existing invoice succeeds only if the row's `xmin` still matches the value read; otherwise EF Core raises `DbUpdateConcurrencyException`. This enforces `requirements.md`'s "Concurrent changes to an invoice".

- **Writes covered:** `UpdateInvoiceCommandHandler`, `SendInvoiceCommandHandler`, `MarkInvoicePaidCommandHandler`, `RecordPaymentCommandHandler`, `VoidPaymentCommandHandler`, `CancelInvoiceCommandHandler`, `ArchiveInvoiceCommandHandler`, and `OverdueInvoiceScannerService`.
- **All or nothing:** the invoice row update and every related change (e.g. `UpdateInvoice`'s line-item removal and insertion) are committed in one transaction, so a conflict leaves all of them unapplied. Line items carry no token of their own.
- **API response:** a conflict on any of the seven API writes returns `409 Conflict` with the existing error body shape, `{ title }`. The `title` is human-readable and tells the user the invoice was changed and to review it and retry. The translation lives in one place (the API's exception-handling middleware), not in each handler. The server does not retry these requests.
- **Send:** the conflict surfaces on the status-transition save, before the PDF is generated, so a losing Send creates no `Notification` row and sends no email.
- **Scanner:** locks the invoices it claims (`FOR UPDATE SKIP LOCKED`) and keeps the `xmin` check with bounded retry — see "`OverdueInvoiceScannerService`" below. An API write to an invoice the scanner has locked waits for the scanner's batch to commit, then fails the `xmin` check and returns `409`.
- **Limit of the check:** it covers the interval between the server's own read and save within one request or scan pass. The client supplies no version, so an edit form opened before another user's already-saved change is not detected (out of scope — see `requirements.md`). A request that reads the invoice after the other change was saved is not a conflict; the existing rules (status transitions, Draft-only edit lock) apply to it.

## Kafka: overdue-notification pipeline

Four hosted (`BackgroundService`) pipeline components, all running inside `InvoiceTracker.Api` (no separate deployable project) — each communicates with the others only via the database or the Kafka topic, never by direct method call, so they could be split into independent processes later with no code change beyond deployment config. A fifth hosted service creates the topic at startup (see "Kafka topic configuration" below). Every component is safe to run in more than one API instance at once.

### 1. `OverdueInvoiceScannerService` — flags overdue invoices, writes an outbox entry

Runs on an interval (e.g. every 15 minutes). A pass works through the eligible invoices in batches of up to 100. Each batch uses a fresh scope and a **single database transaction**:
1. Claim up to 100 rows of `Invoices WHERE Status IN (Unpaid, PartiallyPaid) AND DueDate < startOfTodayUtc AND ArchivedAt IS NULL` with `FOR UPDATE SKIP LOCKED`, where `startOfTodayUtc` is 00:00 UTC on the current UTC date
2. For each claimed invoice: flip `Status → Overdue` and insert an `OutboxMessage` row for it
3. Save and commit, which releases the row locks

The pass repeats until a claim returns no rows.

**Claim:** exposed as a method on `IApplicationDbContext` (as the reminder claim is), so no PostgreSQL-specific SQL leaks into the scanner. It runs inside the batch's transaction and returns tracked entities. Implementation constraints:
- The raw query must select the `xmin` system column as well as the data columns (`SELECT *` omits it), so the concurrency token is populated.
- The whole query, including `LIMIT` and `FOR UPDATE SKIP LOCKED`, is written in the SQL; no LINQ operator is composed over it.
- The `Status IN ('Unpaid', 'PartiallyPaid')` and `ArchivedAt IS NULL` conditions are written as SQL literals, not parameters, so the planner can use the partial index (see "Indexing" above).

**Multiple instances:** a row claimed by one instance is skipped, not waited on, by another, and no longer matches once committed as `Overdue`. Two instances therefore never flag the same invoice or queue two events for one transition. A row locked by any other open transaction is also skipped, and is picked up by a later pass if still eligible.

**Overdue cutoff:** the comparison is against the start of the current UTC day, not the current instant, so an invoice is never flagged on its due date. An invoice due today becomes eligible from 00:00 UTC the following day and is picked up by the next scan. Dates are evaluated in UTC; per-business time zones are not supported (see `requirements.md`'s "Overdue eligibility").

Using the transactional outbox pattern here (rather than publishing to Kafka directly from the scanner) means the "this invoice is now overdue" fact and "an event needs to be published for it" fact are committed atomically. If the process crashes right after, nothing is lost — the outbox row is already durably recorded and will be picked up on the next relay pass, even though the invoice itself won't be re-selected by the scanner's query (it's no longer freshly overdue, but its outbox row is still unprocessed).

**Concurrency conflicts:** the row locks stop other writers from changing a claimed invoice until the batch commits (their write waits, then returns `409` — see "Optimistic concurrency on `Invoice`" above), so a scanner save is not expected to conflict. The `xmin` check and retry remain as a safeguard: if a save does conflict, the scanner never overwrites the newer state with `Overdue`.
- The whole batch rolls back: none of its status changes or `OutboxMessage` rows are committed, including those for invoices that did not conflict. Batches already committed in the same pass stay committed.
- The scanner then re-runs the batch from the claim, in a new transaction with no tracked entities or pending outbox rows carried over from the failed attempt. An invoice that is no longer eligible is therefore not claimed.
- Retries of a batch are bounded by a small fixed limit. Once it is reached, the scanner ends the pass and leaves the remaining work to the next scheduled pass.

**OutboxMessage entity**: `Id, Type, Payload (JSON), OccurredAt, ProcessedAt (nullable), AttemptCount, NextAttemptAt (nullable)`. `AttemptCount` (`int`, non-null, default 0) counts failed publish attempts. `NextAttemptAt` is the earliest time of the next attempt; null means eligible now. The migration adds both, so existing unprocessed rows are eligible immediately.

### 2. `OutboxRelayService` — publishes outbox entries to Kafka

Runs on a short interval (e.g. every 10-30 seconds), once the topic is ready (see "Kafka topic configuration" below). Each tick works through the eligible rows in batches of up to 20. Each batch uses a fresh scope and a **single database transaction**:
1. Claim up to 20 rows of `OutboxMessage WHERE ProcessedAt IS NULL AND (NextAttemptAt IS NULL OR NextAttemptAt <= now)`, oldest `OccurredAt` first, with `FOR UPDATE SKIP LOCKED` (a method on `IApplicationDbContext`)
2. For each: publish `Payload` via `IEventPublisher` to the topic named by `Kafka:OverdueTopic` (default `invoice-overdue`) — the same setting the provisioner and consumer use, never a hardcoded name
3. On successful publish, set `ProcessedAt = now`; on failure, schedule a retry (below)
4. Commit

The tick repeats until a claim returns no rows, or stops after 3 consecutive publish failures.

**Failures and backoff:** a failed publish leaves `ProcessedAt` null, increments `AttemptCount` and sets `NextAttemptAt = now + min(15 s × 2^(AttemptCount − 1), 1 h)`, where `now` is the time of the failure and `AttemptCount` is the incremented value: 15 s, 30 s, 1 min, 2 min, 4 min, 8 min, 16 min, 32 min, then 1 h for every later failure. The delay calculation must not overflow for a large `AttemptCount`. There is no attempt limit: a row is never abandoned. A row waiting for its next attempt is not claimed, so a failing row does not block others.

**Stopping:** the count of consecutive failures runs across the batches of one tick, and a success resets it. At 3, the relay attempts no further rows in that tick. It still commits the current batch, so successes stay marked, failures keep their new schedule, and unattempted rows are released unchanged.

**Producer configuration (`KafkaEventPublisher`):** idempotence enabled (`EnableIdempotence = true`), `Acks = All`, `MessageTimeoutMs = 10000`. A publish that is not acknowledged within 10 seconds counts as a failure.

**Delivery guarantee:** at-least-once. Row locks stop two instances publishing the same row at the same time, but if a process stops (or the commit fails) after publishing and before committing, every row published in that batch is published again (and that batch's `AttemptCount` and `NextAttemptAt` changes are lost). The idempotent producer only removes duplicates caused by its own internal retries. The consumer's `SourceEventId` check handles redelivered events.

If Kafka is unavailable, rows are retried on the backoff schedule — the fact that the invoice went overdue is never lost, only the publish is delayed. After Kafka recovers, a row can wait up to its current delay (at most 1 hour) before it is published.

### 3. Event contract

- Topic: `invoice-overdue`
- Kafka message key: `InvoiceId` (keeps all events for one invoice on the same partition)
- Payload:
```json
{
  "eventId": "a3f1...",
  "eventType": "InvoiceOverdue",
  "occurredAt": "2026-10-19T09:00:00Z",
  "invoiceId": "b7e2...",
  "businessId": "c91a...",
  "invoiceNumber": "INV-0001",
  "clientId": "d44f...",
  "clientName": "Acme Co",
  "clientEmail": "billing@acme.co",
  "dueDate": "2026-10-12",
  "totalAmount": 1500.00
}
```

The payload itself stays exactly as above — lightweight, summary fields only, no line items. `PaymentDetails`, the PDF attachment and the client's current email address come from database lookups (by the consumer and dispatcher, below), not from new fields added to the event. `clientEmail` stays in the payload but is not used as the send address. This keeps the event contract decoupled from the email template: changing the reminder's wording, or what gets attached, never requires a payload schema change or coordination with the producer side (the scanner/relay).

### 4. `OverdueNotificationConsumer` — ingests events only

Kafka is not a retry mechanism for reminders. An uncommitted offset is not redelivered to a running consumer (its read position has already moved on; it returns to the committed offset only after a restart or partition reassignment), and committing a later message on the same partition commits past the earlier one. So the consumer only records what must be sent, and `OverdueReminderDispatcher` (below) owns delivery and retry. The consumer never calls `IInvoicePdfService` or `IEmailSender`.

Subscribed to `invoice-overdue` once the topic is ready (see "Kafka topic configuration" below), with auto-commit disabled. Instances share one consumer group, so the topic's partitions are divided between them. For each message:

1. Deserialize the event. **Unparseable:** log and commit the offset.
2. Look up a `Notification` by `SourceEventId` = the event's `eventId`. **Exists, in any status:** nothing to do; commit.
3. Look up the invoice's `Status`, `ArchivedAt` and `PaymentDetails`, scoped by the event's `invoiceId` and `businessId`:

| Invoice | Row inserted | Offset |
|---|---|---|
| Found, `Overdue`, `ArchivedAt` null (still owed) | `NotificationType = OverdueReminder`, `Status = Pending`, `Channel = "Email"`, `Message` = initial reminder body built now (the dispatcher rebuilds it), `AttemptCount = 0`, `NextAttemptAt = now`, `LockedUntil = null` | Commit after the insert is saved |
| Found, not `Overdue` or `ArchivedAt` set (not owed) | None | Commit |
| Not found | As for "still owed", but `Status = Failed` and `NextAttemptAt = null` (never retried) | Commit after the insert is saved |

4. **Unique violation on `SourceEventId`** (another consumer inserted the same event first): nothing to do; commit.
5. **Any other failure while ingesting** (e.g. database unavailable): do not commit; seek the consumer back to this message's offset and retry after 5 seconds. The loop does not move on to a later offset on that partition first, so the event is never skipped.

### 5. `OverdueReminderDispatcher` — sends reminders, with retry

A `BackgroundService` that polls on a configurable interval (`Reminders:DispatchIntervalSeconds`, default 15). It handles only `NotificationType = OverdueReminder`; `InvoiceSent` rows are never selected or changed.

**Claim.** A row is eligible when all of these hold:

- `NotificationType = OverdueReminder`
- `Status` is `Pending` or `Failed`
- `NextAttemptAt` is not null and `<= now`
- `LockedUntil` is null or `< now`
- `AttemptCount < 5`

Claiming sets `Status = Pending`, `LockedUntil = now + 5 minutes` and `AttemptCount + 1`, and leaves `NextAttemptAt` unchanged, so that a crashed attempt becomes eligible again when its lease expires. Selecting and claiming is atomic: two instances never claim the same row in the same claim. Use `FOR UPDATE SKIP LOCKED` (or an equivalent) exposed through a method on `IApplicationDbContext`, so no PostgreSQL-specific SQL leaks into the dispatcher. The claim is **committed before** anything is sent, preserving Pending-before-send. A claim should take no more rows than can be attempted within the lease.

**Send.** For each claimed row:

1. Check the invoice is still owed (found, `Overdue`, `ArchivedAt` null), scoped by the invoice's business. The event is no longer available here: the business is resolved from the row's `InvoiceId`. If not owed: `Status = Failed`, `NextAttemptAt = null`; no PDF, no email.
2. Generate the PDF with `IInvoicePdfService.GenerateAsync(invoiceId, businessId, ct)`.
3. Build the body from the invoice's current data (client name, invoice number, balance due, total and amount paid, due date, `PaymentDetails`) and save it to `Notification.Message` before sending, only if this attempt's claim is still current (`AttemptCount` unchanged and not `Sent`). Call `IEmailSender` with the client's **current** email address, subject `Invoice {number} is overdue`, that body, the PDF, and idempotency key `overdue-reminder/{SourceEventId}/{contentHash}`, where `contentHash` is a short hash of the recipient address and the balance due (formatted culture-invariantly with 2 decimals) used for this attempt. The body's balance and the key must come from the same read. The hash must be stable across processes and restarts (e.g. a truncated SHA-256, not `string.GetHashCode()`). Attempts to the same address for the same balance share a key; a corrected address or a changed balance gets a new key, so it does not block the retry.
4. Record the outcome and set `LockedUntil = null`. The write is conditional: it applies only if the row's `Status` is not `Sent` **and** its `AttemptCount` still equals the value set by this attempt's claim, checked atomically with the update. Otherwise nothing is written, so a slow attempt whose lease expired cannot overwrite a newer claim or a `Sent` result. This covers every outcome of an attempt, including "not owed" in step 1.

| Outcome | `Status` | `NextAttemptAt` |
|---|---|---|
| Accepted by the provider | `Sent` (`SentAt = now`) | null |
| Failure (including PDF generation, and Resend `409 concurrent_idempotent_requests`), attempts 1-4 | `Failed` | now + 1 min, 5 min, 30 min, 2 h after attempt 1, 2, 3, 4 |
| Failure, attempt 5 | `Failed` | null |
| Resend `409 invalid_idempotent_request` (key reused with a different payload) | `Failed`, logged | null, so no possible duplicate is sent |

**Expired final attempt.** A `Pending` `OverdueReminder` row whose lease has expired with `AttemptCount >= 5` (the process stopped during the fifth attempt) is set to `Failed` with `NextAttemptAt = null` and `LockedUntil = null`.

**Idempotency.** The `Pending` claim records intent before the send, but cannot by itself tell whether a crashed attempt reached the provider. Duplicate protection for retries is the Resend `Idempotency-Key`, which Resend keeps for 24 hours; the schedule above (under 3 hours in total) stays within that window while the dispatcher is running. After an outage longer than 24 hours a retry is not protected.

**Deterministic payload.** Resend compares the payload sent under a reused key, so it should be identical across attempts where practical: the body is built from the same template and data each time; the PDF must not embed anything that varies between renders — set `QuestPdfInvoiceGenerator`'s document metadata (creation and modification dates) to fixed values derived from the invoice rather than the current time. Line item ordering is unchanged. A change of recipient address or balance due produces a new key. Any other change to the payload between attempts with the same key (for example to the client's name or the payment details) may end in `409 invalid_idempotent_request`. A new key also means no duplicate protection against an earlier attempt that reached the provider without being recorded. The PDF is loaded separately from the body, so a payment recorded between the two reads can make them disagree for that attempt; this is accepted.

**Existing data.** The migration adds `AttemptCount` (`int`, non-null, default 0), `NextAttemptAt` (nullable) and `LockedUntil` (nullable) to `Notifications`. The same change makes `Notifications.Message` unbounded `text` (previously limited to 2000 characters): a reminder body that includes long `PaymentDetails` could otherwise fail to save, and ingest would retry that event forever. **Known limit:** existing `Pending` and `Failed` reminder rows are left as they are. They keep `NextAttemptAt = null`, are never retried automatically, and a redelivered event for them changes nothing. Manual Send/Resend is unchanged. No API route, DTO or UI change.

**Overdue reminder email content:** today's bare one-line message (`"Invoice {number} for {client} is overdue (due {date}, total {amount})."`, no greeting, no attachment) is replaced with a proper letter, structured the same way as the Send/Resend invoice email — greeting, body content, closing — but worded for an overdue reminder rather than "here's your invoice":

- Subject: `Invoice {number} is overdue`
- Body: `Dear {client},\n\nThis is a reminder that invoice {number} is now overdue.\n\nAmount due: {balanceDue}\nDue date: {date}\n\nPlease arrange payment as soon as possible. A copy of the invoice is attached for your reference.\n\nThank you.`
- Attachment: the invoice PDF generated by the dispatcher, same as the Send/Resend flow's `pdfAttachment`.
- While `AmountPaid > 0`, the `Amount due:` line is replaced by the `Total:`, `Amount paid:` and `Balance due:` lines (see "Partial payments").
- The consumer stores an initial body at ingest; the dispatcher builds the body again at each attempt and overwrites `Notification.Message`, which therefore records what was last sent (or last attempted). The subject is derived at send time.

Whether this is added as a new method on the existing `InvoiceEmailContentBuilder` (e.g. `BuildOverdueReminder(...)` alongside its Send/Resend method) or a small sibling builder is an implementation detail left to the developer's judgment — either way, the overdue and Send/Resend templates should stay visibly related (same greeting/closing conventions, same construction from Invoice+LineItems+Client+Business) so a future wording change to one doesn't quietly drift from the other.

### Kafka topic configuration

Single-broker KRaft mode (no Zookeeper container) given this runs on one small VM.

The application creates the `invoice-overdue` topic itself (name from `Kafka:OverdueTopic`) rather than relying on broker auto-creation. `KafkaTopicProvisioner`, a hosted service, runs at startup:

- Partition count: `Kafka:OverdueTopicPartitions` (default 3). Replication factor: 1.
- Topic missing: create it. A "topic already exists" response (another instance created it first) is success.
- Topic exists with fewer partitions than configured: increase them to the configured count. A failure caused by another instance having already done so is success.
- Topic exists with as many or more partitions: leave it unchanged (Kafka cannot reduce partitions).
- Kafka unavailable: log and retry every 5 seconds. Neither startup nor the HTTP API waits for it, and the failure never stops the host.

`OutboxRelayService` and `OverdueNotificationConsumer` do not produce or consume until provisioning has succeeded in their own process. They learn this from a shared in-process readiness signal, the one exception to the database-or-topic communication rule above. The scanner and dispatcher do not wait.

Increasing the partition count changes which partition a given `InvoiceId` maps to. This is harmless here: each event is handled independently and deduplicated by `SourceEventId`, and the consumer's `AutoOffsetReset = Earliest` reads new partitions from the start.

## Running multiple API instances and behind a proxy

Several API instances may run against one database and one Kafka broker. The scanner, relay, consumer and dispatcher are each safe to run concurrently (see the pipeline sections above). The live deployment remains a single instance and the Kubernetes manifests keep their current replica count.

**Data Protection keys:** ASP.NET Core Identity's password-reset tokens are protected with Data Protection keys. The keys are persisted in PostgreSQL (`Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`: `ApplicationDbContext` implements `IDataProtectionKeyContext`, adding a `DataProtectionKeys` table by migration) and the application name is fixed (`SetApplicationName("InvoiceTracker")`). A reset token issued by one instance is therefore accepted by another, and survives a restart or redeploy. **Known limit:** the keys are stored unencrypted at rest, so anyone able to read the database (or a backup of it) can read them. Reset tokens issued before this change become invalid when it is deployed.

**Forwarded headers:** `X-Forwarded-For` (client IP) and `X-Forwarded-Proto` (protocol) are honoured only when the request comes from a trusted network.

- Configuration: `ForwardedHeaders:KnownNetworks`, a list of CIDR ranges, empty by default.
- Empty: forwarded headers are ignored. The middleware must not be added with empty trust lists, because ASP.NET Core then accepts the headers from any sender.
- Non-empty: the configured ranges replace the framework's default trusted networks and proxies.
- The middleware runs before everything that reads the client IP or protocol, including HSTS, HTTPS redirection and rate limiting.
- `docker-compose.prod.yml` configures both private ranges Docker allocates networks from: `172.16.0.0/12` and `192.168.0.0/16`. The API publishes no host port there, so it is reachable only through Caddy.

**Known limit — auth rate limiting is per instance:** the limiter's counters are held in memory. With N instances behind a load balancer, one client IP can make up to N times the configured limit per window, and a restart resets the counters. There is no distributed limiter.

## Invoice send/resend email delivery

Unlike the overdue-reminder pipeline, invoice Send and Resend are **foreground, user-initiated actions**, so they skip the outbox+Kafka pattern and call `IEmailSender.SendAsync(...)` directly from the command handler — the same pattern already used by `ForgotPasswordCommandHandler`/`CreateStaffUserCommandHandler`. Outbox+Kafka's crash-safety machinery exists to make an *unattended background job* (the overdue scanner) safe; here, a failure surfaces synchronously to the user, who can just retry (via Resend), so the added complexity isn't justified. `InvoiceSent` rows keep `NextAttemptAt = null` and are never picked up by `OverdueReminderDispatcher`.

**`IEmailSender` interface change:**
```csharp
public interface IEmailSender
{
    // A failed send throws.
    Task SendAsync(string to, string subject, string body, IReadOnlyList<EmailAttachment> attachments, CancellationToken ct, string? idempotencyKey = null);
}

public record EmailAttachment(string FileName, byte[] Content, string ContentType);
```
Only `OverdueReminderDispatcher` passes `idempotencyKey`; `ResendEmailSender` sends it as the `Idempotency-Key` HTTP header, and `NoOpEmailSender` ignores it. A `409 invalid_idempotent_request` response must be distinguishable by the caller from other failures (e.g. a dedicated exception type), because the dispatcher does not retry it.
Existing callers with no attachment (`ForgotPasswordCommandHandler`, `CreateStaffUserCommandHandler`) pass `Array.Empty<EmailAttachment>()`. `ResendEmailSender` sends attachments as base64-encoded content in the same JSON payload as the rest of the message — simpler than a multipart upload; `NoOpEmailSender` logs each attachment's filename and byte count instead of sending; any test double implementing `IEmailSender` needs the new parameter.

**`IInvoicePdfService` (new, Application-layer):**
```csharp
public interface IInvoicePdfService
{
    Task<byte[]> GenerateAsync(Guid invoiceId, Guid businessId, CancellationToken ct);
}
```
Implemented in `Application/Common/Services/` (not Infrastructure — it only orchestrates `IApplicationDbContext` for the Invoice+LineItems+Client+Business assembly query and `IPdfGenerator` for rendering, both of which are already Application-layer-visible dependencies). `GetInvoicePdfQueryHandler`, `SendInvoiceCommandHandler`, `ResendInvoiceEmailCommandHandler`, and `OverdueReminderDispatcher` all depend on this instead of each assembling the query themselves.

**`SendInvoiceCommandHandler` sequence (replaces the plain status-flip):**
1. Load the invoice (`BusinessId`-scoped), require `Draft` (`400` otherwise), call `Invoice.TransitionTo(InvoiceStatus.Unpaid)` (sets `IssueDate = now` as already specified), save. This is the transition proper — if it fails (e.g. invoice not in `Draft`, or the save loses a concurrency conflict, which returns `409`), the whole command fails, and nothing below runs: no `Notification` row and no email.
2. Once committed, call `IInvoicePdfService.GenerateAsync(...)`.
3. Insert a `Notification` row (`Status = Pending`, `NotificationType = InvoiceSent`, `SourceEventId = Guid.NewGuid()`), then call `IEmailSender.SendAsync(client.Email, subject, bodyWithInvoiceDetails, [pdfAttachment], ct)`.
4. On success, update the row to `Sent`, `SentAt = now`; on failure (exception or non-success result), update to `Failed`. Either outcome is returned alongside the (already-committed) invoice — the email step never rolls back step 1.

Result shape:
```csharp
public record EmailDeliveryResult(string Status, Guid NotificationId); // "Sent" | "Failed"
public record SendInvoiceResult(InvoiceDto Invoice, EmailDeliveryResult EmailDelivery);
```

**`ResendInvoiceEmailCommandHandler` (new):**
1. Load the invoice (`BusinessId`-scoped, via the shared lookup helper). If `Status == Draft`, reject with `400` — nothing to resend yet.
2. Call `IInvoicePdfService.GenerateAsync(...)`.
3. Insert a new `Notification` row (`Pending`, `NotificationType = InvoiceSent`, fresh `SourceEventId`), call `IEmailSender.SendAsync(...)`, update to `Sent`/`Failed` — identical pattern to Send's steps 3-4, with no preceding status transition and no interaction with the Draft-only edit lock (resending never touches invoice content).

Result shape: `public record ResendInvoiceEmailResult(EmailDeliveryResult EmailDelivery);`

## Business payment details

**Migration:** adds two nullable string columns — `Businesses.PaymentDetails` and `Invoices.PaymentDetails`. No backfill needed; existing rows default to `null`, which renders as "nothing" everywhere this field is read (see below).

**`GetBusinessProfileQueryHandler` / `UpdatePaymentDetailsCommandHandler` (new, `Application/Business/`):** both resolve the target business as `ICurrentUserService.BusinessId`, never a client-supplied id — the same multi-tenancy rule as every other handler. `UpdatePaymentDetailsCommandHandler` takes `{ PaymentDetails: string? }` and writes it straight to `Business.PaymentDetails`; no FluentValidation rule beyond the nullable-string shape itself is needed, consistent with how `Invoice.Notes` also has no documented length/format constraint. Neither handler performs a role check (`Owner` vs `Staff`) — both are reachable by any authenticated member of the caller's business, per `requirements.md`'s "Business payment details" section and mirroring the existing `GET /api/users` any-authenticated-user precedent. `BusinessController` exposes these as `GET /api/business` and `PUT /api/business/payment-details` (see REST API routes above).

**`CreateInvoiceCommandHandler` — resolving `Invoice.PaymentDetails`:** when the create request includes an explicit `paymentDetails` override, that value is used as-is. Otherwise, the handler reads the caller's `Business.PaymentDetails` (same `BusinessId`-scoped lookup already used for every other business-scoped read) and copies its current value onto the new `Invoice.PaymentDetails` at the moment of creation — a one-time snapshot, not a live reference. A later change to `Business.PaymentDetails` never retroactively touches invoices already created, the same "fixed once set" treatment this document already applies to `Invoice.IssueDate` once an invoice is sent.

**`UpdateInvoiceCommandHandler` — editing `Invoice.PaymentDetails`:** treated exactly like the handler's other Draft-only-editable fields (line items, due date, client) — the existing Draft-only edit lock already documented for `PUT /api/invoices/{id}` applies unchanged: the field can be changed while the invoice is still `Draft`, and is rejected (along with the rest of the payload) once the invoice has moved past `Draft`. No special-casing is introduced for this field relative to the lock that already governs the rest of the invoice.

**`QuestPdfInvoiceGenerator` — rendering:** a new section is added near the bottom of the invoice template, after the line items/totals block, rendered only when `Invoice.PaymentDetails` is non-empty — a small "Payment Details" heading followed by the free-text value. When `Invoice.PaymentDetails` is null/empty, the section (heading included) is omitted entirely rather than rendered empty.

**`InvoiceEmailContentBuilder` — `Build(...)` and `BuildOverdueReminder(...)`:** both methods (Send/Resend's `Build(...)` and the overdue reminder's `BuildOverdueReminder(...)`, added alongside it per the "Overdue reminder email content" section above) append a payment-details line to the body — placed with the other invoice details, before the closing line — whenever the invoice's `PaymentDetails` is non-empty. When it's null/empty, neither method adds anything, so the body is byte-for-byte what it was before this feature. This applies the payment-details line to both email bodies, not just the PDF attachment, per `requirements.md`'s "Invoice email delivery" section.

## Forced password change for temp-password logins

A Staff user's temp password (created by `CreateStaffUserCommandHandler` — see `requirements.md`'s "Multi-user onboarding") must be changed before that user can use the rest of the system. This is a new, mid-session flow — distinct from the existing `forgot-password`/`reset-password` pair, which remains a pre-auth, reset-token-based flow for "I don't remember my password at all." The forced-change flow instead assumes the caller already holds a valid JWT and knows their current (temp) password.

**`MustChangePassword` (bool, default `false`) — new column on the identity (`ApplicationUser`), needs an EF Core migration.**
- Set `true` by `CreateStaffUserCommandHandler` at the same point it generates and emails the temp password.
- Cleared to `false` by the new `ChangePasswordCommandHandler` (below) on a successful change.

**`AuthResultDto` gains a `MustChangePassword` field:**
```csharp
public record AuthResultDto(
    string AccessToken,
    DateTime ExpiresAtUtc,
    Guid UserId,
    Guid BusinessId,
    string Email,
    string Role,
    bool MustChangePassword);
```
Returned by `POST /api/auth/login`. `RegisterCommandHandler` returns the same `AuthResultDto` shape (`register` creates the Owner and logs them in immediately) — `MustChangePassword` is always `false` there, since a newly-registered Owner chooses their own password at registration and never has a temp password.

**`ChangePasswordCommandHandler` (new, `Auth/Commands/ChangePassword/`):** takes only `{ newPassword }` from the authenticated caller (`ICurrentUserService` resolves the user, never a client-supplied id) — no `currentPassword` field, and no verification step against it. The caller already holds a valid JWT issued at the moment they authenticated with the temp password moments earlier, which is proof enough for this mid-session change; re-verifying the password they just logged in with adds no additional security.
1. Load the current user via `ICurrentUserService`.
2. Set the new password directly, without needing or verifying the old one: `UserManager.RemovePasswordAsync(user)` followed by `UserManager.AddPasswordAsync(user, newPassword)` (rather than `UserManager.ChangePasswordAsync`, which requires the old password).
3. On success, set `MustChangePassword = false`, save.

`ChangePasswordCommandValidator` applies the same shared `RuleBuilderExtensions.PasswordRules()` extension already used by `RegisterCommandValidator` and `ResetPasswordCommandValidator` (per this document's "shared rules across validators" convention above) — the password-strength policy is not re-implemented a third time.

No JWT re-issuance happens here and none is needed: the already-issued JWT remains valid and usable to call `change-password`, because `MustChangePassword` was never a JWT claim — it's response-body/DB state only, consistent with the project's existing minimal-JWT, no-refresh-token design (see `requirements.md`'s Auth row).

## Frontend architecture

**Stack:** React + TypeScript via Vite, React Router, **TanStack Query** for server state, **React Hook Form + Zod** for forms/validation, **Tailwind CSS + shadcn/ui** for styling/components.

```
frontend/
├── src/
│   ├── api/                        # typed fetch wrappers per resource — called by TanStack Query hooks, not by components directly
│   │   ├── client.ts                # base fetch wrapper — attaches JWT, handles 401 → logout
│   │   └── authApi.ts, clientsApi.ts, invoicesApi.ts, notificationsApi.ts, usersApi.ts, dashboardApi.ts, businessApi.ts
│   ├── types/                      # TS types mirroring backend DTOs
│   │   └── invoice.ts, client.ts, notification.ts, auth.ts, business.ts
│   ├── schemas/                    # Zod validation schemas, one per form — same shape as the backend's FluentValidation validators
│   │   └── invoiceSchema.ts, clientSchema.ts, authSchemas.ts
│   ├── hooks/                      # TanStack Query hooks per resource
│   │   └── useClients.ts (useClientsQuery, useCreateClientMutation, ...), useInvoices.ts, useNotifications.ts, useAuth.ts, useDashboard.ts, useBusiness.ts (useBusinessProfileQuery, useUpdatePaymentDetailsMutation — the mutation invalidates the `['business']` query key on success, the same invalidate-on-mutate pattern every other resource hook already follows)
│   ├── context/
│   │   └── AuthContext.tsx          # current user/business, login/logout, token storage
│   ├── routes/                     # page-level components
│   │   ├── LoginPage.tsx, RegisterPage.tsx, ForgotPasswordPage.tsx, ResetPasswordPage.tsx, ChangePasswordPage.tsx
│   │   ├── DashboardPage.tsx
│   │   ├── ClientsListPage.tsx, ClientDetailPage.tsx
│   │   ├── InvoicesListPage.tsx, InvoiceDetailPage.tsx, InvoiceFormPage.tsx  # create/edit, edit only while Draft
│   │   ├── NotificationsPage.tsx
│   │   ├── UsersPage.tsx            # Owner-only team management
│   │   └── SettingsPage.tsx         # business profile/payment-details settings — visible to all authenticated users, not role-filtered (unlike UsersPage)
│   ├── components/
│   │   ├── ui/                      # shadcn/ui primitives (Button, Table, Dialog, Badge, DropdownMenu, ...) — generated into the project and owned as source, not a node_modules dependency
│   │   ├── layout/                  # AppShell (nav/header), ProtectedRoute, Footer (new — simple support-contact line, "Need help? Contact support@..." with a `mailto:emiliochanderdutt9@gmail.com` link; rendered once at the root of `App.tsx`'s route tree rather than inside `AppShell`, so it shows on both the authenticated pages `AppShell` wraps (Dashboard/Clients/Invoices/Users/Notifications/Settings) and the standalone public auth pages (Login/Register/ForgotPassword/ResetPassword/ChangePassword) that currently render outside `AppShell` — never duplicated per-page)
│   │   ├── invoices/                # InvoiceStatusBadge, InvoiceLineItemsEditor, InvoiceFilters
│   │   ├── clients/                 # ClientForm
│   │   └── common/                  # DataTable, Pagination, ConfirmDialog
│   ├── App.tsx                      # route definitions
│   └── main.tsx                     # entry point, wraps App in QueryClientProvider + AuthContext
├── components.json                  # shadcn/ui config
├── tailwind.config.ts
├── public/
├── index.html
├── vite.config.ts
└── Dockerfile
```

**New route and nav entry for Settings:** `App.tsx` adds a `/settings` route, rendered inside `AppShell` like every other authenticated page, pointing at the new `SettingsPage.tsx`. `AppShell.tsx`'s `navItems` gains a corresponding "Settings" entry — unlike the "Users" entry, which `AppShell` filters out for non-Owner roles, the "Settings" entry is shown to every authenticated user regardless of role, matching the "any authenticated business member" access rule from `requirements.md`'s "Business payment details" section.

**Footer:** `App.tsx` renders the new `Footer.tsx` (see `components/layout/` above) once, outside/beneath whichever route tree is active, so it appears under both the `AppShell`-wrapped authenticated routes and the standalone public auth routes without being added to either layout individually.

**Auth transitions and the TanStack Query cache:** because multiple businesses' users can log into the same browser tab over time, `AuthContext.tsx`'s `logout()` — both the explicit user-initiated one and the automatic one triggered by `api/client.ts`'s `401` handler — and the completion of a new `login()` must call `queryClient.clear()` (before updating auth state on logout, after updating it on login) to wipe every cached query. Without this, a second business's user could briefly see the first business's cached invoices, clients, notifications, or dashboard summary rendered from stale cache before any refetch completes. This is a hard requirement, not an optimization: multi-tenant data must never persist across a user switch in the same browser tab.

**Business-selector and switcher UI:** when `login()`'s response has `requiresBusinessSelection: true`, `AuthContext.tsx` must not persist a token or user yet — it hands the `preAuthToken` + `memberships` list to a new `SelectBusinessPage.tsx`, which calls `authApi.selectBusiness(preAuthToken, businessId)` on selection; that call's success is treated exactly like a normal `login()` completion (persist token/user, `queryClient.clear()`). Separately, an authenticated person whose identity holds more than one active membership gets a "Switch business" affordance (e.g. in `AppShell`'s header, next to the current business name) that lists their other active memberships (fetched lazily, only when opened) and calls a new `switchBusiness(businessId)` on selection — which must run through the same state-update-plus-`queryClient.clear()` sequence as `login`/`logout`. The existing comment above ("because multiple businesses' users can log into the same browser tab over time") describes *different people* logging in sequentially in one tab; it is extended, not superseded, by this feature — there are now four auth-transition points that must each clear the cache: `login`, `logout`, `selectBusiness`, and `switchBusiness`.

**Forced password-change route guard:** when `login()` resolves with `mustChangePassword: true`, `AuthContext.tsx` routes the SPA to a new `ChangePasswordPage.tsx` and keeps it there — the inverse of the existing `ProtectedRoute` (`components/layout/ProtectedRoute.tsx`), which keeps unauthenticated users *out* of the app; this guard keeps an authenticated-but-not-yet-compliant user *out of everything else*, until the `POST /api/auth/change-password` call succeeds and clears the flag in client state, at which point normal routing resumes with no new login required.

**Mobile responsiveness:** the frontend supports exactly one responsive breakpoint, ~768px — below it, a mobile treatment applies; at and above it, the existing desktop layout is unchanged, with no dedicated intermediate tablet layout (tablet-width screens inherit the desktop layout as-is). `AppShell.tsx` collapses its header nav into a hamburger/drawer menu below the breakpoint, in place of the unconditional horizontal nav row it renders today. `DataTable.tsx` renders a card-per-row layout below the breakpoint instead of its current table layout; because `DataTable` is generic over column config, this isn't automatic from the existing column config alone — each calling page (`ClientsListPage`, `InvoicesListPage`, `UsersPage`, `NotificationsPage`) must additionally specify which fields surface in its card view. Forms and dialogs (`ClientForm`, the invoice line-item editor, `AddBusinessForm`, and other dialog-based forms) get a pass for input sizing and touch-target spacing (44×44px minimum) as part of the same effort, not deferred to a later one.

**Data-fetching pattern** — one hook file per resource wraps the matching `api/*.ts` functions in TanStack Query:

```ts
// hooks/useInvoices.ts
export function useInvoicesQuery(filters: InvoiceFilters) {
  return useQuery({ queryKey: ['invoices', filters], queryFn: () => invoicesApi.list(filters) });
}

export function useCreateInvoiceMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: invoicesApi.create,
    onSuccess: () => queryClient.invalidateQueries({ queryKey: ['invoices'] }),
  });
}
```

The example above shows only the `['invoices']` invalidation for brevity. In practice, **any mutation that changes an invoice's status, balance or existence** — create, send, mark-paid, record payment, void payment, cancel, and archive — must invalidate both `['invoices']`-prefixed keys **and** `['dashboard', 'summary']`, since every one of those transitions changes the dashboard's per-status counts and/or outstanding total.

Pages call these hooks directly (`const { data, isLoading } = useInvoicesQuery(filters)`) — no manual loading/error state, no manual refetch-after-mutation wiring.

**Payments UI:** `types/invoice.ts` adds `PartiallyPaid`, `amountPaid`, `balanceDue` and `payments` (present on single-invoice responses only). "Record payment", "Mark paid" and "Void" are hidden for an archived invoice, and "Cancel" is hidden while `amountPaid > 0`, wherever these actions appear. `InvoiceFilters` offers `PartiallyPaid`. `InvoiceStatusBadge` labels it "Partially paid" and also shows that badge, next to the status badge, whenever `0 < amountPaid < total` (including `Overdue`). `InvoiceDetailPage` shows amount paid, balance due and the payment history, a "Record payment" dialog (React Hook Form + Zod, matching the backend validator; one idempotency key per opened dialog, reused on retry) and "Mark paid" for `Unpaid`/`PartiallyPaid`/`Overdue`, and a "Void" action with a required reason for the Owner only. The record and void mutations invalidate the `['invoices']` keys and `['dashboard', 'summary']`.

**Conflict (`409`) handling:** when an invoice action (send, mark-paid, record payment, void payment, cancel, archive — from the detail page or the list) or an edit save returns `409`, the UI shows the response's `title` to the user and refetches the invoice, so the user reviews its current state before retrying. The refetch belongs in the invoice mutation hooks (invalidating the invoice's query keys on a `409`), the same place as the success invalidation above. The UI does not retry the request automatically.

**Rejected record-payment and mark-paid requests:** `useRecordPaymentMutation` and `useMarkInvoicePaidMutation` invalidate the `['invoices']` keys and `['dashboard', 'summary']` on every error, not only on `409`. On `400`, the "Record payment" dialog or the "Mark paid" confirmation stays open and the returned message is shown. The record dialog takes its balance, and builds its Zod schema, from the live invoice query, so it picks up the refetched balance while keeping the typed values and the same idempotency key (nothing was recorded). It stays open even if the refetched invoice can no longer take a payment; the user closes it. `409` keeps the behaviour above: the dialog closes and the message is shown on the page.

**Edit form after a `409`:** `InvoiceFormPage` holds a conflict state, set when the update mutation returns `409`. While it is set and the refetched invoice is `Draft`, the page shows the response's `title` with "Reload current invoice" and "Keep my changes", Save is disabled and the submit handler does nothing. Typed values are never replaced by the background refetch.

- "Reload current invoice" fetches the invoice again and, only if that succeeds, resets the form to the fetched values (so the form is no longer dirty) and clears the conflict state and error. If it fails, the form and the warning are unchanged.
- "Keep my changes" clears the conflict state and error and changes no value. The next Save is an ordinary `PUT` of the whole form, which the server accepts because it reads the current row.
- If the refetched invoice is not `Draft`, the existing read-only notice is shown instead.

No API change: the client still sends no invoice version (see "Optimistic concurrency on `Invoice`").

**Forms pattern** — a Zod schema defines both the TypeScript type and the validation rules, wired into React Hook Form via `zodResolver`:

```ts
// schemas/invoiceSchema.ts
export const invoiceSchema = z.object({
  clientId: z.string().uuid(),
  dueDate: z.coerce.date(),
  lineItems: z.array(z.object({ description: z.string().min(1), quantity: z.number().positive(), unitPrice: z.number().nonnegative() })).min(1),
});
export type InvoiceFormValues = z.infer<typeof invoiceSchema>;

// InvoiceFormPage.tsx
const form = useForm<InvoiceFormValues>({ resolver: zodResolver(invoiceSchema) });
```

The example is abbreviated. The real invoice schema also covers the tax rate, the decimal-place limits and the maximum values in "Input precision and totals".

## Test plan

### Backend unit tests (`InvoiceTracker.UnitTests` — xUnit, FluentAssertions, NSubstitute)

Pure domain/application logic, no database, no network:
- Status transitions — every valid transition listed under "Domain invariants" succeeds, every invalid one is rejected (e.g. `Paid→Cancelled`, `PartiallyPaid→Cancelled`, cancel with `AmountPaid > 0`, and any transition out of `Cancelled`) for `Invoice`; the same pattern for `Client` (`Active→Removed` succeeds, there is no reverse transition to test) and `User` (`Active→Deactivated` and `Deactivated→Active` both succeed, since `UserStatus` is explicitly bidirectional)
- Overdue detection (cutoff is 00:00 UTC on the current UTC date) — `Unpaid` or `PartiallyPaid`, not archived, due yesterday (including 23:59:59 UTC yesterday) → should flip; due today (at 00:00 UTC or any later time today, including a time earlier than the current instant) → should not; the same invoice due today → should flip once the current UTC date is the following day; archived → should not; already `Paid`/`Cancelled`/`Overdue` → never reprocessed
- Totals calculation — `LineTotal = Quantity × UnitPrice`, `Subtotal` = sum of line totals, `TaxAmount = Subtotal × TaxRate`, `Total = Subtotal + TaxAmount`, each rounded to 2 decimals away from zero (including midpoint cases, and `Subtotal` summing the rounded line totals)
- Input precision — create and update validators accept `quantity` and `unitPrice` with 2 decimals (and trailing zeros such as `1.500`) and reject 3; accept `taxRate` `0.07125` and `0.14975` and 6 decimals, and reject 7
- Input maximums — create and update validators accept `quantity` 1,000,000, `unitPrice` 1,000,000,000 and a total of exactly 999,999,999,999.99, and reject the next value above each (`1000000.01`, `1000000000.01`, `1000000000000.00`); reject a total that exceeds the maximum only once tax is added, or only as the sum of several line items; very large values (including `decimal.MaxValue`) produce validation errors, not an exception
- Invoice numbering format — `INV-0001` → `INV-0002` sequencing logic in isolation (concurrency-safety is covered at the integration level, below)
- FluentValidation validators — e.g. `CreateInvoiceCommandValidator` rejects empty line items, negative quantity/price, missing `ClientId`
- Command handlers — using EF Core's in-memory provider (fast, no real Postgres) rather than mocking `DbContext` directly: e.g. `MarkInvoicePaidCommandHandler` throws for an invoice not in `Unpaid`/`PartiallyPaid`/`Overdue`
- `RecordPaymentCommandHandler` and its validator:
  - a part payment moves `Unpaid` to `PartiallyPaid`, leaves `PartiallyPaid` and `Overdue` unchanged, and increases `AmountPaid`; paying the exact balance gives `Paid` from each of the three
  - rejects `Draft`, `Paid` and `Cancelled`; rejects zero, negative, more than 2 decimals, above the balance, an archived invoice, a missing or non-GUID key, `method` over 50 and `reference` over 200 characters
  - `paidAt` of today plus one day (UTC) and a date long before the issue date are accepted; today plus two days is rejected
  - a repeated key with the same amount and `paidAt` records nothing and returns the invoice, including after it became `Paid`, was archived, or that payment was voided; with a different amount or `paidAt` it returns a conflict; the same key on another invoice records a payment
  - `VoidPaymentCommandHandler` and `MarkInvoicePaidCommandHandler` reject an archived invoice; a void reason over 500 characters is rejected
- `VoidPaymentCommandHandler`: sets the void fields and reduces `AmountPaid`; from `Paid` or `PartiallyPaid` the resulting status is `Overdue` when past due, else `PartiallyPaid`, else `Unpaid` (due today is not past due); an `Overdue` invoice stays `Overdue`; writes no `OutboxMessage`; rejects an already voided payment and an empty reason
- `MarkInvoicePaidCommandHandler`: records one payment for the balance, not the total, after a part payment; records none for a zero balance
- `SendInvoiceCommandHandler` rejects `PartiallyPaid` and `Paid` invoices and leaves `IssueDate` unchanged
- `CancelInvoiceCommandHandler`: rejected while a non-voided payment exists; allowed once all are voided and the status is `Unpaid` or `Overdue`
- PDF and email content show amount paid and balance due only when `AmountPaid > 0`
- Kafka pipeline components tested in isolation: `OverdueInvoiceScannerService`, `OutboxRelayService`, `OverdueNotificationConsumer`, and `OverdueReminderDispatcher` each get unit tests against mocked dependencies (`IEventPublisher`/`IEmailSender`/`IInvoicePdfService`) — no real Kafka broker in the test suite. End-to-end confidence that the full chain works together comes from manual verification against the real `docker-compose` stack, not an automated test.
- `OverdueInvoiceScannerService` batching (claim faked):
  - claims with a batch size of 100 and keeps claiming until a claim returns no rows, committing each batch separately
  - a batch whose save throws `DbUpdateConcurrencyException` is retried in a fresh scope; earlier batches stay committed; at the retry limit the pass ends
- `OutboxRelayService` (claim and `IEventPublisher` faked):
  - claims batches of 20, one transaction each, and keeps claiming until a claim returns no rows; a successful publish sets `ProcessedAt`
  - publishes to the configured `Kafka:OverdueTopic` (asserted with a non-default name)
  - a failed publish leaves its row unprocessed, increments `AttemptCount`, sets `NextAttemptAt`, and the next row is still attempted
  - with a controllable clock, delays are 15 s, 30 s, 1 min and so on, capped at 1 h, including for a very large `AttemptCount`; a row is still retried after many failures
  - the tick stops after 3 consecutive failures, including when they span two batches, and still commits earlier successes; a success between failures resets the count
  - nothing is claimed or published before the topic is ready
- `KafkaEventPublisher` producer configuration has idempotence enabled, `Acks = All` and a 10-second message timeout
- Topic provisioning (Kafka admin client behind a fake): creates a missing topic with the configured partition count (default 3) and replication factor 1; increases a topic with fewer partitions; leaves one with as many or more; treats "already exists" as success; when the broker is unavailable, retries without throwing out of the hosted service, and signals ready only after success
- Forwarded headers (in-memory test host, controlled remote address): with no known networks, `X-Forwarded-For` and `X-Forwarded-Proto` are ignored; from a trusted network they are applied; from an untrusted address they are ignored; two forwarded client IPs behind one trusted proxy get separate rate-limit partitions
- `OverdueNotificationConsumer` (ingest only; `IEmailSender` and `IInvoicePdfService` are never called):
  - a new event for an owed invoice inserts one `OverdueReminder` row (`Pending`, `AttemptCount = 0`, `NextAttemptAt` set, `Message` = the reminder template with greeting, amount due, due date, closing) and commits
  - an existing row in each status (`Pending`, `Sent`, `Failed`) is left unchanged and the offset is committed; a unique-violation race is committed
  - a not-owed invoice (`Cancelled`, `Paid`, or archived while `Overdue`) creates no row and commits; an existing row is not changed
  - an invoice that cannot be found yields a `Failed` row with `NextAttemptAt` null and commits; an unparseable message commits
  - the lookup is scoped by both `invoiceId` and `businessId`
  - an ingest failure (e.g. save throws) does not commit, seeks back to the same offset, waits 5 seconds, and the same message succeeds on retry
- `OverdueReminderDispatcher` (claiming faked; its real behaviour is covered by integration tests):
  - success sends to the client's current email with the expected subject, a body built from the current balance due, the PDF and key `overdue-reminder/{SourceEventId}/{contentHash}`, stores that body in `Message`, then records `Sent`, `SentAt`, `NextAttemptAt` and `LockedUntil` null
  - failures after attempts 1-4 schedule 1 min, 5 min, 30 min and 2 h (using a controllable clock); attempt 5 leaves `NextAttemptAt` null
  - PDF generation throwing is a failed attempt, not left `Pending`
  - a not-owed or missing invoice ends `Failed` with no retry, and neither PDF generation nor send is called
  - `concurrent_idempotent_requests` is rescheduled; `invalid_idempotent_request` ends `Failed` with no retry
  - an expired `Pending` row with 5 attempts used becomes `Failed`
  - the key and body are the same for repeated attempts with one address and balance; the key differs after the client's email or the balance due changes, and the body shows the new balance
- Payload determinism: rendering the same unchanged invoice twice, at different times, yields identical PDF bytes
- `SendInvoiceCommandHandler`: status transition still succeeds and persists when `IEmailSender` throws/returns failure; `Notification` recorded as `Sent` on success and `Failed` on failure, in both cases `NotificationType = InvoiceSent`
- `ResendInvoiceEmailCommandHandler`: rejects a `Draft` invoice with no side effects; succeeds for `Unpaid`/`PartiallyPaid`/`Overdue`/`Paid`/`Cancelled` without mutating invoice status; records a new `Notification` with a fresh `SourceEventId` each call
- `ResendEmailSender`: builds a correct JSON request with base64-encoded attachments when present (against a fake `HttpMessageHandler`, no real Resend call); sends the `Idempotency-Key` header only when a key is supplied; surfaces `409 invalid_idempotent_request` distinctly from `409 concurrent_idempotent_requests` and other failures
- Account lockout in `IdentityService` (mocked `UserManager` and `ILoginAttemptStore`):
  - the configured Identity options are 5 attempts, 15 minutes, enabled for new users
  - an unknown email returns null and records nothing
  - a wrong password records one failure and returns null
  - a locked identity returns null with the correct and with a wrong password, still verifies the password, and records nothing
  - a correct password clears the count and returns the identity; if the clear updates no row, it returns null
  - a successful password reset clears the count and lockout; a failed one does not
- `ChangePasswordCommandHandler`: resolves the caller via `ICurrentUserService` (never a client-supplied id), sets the new password without a current-password check, and clears `MustChangePassword` to `false` on success; `ChangePasswordCommandValidator` enforces the same shared `PasswordRules()` used by `RegisterCommandValidator`/`ResetPasswordCommandValidator`
- `GetBusinessProfileQueryHandler` / `UpdatePaymentDetailsCommandHandler`: both resolve the business via `ICurrentUserService.BusinessId`; `UpdatePaymentDetailsCommandHandler` writes the submitted value (including setting it back to `null`) with no role check performed
- `CreateInvoiceCommandHandler`: `PaymentDetails` is snapshotted from the business's current `Business.PaymentDetails` when the create request supplies no override; an explicit override in the request is used instead of the business default; the snapshotted/overridden value is unaffected by a later change to `Business.PaymentDetails`
- `UpdateInvoiceCommandHandler`: accepts a change to `Invoice.PaymentDetails` while the invoice is `Draft`; rejects it (along with the rest of the update) once the invoice is no longer `Draft`, identical to the existing line-items/due-date/client lock
- `QuestPdfInvoiceGenerator`: renders the "Payment Details" section when `Invoice.PaymentDetails` is non-empty; omits the section entirely (no empty heading) when it's null/empty
- `InvoiceEmailContentBuilder`: `Build(...)` and `BuildOverdueReminder(...)` each include the payment-details line when `Invoice.PaymentDetails` is non-empty and omit it entirely when null/empty

### Backend integration tests (`InvoiceTracker.IntegrationTests` — xUnit, `WebApplicationFactory`, Testcontainers for Postgres)

Full HTTP pipeline, real database, real migrations:
- Auth — register creates Business+Owner; login succeeds/fails correctly; forgot/reset-password round trip (with a fake `IEmailSender` registered for tests, never a real Resend call)
- Account lockout (real Postgres; expiry is tested by moving `LockoutEnd` into the past, not by waiting):
  - 4 failures then the correct password succeeds and resets the count; 4 further failures still do not lock
  - after 5 failures, the correct password returns `401` with a body matching that of a wrong password and of an unknown email (ignoring per-request fields such as a trace id)
  - after expiry, the correct password succeeds; an attempt made while locked does not move `LockoutEnd`
  - parallel failures: 4 concurrent wrong-password requests leave `AccessFailedCount = 4`; 5 or more concurrent requests leave the identity locked
  - a successful reset-password unlocks the account and the new password logs in; a failed reset leaves it locked
  - a JWT issued before the lockout still works; a lockout applies to an identity with memberships in two businesses
  - an Owner-created Staff identity and a registered Owner both have `LockoutEnabled = true`; the migration enables it on an existing identity that had it off
- Multi-tenancy isolation — Business A creates a client, an invoice, and (indirectly, via an overdue invoice) a notification; Business B's JWT requests each of the three → `404`, proving the BusinessId-scoping rule holds at the HTTP layer for all three resources, not just one
- Client & Invoice CRUD — including the Draft-only edit lock, and that removing a Client (`Status → Removed`) or archiving an Invoice (`ArchivedAt`) each hides the record from the default list without deleting it
- Input precision (real Postgres) — tax rates `0.07125` and `0.14975` read back unchanged; create, `GET` and a re-save with the same values return identical totals; too many decimals returns `400` and saves nothing; the migration leaves existing tax rates and totals unchanged
- Input maximums (real Postgres) — on both create and update, a very large quantity, a very large unit price and an over-maximum total each return `400` with the expected error key, never `500`, and save nothing; an invoice with a total of exactly 999,999,999,999.99 saves and reads back unchanged
- Invoice numbering concurrency — fire concurrent create-invoice requests for the same business, assert no duplicate numbers (proves the row-locking counter approach under contention)
- Invoice write conflicts (real Postgres, since the in-memory provider has no `xmin`) — force each conflict deterministically by committing a competing change between the writer's read and its save, not by relying on timing:
  - each of update, send, mark-paid, record payment, void payment, cancel, and archive returns `409` with a `title`, and the competing change remains intact
  - a losing record or void leaves the payments and `AmountPaid` unchanged; two concurrent payments can never take `AmountPaid` above `Total`
  - a losing update leaves the invoice fields and line items unchanged
  - a losing send calls `IEmailSender` zero times and creates no `Notification` row
  - a scanner batch whose save conflicts (injected, since a competing writer cannot change a locked row) commits no status changes and no `OutboxMessage` rows from that attempt; the retry flags the eligible invoices once
  - a scanner batch that conflicts on every attempt stops at the retry limit and commits nothing from that batch
  - a competing write to an invoice the scanner has claimed waits for the batch to commit, then fails with a concurrency conflict (`409` through the API) and leaves the invoice `Overdue`
- Multi-instance claiming (real Postgres; separate `DbContext`s; held open transactions rather than timing):
  - while one transaction holds a claim, a second invoice claim returns only other rows, without waiting
  - two scanner passes over the same data flag each invoice once and create exactly one `OutboxMessage` per invoice
  - with more than 100 eligible invoices, one pass flags them all
  - a row locked by another transaction is skipped and flagged by a later pass; ineligible invoices (not `Unpaid` or `PartiallyPaid`, due today, archived) are never claimed
  - the claimed entities carry their `xmin` token
  - the same skip-locked behaviour for outbox claims, which return at most 20 eligible rows, oldest first; two relays running together publish each row once
  - outbox claims exclude processed rows and rows whose `NextAttemptAt` is in the future, and include rows with it null or past; older rows that are backing off do not stop newer rows being claimed
  - the migration leaves existing outbox rows with `AttemptCount = 0` and `NextAttemptAt` null
  - the migration creates the partial index on `DueDate`
- Data Protection: a password-reset token issued by one application host is accepted by a second host sharing the database, including after the first is disposed; the key is stored in `DataProtectionKeys`
- Startup with an unreachable Kafka bootstrap address: the API starts and serves requests
- Reminder dispatch (real Postgres; fake `IEmailSender`; claiming and passes invoked directly rather than by timing):
  - concurrent claims from separate `DbContext`s never return the same row; a row locked by one open claim is skipped, not waited on, by the other
  - only eligible rows are claimed: not `Sent`, not `InvoiceSent`, not `NextAttemptAt` null or in the future, not under a live lease, not at 5 attempts
  - a claim is committed (visible to another connection as `Pending`, incremented, leased) before `IEmailSender` is called
  - an expired lease is reclaimed; a failed reminder is retried once due and ends `Sent`
  - the migration leaves existing rows with `AttemptCount = 0` and `NextAttemptAt` null, and they are never claimed
  - an outcome write is discarded when the row is already `Sent`, or when `AttemptCount` has moved past that attempt's claim
  - a `Notification` with a `Message` longer than 2000 characters saves
- Role-based authorization — Staff attempting `POST /api/users` → `403`; Owner succeeds; Owner attempting to deactivate their own account → `400`; Owner reactivating a previously deactivated Staff user succeeds and the user can log in again
- Dashboard summary — seed invoices across statuses, including `PartiallyPaid` and a partly paid `Overdue` one, assert the numbers match (outstanding = balances due)
- Payments (real Postgres, full HTTP):
  - record, then void, round trip; `GET` returns `amountPaid`, `balanceDue` and `payments`, including voided ones
  - Owner and Staff can record; Staff voiding gets `403`; another business's invoice or payment gets `404`; a payment id from a different invoice gets `404`
  - a repeated idempotency key creates one row; concurrent duplicates create one row; a reused key with a different amount or `paidAt` returns `409`
  - record, void and mark-paid on an archived invoice return `400`
  - `payments` appears on single-invoice responses with exactly the listed item fields and not on list responses, which carry `amountPaid` and `balanceDue`
  - an invoice whose totals need rounding returns the same values on create and on a later `GET`, and can be paid to a zero balance
  - cancel returns `400` with a non-voided payment and succeeds after voiding it
  - the scanner flags a past-due `PartiallyPaid` invoice once and queues one event
  - the migration gives each existing `Paid` invoice with `Total > 0` one payment with `RecordedByUserId` null and `AmountPaid = Total`, leaves other invoices at 0, and creates the new partial index filter
- PDF export — response is a valid PDF (content-type + `%PDF` magic bytes), not a visual/content assertion
- `POST /api/invoices/{id}/send` response includes `EmailDelivery.Status`; invoice transitions to `Unpaid` even when the test's fake `IEmailSender` is configured to fail
- `POST /api/invoices/{id}/resend-email` → `400` for a `Draft` invoice, `200` + new `Notification` row for a non-`Draft` one
- `GET /api/notifications` list DTO includes `NotificationType` and distinguishes `OverdueReminder` from `InvoiceSent` rows
- Forced password change — `POST /api/auth/login` response's `MustChangePassword` is `true` immediately after a Staff user is created via `CreateStaffUser` (temp password), and `false` for a freshly registered Owner; `POST /api/auth/change-password` requires a valid JWT (`401` without one); end-to-end, a Staff user created via `CreateStaffUser` logs in with the temp password, calls `change-password` with just `{ newPassword }`, succeeds, and a subsequent login shows `MustChangePassword: false`
- Multi-business login — an identity with exactly one active membership logs in exactly as before (unchanged response shape); an identity with two active memberships (one Owner, one Staff, in different businesses) gets `requiresBusinessSelection: true` with both listed; `select-business` with a valid `preAuthToken` + a business the identity belongs to succeeds; `select-business` with a business id the identity does *not* belong to is rejected even with a structurally valid `preAuthToken`
- Switch-business — succeeds and returns a token scoped to the new business/role for a membership the caller actually holds; `404` for a business id the caller's identity has no active membership in; a JWT issued for Business A is rejected (`404`, the existing cross-tenant rule) when used to call any Business-B-scoped endpoint, proving a switch requires a new token rather than letting one token silently span businesses
- Register with an already-registered email — `409 Conflict`, no new Business/identity/membership created; "Add a business" (authenticated) for an existing identity succeeds and does not disturb its existing membership(s)
- Deactivating a membership in one business does not affect the same identity's membership (or ability to log into) a different business
- `GET /api/business` / `PUT /api/business/payment-details` — succeeds for both an Owner's and a Staff user's JWT (no `403` for either); Business A's JWT reading/updating Business B's payment details is unreachable (`404`, the same cross-tenant rule as every other resource) since the handler never takes a business id from the request; a value set via `PUT` is reflected by a subsequent `GET`
- Invoice creation snapshots `PaymentDetails` from the business's current default at the moment of creation; changing the business default afterward does not change an already-created invoice's `PaymentDetails`; supplying an explicit `paymentDetails` value on the create request takes precedence over the business default
- `PUT /api/invoices/{id}` can change `PaymentDetails` while the invoice is `Draft`; the same call is rejected once the invoice is `Unpaid`, consistent with the existing Draft-only edit lock
- `GET /api/invoices/{id}/pdf` and the Send/Resend/overdue-reminder email content each include the payment-details line/section when the invoice's `PaymentDetails` is non-empty, and omit it entirely when null/empty

### Frontend tests (Vitest, React Testing Library, MSW)

A handful of the highest-value cases, not exhaustive coverage:
- Invoice form validation (Zod/RHF) blocks submission on bad input, succeeds on valid input
- `InvoiceStatusBadge` renders the right label per status, and shows "Partially paid" alongside `Overdue` for a partly paid invoice
- Record payment dialog blocks an amount of zero, above the balance or with 3 decimals; the Void action is shown to the Owner and not to Staff, and requires a reason
- Record payment, Mark paid and Void are hidden for an archived invoice; Cancel is hidden while `amountPaid > 0`
- `ProtectedRoute` redirects when unauthenticated
- Invoice list status filter produces the right query params against a mocked API
- A `409` from an invoice action or edit shows the returned message and refetches the invoice
- Invoice form precision: 3 decimals in quantity or unit price, or 5 in the tax percentage, blocks submission; 7.125% and 14.975% are submitted as `0.07125` and `0.14975`, preview the server's totals, and pre-fill unchanged on edit
- Invoice form maximums: a quantity, unit price or total including tax above its maximum shows an error and blocks submission; values exactly at the maximums submit
- A `400` from record payment or mark paid keeps the dialog open, shows the message and refetches the invoice; the record dialog then shows and validates against the new balance
- Edit form after a `409`: typed values stay and Save is disabled until a choice; "Reload current invoice" loads server values; "Keep my changes" keeps typed values and the next Save sends them; a non-`Draft` invoice shows the read-only notice with no choices

## README outline

The actual `README.md`, written once implementation starts, will cover:

1. Overview — what the system does (one paragraph)
2. Tech stack summary (table, linking here for depth)
3. Architecture overview — brief diagram/description: React SPA → .NET API → Postgres + Kafka
4. Live deployment links (Vercel frontend, EC2-hosted API + Swagger) once deployed
5. Local development — prerequisites, `.env.example`, single `docker-compose up` to run the full stack, URLs to hit once it's up
6. Running tests — `dotnet test` (unit vs. integration, noting integration needs Docker running for Testcontainers), `npm test`
7. API documentation — Swagger/OpenAPI link
8. Database migrations — how they're applied (auto-applied on container startup, or manual `dotnet ef database update`)
9. Deployment — Vercel's git-integration for the frontend; GitHub Actions building/pushing the API image to GHCR, then how it's rolled out on the EC2 instance; note on the Kubernetes manifests being present but not live
10. CI/CD — what the GitHub Actions pipeline actually runs
11. **Design decisions & trade-offs** — the most important section: clean architecture + CQRS/MediatR, JWT+Identity over cookie auth, transactional outbox for Kafka publishing, database-driven reminder retry rather than Kafka redelivery, KRaft mode Kafka, the Resend sandbox-mode delivery limitation, the `t3.micro` RAM trade-off and mitigations, why K8s manifests aren't live, Draft-only invoice editing, an append-and-void payment ledger with idempotent recording, centralized status transitions (`TransitionTo`) applied consistently across Invoice/Client/User, soft-delete via `Status`/`ArchivedAt` over hard delete, per-business invoice numbering under concurrency, idempotent Kafka consumption via `SourceEventId`, duplicate-send protection via the Resend `Idempotency-Key`, multi-instance safety through `FOR UPDATE SKIP LOCKED` claims, shared Data Protection keys, trusted-network forwarded headers, per-instance rate limiting, account lockout counted atomically in the database (and its deliberate-lockout trade-off)
12. Known limitations / possible future work — ties back to `requirements.md`'s out-of-scope list
13. Folder structure overview (brief, linking back to this document)

## Build order

A sequence that gets something runnable early and layers on from there:

1. **Repo & tooling scaffold** — solution + projects (Domain/Application/Infrastructure/Api/UnitTests/IntegrationTests), Vite+React+TS frontend scaffold, initial `docker-compose.yml` (Postgres + Kafka in KRaft mode)
2. **Domain + persistence foundation** — entities, enums, EF Core `DbContext` + configurations, first migration
3. **Auth** — Identity + JWT issuance, register/login, `ICurrentUserService` + BusinessId scoping, forgot/reset password (with a no-op `IEmailSender` for now)
4. **Core CRUD** — Clients and Invoices (incl. line items, per-business invoice numbering, status-transition endpoints, archive)
5. **Team management** — Owner-only Staff user creation/listing/deactivation/reactivation
6. **Kafka pipeline** — `OutboxMessage` + migration, scanner, relay, Kafka topic, consumer, `ResendEmailSender`, Notifications endpoint
7. **PDF export** — QuestPDF invoice template + endpoint
8. **Dashboard summary endpoint**
9. **Backend tests** — unit (domain rules, handlers, validators, Kafka components mocked) then integration (Testcontainers Postgres, full HTTP flows)
10. **Frontend foundation** — Tailwind+shadcn setup, routing skeleton, `AuthContext`, API client with JWT attach + 401 handling, TanStack Query provider
11. **Frontend screens** — auth pages, then Clients, then Invoices (list/detail/form + status actions + PDF download), then Notifications/Dashboard/Users
12. **Frontend tests** — the handful specified in the test plan
13. **Dockerization** — multi-stage Dockerfiles (API, frontend), full `docker-compose.yml` wiring everything together
14. **Kubernetes manifests** (artifacts only — Deployment/Service/ConfigMap/Secret for API, Postgres, Kafka)
15. **CI/CD** — GitHub Actions workflow (backend build/test/image push); connect the repo to Vercel for the frontend
16. **Live deployment** — provision the EC2 instance, run the stack there, point Vercel's env var at its public address, verify the full flow end-to-end against the live system
17. **README + final polish**
