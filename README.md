# Eternity Invoicing

A multi-tenant invoice tracking system: businesses manage clients and invoices, record full and partial payments, track payment status through a defined workflow, and automatically notify clients by email when an invoice becomes overdue.

## Overview

Eternity Invoicing lets a business register, add clients, create and send invoices, record the payments they receive, and track each invoice through `Draft → Unpaid → PartiallyPaid → Paid`, with `Overdue` once the due date has passed (or `Cancelled`). The app records payments; it does not move money. A background pipeline detects overdue invoices and emails the client a reminder automatically; invoices themselves can be downloaded as a PDF and emailed directly from the app. Multiple people can belong to the same business (Owner/Staff roles), and the same person's login can belong to more than one business at once.

## Tech stack

| Layer | Choice |
|---|---|
| Backend | C# / .NET 10 Web API, Clean Architecture (Domain / Application / Infrastructure / Api), CQRS via MediatR, FluentValidation |
| Database | PostgreSQL via EF Core |
| Messaging | Kafka (KRaft mode, no Zookeeper), transactional outbox pattern for publishing |
| Auth | ASP.NET Core Identity + JWT bearer tokens |
| Email | [Resend](https://resend.com), behind an `IEmailSender` abstraction |
| PDF | QuestPDF |
| Frontend | React + TypeScript (Vite), React Router, TanStack Query, React Hook Form + Zod, Tailwind CSS + shadcn/ui |
| Backend tests | xUnit, FluentAssertions, NSubstitute, Testcontainers |
| Frontend tests | Vitest, React Testing Library, MSW |
| Containerization | Docker, docker-compose |
| Backend hosting | AWS EC2 (`t3.micro`), via docker-compose |
| Frontend hosting | Vercel |
| CI/CD | GitHub Actions (backend build/test/image push to GHCR), Vercel's own git integration (frontend) |

See [Design decisions & trade-offs](#design-decisions--trade-offs) below for the reasoning behind these choices, and `source_documents/architecture.md` for full technical depth.

## Architecture overview

```
React SPA (Vercel)  --HTTPS-->  .NET API (EC2, behind Caddy)  --->  PostgreSQL
                                        |
                                        +--> Kafka (overdue-invoice events)
                                        |          |
                                        |          v
                                        +--> OverdueNotificationConsumer --> PostgreSQL (Notification row)
                                        |
                                        +--> OverdueReminderDispatcher --> Resend (email)
```

The API is a layered Clean Architecture project (`Domain` → `Application` → `Infrastructure` → `Api`), with each use case implemented as a single MediatR command/query + handler. Invoice status changes that need to notify a client go through a transactional outbox (`OutboxMessage` table) rather than publishing to Kafka directly inside the same transaction, so a Kafka outage only delays an overdue reminder. The consumer just records the reminder; delivery and retry are driven from the database by a separate dispatcher. See `source_documents/architecture.md` for the full design, including the domain model, Kafka event contract, and every request-handling pattern.

## Live deployment

- **Frontend:** https://invoice-tracker-frontend-sigma.vercel.app
- **Backend API:** https://13-53-216-75.nip.io (an EC2 instance's public IP via a free [nip.io](https://nip.io) hostname + Let's Encrypt cert — see [Deployment](#deployment) below for why)
- Swagger/OpenAPI is **not** exposed on the live deployment (see [API documentation](#api-documentation)) — the raw spec is available when running the API locally.
- Kubernetes manifests exist as artifacts only (`k8s/`) — there is no live cluster; see [Design decisions & trade-offs](#design-decisions--trade-offs).

## Local development

### Prerequisites

- .NET 10 SDK
- The EF Core CLI tool: `dotnet tool install --global dotnet-ef`, and make sure `~/.dotnet/tools` is on your `PATH` — without this, `dotnet ef` (used throughout [Database migrations](#database-migrations)) fails with "Could not execute because the specified command or file was not found," not an obviously-migrations-related error.
- Node.js 26+
- Docker (for the full `docker-compose` stack, and for backend integration tests, which use Testcontainers)

### Option A — full stack via Docker (simplest)

```bash
docker compose up -d
```

This builds and runs Postgres, Kafka, the API, and the frontend together. Once it's up:

| Service | URL |
|---|---|
| Frontend | http://localhost:5173 |
| API | http://localhost:5100 |
| Postgres | localhost:5432 (`invoicetracker` / `invoicetracker` / db `invoicetracker`) |
| Kafka | localhost:9092 (host tools), `kafka:29092` (in-network) |

The database schema is **not** auto-applied on container startup (see [Database migrations](#database-migrations)) — after the first `docker compose up`, apply migrations once:

```bash
cd backend/src/InvoiceTracker.Api
dotnet ef database update
```

### Option B — native dev loop (hot reload, faster iteration)

Bring up just Postgres + Kafka via Docker, then run the API and frontend natively:

```bash
docker compose up -d postgres kafka
cd backend/src/InvoiceTracker.Api
ASPNETCORE_ENVIRONMENT=Development dotnet run --launch-profile http
dotnet ef database update   # first time only, or after a new migration
```

```bash
cd frontend
cp .env.example .env        # VITE_API_BASE_URL defaults to http://localhost:5100
npm install
npm run dev                 # http://localhost:5173
```

The API's CORS policy (`Cors:AllowedOrigins` in `appsettings.Development.json`) already allows `http://localhost:5173` by default.

## Running tests

```bash
# Backend — unit tests (fast, no external dependencies)
cd backend
dotnet test tests/InvoiceTracker.UnitTests

# Backend — integration tests (needs Docker running: spins up a real Postgres via Testcontainers)
dotnet test tests/InvoiceTracker.IntegrationTests
```

```bash
# Frontend
cd frontend
npm test
```

## Manually testing a local run

Beyond the automated suites above, here's a checklist for exercising the actual running app end-to-end (either [Option A or B](#local-development)):

- **Auth** — register a business (creates its Owner user), log out/in, confirm a bad password is rejected, and that after 5 wrong passwords in a row even the correct one is rejected (same message) for 15 minutes, or until a password reset. Add a Staff user, log in as them, confirm Staff can't reach Owner-only actions (e.g. deactivating a user, or voiding a payment). Confirm the Owner account can't deactivate itself. Confirm the same login can belong to more than one business (switch between them if the UI exposes that).
- **Clients** — create, edit, remove (soft delete — confirm it disappears from the default list but the invoices referencing it are unaffected) a client.
- **Invoices** — create a Draft invoice with multiple line items, edit it while still Draft, then confirm the whole invoice (line items, due date, client, notes — everything) becomes locked once it's sent (`Draft → Unpaid`); the edit endpoint rejects any update outright once status isn't `Draft`, not just those few fields. Confirm invoice numbers are sequential per business (`INV-0001`, `INV-0002`, …) and that a second business's numbering starts independently at `INV-0001` too.
- **Status workflow** — walk an invoice through `Draft → Unpaid → Paid` and separately `Draft → Unpaid → Cancelled`; confirm an `Overdue` invoice with no payments can also be cancelled but a `PartiallyPaid` or `Paid` one cannot. `Overdue` is never set by hand: it comes from the background scan below, or from voiding a payment on an invoice that is already past due.
- **Payments** — on a sent invoice, record a part payment (`Unpaid → PartiallyPaid`; an `Overdue` invoice stays `Overdue`), then the rest (`Paid`). "Mark paid" records one payment for whatever is still owed. A payment above the balance, or dated more than one day after today (UTC), is rejected. As the Owner, void a payment with a reason: it stays in the history, and the invoice returns to `Overdue` if past due, otherwise `PartiallyPaid` or `Unpaid`. Confirm Staff can record payments but get `403` on void, and that an archived invoice accepts neither.
- **PDF** — download an invoice's PDF (`GET /api/invoices/{id}/pdf`) and confirm it renders the correct line items/totals, plus the amount paid and balance due once something has been paid.
- **Multi-tenancy** — log in as a user from Business A, grab an invoice/client id from Business B (e.g. via its own session), and confirm requesting it returns `404`, not `403` or the actual data.
- **Dashboard** — confirm the summary numbers (outstanding total, which is the sum of balances still due; overdue count; status breakdown) match what you'd expect from the invoices you've created.
- **Email-triggering actions** — see the next section; this is the part worth checking deliberately rather than glancing past.

## Confirming emails are actually sent

There are two independent email-sending paths, and three ways to verify either of them actually fired — without ever needing to print or expose the real Resend API key.

### The two paths

| Trigger | Flow |
|---|---|
| Manual — `POST /api/invoices/{id}/send` or `POST /api/invoices/{id}/resend-email` | Handler calls `IEmailSender.SendAsync` directly within the request; the response body's `emailDelivery.status` already tells you `Sent` or `Failed` with no further digging needed. |
| Automatic overdue reminder | `OverdueInvoiceScannerService` (every `Kafka:OverdueScanIntervalMinutes`, default 15 min) flags, in batches of 100, `Unpaid` or `PartiallyPaid`, non-archived invoices whose due date has fully passed (`DueDate` before 00:00 UTC today, so never on the due date itself) and writes an outbox row → `OutboxRelayService` (every `Kafka:OutboxRelayIntervalSeconds`, default 15s) publishes it to the `invoice-overdue` Kafka topic (a failed publish is retried after 15 s, doubling up to 1 h, and is never dropped) → `OverdueNotificationConsumer` consumes it and records a `Pending` `Notification` (it sends nothing) → `OverdueReminderDispatcher` (every `Reminders:DispatchIntervalSeconds`, default 15s) emails it, retrying a failure 1 min, 5 min, 30 min and 2 h later (five attempts in all). |

### Local default: no real email is sent unless you configure a Resend key

Out of the box (`Resend:ApiKey` left as the placeholder empty string in `appsettings.Development.json`), `Infrastructure/DependencyInjection.cs` falls back to `NoOpEmailSender`, which **doesn't actually call Resend** — it only logs what it would have sent. This is deliberate (see [Design decisions & trade-offs](#design-decisions--trade-offs)) and is enough to prove the whole pipeline fires correctly end-to-end. To exercise a *real* send:

```bash
cd backend/src/InvoiceTracker.Api
dotnet user-secrets set "Resend:ApiKey" "<your real Resend API key>"
```

(or `Resend__ApiKey` as an environment variable if running via Docker/`docker compose`). Remember Resend's sandbox mode only delivers to the email address that owns the Resend account, not arbitrary client addresses — see the known limitation already called out above.

### 1. Logs — the fastest check, works with or without a real key

```bash
# Docker route
docker compose logs -f api

# Native dev-loop route: just watch the `dotnet run` console directly
```

Look for one of these lines, matching whichever sender is actually registered:

- `[NoOpEmailSender] Would send to {To} | Subject: {Subject} | Body: {Body}` (plus a `[NoOpEmailSender] Would attach {FileName} ({ByteCount} bytes)` line per attachment) — confirms the pipeline reached the send step, no real API key configured.
- `[ResendEmailSender] Sent to {To} | Subject: {Subject} | Attachments: {AttachmentCount}` — confirms a real Resend call succeeded.
- `Failed to send invoice email for invoice {InvoiceId}.` / `Failed to send overdue notification email for invoice {InvoiceId} (attempt {Attempt} of {MaxAttempts}).` — the send threw; the exception detail is logged right above this line.

For the overdue path specifically, you can watch it happen in order:
1. `Flagged {Count} invoice(s) as Overdue and queued their outbox events.` (scanner)
2. *(no explicit success line for the relay — see the Outbox check below)*
3. The consumer logs nothing for a normally recorded event; the next line is the sender's, once the dispatcher picks the reminder up. `Notification for event {EventId} already recorded; skipping.` only appears if Kafka delivers an event a second time.

### 2. The `Notification` row — the authoritative record, per invoice

```
GET /api/notifications?invoiceId={id}
```
(or visit `/notifications` in the frontend). Each row has `status` (`Pending`/`Sent`/`Failed`), `sentAt`, and the exact email `message` body that was sent. For an overdue reminder, `Pending` means it is waiting for the dispatcher or being attempted, and `Failed` may still be retried (the `NextAttemptAt` column in the database says when; null means no further automatic attempt). A reminder left `Pending` by a crash is retried when its 5-minute claim expires. For a manual send, a lingering `Pending` means something crashed mid-send and nothing retries it — check the logs for that invoice's id and resend.

### 3. The database directly (useful for the overdue pipeline's intermediate steps)

```bash
docker exec -it invoicetracker-postgres psql -U invoicetracker -d invoicetracker \
  -c "SELECT \"Id\", \"Type\", \"OccurredAt\", \"ProcessedAt\" FROM \"OutboxMessages\" ORDER BY \"OccurredAt\" DESC LIMIT 5;"
```
A non-null `ProcessedAt` confirms `OutboxRelayService` successfully published that row to Kafka (this is the one step with no dedicated success log line, so this query is the only direct confirmation of it). A row still unpublished after a failure has its `AttemptCount` and `NextAttemptAt` columns set.

The API creates the topic itself at startup (`Kafka:OverdueTopicPartitions`, default 3). Until that succeeds, nothing is published or consumed, and `Could not provision Kafka topic` appears in the log every 5 seconds.

```bash
docker exec -it invoicetracker-postgres psql -U invoicetracker -d invoicetracker \
  -c "SELECT \"Id\", \"InvoiceId\", \"NotificationType\", \"Status\", \"SentAt\", \"AttemptCount\", \"NextAttemptAt\" FROM \"Notifications\" ORDER BY \"SentAt\" DESC NULLS FIRST LIMIT 5;"
```

### 4. Resend's own dashboard (only if you configured a real API key)

[resend.com/emails](https://resend.com/emails) shows every send attempt with delivery status — the most authoritative check when you actually want to confirm real-world delivery rather than just that the app attempted it.

### Triggering the overdue path without waiting 15 minutes

Two options, from least to most invasive:

- **Backdate the due date directly in Postgres** (fastest, no restart needed) — send a Draft invoice first (so it's `Unpaid`), then:
  ```bash
  docker exec -it invoicetracker-postgres psql -U invoicetracker -d invoicetracker \
    -c "UPDATE \"Invoices\" SET \"DueDate\" = NOW() - INTERVAL '1 day' WHERE \"Id\" = '<invoice-id>';"
  ```
  The next scanner tick (≤15 min by default) will pick it up. The due date has to fall before today in UTC: an invoice due today is not flagged until 00:00 UTC the following day, so backdating by only a few hours may not be enough. Combine with the next option to not wait even that long.
- **Lower the intervals for a test run** — override `Kafka__OverdueScanIntervalMinutes` (try `1`) and `Kafka__OutboxRelayIntervalSeconds` (try `5`) as environment variables (or edit `appsettings.Development.json` directly, but don't commit that change) before starting the API.

### Retrieving a new staff user's temp password

Adding a Staff user (`Users` page → `Add Staff`) for an email that has **no existing account** creates a brand-new identity with a system-generated temporary password, emailed to them with a forced change on first login. The same Resend sandbox restriction above applies here too — delivery only succeeds for the Resend account's own email address, so testing this with any other address needs another way to read the password.

**Locally, this is easy** — `NoOpEmailSender` logs the full email, temp password included:

```bash
# Docker route
docker compose logs api | grep "Temporary password"

# Native dev-loop route: same text in the `dotnet run` console
```

Look for:
```
[NoOpEmailSender] Would send to {email} | Subject: Your Eternity Invoicing account | Body: An account has been created for you. Temporary password: {password}. ...
```

**On the live deployment, there is no equivalent — the temp password genuinely cannot be recovered after the fact for any address other than the Resend account's own.** Unlike invoice emails, a staff-invite email has no `Notification` row at all (it isn't invoice-related, so it's outside that audit trail), and the plaintext password is never logged or persisted anywhere — it exists only in memory for the single request that generates it, used immediately to hash the stored credential and attempt the send. If that send fails (the sandbox rejecting the recipient), the password is gone; the API logs only capture the failure itself (`Failed to send new-account email to {email}...`), never the password. The only way to see a real temp password on the live deployment is to invite the Resend account's own address, where delivery actually succeeds and the real inbox receives it.

If the invited email **already has an account** (in this business or another — the same login can belong to more than one business, see the Auth bullet under [Manually testing a local run](#manually-testing-a-local-run)), no new password is generated at all: a membership is attached to that existing identity, and the invite email just says to log in with the existing password.

## API documentation

Swagger/OpenAPI generation is wired up (`app.UseSwaggerUI()`) but only enabled when `ASPNETCORE_ENVIRONMENT=Development`. It is intentionally not exposed on the live Production deployment.

The OpenAPI document is available at **http://localhost:5100/swagger/v1/swagger.json** whenever the API is running locally (see [Local development](#local-development)). It can be downloaded and imported into external tools — e.g. [editor.swagger.io](https://editor.swagger.io), Postman, or Insomnia — to browse or exercise the API, or fed into an OpenAPI codegen tool to generate a typed client.

## Database migrations

Migrations are **applied manually**, not automatically on container/application startup — there is no `Database.Migrate()` call in `Program.cs`. After bringing up a fresh Postgres (via either local-dev option above, or a fresh deployment), apply the schema with:

```bash
cd backend/src/InvoiceTracker.Api
dotnet ef database update
```

**Forgot this step?** Nothing in the app detects or reports a missing schema — you'll just see generic 500s from the API, and the frontend will show a generic error rather than anything pointing at the real cause. If you see `relation "..." does not exist` in `docker compose logs api` (or in the native `dotnet run` console), that's the tell — run the command above now; it's safe to run at any time and won't duplicate or break anything already applied.

For a deployment target where the .NET SDK isn't installed (e.g. the live EC2 instance, which only runs the published container image), generate an idempotent SQL script locally instead and apply it directly against Postgres:

```bash
dotnet ef migrations script --idempotent --project ../InvoiceTracker.Infrastructure --output migrate.sql
# then apply migrate.sql against the target Postgres, e.g. via `psql -f` or `docker exec -i <postgres container> psql ... -f migrate.sql`
```

## Deployment

**Behind a reverse proxy** the API honours `X-Forwarded-For` and `X-Forwarded-Proto` only from the networks in `ForwardedHeaders:KnownNetworks` (CIDR, empty by default, which ignores the headers). `docker-compose.prod.yml` sets the Docker private ranges, so auth rate limiting sees each client's own address rather than Caddy's.

**Multiple API instances** may share one database and broker: background work is claimed with `FOR UPDATE SKIP LOCKED`, and Data Protection keys (password-reset tokens) are stored in PostgreSQL. The live deployment runs one instance.

**Apply migrations before rolling out a new image** (see [Database migrations](#database-migrations)).

**Frontend** deploys via Vercel's own git integration — every push to `main` triggers a new production build automatically (root directory `frontend/`, framework Vite). `VITE_API_BASE_URL` is a Vercel project environment variable pointing at the live API.

**Backend** builds via GitHub Actions (`.github/workflows/backend-ci.yml`): every push to `main` that touches `backend/**` runs the full test suite, then builds and pushes `ghcr.io/emilioc2/invoice-tracker-api:latest` (tagged with both `latest` and the commit SHA — image pushes are gated to pushes on `main`, never PRs, since a PR's `GITHUB_TOKEN` has no `packages:write` scope). The image is then pulled and run on a single AWS EC2 `t3.micro` via `docker-compose.prod.yml`, which defines all four services together — Postgres, Kafka, the API, and a Caddy reverse proxy that terminates HTTPS. Rolling out a new image on the instance today is a manual `docker compose pull && docker compose up -d` — there is no auto-deploy webhook from GHCR to the EC2 instance.

Caddy exists specifically because the live frontend is HTTPS (Vercel) and browsers block a secure page from calling a plain-HTTP API as "mixed content" — this was discovered by actually driving a real browser session against the live deployment, not assumed up front. Since the project has no purchased domain, Caddy gets a free Let's Encrypt certificate against a [nip.io](https://nip.io) hostname, which resolves straight back to the instance's own public IP (`13-53-216-75.nip.io` → `13.53.216.75`) — no DNS registration needed.

**Kubernetes manifests** (`k8s/`) exist as artifacts demonstrating Deployment/Service/PVC orchestration for all three components, plus ConfigMap/Secret specifically for the API and Postgres — written to be runnable against a local `kind`/`minikube` cluster (and verified against a real `kind` cluster during development), but never deployed to a live cluster. See [Design decisions & trade-offs](#design-decisions--trade-offs) for why.

## CI/CD

`.github/workflows/backend-ci.yml` runs on every pull request and push to `main` that touches `backend/**`:

1. **`build-and-test`** — `dotnet restore`/`build` against `InvoiceTracker.sln`, then runs both the unit and integration test projects individually, on every PR and push.
2. **`build-and-push-image`** — builds `backend/Dockerfile` and pushes to GHCR, only on a push to `main` (never a PR).

The frontend has no custom GitHub Actions workflow — Vercel's own git integration handles its build/test/deploy pipeline independently.

## Design decisions & trade-offs

- **Clean Architecture + CQRS/MediatR** — every use case is one command/query + one handler, keeping controllers as thin dispatchers. This adds a bit of ceremony for simple CRUD but keeps business logic out of controllers and easy to unit-test in isolation.
- **JWT + Identity over cookie auth** — the SPA and API are on different origins (Vercel vs. EC2/nip.io), so a bearer token is simpler than fighting cross-origin cookies. Trade-off: no refresh-token flow or server-side revocation — an expired token just forces re-login, and deactivating a user blocks *future* logins but doesn't invalidate a token already issued. Accepted as a reasonable trade-off for a project this size.
- **Account lockout counted atomically in the database** — 5 consecutive wrong passwords lock the login for 15 minutes. Each count is a single SQL `UPDATE` rather than Identity's read-then-save `AccessFailedAsync`, so parallel guesses are not lost, and all instances share the state. A locked login gets the same `401` as a wrong password. Trade-off: anyone who knows an email address can deliberately lock that account; a password reset unlocks it.
- **Transactional outbox for Kafka publishing** — an invoice going overdue and the resulting Kafka event are written in the same database transaction (via the `OutboxMessage` table), with a separate relay service doing the actual publish. This means the "invoice is overdue" fact is never lost even if Kafka is briefly unavailable, at the cost of a small publish delay.
- **KRaft-mode Kafka** — no separate Zookeeper container, which matters on a RAM-constrained single VM.
- **Resend sandbox-mode limitation** — the deployed `IEmailSender` implementation uses Resend's shared sender address with no domain verification, which in sandbox mode can only deliver to the email address that owns the Resend account, not arbitrary client inboxes. This is enough to prove the outbound integration (including PDF attachments) fires correctly on every triggering event, but not to guarantee delivery to a real client's inbox — verifying a real sending domain with Resend would lift this limitation.
- **AWS `t3.micro` RAM trade-off** — running Postgres + Kafka + the API together on a 1GB-RAM instance is tight. Mitigations actually applied: KRaft-mode Kafka (no Zookeeper), a trimmed Kafka JVM heap (`KAFKA_HEAP_OPTS=-Xmx384M -Xms384M` — the image's 1GB default heap alone exceeded the instance's total RAM), and a 2GB swap file on the instance. Kafka OOM'd on first boot before these were applied, confirming the trade-off is real, not theoretical.
- **Why the Kubernetes manifests aren't live** — they exist purely to demonstrate container-orchestration literacy (Deployment/Service/PVC for each of the three components, plus ConfigMap/Secret for the API and Postgres), not because the project needs a cluster at this scale; a single EC2 instance running docker-compose is simpler and cheaper for one small app. The manifests were verified against a real local `kind` cluster, which caught three genuine Kubernetes-specific bugs in the process (see git history around the Kubernetes-manifests commit) that a Docker-only comparison never would have surfaced.
- **Draft-only invoice editing** — line items, due date, and client can only change while an invoice is `Draft`; once sent, the only path forward is Cancel + recreate. This keeps the "what the client was actually sent" question unambiguous, at the cost of not supporting in-place corrections to a sent invoice.
- **Payment ledger with voiding, not editing** — each payment is its own row and is never deleted; a mistake is voided (Owner only) with a reason. The invoice stores the sum of non-voided payments, updated in the same transaction and protected by the invoice's concurrency token, so two concurrent payments cannot overpay it (the loser gets `409`). Each record request carries an idempotency key, so a retry does not record the payment twice. Invoices already `Paid` before this existed are given one backfilled payment by the migration.
- **Centralized status transitions (`TransitionTo`)** — `Invoice`, `Client`, and `UserBusinessMembership` each guard their own status changes through a single domain method rather than letting every caller re-implement "is this transition legal," so the transition rules live in exactly one place per entity.
- **Soft delete via `Status`/`ArchivedAt`, never a hard delete** — a removed client or archived invoice simply stops appearing in default list views; the row (and its history) is never destroyed.
- **Per-business invoice numbering under concurrency** — `INV-0001`, `INV-0002`, etc., scoped per business, generated via an atomic `INSERT ... ON CONFLICT DO UPDATE` upsert on `BusinessInvoiceCounter` (deliberately not explicit row-locking, and not a native Postgres sequence, which would mean dynamically running `CREATE SEQUENCE` for every business created at runtime).
- **Row claims for multiple instances** — the overdue scanner and outbox relay lock the rows they work on with `FOR UPDATE SKIP LOCKED`, so two instances do not flag the same invoice or publish the same outbox row at once. Publishing remains at-least-once.
- **Shared Data Protection keys** — kept in PostgreSQL so a password-reset token works on any instance and survives a redeploy. They are not encrypted at rest, and tokens issued before this change stop working when it is deployed.
- **Forwarded headers only from trusted networks** — otherwise any client could choose the IP address it is rate-limited as.
- **Idempotent Kafka consumption via `SourceEventId`** — the consumer records at most one `Notification` per event (unique `SourceEventId`) and commits the offset only once that is saved; if saving fails it seeks back and tries the same message again.
- **Database-driven reminder retry, not Kafka redelivery** — an uncommitted offset is not redelivered to a running consumer, and a later commit skips past it, so delivery and retry belong to `OverdueReminderDispatcher`. It claims due rows with `FOR UPDATE SKIP LOCKED` and commits the claim before sending.
- **Duplicate-send protection via the Resend `Idempotency-Key`** — every attempt for a reminder to the same recipient reuses one key, so a retry after a crash does not send twice. Resend keeps keys for 24 hours, so this does not cover a retry made after a longer outage.

## Known limitations / possible future work

The first five tie back to `source_documents/requirements.md`'s explicit out-of-scope list; the rest are operational limitations of the current deployment, not scope decisions:

- No real payment gateway integration — payments are records entered by the business, not captured money.
- No refunds, credit notes, overpayments or client credit.
- No recurring invoices or invoice templates.
- No multi-currency support or i18n (amounts are formatted as ZAR).
- No live Kubernetes cluster (manifests only — see above).
- No reporting/analytics beyond the basic dashboard summary (outstanding total, overdue count, status breakdown).
- Swagger/OpenAPI is only reachable locally, not on the live deployment (see [API documentation](#api-documentation)).
- Rolling out a new backend image to the live EC2 instance is a manual step today, not an automated deploy hook.
- Auth rate limiting is counted in memory per instance, so several instances multiply the limit and a restart resets it.
- Account lockout is not a strict cap of 5 guesses: attempts already being verified when the fifth failure is recorded can still test a password.
- The EC2 instance's public IP (and therefore the `nip.io` hostname it's built on) isn't static — if the instance is ever stopped/restarted without an Elastic IP attached, the live API address would change and both Vercel's env var and Caddy's hostname would need updating.

## Folder structure

```
.
├── backend/
│   ├── src/
│   │   ├── InvoiceTracker.Domain          # Entities, enums, domain invariants
│   │   ├── InvoiceTracker.Application     # MediatR commands/queries/handlers, validators
│   │   ├── InvoiceTracker.Infrastructure  # EF Core, Identity, Kafka, email/PDF providers
│   │   └── InvoiceTracker.Api             # Controllers, DI composition, Program.cs
│   └── tests/
│       ├── InvoiceTracker.UnitTests
│       └── InvoiceTracker.IntegrationTests
├── frontend/
│   └── src/                               # React SPA (routes, components, api client, hooks)
├── k8s/                                   # Kubernetes manifests (artifacts only — see above)
├── source_documents/                      # requirements.md + architecture.md — authoritative source docs
├── docker-compose.yml                     # Local dev / full stack
├── docker-compose.prod.yml                # Live-deployment variant (EC2)
├── Caddyfile                              # Live-deployment HTTPS reverse proxy
└── .github/workflows/backend-ci.yml       # Backend CI/CD
```

See `source_documents/requirements.md` and `source_documents/architecture.md` for the full product/domain requirements and technical design this README summarizes.
