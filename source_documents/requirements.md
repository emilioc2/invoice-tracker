# Eternity Invoicing — Requirements Document

## Overview

Eternity Invoicing is a multi-tenant web application that allows businesses to manage clients and invoices, record full and partial payments, track payment status through a defined workflow, and automatically trigger notifications when invoices become overdue.

## Tech & infrastructure decisions

| Area | Decision |
|---|---|
| Backend | C# / .NET Core Web API, layered/clean architecture (Domain / Application / Infrastructure / API) |
| Auth | ASP.NET Core Identity (password hashing, lockout, email-confirmation/reset token plumbing) underneath, issuing JWT bearer tokens for the SPA to call the API cross-origin. Repeated wrong passwords at login lock the identity temporarily (see "Account lockout" below). Includes self-service "forgot password" flow (Identity reset token + email via `IEmailSender` + reset-password page). Also includes a separate **forced password-change flow** for temp-password logins (see "Forced password change for temp-password logins" below) — distinct from the self-service flow above, since it happens mid-session with a known current password rather than via a reset token; tracked via a `MustChangePassword` flag on the user's identity (see "Multi-business membership" below) (response-body/DB state, not a JWT claim), consistent with this row's minimal-JWT, no-refresh-token design. No refresh-token flow — an expired JWT simply forces re-login (the frontend intercepts `401` and redirects to `/login`). This stateless, no-refresh-token design also means there is no token-revocation mechanism: deactivating a user (see User entity below) transitions them to `UserStatus.Deactivated` immediately and blocks all future logins, but does not revoke any JWT already issued to that user — a token issued before deactivation remains valid and usable until it naturally expires at the end of its configured lifetime. This is an accepted limitation of the design, not a bug. |
| Database | PostgreSQL |
| Messaging | Kafka, **KRaft mode** (no separate Zookeeper container — lighter footprint) |
| Frontend | React + TypeScript |
| Email | Resend, behind a generic `IEmailSender` interface (Application layer) so the concrete provider is a one-class swap later. `IEmailSender.SendAsync` accepts an optional list of attachments (filename + bytes + content-type) alongside the plain-text body, used by the invoice Send/Resend flow below to deliver the invoice PDF. **Known limitation to document:** this implementation uses Resend's shared default sender address (no domain/DNS verification), which in sandbox mode can only deliver to the email address that owns the Resend account rather than to arbitrary third-party recipients — this is for testing purposes, so it proves the outbound integration (including attachment delivery) fires correctly on events, rather than guaranteeing delivery to each client's actual inbox. |
| PDF export | QuestPDF for generating an invoice PDF on demand. (Its free Community license has company-size/revenue eligibility conditions — acceptable here as a personal project, called out for completeness alongside the other licensing/cost trade-offs in this table.) |
| Frontend hosting | Vercel (live), using Vercel's own git integration for frontend CI/CD |
| Backend/DB/Kafka hosting | Single AWS EC2 **t3.micro**, running the full `docker-compose` stack (API + Postgres + Kafka) live. 1GB RAM is tight for this combination — mitigations: KRaft mode Kafka, trimmed JVM heap settings, lightweight Postgres config, swap file configured on the instance. |
| CI | GitHub Actions: `dotnet build`/`test` on PR, build + push Docker image to GitHub Container Registry |
| Kubernetes | Deployment/Service/ConfigMap/Secret manifests written as artifacts demonstrating container orchestration, runnable against `kind`/`minikube` — not deployed to a live cluster |

## Domain model

- **Business** — the tenant. `Id, Name, Email, PaymentDetails`. `PaymentDetails` is a nullable free-text field holding the business's default payment instructions (e.g. bank account details, a payment link) shown to clients on invoices unless overridden per-invoice — see "Business payment details" below. A single business may now have more than one person holding a membership in it, and a single person's identity may hold memberships in more than one business — see "Multi-business membership" below.
- **User identity** (credential store, via ASP.NET Core Identity) — `Id, Email (globally unique), PasswordHash, MustChangePassword`. One identity row per real-world person, regardless of how many businesses they belong to — `Email` is globally unique at this layer (enforced by Identity's `NormalizedUserName` unique index, since username = email here), which is what makes one email usable across multiple business memberships instead of colliding on a second registration. `MustChangePassword` lives here, not on the membership below, because a temp password is a property of the one credential an identity has — not of any particular business membership — see "Multi-business membership" for the full reasoning.
- **UserBusinessMembership** — `Id, UserId (the identity above), BusinessId, Role (Owner | Staff), Status, StatusChangedAt`. No `Email` field of its own — `Email` lives solely on the identity (see above) and is unique there; anything needing to display a membership's email (e.g. the Users list) joins via `UserId`, rather than carrying a second copy that could drift. One row per (person, business) pair — this is what used to be modeled as a single 1:1 `User` row before multi-business membership was introduced (see "Multi-business membership" below for the full model, the migration from the old shape, and why `Role`/`Status` live here rather than on the identity). `Status` is a `UserStatus` enum (`Active | Deactivated`), changed only via the guarded `UserBusinessMembership.TransitionTo(UserStatus)` domain method (see `architecture.md`'s "Domain invariants: centralized status transitions"); it defaults to `Active`. An Owner can transition a Staff membership in their own business to `Deactivated`, which blocks logins *for that business* immediately (a deactivated membership in Business A has no effect on the same identity's membership in Business B, if any) — but, per the Auth row above, does not revoke a JWT already scoped to that business and issued before the change; it remains valid until it expires. This transition is reversible: an Owner can later transition a `Deactivated` Staff membership in their business back to `Active` (reactivation). `StatusChangedAt` is set by `TransitionTo` on every transition. An Owner can never deactivate their own membership — see Permissions below. **Note:** the `Owner` role is displayed to end users in the UI as "Admin" (a display-only label change, unaffected by this restructuring) — the internal role identifier and the persisted `"Owner"` string are unchanged.
- **Client** — the business's customer being invoiced. `Id, BusinessId, Name, Email, Phone, Address, CreatedAtDate, LastModifiedDate, Status, StatusChangedAt`. `Status` is a `ClientStatus` enum (`Active | Removed`), changed only via the guarded `Client.TransitionTo(ClientStatus)` domain method (see `architecture.md`'s "Domain invariants: centralized status transitions"); it defaults to `Active`. The only legal transition is `Active → Removed` (user-facing "Remove") — there is no reverse transition; a removed client cannot currently be restored. `StatusChangedAt` (non-nullable `DateTime`) is set by `TransitionTo` on every transition and records when the client's status last changed, replacing the former nullable `ArchivedAt` timestamp — kept separate from `LastModifiedDate`, which bumps on any field edit, not specifically a status change.
- **Invoice** — `Id, BusinessId, ClientId, InvoiceNumber, CreatedAtDate, IssueDate (nullable), DueDate, Status, Subtotal, TaxRate, TaxAmount, Total, AmountPaid, Notes, PaymentDetails, LastModifiedDate, ArchivedAt`. `InvoiceNumber` is auto-incrementing *per business* (e.g. `INV-0001`, `INV-0002`, each business starts its own sequence) — needs a per-business counter generated transactionally: a `BusinessInvoiceCounter` row (one per business) incremented under row-level locking within the same transaction as invoice creation, to avoid race conditions when multiple Staff users create invoices concurrently. (A native Postgres sequence per business was considered and rejected: it would mean dynamically running `CREATE SEQUENCE` on every business registration, which doesn't fit a system where tenants are created at runtime.) Tax is calculated at the invoice level (single `TaxRate`/`TaxAmount` against the subtotal), not per line item. Every computed money value (`LineTotal`, `Subtotal`, `TaxAmount`, `Total`) is rounded to 2 decimals, midpoints away from zero; balance checks use the stored values. `ArchivedAt` follows the same nullable-timestamp pattern as Client. `CreatedAtDate` is set at row creation (while still `Draft`) for audit purposes. `IssueDate` is `null` while `Draft` and is never directly editable by the business — it's set automatically, and becomes immutable, the moment the invoice is sent (`Draft → Unpaid`). `AmountPaid` (default 0) is the sum of the invoice's non-voided payments (see "Partial payments" below); the **balance due** is `Total − AmountPaid` and is derived, not stored. `DueDate` remains editable like other fields only while still `Draft`, per the existing edit-lock rule. `PaymentDetails` is nullable free-text, mirroring `Business.PaymentDetails`: when an invoice is created, it is populated from the business's *current* `PaymentDetails` value at that moment, unless the caller explicitly supplies an override at creation time; once set, it does not retroactively track later changes to the business's default — the same "fixed once set" treatment the system already applies to other invoice state (e.g. `IssueDate` once sent). Like other invoice content, it remains editable only while the invoice is still `Draft`, per the existing edit-lock rule — once sent, it is locked along with line items/due date/client. When populated (whether from the snapshot or an explicit override) it appears on the invoice PDF and in the Send/Resend and overdue-reminder email bodies (see "Invoice email delivery" below); when null/empty, nothing renders for it anywhere.
- **InvoiceLineItem** — `Id, InvoiceId, Description, Quantity, UnitPrice, LineTotal`
- **Payment** — one entry in an invoice's payment ledger: money the business records as received. `Id, BusinessId, InvoiceId, Amount, PaidAt (date), Method (optional), Reference (optional), IdempotencyKey, RecordedByUserId (nullable), CreatedAt, VoidedAt (nullable), VoidedByUserId (nullable), VoidReason (nullable)`. A payment is never deleted; a mistake is corrected by **voiding** it, which sets the three `Void...` fields and keeps the row. `RecordedByUserId` and `VoidedByUserId` are user identity ids. `RecordedByUserId` is null only for payments created by the migration of invoices that were already `Paid`. See "Partial payments" below.
- **Notification** — record of an email-based notification sent to a client: an overdue reminder (automatic, via the Kafka pipeline) or an invoice-sent/resent copy (manual, via Send/Resend — see "Invoice email delivery" below). `Id, InvoiceId, NotificationType (OverdueReminder | InvoiceSent), Status (Pending | Sent | Failed), SentAt (nullable), Channel, Message, SourceEventId, AttemptCount, NextAttemptAt (nullable), LockedUntil (nullable)`. The last three drive automatic retry of overdue reminders (see "Overdue reminder delivery and retry" below): `AttemptCount` (default 0) counts the delivery attempts claimed so far, `NextAttemptAt` is the earliest time of the next automatic attempt (null means no automatic attempt will follow), and `LockedUntil` is the expiry of the current claim on the row (the **lease**). `InvoiceSent` rows are never retried automatically. `SourceEventId` (unique) ties the notification back to what triggered it: the Kafka event's `eventId` for an `OverdueReminder`, or a freshly generated `Guid` per attempt for an `InvoiceSent` row (Send and Resend each generate their own `SourceEventId` — there is no Kafka event on this path). The row is inserted as `Pending` *before* the send is attempted, not after, in both cases — so a crash between sending and recording never silently loses the fact that an attempt was made. For an `OverdueReminder`, a repeated attempt after such a crash is protected against a duplicate email by the provider idempotency key (see "Overdue reminder delivery and retry" below). See `architecture.md`'s overdue-notification pipeline and "Invoice send/resend email delivery" sections for the full sequences.

### Invoice amounts and precision

Line item quantities, unit prices and the tax rate are limited to the precision the system stores, so that the totals computed from a request are the totals computed from the stored invoice. The tax rate is entered as a percentage in the UI and exchanged and stored as a fraction (7.125% is `0.07125`). See `architecture.md`'s "Input precision and totals".

Quantities, unit prices and invoice totals also have maximum values, so that no amount can exceed what the system can calculate and store. Each maximum is inclusive. The invoice total is the total including tax, calculated from the request's line items and tax rate. Because quantities, unit prices and the tax rate cannot be negative, limiting the total also limits every line total, the subtotal and the tax amount.

Decimal places are counted on the numeric value, so trailing zeros do not count (`1.500` has one decimal place).

- The system shall accept a line item `quantity` and `unitPrice` with at most 2 decimal places.
- If a create or update request has a line item `quantity` or `unitPrice` with more than 2 decimal places, then the system shall reject the request with `400` and a validation error naming that field, and shall save nothing.
- The system shall accept a tax rate with at most 4 decimal places as a percentage, which is at most 6 decimal places as the fraction in `taxRate`.
- If a create or update request has a `taxRate` with more than 6 decimal places, then the system shall reject the request with `400` and a validation error naming that field, and shall save nothing.
- The system shall store an accepted quantity, unit price and tax rate without rounding (for example, 7.125% and 14.975%).
- If a quantity or unit price in the invoice form has more than 2 decimal places, or the tax rate has more than 4, then the system shall show an error on that field and shall not submit the form.
- When the invoice form submits a tax rate, the system shall send the exact fraction for the entered percentage, with no binary floating-point residue.
- When the edit form loads an invoice, and when the invoice detail page or the invoice PDF shows the tax rate, the system shall show the stored rate without rounding it.
- While the invoice form holds valid values, the system shall preview the same line totals, subtotal, tax amount and total that the server computes for those values.
- When an invoice is saved again with unchanged line items and tax rate that were accepted under these rules, the system shall produce the same line totals, subtotal, tax amount and total as before.
- When the system is upgraded to these rules, the system shall not change or recalculate any existing invoice or line item value.
- The system shall accept a line item `quantity` of at most 1,000,000.
- The system shall accept a line item `unitPrice` of at most 1,000,000,000.
- The system shall accept an invoice whose total including tax is at most 999,999,999,999.99.
- If a create or update request has a line item `quantity` or `unitPrice` above its maximum, then the system shall reject the request with `400` and a validation error naming that field, and shall save nothing.
- If a create or update request has an invoice total above 999,999,999,999.99, then the system shall reject the request with `400` and a validation error naming the line items, and shall save nothing.
- If a create or update request exceeds any of these maximums, however large the value, then the system shall not respond with `500`.
- If a quantity or unit price in the invoice form is above its maximum, then the system shall show an error on that field and shall not submit the form.
- If the invoice form's total including tax is above 999,999,999,999.99, then the system shall show an error stating that maximum and shall not submit the form.

**Known limit:** an invoice saved before these rules may have totals computed from values with more precision than was stored. Its totals stay as they are, but saving such a `Draft` again recalculates them from the stored values and may change them. An invoice saved before the maximums existed may exceed them. It stays as it is, but saving such a `Draft` again is rejected until its values are within the maximums.

### Status workflow
Statuses are `Draft`, `Unpaid`, `PartiallyPaid`, `Overdue`, `Paid` and `Cancelled`.

| Transition | Trigger |
|---|---|
| `Draft → Unpaid` | Manual: the business finalizes and sends the invoice. This is the only transition that sets `IssueDate` |
| `Unpaid → PartiallyPaid` | A payment is recorded that leaves a balance due |
| `Unpaid/PartiallyPaid → Overdue` | Automatic: the background job, once the due date has fully passed (see "Overdue eligibility" below) |
| `Unpaid/PartiallyPaid/Overdue → Paid` | A recorded payment brings the balance due to zero, including through "mark paid" |
| `Draft/Unpaid/Overdue → Cancelled` | Manual; only while the invoice has no non-voided payment; not allowed once `Paid` |
| `Paid → Overdue`, `Paid → PartiallyPaid`, `Paid → Unpaid` | A payment is voided |
| `PartiallyPaid → Overdue`, `PartiallyPaid → Unpaid` | A payment is voided (`PartiallyPaid → Overdue` is also the automatic transition above) |

`Cancelled` is terminal: no transition leads out of it. `Overdue` takes priority over `PartiallyPaid`: an `Overdue` invoice that is partly paid stays `Overdue`. Every status change goes through the invoice's single guarded transition method (see `architecture.md`'s "Domain invariants: centralized status transitions").

**Overdue eligibility:** an invoice is flagged `Overdue` only once its due date has fully passed, not on the due date itself. Dates are evaluated in UTC; per-business time zones are not supported.

- When the background job runs, the system shall transition an invoice to `Overdue` only if its status is `Unpaid` or `PartiallyPaid`, it is not archived (`ArchivedAt` is null), and its `DueDate` is earlier than the start of the current day in UTC (`DueDate < today 00:00 UTC`).
- While the current UTC date is the invoice's due date, the system shall not flag the invoice `Overdue`.
- The invoice becomes eligible to be flagged from 00:00 UTC on the day after its due date.

### Partial payments

A business records payments it has received against an invoice. The system moves no money. See `architecture.md`'s "Partial payments".

**Ledger**

- The system shall never delete a payment.
- The system shall keep an invoice's `AmountPaid` equal to the sum of the amounts of its non-voided payments.
- When the system records or voids a payment, the system shall save the payment, `AmountPaid` and any status change in one transaction, so that either all or none are applied.

**Recording a payment**

A request supplies `amount`, `paidAt`, an `idempotencyKey` (a GUID) and, optionally, `method` (at most 50 characters) and `reference` (at most 200 characters).

- The system shall allow any member of the business (Owner or Staff) to record a payment.
- When a payment is recorded for an `Unpaid`, `PartiallyPaid` or `Overdue` invoice, the system shall add the payment with the caller as `RecordedByUserId` and increase `AmountPaid` by its amount.
- If the invoice is `Draft`, `Paid` or `Cancelled`, then the system shall reject the payment with `400`.
- If the amount is not greater than zero, has more than 2 decimal places, or exceeds the balance due, then the system shall reject the payment with `400`.
- If `paidAt` is more than one day after the current UTC date, then the system shall reject the payment with `400`. There is no earliest allowed date.
- If the request has no idempotency key, or the key is not a GUID, then the system shall reject it with `400`.
- If `method` or `reference` exceeds its length limit, then the system shall reject the payment with `400`.
- If the invoice is archived, then the system shall reject a new payment with `400`.
- If a request repeats an idempotency key already used for that invoice with the same amount and `paidAt`, then the system shall record nothing and shall return the current invoice, even if the invoice's status, balance or archived state would now reject a new payment.
- If a request repeats an idempotency key already used for that invoice with a different amount or `paidAt`, then the system shall record nothing and shall return `409 Conflict`.
- When a payment leaves a balance due on an `Unpaid` invoice, the system shall set the status to `PartiallyPaid`.
- When a payment leaves a balance due on a `PartiallyPaid` or `Overdue` invoice, the system shall keep its status.
- When a payment brings the balance due to zero, the system shall set the status to `Paid`.

**Mark paid**

- When a member marks an `Unpaid`, `PartiallyPaid` or `Overdue` invoice as paid, the system shall record one payment for the whole balance due, dated the current UTC date and attributed to the caller, and shall set the status to `Paid`.
- When a member marks as paid such an invoice whose balance due is zero, the system shall set the status to `Paid` without recording a payment.
- If the invoice is archived, then the system shall reject a mark-paid request with `400` and change nothing.

**Voiding a payment**

Voiding is also how a wrongly `Paid` invoice is reverted.

- The system shall allow only the Owner to void a payment, and shall reject a Staff request with `403`.
- If the invoice or payment does not belong to the caller's business, or the payment does not belong to the invoice, then the system shall return `404`.
- If the payment is already voided, then the system shall return `400`.
- If no reason is supplied, or the reason exceeds 500 characters, then the system shall return `400`.
- If the invoice is archived, then the system shall return `400` and change nothing.
- When the Owner voids a payment, the system shall record `VoidedAt`, `VoidedByUserId` and `VoidReason` and shall reduce `AmountPaid` by the payment's amount.
- When a payment is voided on an `Overdue` invoice, the system shall leave its status `Overdue`.
- When a payment is voided on a `Paid` or `PartiallyPaid` invoice, the system shall set the status to the first of these that applies: `Overdue` if the due date has fully passed (the rule under "Overdue eligibility"); otherwise `PartiallyPaid` if `AmountPaid` is greater than zero; otherwise `Unpaid`.
- When voiding sets an invoice to `Overdue`, the system shall not queue an overdue event or send an automatic reminder.

**Cancelling**

- If an invoice has a non-voided payment, then the system shall reject a cancel request with `400` and change nothing.

**What the business and client see**

- The system shall return `amountPaid` and `balanceDue` with every invoice, including in list responses.
- The system shall return the `payments` array, including voided payments, only in single-invoice responses. Each item carries `id`, `amount`, `paidAt`, `method`, `reference`, `createdAt`, `voidedAt` and `voidReason`.
- While an invoice's `AmountPaid` is greater than zero and less than its `Total`, the UI shall show a "Partially paid" badge, including when the status is `Overdue` (alongside the `Overdue` badge).
- The invoice list's status filter shall offer `PartiallyPaid`. It matches on status only, so a partly paid `Overdue` invoice appears under `Overdue`.
- The invoice detail page shall show the amount paid, the balance due and the payment history, including voided payments and their reasons.
- While an invoice is `Unpaid`, `PartiallyPaid` or `Overdue` and not archived, the detail page shall offer a "Record payment" dialog and the "Mark paid" action.
- The UI shall offer "Void", requiring a reason, only to the Owner and only while the invoice is not archived.
- While an invoice is archived, the UI shall hide "Record payment", "Mark paid" and "Void".
- While an invoice's `amountPaid` is greater than zero, the UI shall hide "Cancel".
- When the API rejects a record-payment or mark-paid request with an error response (including `400` and `409`), the UI shall show the returned message and refetch the invoice, so that no dialog or page keeps showing a stale balance.
- When the API rejects a record-payment or mark-paid request with `400`, the UI shall keep the dialog open.
- While the "Record payment" dialog is open after a rejection with `400`, the UI shall show the refetched balance due, validate the amount against it and keep the typed values.
- The dashboard's outstanding total shall be the sum of the balance due over `Unpaid`, `PartiallyPaid` and `Overdue` invoices that are not archived, and its counts by status shall include `PartiallyPaid`.
- While an invoice's `AmountPaid` is greater than zero, the invoice PDF and the invoice email (Send/Resend) shall show the amount paid and the balance due.

**Existing paid invoices**

- When the system is upgraded, the system shall give each existing `Paid` invoice with a `Total` greater than zero one payment for its `Total`, with `RecordedByUserId` null and a note that it was recorded before payment tracking, and shall set its `AmountPaid` to its `Total`.

### Concurrent changes to an invoice

Two writers (two users, or a user and the overdue background job) can read the same invoice and then both try to change it. A write based on a stale read must never overwrite a newer change. A read is **stale** when the invoice has changed since the system read it in order to make that write. Invoices use optimistic concurrency based on PostgreSQL's `xmin` system column; no data column is added. See `architecture.md`'s "Optimistic concurrency on `Invoice`".

- If a write to an invoice is based on a stale read, then the system shall not overwrite the newer change.
- If an update, send, mark-paid, cancel, archive, record-payment, or void-payment request loses such a conflict, then the system shall change nothing, including the invoice's line items and payments.
- If an update, send, mark-paid, cancel, archive, record-payment, or void-payment request loses such a conflict, then the system shall return `409 Conflict` with a human-readable `title` that tells the user the invoice was changed and to review it and retry.
- If a send request loses such a conflict, then the system shall not send the invoice email.
- While the overdue background job holds an invoice it has claimed, the system shall make other writes to that invoice wait until the job commits, after which a write based on the earlier read loses the conflict.
- If the overdue background job's save conflicts, then the system shall commit nothing from that batch: no status changes and no outbox rows. Batches already committed remain.
- When the overdue background job's save conflicts, the system shall re-read the eligible invoices and retry the batch with their fresh state, up to a bounded number of retries.
- If every retry conflicts, then the system shall leave the remaining work to the next scheduled pass.
- When the frontend receives `409` from an invoice action or edit, the system shall show the returned message and refetch the invoice.

**Edit form after a conflict**

These rules apply when saving the edit form returns `409` and the refetched invoice is still `Draft`. Overwriting is then an explicit choice by the user, never the result of simply saving again.

- When saving the edit form returns `409`, the system shall keep the typed values and shall show the returned message with two choices: "Reload current invoice" and "Keep my changes".
- While neither choice has been made, the system shall disable Save and shall not submit the form by any other means (for example, the Enter key).
- When the user chooses "Reload current invoice", the system shall discard the typed values, load the current server values into the form, dismiss the warning and enable Save.
- If the current invoice cannot be loaded after the user chooses "Reload current invoice", then the system shall keep the typed values and the warning.
- When the user chooses "Keep my changes", the system shall keep the typed values, dismiss the warning and enable Save.
- When the user saves after choosing "Keep my changes", the system shall replace the invoice's editable content with the form's values, overwriting the other change.
- If a later save returns `409`, then the system shall show the warning and both choices again.
- If the refetched invoice is no longer `Draft`, then the system shall show that the changes were not saved and that the invoice can no longer be edited, and shall offer neither choice.

### Permissions
Role is now a property of a `UserBusinessMembership`, not of a person's identity — the same identity can be Owner of one business and Staff of another, each independently.
- **Owner**: full CRUD on clients/invoices in that business + can record and void payments + can create, deactivate, and reactivate other memberships for that business. Exactly one Owner membership exists per business (the person who registered it, or who later used "Add a business" — see "Multi-business membership" below) — a business's Owner membership cannot be duplicated, and **an Owner can never deactivate their own membership in that business**, so a given business can never end up with no one able to manage its users. This invariant is per-business: it does not restrict how many *different* businesses the same identity may be Owner of at once.
- **Staff**: full CRUD on clients/invoices in that business and can record payments (including "mark paid"); no voiding of payments and no user management. This includes the Users screen itself — the frontend hides the Users nav tab and page from Staff entirely, though `GET /api/users` remains callable by any authenticated user at the API layer (unchanged). Deactivating a Staff membership only affects that person's access to that one business — any other membership they hold elsewhere is untouched.

### Multi-user onboarding
First registration creates the Business + its Owner user. Owner adds Staff users directly from the UI (email + auto-generated temp password, emailed via the `IEmailSender` abstraction) — no separate invite-token flow.

## Forced password change for temp-password logins

A Staff user created via the Multi-user onboarding flow above receives an auto-generated temp password by email. Logging in with a temp password must not grant normal access to the system until the user has set their own password — this is standard security practice for temp-password flows, so a password nobody but the business chose (and that passed through an email) isn't left as the account's permanent credential.

- The identity's `MustChangePassword` flag is set `true` at the moment a Staff user's temp password is created (alongside the existing temp-password email), and cleared to `false` only on that user's next successful password change via the flow described here.
- On login, the API reports `MustChangePassword` back to the caller alongside the existing login response; the SPA must redirect to a forced change-password screen and block navigation to anything else in the app until the change succeeds — the user keeps the JWT already issued (it remains valid and usable to perform the change) but cannot reach clients, invoices, or any other screen while the flag is still `true`.
- The forced change happens **mid-session, with the user's current (temp) password known to them** — this is a different situation from "I forgot my password entirely," which the existing self-service forgot-password/reset-password flow (reset token via email) already covers. The two flows are independent and neither replaces the other: forgot-password/reset-password is unaffected by this feature.
- Completing the forced change requires only a new password meeting the same password-strength rules as every other password set in the system — the user does not need to re-supply their current (temp) password, since already holding a valid JWT issued at the moment they logged in with it is proof enough; on success, `MustChangePassword` clears to `false` and the user has normal access from then on, with no new login required.
- This flow applies only to Staff users created with a temp password. A newly-registered Owner chooses their own password at registration, so `MustChangePassword` is always `false` for a freshly registered Owner.

## Account lockout

Repeated wrong passwords temporarily lock a person's login, to limit password guessing. A lockout belongs to the user identity, not to a membership, so it applies to Owners and Staff alike and to every business the identity belongs to. See `architecture.md`'s "Account lockout".

**Locking**

- When 5 consecutive password attempts at login fail for an identity, the system shall lock that identity for 15 minutes.
- When login attempts for one identity fail concurrently, the system shall count every failed attempt made while the identity is not locked, so that parallel guessing cannot undercount.
- While an identity is locked, the system shall reject every login for it, including one with the correct password.
- While an identity is locked, the system shall not count further attempts or extend the lockout.
- When the 15 minutes have passed, the system shall accept the correct password again and shall count failures from zero.

**What the caller sees**

- When the system rejects a login because the identity is locked, the system shall return the same `401` status and generic message as for a wrong password.
- The login response shall not reveal that an identity is locked or whether an email address has an account.
- When a login names an email that has no identity, the system shall respond as it did before lockout was introduced and shall record nothing.

**Clearing**

- When a login's password is accepted, the system shall reset the identity's failed-attempt count to zero.
- When a password reset through the forgot-password flow succeeds, the system shall clear the identity's failed-attempt count and any lockout.
- If a password reset fails (for example, an invalid token or a password that is too weak), then the system shall leave the count and lockout unchanged.

**Scope**

- The system shall have lockout enabled for every identity, both existing and newly created.
- A lockout shall not affect tokens already issued: a signed-in session keeps working, including "switch business".
- The system shall keep per-IP rate limiting on the auth endpoints.
- This behaviour adds no UI change.

**Known limit — deliberate lockout:** someone who knows an email address can lock that account by submitting wrong passwords, and can do so again after each lockout ends. A successful password reset unlocks the account.

## Multi-business membership

One person's email identity can belong to more than one business — as Owner of one and Staff of another, or Staff of several, or Owner of several. This replaces the earlier 1:1 assumption (one `User` row = one business), under which registering a second business with an email already in use anywhere would fail outright at the credential-store layer.

**Identity vs. membership:** a person's login credential (email + password + `MustChangePassword`) is one thing, globally unique; which business(es) they belong to, and what role they hold in each, is modeled separately as a `UserBusinessMembership` row per (person, business) pair. See the Domain model above for the full shape.

**Registering a new business:**
- `POST /api/auth/register` (unauthenticated) creates a brand-new identity + a new business + an Owner membership, exactly as before, **only when the submitted email has no existing identity**. If the email already belongs to an existing identity, registration is rejected (`409 Conflict`) — the response directs the caller to log in and use "Add a business" instead, rather than silently reusing or colliding with the existing account.
- An **already logged-in** identity can register an additional business via a separate action ("Add a business"), which creates the new business plus a new Owner membership for the caller's existing identity — no new identity or password is created — and immediately switches the caller's active session into the new business (see "Switching business" below).
- The same existing-identity question applies to Owner-created Staff invites: if the invited email already has an identity, a new Staff membership is attached to that existing identity (no new temp password generated, and no new identity created) rather than failing or duplicating the account; the invited person is notified by email to log in with their existing password. If the invited email has no identity yet, the Staff invite behaves exactly as before (temp password, `MustChangePassword = true`).

**Logging in with multiple memberships:** `POST /api/auth/login` still takes `{ email, password }`. If the credentials match an identity with exactly one `Active` membership, login behaves exactly as it always has — this is, and must remain, the common case with zero visible change. If the identity has credentials matching but **zero** active memberships, login fails identically to a bad password (no information is leaked about which part failed). If the identity has **more than one** active membership, login does not issue a usable access token on this call; instead it returns a short-lived, single-purpose token and the list of businesses/roles the identity can choose from, and the caller must complete the login via `POST /api/auth/select-business` with the chosen business — see `architecture.md`'s Auth routes for the exact shapes. A membership that is `Deactivated` never appears as a selectable option and can never be logged into, even if other memberships for the same identity are active.

**Switching business:** once logged in, a person whose identity holds more than one active membership can switch their active session to a different one of their own businesses via an explicit "switch business" action, without re-entering their password. The server always re-validates that the caller's identity actually holds an active membership in the requested business before issuing a new token scoped to it — a client can never switch into a business it doesn't belong to by supplying an arbitrary business id. Switching issues a brand-new JWT scoped to the new business/role; the previous token is not revoked and remains usable until it naturally expires, consistent with this system's existing no-refresh-token, no-revocation design (see the Auth row above).

**Permissions remain per-business:** the "exactly one Owner per business" rule, and "an Owner can never deactivate their own account," are unaffected by multi-business membership — both are evaluated per business, not per identity. The same identity being Owner of two businesses does not create a second Owner of either individual business, and does not let that identity deactivate its own membership in either one.

## Business payment details

Businesses can maintain a default payment note — bank account details, a payment link, or other payment instructions — so clients know how to pay. This is the business's first dedicated settings/profile concept; no such screen or field existed before it.

- **Who can edit it:** any authenticated member of the business — Owner or Staff — can view and edit `Business.PaymentDetails`. This is a deliberate exception to the otherwise Owner-gated pattern for business-wide settings (e.g. user management, which is Owner-only — see Permissions below): payment details are treated as everyday business information rather than an administrative control, so no role restriction applies.
- **Where it lives:** a new settings screen, reachable by all authenticated users of the business (not role-filtered, unlike the Users screen), lets a user view the business's current `PaymentDetails` and save changes to it.
- **Effect on invoices:** see `Invoice.PaymentDetails` in the Domain model above, and "Invoice email delivery" below, for how the business-level default flows onto individual invoices (snapshot at creation, overridable) and from there to what the client sees.

## Invoice email delivery

Sending an invoice (`Draft → Unpaid`) emails the client a copy of the invoice — the PDF as an attachment, plus the invoice's details (invoice number, amount, due date) in the email body — using the same `IEmailSender` abstraction as the rest of the system. When the invoice's `PaymentDetails` is set (whether snapshotted from the business default or explicitly overridden — see the Domain model above), the email body also includes a payment-details line alongside the other invoice details, so the client can see how to pay without needing to open the attached PDF; when `PaymentDetails` is null/empty, the line is omitted entirely from both the email body and the PDF. The status transition itself always succeeds on its own merits; email delivery is attempted as a best-effort side effect and never blocks or reverses the transition. The outcome of each attempt (`Sent` or `Failed`) is recorded as its own `Notification` row (`NotificationType = InvoiceSent`) and reported back to the caller separately from the transition result, so the UI can distinguish "sent successfully" from "sent, but email delivery failed."

While the invoice's `AmountPaid` is greater than zero, the email body and the PDF also show the amount paid and the balance due (see "Partial payments" above).

Because email delivery isn't guaranteed, a business can **resend** the same invoice email at any time after it has first been sent — for an invoice in `Unpaid`, `PartiallyPaid`, `Overdue`, `Paid`, or `Cancelled` status (any status other than `Draft`), resending is just "send the client another copy of this invoice," independent of payment status. A resend does not transition the invoice's status and does not reactivate the Draft-only edit lock — it only re-delivers the same PDF+details email and records another `Notification` row (fresh `SourceEventId`, same `NotificationType = InvoiceSent`).

**Accepted limitation:** unlike the overdue-reminder path, nothing automatically retries a `Failed` row, or a `Pending` row left behind by a process crash mid-send, on this path. The automatic retry described in "Overdue reminder delivery and retry" below never picks up `InvoiceSent` rows. A human notices (e.g. a `Failed` or stuck `Pending` row in the Notifications list) and resends manually.

**Overdue reminder email content:** the automatic, Kafka-driven overdue reminder (`NotificationType = OverdueReminder`) is structured the same way as the Send/Resend invoice email above — a greeting, the invoice's amount due and due date, and a closing line — with the invoice PDF attached, instead of a single bare status sentence with no attachment. The wording differs because the framing differs (a reminder that payment is late, not "here's a copy of your invoice"), but a client reading either email should recognize them as the same kind of correspondence from the same business. For the same reason, when the invoice's `PaymentDetails` is set, the overdue reminder's body also includes the payment-details line, not just the attached PDF — treating the body text inconsistently with the Send/Resend email (payment details in the PDF but silently missing from the reminder's own text) would undercut the "same kind of correspondence" goal this section already states; when `PaymentDetails` is null/empty, the line is omitted here too, same as Send/Resend. The Kafka event itself stays lightweight (invoice/client summary fields only, no line items). The amount due in a reminder is the invoice's balance due. The reminder body is built at each delivery attempt from the invoice's current data, and the `Notification`'s `Message` records what was last sent; while `AmountPaid` is greater than zero, the body also shows the invoice total and the amount paid. The PDF is generated from the database at send time, the same way the Send/Resend handlers do. See `architecture.md`'s overdue-notification pipeline section for the exact sequence and template.

**No reminder for an invoice that is no longer owed:** an invoice can change status (e.g. to `Cancelled` or `Paid`) or be archived after its overdue event is queued and before the consumer processes it. An invoice is **no longer owed** when its status is not `Overdue` or it is archived (`ArchivedAt` is set): an archived invoice is treated as closed, even if its status is still `Overdue`. This rule applies to the automatic overdue reminder only, not to manual Resend.

The check is made twice: when the event is received, and again before every delivery attempt.

- When the system receives an overdue event that has no `Notification`, the system shall look up the invoice's current status and `ArchivedAt`, scoped by the event's `invoiceId` and `businessId`.
- If the invoice is found and is no longer owed when the event is received, then the system shall not create a `Notification` and shall commit the event's Kafka offset.
- If the invoice cannot be found when the event is received, then the system shall record a `Failed` `Notification` with no further automatic attempts and shall commit the event's Kafka offset.
- Before each delivery attempt, the system shall check again, scoped by the same invoice and business, that the invoice is still owed.
- If the invoice is no longer owed (or cannot be found) before a delivery attempt, then the system shall not generate the invoice PDF, shall not send the email, and shall set the `Notification` to `Failed` with no further automatic attempts.

### Overdue reminder delivery and retry

Receiving an overdue event and delivering its reminder are separate steps. Receiving records what is to be sent; a background process then delivers it and retries on failure. Retries do not depend on Kafka: a Kafka offset left uncommitted is not redelivered to a running consumer, and a later commit on the same partition skips past it.

**Receiving the event**

- When the system receives an overdue event with no existing `Notification` for an invoice that is still owed, the system shall record an `OverdueReminder` `Notification` with status `Pending`, an initial reminder body built at that moment (replaced at each delivery attempt), and `NextAttemptAt` set to the current time, and shall then commit the Kafka offset. Receiving an event shall not send email.
- If a `Notification` already exists for the event, in any status, then the system shall change nothing and shall commit the offset. This includes losing a race to record the same event.
- If an event cannot be parsed, then the system shall log it and commit its offset.
- If recording the event fails (for example, the database is unavailable), then the system shall not commit the offset and shall process the same event again after a 5-second delay, so that the event is never skipped.
- The system shall store a `Notification`'s `Message` without a length limit, so that a long reminder body cannot prevent the event from being recorded.

**Delivering the reminder**

- The system shall check for due reminders at a configurable interval (configuration key `Reminders:DispatchIntervalSeconds`, default 15 seconds).
- The system shall treat a reminder as due when it is an `OverdueReminder` with status `Pending` or `Failed`, `NextAttemptAt` is not null and not in the future, `LockedUntil` is null or in the past, and `AttemptCount` is less than 5.
- When the system takes a due reminder, the system shall claim it by setting it to `Pending`, setting a 5-minute lease and incrementing `AttemptCount`, and shall save the claim before sending.
- While multiple API instances are running, the system shall not allow two of them to claim the same reminder in the same claim.
- When an attempt is made for an invoice that is still owed, the system shall build the body from the invoice's current balance due, record it in the `Notification`'s `Message`, and email it to the client's current email address with the invoice PDF attached and the subject `Invoice {number} is overdue`.
- When the email provider accepts the reminder, the system shall set the `Notification` to `Sent`, set `SentAt`, and clear `NextAttemptAt`.
- If an attempt fails, then the system shall set the `Notification` to `Failed` and schedule the next attempt 1 minute, 5 minutes, 30 minutes or 2 hours later, after the first, second, third or fourth attempt respectively.
- If the fifth attempt fails, then the system shall leave the `Notification` `Failed` with no further automatic attempts.
- If a `Pending` reminder's lease expires after five attempts have been used, then the system shall set it to `Failed` with no further automatic attempts.
- The system shall record an attempt's outcome only if the `Notification` is not `Sent` and its `AttemptCount` still equals the value set by that attempt's claim; otherwise the system shall discard the outcome.

**Preventing duplicate emails**

- The system shall send each attempt with the provider idempotency key `overdue-reminder/{SourceEventId}/{short hash of the recipient address and balance due}`, so that attempts to the same address for the same balance share a key, and neither a corrected client email address nor a changed balance blocks the retry.
- While the recipient address and balance due are unchanged, the system shall keep the content of a reminder identical across its attempts where practical.
- If the provider reports that another request with the same key is still in progress, then the system shall treat the attempt as failed and retry it on the schedule above.
- If the provider reports that the key was already used with different content, then the system shall set the `Notification` to `Failed` with no further automatic attempts and shall log the reason, so that a possible duplicate is not sent.

**Limits**

- A change to the balance due between attempts produces a new key. If an earlier attempt did reach the provider without its outcome being recorded, the client receives a second reminder showing the new balance.
- The provider remembers an idempotency key for 24 hours. The retry schedule spans under 3 hours; duplicate protection does not extend to an attempt made more than 24 hours after an earlier one (for example, after a long outage).
- **Known limit:** `Pending` and `Failed` reminder rows that existed before this behaviour was introduced are left as they are. They have no `NextAttemptAt` and are never retried automatically, and a redelivery of their event changes nothing.
- Delivery and retry add no API or UI change.

## Running more than one API instance

Several API instances may run against the same database and Kafka broker without doing the same background work twice or rejecting each other's tokens. The live deployment remains a single instance. See `architecture.md`'s pipeline sections and "Running multiple API instances and behind a proxy".

**Flagging overdue invoices**

- When the overdue background job runs, the system shall claim eligible invoices in batches of at most 100, skipping invoices locked by another transaction, until no claimable invoice remains.
- While multiple API instances are running, the system shall flag each eligible invoice `Overdue` only once and shall queue only one overdue event for that transition.

**Publishing events**

- When the system publishes queued events, the system shall claim eligible events oldest first, in batches of at most 20 with one transaction per batch, skipping events claimed by another instance, until no eligible event remains.
- The system shall treat an unprocessed event as eligible when its `NextAttemptAt` is empty or not in the future.
- The system shall publish events to the topic configured by `Kafka:OverdueTopic`.
- When the broker acknowledges an event, the system shall mark it processed.
- If publishing an event fails, including when no acknowledgement arrives within 10 seconds, then the system shall leave it unprocessed, increment its `AttemptCount`, set `NextAttemptAt` to the current time plus the lesser of 15 seconds × 2^(`AttemptCount` − 1) and 1 hour, and continue with the next event.
- The system shall retry a failed event without an attempt limit.
- While a failed event is waiting for its next attempt, the system shall continue to publish other eligible events.
- If 3 consecutive publishes fail, then the system shall stop publishing until the next scheduled run.
- The system shall require acknowledgement from all in-sync replicas and shall publish with an idempotent producer.
- The system shall deliver each queued event at least once. An event may be delivered more than once; the receiving step records only one `Notification` per event.

**Kafka topic**

- When the system starts, the system shall create the configured overdue topic (`Kafka:OverdueTopic`, default `invoice-overdue`) if it does not exist, with the configured partition count (`Kafka:OverdueTopicPartitions`, default 3) and replication factor 1.
- If the topic exists with fewer partitions than configured, then the system shall increase them to the configured count.
- The system shall not publish or consume events until the topic is ready.
- If Kafka is unavailable at startup, then the system shall keep the API running and retry the topic setup.

**Password-reset tokens**

- The system shall store the keys that protect password-reset tokens in PostgreSQL under a fixed application name.
- When a valid, unexpired reset token is submitted to any instance, including after a restart or redeploy, the system shall accept it.
- **Known limit:** these keys are stored unencrypted at rest.

**Client address and protocol behind a proxy**

- When a request arrives from a network listed in `ForwardedHeaders:KnownNetworks`, the system shall take the client IP address and protocol from the forwarded headers, before applying rate limiting.
- If a request arrives from any other address, then the system shall ignore its forwarded headers.
- While `ForwardedHeaders:KnownNetworks` is empty (the default), the system shall ignore all forwarded headers.
- The production deployment shall trust the Docker private network ranges `172.16.0.0/12` and `192.168.0.0/16`, since the API is reachable only through the reverse proxy there.

**Known limit — auth rate limiting:** each instance counts auth requests in its own memory, so the effective limit grows with the number of instances and resets on restart. A shared (distributed) limiter is out of scope.

## In scope

- Business + Owner registration/login; Owner-created, Owner-deactivated, and Owner-reactivated Staff memberships (an Owner can never deactivate their own membership in that business); JWT auth, scoped to one active business per token; a business-selector screen at login when one identity's credentials match more than one active membership, and an explicit switch-business action afterward — see "Multi-business membership"; self-service forgot-password/reset flow; forced password-change flow for temp-password logins (distinct from the self-service flow, mid-session with a known current password)
- Temporary account lockout after repeated failed logins — see "Account lockout"
- Client CRUD (soft-delete via `ClientStatus.Removed`, not hard delete)
- Invoice CRUD with line items (archive via `ArchivedAt`, not hard delete), full status workflow above
- Partial payments: a per-invoice payment ledger, a `PartiallyPaid` status, Owner-only voiding, and balance-due amounts in the dashboard, PDF and emails — see "Partial payments"
- Optimistic concurrency on invoices, so a write based on a stale read never overwrites a newer change — see "Concurrent changes to an invoice"
- Kafka-driven overdue pipeline: background job flags overdue invoices → publishes event → consumer records a `Notification` → a background dispatcher sends a structured reminder email (letter format, PDF attached) via Resend, with bounded automatic retry and duplicate protection — see "Overdue reminder delivery and retry"
- Invoice email delivery on Send (PDF attachment + invoice details in body), with a manual Resend capability for any invoice past `Draft`; delivery outcome (`Sent`/`Failed`) tracked per attempt via `Notification` records and reported separately from the Send/Resend action's own (always-independent) success
- Business-wide default payment details (`Business.PaymentDetails`), viewable/editable by any authenticated business member (Owner or Staff) via a new settings screen; a per-invoice `PaymentDetails` override, snapshotted from the business's current default at invoice creation (or set explicitly), editable only while the invoice is `Draft`, and shown to the client on the invoice PDF and in the Send/Resend/overdue-reminder email bodies when present
- Notifications list view
- Safe operation of more than one API instance (row claiming for the overdue scan and event publishing, application-managed Kafka topic, shared password-reset keys, trusted forwarded headers) — see "Running more than one API instance"
- Invoice list with filtering (status, client, date range) + dashboard summary (outstanding total, overdue count, etc.)
- Responsive mobile support — a single breakpoint (~768px): below it, a collapsible hamburger/drawer navigation replaces the desktop header nav, and list views (Clients/Invoices/Users/Notifications) render as cards instead of tables; forms and dialogs get touch-target sizing (44×44px minimum). Tablet-width screens inherit the unchanged desktop layout — no dedicated intermediate tablet treatment.
- PDF export of an invoice
- Swagger/OpenAPI docs
- Full `docker-compose` stack (API, Postgres, Kafka in KRaft mode) — this is both the local dev environment and what's deployed live to the EC2 instance
- Live deployment: frontend on Vercel, backend stack on the AWS EC2 instance
- Kubernetes manifests as artifacts (not live)
- GitHub Actions CI for backend; Vercel's own pipeline for frontend
- Automated tests: backend unit tests (status transitions, overdue calculation, totals), backend integration tests (API against a real Postgres), a handful of frontend component tests
- README: run/build/test instructions, architecture overview, and a design decisions & trade-offs section (Resend sandbox-mode delivery limitation, AWS t3.micro RAM trade-off, why K8s manifests aren't live, etc.)

## Out of scope

- Real payment gateway integration (payments are recorded by hand)
- Refunds, credit notes, and overpayments or client credit
- Recurring invoices / invoice templates
- Multi-currency, i18n
- Actual live Kubernetes cluster deployment (manifests only)
- Advanced reporting/analytics beyond the basic dashboard summary
- Detecting that an edit form was opened before another user's already-saved change (the client supplies no invoice version) — see "Concurrent changes to an invoice"
- Distributed (cross-instance) rate limiting, encryption at rest of the password-reset protection keys, and running more than one replica in the Kubernetes manifests or the live deployment — see "Running more than one API instance"
