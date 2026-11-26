# Eternity Invoicing — C4 Architecture Diagrams

Companion to `architecture.md` and `requirements.md`. Diagrams use [Mermaid](https://mermaid.js.org/) (rendered natively by GitHub and most Markdown viewers) and follow the [C4 model](https://c4model.com/): Context → Containers → Components, plus a dynamic view of the overdue pipeline.

If anything here conflicts with `architecture.md` / `requirements.md`, those documents win.

---

## Level 1 — System Context

Who uses the system and which external systems it depends on.

```mermaid
flowchart TB
    owner["<b>Business Owner</b><br/>[Person]<br/>Manages clients, invoices, team and<br/>payment details; records and voids<br/>payments (shown in UI as 'Admin')"]
    staff["<b>Staff User</b><br/>[Person]<br/>Creates and sends invoices,<br/>records payments, manages clients<br/>and payment details"]
    client["<b>Invoice Recipient (Client)</b><br/>[Person]<br/>Receives invoice and overdue-reminder<br/>emails with PDF attached"]

    system["<b>Eternity Invoicing</b><br/>[Software System]<br/>Multi-tenant invoice tracking: clients, invoices,<br/>status workflow, PDFs, overdue reminders"]

    resend["<b>Resend</b><br/>[External System]<br/>Transactional email API"]

    owner -- "Uses (HTTPS)" --> system
    staff -- "Uses (HTTPS)" --> system
    system -- "Sends invoice, reminder, temp-password,<br/>added-to-business and reset emails<br/>[HTTPS/JSON]" --> resend
    resend -. "Delivers email" .-> client

    classDef person fill:#08427b,stroke:#052e56,color:#fff
    classDef sys fill:#1168bd,stroke:#0b4884,color:#fff
    classDef ext fill:#999,stroke:#6b6b6b,color:#fff
    class owner,staff,client person
    class system sys
    class resend ext
```

---

## Level 2 — Containers

The runnable units of the application. Note that the four pipeline workers run **inside** the API process (no separate deployable) but communicate only through the database or Kafka, so they can be split out later. A fifth hosted service creates the Kafka topic at startup and signals the relay and consumer, in process, when it is ready. More than one API instance can run safely; the live deployment runs one, behind a Caddy reverse proxy (not drawn).

```mermaid
flowchart TB
    owner["<b>Owner / Staff</b><br/>[Person]"]
    client["<b>Invoice Recipient</b><br/>[Person]"]

    subgraph boundary["Eternity Invoicing"]
        spa["<b>Web SPA</b><br/>[React, TypeScript, Vite]<br/>React Router, TanStack Query,<br/>RHF + Zod, Tailwind + shadcn/ui"]
        api["<b>API Application</b><br/>[ASP.NET Core Web API, .NET 10]<br/>REST + JWT auth, MediatR CQRS,<br/>hosts 5 background services"]
        db[("<b>Database</b><br/>[PostgreSQL 16]<br/>Business data, Identity tables,<br/>outbox, notifications,<br/>Data Protection keys")]
        kafka[["<b>Message Broker</b><br/>[Kafka, KRaft single broker]<br/>Topic: invoice-overdue"]]
    end

    resend["<b>Resend</b><br/>[External System]<br/>Email API"]

    owner -- "Uses [HTTPS]" --> spa
    spa -- "REST/JSON + JWT bearer [HTTPS]" --> api
    api -- "Reads/writes via EF Core [TCP]" --> db
    api -- "Publishes / consumes<br/>invoice-overdue events" --> kafka
    api -- "Sends email + base64 PDF<br/>[HTTPS/JSON]" --> resend
    resend -. "Delivers email" .-> client

    classDef person fill:#08427b,stroke:#052e56,color:#fff
    classDef cont fill:#438dd5,stroke:#2e6295,color:#fff
    classDef store fill:#2f7d4f,stroke:#1f5636,color:#fff
    classDef ext fill:#999,stroke:#6b6b6b,color:#fff
    class owner,client person
    class spa,api cont
    class db,kafka store
    class resend ext
```

---

## Level 3 — Components of the API Application

Clean Architecture: dependencies point inward only (Api → Infrastructure → Application → Domain). Controllers never call application logic directly — they send MediatR commands/queries, which pass through the `ValidationBehavior` before the handler runs.

```mermaid
flowchart TB
    spa["<b>Web SPA</b><br/>[Container]"]
    db[("<b>PostgreSQL</b>")]
    kafka[["<b>Kafka</b><br/>invoice-overdue"]]
    resend["<b>Resend</b><br/>[External]"]

    subgraph api["API Application — InvoiceTracker.Api / Application / Infrastructure / Domain"]
        direction TB

        subgraph apiLayer["Api layer"]
            controllers["<b>Controllers</b><br/>Auth, Users, Clients, Invoices,<br/>Notifications, Dashboard, Business<br/>JWT auth, role checks, trusted forwarded headers,<br/>per-instance rate limiting"]
            scanner["<b>OverdueInvoiceScannerService</b><br/>[BackgroundService]<br/>Every ~15 min: claims batches of 100 (SKIP LOCKED),<br/>Unpaid or PartiallyPaid + due before today (UTC) → Overdue,<br/>writes OutboxMessage (one transaction per batch),<br/>bounded retry on xmin conflict"]
            relay["<b>OutboxRelayService</b><br/>[BackgroundService]<br/>Every 10–30 s: claims eligible outbox rows in<br/>batches of 20 (SKIP LOCKED), publishes,<br/>sets ProcessedAt or backs off"]
        end

        subgraph appLayer["Application layer"]
            mediatr["<b>MediatR Pipeline</b><br/>ValidationBehavior + FluentValidation<br/>validators per command/query"]
            handlers["<b>Command / Query Handlers</b><br/>Clients, Invoices, Users, Auth,<br/>Business, Notifications, Dashboard<br/>(all scoped by BusinessId)"]
            pdfsvc["<b>InvoicePdfService</b><br/>Assembles invoice + items +<br/>client + business, calls IPdfGenerator"]
            ports["<b>Ports (interfaces)</b><br/>IApplicationDbContext, IEmailSender,<br/>IEventPublisher, IPdfGenerator,<br/>ICurrentUserService, IIdentityService"]
        end

        subgraph domainLayer["Domain layer"]
            domain["<b>Domain Model</b><br/>Business, UserBusinessMembership, Client,<br/>Invoice, InvoiceLineItem, Payment, Notification,<br/>OutboxMessage, BusinessInvoiceCounter<br/>Guarded TransitionTo() state machines"]
        end

        subgraph infraLayer["Infrastructure layer (adapters)"]
            efcore["<b>ApplicationDbContext</b><br/>[EF Core + Npgsql]<br/>Entity configs, migrations"]
            identity["<b>Identity + JWT</b><br/>ASP.NET Core Identity,<br/>JwtTokenGenerator, CurrentUserService"]
            publisher["<b>KafkaEventPublisher</b><br/>: IEventPublisher<br/>idempotent, acks all, 10 s timeout"]
            provisioner["<b>KafkaTopicProvisioner</b><br/>[BackgroundService]<br/>Creates or expands invoice-overdue,<br/>then signals ready"]
            consumer["<b>OverdueNotificationConsumer</b><br/>[BackgroundService]<br/>Ingest only: records a Pending<br/>Notification, then commits the offset"]
            dispatcher["<b>OverdueReminderDispatcher</b><br/>[BackgroundService]<br/>Polls (Reminders:DispatchIntervalSeconds,<br/>default 15): claims due rows,<br/>sends, records Sent/Failed, retries"]
            emailer["<b>ResendEmailSender / NoOpEmailSender</b><br/>: IEmailSender"]
            pdfgen["<b>QuestPdfInvoiceGenerator</b><br/>: IPdfGenerator"]
        end
    end

    spa -- "REST/JSON + JWT" --> controllers
    controllers -- "mediator.Send()" --> mediatr
    mediatr --> handlers
    handlers --> domain
    handlers --> ports
    handlers --> pdfsvc
    pdfsvc --> ports
    scanner --> domain
    scanner -- "via IApplicationDbContext" --> ports
    relay --> ports
    consumer --> ports
    dispatcher --> pdfsvc
    dispatcher --> ports

    ports -. "implemented by" .-> efcore
    ports -. "implemented by" .-> identity
    ports -. "implemented by" .-> publisher
    ports -. "implemented by" .-> emailer
    ports -. "implemented by" .-> pdfgen

    efcore -- "SQL" --> db
    identity -- "SQL (AspNet* tables)" --> db
    publisher -- "Produce" --> kafka
    consumer -- "Consume" --> kafka
    provisioner -- "Admin: create topic /<br/>add partitions" --> kafka
    provisioner -. "ready" .-> relay
    provisioner -. "ready" .-> consumer
    emailer -- "HTTPS/JSON" --> resend

    classDef comp fill:#85bbf0,stroke:#5d82a8,color:#000
    classDef cont fill:#438dd5,stroke:#2e6295,color:#fff
    classDef store fill:#2f7d4f,stroke:#1f5636,color:#fff
    classDef ext fill:#999,stroke:#6b6b6b,color:#fff
    class controllers,scanner,relay,mediatr,handlers,pdfsvc,ports,domain,efcore,identity,publisher,consumer,dispatcher,provisioner,emailer,pdfgen comp
    class spa cont
    class db,kafka store
    class resend ext
```

**Notes**
- Invoice **Send / Resend** is a foreground action: the handler calls `IEmailSender` directly (no outbox/Kafka). Only the unattended **overdue reminder** flow uses outbox + Kafka.
- `KafkaTopicProvisioner`, `OverdueNotificationConsumer` and `OverdueReminderDispatcher` are registered in Infrastructure's `DependencyInjection`; the scanner and relay are registered in `Program.cs`.
- Multiple instances: the scanner, relay and dispatcher claim rows with `FOR UPDATE SKIP LOCKED`, and consumers share one consumer group (see `architecture.md`). Auth rate limiting stays per instance (a known limit).
- Account lockout (5 failed logins, 15 minutes) is held in PostgreSQL, so unlike rate limiting it applies across instances (see `architecture.md`).
- Password-reset tokens work across instances because Data Protection keys are stored in PostgreSQL (unencrypted at rest, a known limit).
- Reminder retry is database-driven by the dispatcher; Kafka redelivery is not used to retry a send.
- Invoice writes (API handlers and scanner) use optimistic concurrency on PostgreSQL's `xmin`. A losing API write returns `409` (see `architecture.md`).
- Payments are recorded and voided by ordinary Invoices commands; `Invoice.AmountPaid` changes in the same transaction. No payment gateway is involved, and neither action publishes an event (see `architecture.md`'s "Partial payments").

---

## Dynamic view — Overdue reminder pipeline

```mermaid
sequenceDiagram
    autonumber
    participant S as OverdueInvoiceScannerService
    participant DB as PostgreSQL
    participant R as OutboxRelayService
    participant K as Kafka (invoice-overdue)
    participant C as OverdueNotificationConsumer
    participant D as OverdueReminderDispatcher
    participant P as InvoicePdfService
    participant E as Resend

    loop every ~15 min
        loop until no claimable invoice remains
            S->>DB: Begin tx, claim up to 100 Unpaid or PartiallyPaid, not archived, due before today 00:00 UTC (FOR UPDATE SKIP LOCKED)
            S->>DB: Invoice.TransitionTo(Overdue) + insert OutboxMessage, commit
            opt xmin conflict on save
                S->>DB: roll back batch, re-claim and retry (bounded), else wait for next pass
            end
        end
    end
    loop every 10–30 s (once topic is ready)
        loop until no eligible row, or 3 consecutive failures
            R->>DB: Begin tx, claim up to 20 eligible OutboxMessages, oldest first (FOR UPDATE SKIP LOCKED)
            loop each claimed row
                R->>K: publish event to Kafka:OverdueTopic (key = InvoiceId)
                R->>DB: success: ProcessedAt = now, failure: AttemptCount + 1, NextAttemptAt backed off (max 1 h)
            end
            R->>DB: commit
        end
    end
    K->>C: deliver event (at-least-once)
    C->>DB: find Notification by SourceEventId
    alt row exists (any status)
        C-->>K: commit offset
    else no row
        C->>DB: look up invoice (invoiceId, businessId)
        alt still owed
            C->>DB: insert Notification (Pending, body, NextAttemptAt = now)
        else not found
            C->>DB: insert Notification (Failed, no retry)
        end
        Note over C,DB: no row if found but not Overdue, or archived
        C-->>K: commit offset
    end
    Note over C,K: if ingest throws: no commit, seek back, retry after 5 s
    loop every 15 s (default)
        Note over D,DB: repeated, one row at a time, until no reminder is due
        D->>DB: claim one due row (Pending, lease 5 min, AttemptCount + 1), commit
        D->>DB: check invoice is still owed
        alt not owed
            D->>DB: Failed, no retry
        else still owed
            D->>P: GenerateAsync(invoiceId, businessId)
            P->>DB: load invoice, items, client, business
            D->>DB: build body from current balance, save as Message
            D->>E: SendAsync(client email, subject, body, PDF, Idempotency-Key incl. balance)
            D->>DB: Sent, or Failed with next attempt (max 5 attempts)
            Note over D,DB: written only if not Sent and AttemptCount matches the claim
        end
    end
```
