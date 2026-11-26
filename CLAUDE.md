# Business Invoice Tracker

Multi-tenant invoice tracking: React + TypeScript SPA, .NET API, PostgreSQL, Kafka. The original build is complete and live; work is now on the roadmap below.

## Source of truth

- `source_documents/requirements.md` — product behaviour, domain model, in/out of scope
- `source_documents/architecture.md` — layering, API routes, Kafka pipeline, frontend structure, test plan

These are authoritative. If this file conflicts with them, they win; update this file. `README.md` covers running, testing and deployment in detail.

## Stack

- Backend: .NET 10, Clean Architecture (Domain/Application/Infrastructure/Api), CQRS via MediatR, FluentValidation, EF Core + PostgreSQL, ASP.NET Core Identity + JWT, QuestPDF, Resend behind `IEmailSender`
- Messaging: Kafka (KRaft mode), transactional outbox
- Frontend: React 19 + TypeScript (Vite), React Router, TanStack Query, React Hook Form + Zod, Tailwind + shadcn/ui
- Tests: xUnit/FluentAssertions/NSubstitute + Testcontainers; Vitest/React Testing Library/MSW

## Key conventions

- **Multi-tenancy:** every handler filters by `BusinessId` from the JWT (`ICurrentUserService`), never from the client. Cross-tenant access returns `404`, not `403`.
- **Memberships:** one identity can belong to several businesses through `UserBusinessMembership` (role + status per business). Each token is scoped to one business.
- **CQRS:** one command/query and handler per use case. Controllers only call `_mediator.Send(...)`. Validation runs in the `ValidationBehavior` pipeline.
- **Status changes** go through each entity's `TransitionTo` method; `Status` setters are private.
- **Invoice workflow:** `Draft → Unpaid → Overdue`; part payment gives `PartiallyPaid` (`Overdue` takes priority and stays `Overdue`); full payment gives `Paid`; voiding a payment can move `Paid`/`PartiallyPaid` back to `Unpaid`, `PartiallyPaid` or `Overdue`; `Draft/Unpaid/Overdue → Cancelled` only with no live payments. `Cancelled` is terminal. Because `Paid → Unpaid` is legal, handlers such as Send must check the starting status explicitly.
- **Overdue:** `Unpaid` or `PartiallyPaid`, only once the due date has fully passed (`DueDate` before today 00:00 UTC).
- **Payments:** a `Payment` ledger, never deleted; `Invoice.AmountPaid` is updated in the same transaction. Any member records payments (idempotency key required); only the Owner voids, with a reason. Archived invoices are frozen. Totals are rounded to 2 dp at each step. Quantity and unit price allow 2 decimals, the tax percentage 4; maximums are quantity 1,000,000, unit price 1,000,000,000, total 999,999,999,999.99.
- **Edit lock:** invoices are editable only while `Draft`. `IssueDate` is set when sent and never edited.
- **Soft delete:** never hard-delete. Invoices use `ArchivedAt`; clients use `Status = Removed`.
- **Users:** the Owner (shown as "Admin" in the UI) can deactivate and reactivate Staff memberships, never their own. One Owner per business.
- **Concurrency:** `Invoice` uses Postgres `xmin` as a shadow concurrency token; a losing write returns `409` and the UI refetches. The scanner retries a conflicting batch up to 3 times. After a `409` the edit form blocks Save until the user chooses to reload or keep their changes.
- **Outbox:** never publish to Kafka in the method that changes business data; write an `OutboxMessage` in the same transaction.
- **Overdue reminders:** the Kafka consumer only records the `Notification` (`Pending`) and commits. `OverdueReminderDispatcher` claims rows (`FOR UPDATE SKIP LOCKED`), commits the claim before sending, makes up to 5 attempts with backoff and sends a Resend `Idempotency-Key`. Never re-send a `Sent` row; send nothing if the invoice is archived or no longer `Overdue`. Kafka does not redeliver uncommitted offsets to a running consumer, so never rely on that for retries.
- **Invoice numbers:** per business (`INV-0001`), from a locked `BusinessInvoiceCounter` row.
- **Multiple instances:** the scanner and outbox relay claim rows with `FOR UPDATE SKIP LOCKED`; the app creates the Kafka topic itself; Data Protection keys live in Postgres; forwarded headers are honoured only from `ForwardedHeaders:KnownNetworks`. Auth rate limiting is still per instance.
- **Lockout:** 5 failed logins lock an identity for 15 minutes, with the same generic 401; a password reset unlocks. Failures are counted with atomic SQL (`ILoginAttemptStore`), not `AccessFailedAsync`. Known minor issue: a failure recorded at the same moment as a password change or reset makes that write fail with a 400; retrying works.

## Running and testing

- Full stack: `docker compose up -d` (UI `localhost:5173`, API `localhost:5100`). Native loop: see README.
- Migrations are manual: `dotnet ef database update` from `backend/src/InvoiceTracker.Api`. Missing schema shows up as generic 500s.
- Tests: `dotnet test` in `backend/` (integration tests need Docker); `npm test`, `npm run build` in `frontend/`.
- Integration tests use real Postgres, no real Kafka.
- When exercising a running stack, set `RESEND_API_KEY=""` and `Resend__ApiKey=""` so no real email goes out, and don't disturb existing local volumes.
- Docker builds need a few GB free; low disk space has crashed Docker here.

## Secrets

The real `Resend:ApiKey` lives only in `dotnet user-secrets` for `InvoiceTracker.Api` (or an uncommitted env var). **Never print it:** do not run `dotnet user-secrets list` or print `secrets.json` into tool output. Its `Resend:ApiKey = <value>` format has defeated naive redaction before. If a key is truly needed, capture it without echoing:
```
RESEND_KEY=$(dotnet user-secrets list | grep "Resend:ApiKey" | sed 's/^Resend:ApiKey = //')
```
then use `$RESEND_KEY` inside commands only.

## Development workflow

One roadmap step at a time, in this order. Don't bundle steps.

1. **Docs first:** check both source documents; if behaviour changes, update them (`analyst` agent, with the owner's approval) before any code.
2. **Implement** with `csharp-developer` (backend) or `react-developer` (frontend), not directly.
3. **Test** with `invoice-qa-engineer`, including a live check for anything touching the running app.
4. **Commit** from the main session only, after QA passes. Subagents never commit or push. Stage files by name.
5. **Push only when asked.**

## Deployment

- Pushing `main` deploys the frontend automatically (Vercel).
- Apply new migrations to the server **before** rolling out the new image.
- Pushing `main` with backend changes publishes a new `latest` image, but the EC2 server only updates on a manual `docker compose pull && docker compose up -d`. Deploy both together when the frontend depends on a backend change.

## Roadmap (agreed with the owner)

Done: cancel Overdue invoices; no reminder for cancelled, paid or archived invoices; Overdue only after the due date passes; concurrency control on `Invoice` (step 3); reminder retry (step 4); running multiple API instances (step 5); account lockout (step 6); partial payments and voiding (step 8).

Next, in order (numbers match the full plan):

7. **Token storage** (last): short-lived access token in memory, rotating refresh token in an HttpOnly cookie, assuming a custom domain. Must work locally on `localhost`. **May be merged and pushed but must not be deployed until the domain exists:** first disable Vercel auto-deploy and pin the server to an earlier image tag.

Full analysis: `~/.claude/plans/theres-a-couple-of-majestic-wave-of-36251b9e-90cf-4c9b-9150-3f53bb5218ca.md` (local to the owner's machine).

## Open bugs (not yet scheduled)

- `"lineItems": [null]` on invoice create/update returns 500.
- Line item order is not preserved.
- An archived Draft can still be edited through the API.
- An invoice can be created for a Removed client through the API.
- A huge `pageNumber` on the invoice list returns 500.
- Some buttons and filters are under 44px on mobile; the invoice number wraps at 375px.

## Out of scope

Payment gateway integration, recurring invoices, multi-currency/i18n, a live Kubernetes cluster (manifests are artifacts only), and reporting beyond the dashboard summary. See `requirements.md`.
