# Eternity Invoicing — Entity Relationship Diagram

Companion to `architecture.md` and `requirements.md`. Derived from the Domain entities, EF Core configurations, and the migration model snapshot (`ApplicationDbContextModelSnapshot.cs`). Rendered with [Mermaid](https://mermaid.js.org/).

If anything here conflicts with `architecture.md` / `requirements.md`, those documents win.

## Domain tables

```mermaid
erDiagram
    Businesses ||--o{ Clients : "has"
    Businesses ||--o{ Invoices : "has"
    Businesses ||--o{ UserBusinessMemberships : "has members"
    Businesses ||--|| BusinessInvoiceCounters : "numbers invoices via"
    Clients ||--o{ Invoices : "billed by"
    Invoices ||--|{ InvoiceLineItems : "contains"
    Invoices ||--o{ Notifications : "triggers"
    Invoices ||--o{ Payments : "paid by"
    AspNetUsers ||--o{ UserBusinessMemberships : "belongs via UserId"

    Businesses {
        uuid Id PK
        string Name "max 200"
        string Email "max 256"
        string PaymentDetails "nullable, max 2000"
    }

    BusinessInvoiceCounters {
        uuid BusinessId PK "1:1 with Businesses"
        int LastNumber "row-locked on invoice create"
    }

    UserBusinessMemberships {
        uuid Id PK
        uuid UserId FK "logical to AspNetUsers.Id"
        uuid BusinessId FK "logical to Businesses.Id"
        string Role "Owner or Staff"
        string Status "Active or Deactivated"
        datetime StatusChangedAt
    }

    Clients {
        uuid Id PK
        uuid BusinessId FK "logical"
        string Name "max 200"
        string Email "max 256"
        string Phone "max 50"
        string Address "max 500"
        string Status "Active or Removed"
        datetime StatusChangedAt
        datetime CreatedAtDate
        datetime LastModifiedDate
    }

    Invoices {
        uuid Id PK
        uuid BusinessId FK "logical"
        uuid ClientId FK "logical"
        string InvoiceNumber "INV-0001, unique per business"
        string Status "Draft, Unpaid, PartiallyPaid, Overdue, Paid, Cancelled"
        datetime CreatedAtDate
        datetime IssueDate "nullable, set on send"
        datetime DueDate
        decimal Subtotal
        decimal TaxRate "numeric(7,6), a 0 to 1 fraction"
        decimal TaxAmount
        decimal Total
        decimal AmountPaid "default 0, sum of non-voided payments"
        string Notes "nullable, max 2000"
        string PaymentDetails "nullable snapshot, max 2000"
        datetime LastModifiedDate
        datetime ArchivedAt "nullable, soft delete"
    }

    InvoiceLineItems {
        uuid Id PK
        uuid InvoiceId FK "enforced, cascade delete"
        string Description "max 500"
        decimal Quantity "numeric(18,2)"
        decimal UnitPrice "numeric(18,2)"
        decimal LineTotal
    }

    Payments {
        uuid Id PK
        uuid BusinessId FK "logical"
        uuid InvoiceId FK "enforced, restrict delete"
        decimal Amount "greater than 0"
        date PaidAt
        string Method "nullable, max 50"
        string Reference "nullable, max 200"
        uuid IdempotencyKey "unique per invoice"
        uuid RecordedByUserId "nullable, null = migrated"
        datetime CreatedAt
        datetime VoidedAt "nullable, null = counts"
        uuid VoidedByUserId "nullable"
        string VoidReason "nullable, max 500"
    }

    Notifications {
        uuid Id PK
        uuid InvoiceId FK "logical"
        uuid SourceEventId UK "idempotency key"
        string Status "Pending, Sent, Failed"
        string NotificationType "OverdueReminder or InvoiceSent"
        string Channel "max 50"
        string Message "text, unbounded"
        datetime SentAt "nullable"
        int AttemptCount "default 0"
        datetime NextAttemptAt "nullable, null = no automatic attempt"
        datetime LockedUntil "nullable, claim lease expiry"
    }

    OutboxMessages {
        uuid Id PK
        string Type "max 100"
        string Payload "JSON event"
        datetime OccurredAt
        datetime ProcessedAt "nullable, null = unpublished"
        int AttemptCount "default 0, failed publishes"
        datetime NextAttemptAt "nullable, null = eligible"
    }

    DataProtectionKeys {
        int Id PK
        string FriendlyName "nullable"
        string Xml "nullable, key material, unencrypted"
    }

    AspNetUsers {
        uuid Id PK
        string Email "max 256"
        string PasswordHash
        bool MustChangePassword "custom column"
        int AccessFailedCount "consecutive failed logins"
        datetime LockoutEnd "nullable, locked while in the future"
        bool LockoutEnabled "true for every identity"
    }
```

## Indexes and constraints

| Table | Index / constraint | Purpose |
|---|---|---|
| `Invoices` | **Unique** `(BusinessId, InvoiceNumber)` | Per-business numbering |
| `Invoices` | `(BusinessId, Status, DueDate)` | Filtered list, dashboard |
| `Invoices` | Partial `(DueDate) WHERE Status IN ('Unpaid', 'PartiallyPaid') AND ArchivedAt IS NULL` | Overdue scanner's cross-business claim |
| `Payments` | `(InvoiceId)`; **Unique** `(InvoiceId, IdempotencyKey)`; **FK → Invoices, ON DELETE RESTRICT** | Payment history; one row per idempotency key |
| `Invoices` | `(BusinessId, ArchivedAt)` | Active vs archived filtering |
| `Clients` | `(BusinessId, Status)` | Every client list query |
| `InvoiceLineItems` | `(InvoiceId)`; **FK → Invoices, ON DELETE CASCADE** | Line items belong to their invoice |
| `Notifications` | `(InvoiceId)`; **Unique** `(SourceEventId)` | One notification per source event (idempotent ingest) |
| `Notifications` | Partial `(NextAttemptAt) WHERE NextAttemptAt IS NOT NULL` | Reminder dispatcher's claim of due rows |
| `OutboxMessages` | `(ProcessedAt)` | Relay's claim of unpublished rows (also filtered by `NextAttemptAt`) |
| `UserBusinessMemberships` | **Unique** `(UserId, BusinessId)`; `(BusinessId)`; `(UserId)` | One membership per person per business |
| `BusinessInvoiceCounters` | PK = `BusinessId` | One counter row per business |

## Notes

- **Logical vs enforced relationships.** Only `InvoiceLineItems → Invoices` and `Payments → Invoices` are database foreign keys (plus the Identity tables' own FKs). All other links are logical: `BusinessId` scoping is applied in every handler via `ICurrentUserService`, not by a DB constraint. Cross-tenant access returns `404`.
- **Multi-tenancy.** `Clients`, `Invoices`, `Payments` and `UserBusinessMemberships` implement `ITenantScopedEntity` (`Id`, `BusinessId`). `Notifications` and `InvoiceLineItems` inherit tenancy through their invoice.
- **Identity split.** `AspNetUsers` is the credential store (one row per person). `UserBusinessMemberships` is the (person, business) pairing carrying role and status, so one person can belong to several businesses. Email lives only on `AspNetUsers`. The remaining standard ASP.NET Core Identity tables (`AspNetRoles`, `AspNetUserRoles`, `AspNetUserClaims`, `AspNetRoleClaims`, `AspNetUserLogins`, `AspNetUserTokens`) exist but are omitted from the diagram.
- **Account lockout.** `AccessFailedCount`, `LockoutEnd` and `LockoutEnabled` are standard Identity columns, updated atomically at login and password reset (see `architecture.md`'s "Account lockout").
- **Enums stored as strings** (max length 20): `InvoiceStatus`, `ClientStatus`, `UserStatus`, `UserRole`, `NotificationStatus`, `NotificationType`.
- **Concurrency token.** `Invoices` uses PostgreSQL's `xmin` system column for optimistic concurrency. It is not a data column, so the diagram does not list it.
- **Reminder retry.** `OverdueReminderDispatcher` claims due `OverdueReminder` rows using `LockedUntil` and `AttemptCount` (see `architecture.md`). `InvoiceSent` rows and rows that predate these columns have `NextAttemptAt` null and are never retried automatically. Existing `Pending` and `Failed` reminder rows are left as they are (a known limit).
- **Soft delete.** `Invoices.ArchivedAt` is orthogonal to `Status`. Clients use `Status = Removed` (no reverse transition). Neither is ever hard-deleted.
- **Payments** are never deleted; a mistake is voided. `RecordedByUserId` and `VoidedByUserId` are logical references to `AspNetUsers.Id`. `Invoices.AmountPaid` is updated in the same transaction as the payment, under the invoice's `xmin` check.
- **Status transitions** are enforced in the domain via private setters and `TransitionTo()`:
  - Invoice: `Draft→Unpaid`, `Unpaid→PartiallyPaid`, `Unpaid/PartiallyPaid→Overdue`, `Unpaid/PartiallyPaid/Overdue→Paid`, `Draft/Unpaid/Overdue→Cancelled` (no non-voided payments), and by voiding a payment `Paid→Unpaid/PartiallyPaid/Overdue`, `PartiallyPaid→Unpaid/Overdue`
  - Client: `Active→Removed`
  - Membership: `Active↔Deactivated`
- **`Invoices.PaymentDetails`** is a one-time snapshot of `Businesses.PaymentDetails` taken at creation (or an explicit override), not a live reference.
- **`OutboxMessages`** is intentionally not related to other tables: `Payload` carries the event JSON, including `invoiceId` and `businessId`.
- **`DataProtectionKeys`** is the framework table holding the keys that protect password-reset tokens. It is not tenant-scoped or related to other tables, and its contents are not encrypted at rest (a known limit).
