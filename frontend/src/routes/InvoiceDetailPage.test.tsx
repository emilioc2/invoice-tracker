import { QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { AuthProvider } from "@/context/AuthContext";
import { InvoiceDetailPage } from "@/routes/InvoiceDetailPage";
import { formatCurrency, todayLocalDateOnly } from "@/lib/utils";
import { server } from "@/test/server";
import { createTestQueryClient, seedAuthenticatedSession } from "@/test/test-utils";
import type { Invoice, Payment } from "@/types/invoice";

// Covers the new Send/Resend email-delivery slice described in architecture.md's "Invoice
// send/resend email delivery" section: the Resend button's visibility by status, that a
// `Failed` emailDelivery outcome surfaces via the non-destructive info Alert (with wording that
// differs between Send and Resend) rather than the destructive error Alert, that a `Sent`
// outcome shows no extra message, and that a genuine request failure still goes through the
// existing destructive `actionError` Alert.

const BASE_CLIENT = {
  id: "client-1",
  name: "Acme Co",
  email: "a@acme.test",
  phone: "",
  address: "",
  createdAtDate: "2026-01-01T00:00:00Z",
  lastModifiedDate: "2026-01-01T00:00:00Z",
  status: "Active",
  statusChangedAt: "2026-01-01T00:00:00Z",
};

function buildInvoice(overrides: Partial<Invoice> = {}): Invoice {
  return {
    id: "invoice-1",
    clientId: "client-1",
    invoiceNumber: "INV-0001",
    createdAtDate: "2026-01-01T00:00:00Z",
    issueDate: null,
    dueDate: "2026-02-01T00:00:00Z",
    status: "Draft",
    subtotal: 100,
    taxRate: 0,
    taxAmount: 0,
    total: 100,
    amountPaid: 0,
    balanceDue: 100,
    payments: [],
    notes: "",
    paymentDetails: null,
    lastModifiedDate: "2026-01-01T00:00:00Z",
    archivedAt: null,
    lineItems: [],
    ...overrides,
  };
}

function renderDetailPage(invoice: Invoice) {
  server.use(
    http.get("*/api/invoices/:id", () => HttpResponse.json(invoice)),
    http.get("*/api/clients/:id", () => HttpResponse.json(BASE_CLIENT)),
  );

  const queryClient = createTestQueryClient();
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={[`/invoices/${invoice.id}`]}>
          <Routes>
            <Route path="/invoices/:invoiceId" element={<InvoiceDetailPage />} />
          </Routes>
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

// requirements.md/architecture.md's "Business payment details" section: shown when present,
// omitted entirely (no empty "Payment details:" label) when null/empty.
describe("InvoiceDetailPage — payment details display", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows the payment details section when the invoice has a value", async () => {
    renderDetailPage(
      buildInvoice({ paymentDetails: "Pay by bank transfer to Acme Business, acct 12345." }),
    );

    expect(await screen.findByText("INV-0001")).toBeInTheDocument();
    expect(screen.getByText("Payment details")).toBeInTheDocument();
    expect(
      screen.getByText("Pay by bank transfer to Acme Business, acct 12345."),
    ).toBeInTheDocument();
  });

  it("omits the payment details section entirely when the invoice has no value", async () => {
    renderDetailPage(buildInvoice({ paymentDetails: null }));

    expect(await screen.findByText("INV-0001")).toBeInTheDocument();
    expect(screen.queryByText("Payment details")).not.toBeInTheDocument();
  });
});

describe("InvoiceDetailPage — Resend button visibility", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("does not show a Resend email button for a Draft invoice", async () => {
    renderDetailPage(buildInvoice({ status: "Draft" }));

    expect(await screen.findByText("INV-0001")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /resend email/i })).not.toBeInTheDocument();
  });

  it("shows a Resend email button for a non-Draft invoice", async () => {
    renderDetailPage(
      buildInvoice({ status: "Unpaid", issueDate: "2026-01-02T00:00:00Z" }),
    );

    expect(await screen.findByText("INV-0001")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: /resend email/i })).toBeInTheDocument();
  });
});

// requirements.md's status workflow: Draft/Unpaid/Overdue can be cancelled; Paid cannot, and
// Cancelled is terminal.
describe("InvoiceDetailPage — Cancel invoice button visibility", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it.each(["Draft", "Unpaid", "Overdue"] as const)(
    "shows a Cancel invoice button for a %s invoice",
    async (status) => {
      renderDetailPage(buildInvoice({ status }));

      expect(await screen.findByText("INV-0001")).toBeInTheDocument();
      expect(screen.getByRole("button", { name: /cancel invoice/i })).toBeInTheDocument();
    },
  );

  it.each(["Paid", "Cancelled"] as const)(
    "does not show a Cancel invoice button for a %s invoice",
    async (status) => {
      renderDetailPage(buildInvoice({ status }));

      expect(await screen.findByText("INV-0001")).toBeInTheDocument();
      expect(screen.queryByRole("button", { name: /cancel invoice/i })).not.toBeInTheDocument();
    },
  );
});

describe("InvoiceDetailPage — Send email delivery outcome", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows no info message when Send succeeds and email delivery is Sent", async () => {
    const draft = buildInvoice({ status: "Draft" });
    renderDetailPage(draft);
    server.use(
      http.post("*/api/invoices/:id/send", () =>
        HttpResponse.json({
          invoice: { ...draft, status: "Unpaid", issueDate: "2026-01-05T00:00:00Z" },
          emailDelivery: { status: "Sent", notificationId: "notif-1" },
        }),
      ),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /^send$/i }));
    await user.click(await screen.findByRole("button", { name: /^send$/i }));

    await waitFor(() =>
      expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument(),
    );
    expect(screen.queryByText(/email delivery/i)).not.toBeInTheDocument();
  });

  it("shows the Send-specific info Alert when email delivery fails, without the destructive error Alert", async () => {
    const draft = buildInvoice({ status: "Draft" });
    renderDetailPage(draft);
    server.use(
      http.post("*/api/invoices/:id/send", () =>
        HttpResponse.json({
          invoice: { ...draft, status: "Unpaid", issueDate: "2026-01-05T00:00:00Z" },
          emailDelivery: { status: "Failed", notificationId: "notif-2" },
        }),
      ),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /^send$/i }));
    await user.click(await screen.findByRole("button", { name: /^send$/i }));

    expect(
      await screen.findByText(
        "Invoice sent, but email delivery failed. You can try resending it below.",
      ),
    ).toBeInTheDocument();
    expect(screen.queryByText("Action failed")).not.toBeInTheDocument();
  });
});

describe("InvoiceDetailPage — Resend email delivery outcome", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows the Resend-specific info Alert when email delivery fails", async () => {
    renderDetailPage(buildInvoice({ status: "Unpaid", issueDate: "2026-01-02T00:00:00Z" }));
    server.use(
      http.post("*/api/invoices/:id/resend-email", () =>
        HttpResponse.json({
          emailDelivery: { status: "Failed", notificationId: "notif-3" },
        }),
      ),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /resend email/i }));
    await user.click(await screen.findByRole("button", { name: /^resend$/i }));

    expect(
      await screen.findByText(
        "Email delivery failed. You can try resending it again below.",
      ),
    ).toBeInTheDocument();
    expect(screen.queryByText("Action failed")).not.toBeInTheDocument();
  });

  it("shows no info message when Resend succeeds and email delivery is Sent", async () => {
    const invoice = buildInvoice({ status: "Paid", issueDate: "2026-01-02T00:00:00Z" });
    renderDetailPage(invoice);
    server.use(
      http.post("*/api/invoices/:id/resend-email", () =>
        HttpResponse.json({
          emailDelivery: { status: "Sent", notificationId: "notif-4" },
        }),
      ),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /resend email/i }));
    await user.click(await screen.findByRole("button", { name: /^resend$/i }));

    await waitFor(() =>
      expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument(),
    );
    expect(screen.queryByText(/email delivery/i)).not.toBeInTheDocument();
    // Status/invoice content is unaffected by a resend.
    expect(screen.getByText("INV-0001")).toBeInTheDocument();
  });

  it("falls back to the destructive error Alert, not the info Alert, on an outright request failure", async () => {
    renderDetailPage(buildInvoice({ status: "Unpaid", issueDate: "2026-01-02T00:00:00Z" }));
    server.use(
      http.post("*/api/invoices/:id/resend-email", () =>
        HttpResponse.json({ title: "Invoice is in Draft status." }, { status: 400 }),
      ),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /resend email/i }));
    await user.click(await screen.findByRole("button", { name: /^resend$/i }));

    expect(await screen.findByText("Action failed")).toBeInTheDocument();
    expect(screen.getByText("Invoice is in Draft status.")).toBeInTheDocument();
    expect(screen.queryByText(/email delivery failed/i)).not.toBeInTheDocument();
  });
});

const CONFLICT_TITLE = "This invoice was changed. Review it and try again.";

describe("InvoiceDetailPage — 409 conflict", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows the server's title, closes the dialog, and refetches without retrying", async () => {
    let status: Invoice["status"] = "Unpaid";
    let markPaidCalls = 0;
    renderDetailPage(buildInvoice({ status }));
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(buildInvoice({ status }))),
      http.post("*/api/invoices/:id/mark-paid", () => {
        markPaidCalls += 1;
        status = "Cancelled"; // the competing change that won
        return HttpResponse.json({ title: CONFLICT_TITLE }, { status: 409 });
      }),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Mark paid" }));
    await user.click(
      within(screen.getByRole("alertdialog")).getByRole("button", { name: "Mark paid" }),
    );

    expect(await screen.findByText(CONFLICT_TITLE)).toBeInTheDocument();
    expect(await screen.findByText("Cancelled")).toBeInTheDocument();
    expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Mark paid" })).not.toBeInTheDocument();
    expect(markPaidCalls).toBe(1);
  });
});

function buildPayment(overrides: Partial<Payment> = {}): Payment {
  return {
    id: "payment-1",
    amount: 40,
    paidAt: "2026-01-10",
    method: "EFT",
    reference: null,
    createdAt: "2026-01-10T08:00:00Z",
    voidedAt: null,
    voidReason: null,
    ...overrides,
  };
}

function buildPartlyPaid(overrides: Partial<Invoice> = {}): Invoice {
  return buildInvoice({
    status: "PartiallyPaid",
    amountPaid: 40,
    balanceDue: 60,
    payments: [buildPayment()],
    ...overrides,
  });
}

describe("InvoiceDetailPage — payment actions", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it.each(["Unpaid", "PartiallyPaid", "Overdue"] as const)(
    "offers Record payment and Mark paid for a %s invoice",
    async (status) => {
      renderDetailPage(buildInvoice({ status }));

      expect(await screen.findByRole("button", { name: "Record payment" })).toBeInTheDocument();
      expect(screen.getByRole("button", { name: "Mark paid" })).toBeInTheDocument();
    },
  );

  it.each(["Draft", "Paid", "Cancelled"] as const)(
    "offers neither for a %s invoice",
    async (status) => {
      renderDetailPage(buildInvoice({ status }));

      expect(await screen.findByText("INV-0001")).toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Record payment" })).not.toBeInTheDocument();
      expect(screen.queryByRole("button", { name: "Mark paid" })).not.toBeInTheDocument();
    },
  );

  it("hides every payment action on an archived invoice", async () => {
    renderDetailPage(buildPartlyPaid({ archivedAt: "2026-01-20T00:00:00Z" }));

    expect(await screen.findByText("Payment history")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /record payment|mark paid|void/i })).toBeNull();
  });

  it("hides Cancel and shows one extra badge for a partly paid Overdue invoice", async () => {
    renderDetailPage(buildPartlyPaid({ status: "Overdue" }));

    expect(await screen.findByText("Overdue")).toBeInTheDocument();
    expect(screen.getByText("Partially paid")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /cancel invoice/i })).not.toBeInTheDocument();
  });

  it("lists voided payments with their reason and no Void button", async () => {
    renderDetailPage(
      buildInvoice({
        status: "Unpaid",
        payments: [
          buildPayment({ voidedAt: "2026-01-11T00:00:00Z", voidReason: "Wrong invoice" }),
        ],
      }),
    );

    expect(await screen.findByText("Voided")).toBeInTheDocument();
    expect(screen.getByText(/wrong invoice/i)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /void/i })).not.toBeInTheDocument();
  });
});

describe("InvoiceDetailPage — Record payment dialog", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  async function openDialog() {
    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Record payment" }));
    const dialog = within(screen.getByRole("dialog"));
    const submit = async (amount: string) => {
      await user.clear(dialog.getByLabelText("Amount"));
      await user.type(dialog.getByLabelText("Amount"), amount);
      await user.click(dialog.getByRole("button", { name: "Record payment" }));
    };
    return { user, dialog, submit };
  }

  it.each([
    ["0", "Amount must be greater than 0."],
    ["60.01", /can't exceed the balance due/],
    ["1.005", "Amount can have at most 2 decimal places."],
  ])("blocks an amount of %s", async (amount, message) => {
    renderDetailPage(buildPartlyPaid());
    // No POST handler: MSW fails any request that gets through.
    const { dialog, submit } = await openDialog();
    await submit(amount);

    expect(await dialog.findByText(message)).toBeInTheDocument();
  });

  it("blocks a payment date after today", async () => {
    renderDetailPage(buildPartlyPaid());
    const { dialog, submit } = await openDialog();
    fireEvent.change(dialog.getByLabelText("Payment date"), { target: { value: "2999-01-01" } });
    await submit("10");

    expect(await dialog.findByText(/can't be later than today/)).toBeInTheDocument();
  });

  describe("when the local date is ahead of the UTC date", () => {
    afterEach(() => {
      vi.useRealTimers();
      vi.unstubAllEnvs();
    });

    it("defaults, caps and sends the local date", async () => {
      // 00:30 on 11 March in Johannesburg (UTC+2) is still 10 March in UTC.
      vi.stubEnv("TZ", "Africa/Johannesburg");
      vi.useFakeTimers({ toFake: ["Date"] });
      vi.setSystemTime(new Date("2026-03-10T22:30:00Z"));
      const bodies: Array<Record<string, unknown>> = [];
      renderDetailPage(buildPartlyPaid());
      server.use(
        http.post("*/api/invoices/:id/payments", async ({ request }) => {
          bodies.push((await request.json()) as Record<string, unknown>);
          return HttpResponse.json(buildPartlyPaid());
        }),
      );

      const { dialog, submit } = await openDialog();
      const dateInput = dialog.getByLabelText("Payment date");
      expect(dateInput).toHaveValue("2026-03-11");
      expect(dateInput).toHaveAttribute("max", "2026-03-11");

      await submit("10");
      await waitFor(() => expect(bodies).toHaveLength(1));
      expect(bodies[0].paidAt).toBe("2026-03-11");
    });
  });

  it("reuses the idempotency key on retry and uses a new one for a new dialog", async () => {
    const bodies: Array<Record<string, unknown>> = [];
    renderDetailPage(buildPartlyPaid());
    server.use(
      http.post("*/api/invoices/:id/payments", async ({ request }) => {
        bodies.push((await request.json()) as Record<string, unknown>);
        return bodies.length === 1
          ? HttpResponse.json({ title: "Server unavailable." }, { status: 500 })
          : HttpResponse.json(buildPartlyPaid());
      }),
    );

    const first = await openDialog();
    await first.submit("60");
    expect(await first.dialog.findByText("Server unavailable.")).toBeInTheDocument();
    await first.user.click(first.dialog.getByRole("button", { name: "Record payment" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());

    const second = await openDialog();
    await second.submit("5.5");
    await waitFor(() => expect(bodies).toHaveLength(3));

    expect(bodies[0]).toMatchObject({ amount: 60, paidAt: todayLocalDateOnly() });
    expect(bodies[0]).not.toHaveProperty("method");
    expect(bodies[0].idempotencyKey).toMatch(/^[0-9a-f-]{36}$/);
    expect(bodies[1].idempotencyKey).toBe(bodies[0].idempotencyKey);
    expect(bodies[2].idempotencyKey).not.toBe(bodies[0].idempotencyKey);
  });

  it("on 409, closes the dialog, shows the title and refetches", async () => {
    let invoice = buildPartlyPaid();
    renderDetailPage(invoice);
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(invoice)),
      http.post("*/api/invoices/:id/payments", () => {
        invoice = buildInvoice({ status: "Paid", amountPaid: 100, balanceDue: 0 });
        return HttpResponse.json({ title: CONFLICT_TITLE }, { status: 409 });
      }),
    );

    const { submit } = await openDialog();
    await submit("10");

    expect(await screen.findByText(CONFLICT_TITLE)).toBeInTheDocument();
    expect(await screen.findByText("Paid")).toBeInTheDocument();
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
  });
});

describe("InvoiceDetailPage — 400 from a payment action", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  const title = "Amount can't exceed the balance due.";
  // Testing Library collapses the formatter's non-breaking spaces in the DOM text, not in matchers.
  const money = (amount: number) => formatCurrency(amount).replace(/\s/g, " ");

  it("keeps the record dialog open with the same key and uses the new balance", async () => {
    let invoice = buildPartlyPaid();
    const bodies: Array<Record<string, unknown>> = [];
    renderDetailPage(invoice);
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(invoice)),
      http.post("*/api/invoices/:id/payments", async ({ request }) => {
        bodies.push((await request.json()) as Record<string, unknown>);
        if (bodies.length > 1) return HttpResponse.json(invoice);
        invoice = buildPartlyPaid({ amountPaid: 75, balanceDue: 25 });
        return HttpResponse.json({ title }, { status: 400 });
      }),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Record payment" }));
    const dialog = within(screen.getByRole("dialog"));
    const amount = dialog.getByLabelText("Amount");
    const submit = () => user.click(dialog.getByRole("button", { name: "Record payment" }));
    await user.type(amount, "50");
    await submit();

    expect(await dialog.findByText(title)).toBeInTheDocument();
    expect(await dialog.findByText(`Balance due: ${money(25)}`)).toBeInTheDocument();
    expect(amount).toHaveValue(50);

    await submit();
    expect(await dialog.findByText(`Amount can't exceed the balance due of ${money(25)}.`)).toBeInTheDocument();
    expect(bodies).toHaveLength(1);

    await user.clear(amount);
    await user.type(amount, "25");
    await submit();
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(bodies[1].idempotencyKey).toBe(bodies[0].idempotencyKey);
  });

  it("keeps the record dialog open when the invoice can no longer take a payment", async () => {
    let invoice = buildPartlyPaid();
    renderDetailPage(invoice);
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(invoice)),
      http.post("*/api/invoices/:id/payments", () => {
        invoice = buildInvoice({ status: "Paid", amountPaid: 100, balanceDue: 0 });
        return HttpResponse.json({ title }, { status: 400 });
      }),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Record payment" }));
    const dialog = within(screen.getByRole("dialog"));
    await user.type(dialog.getByLabelText("Amount"), "10");
    await user.click(dialog.getByRole("button", { name: "Record payment" }));

    expect(await dialog.findByText(`Balance due: ${money(0)}`)).toBeInTheDocument();
    expect(dialog.getByText(title)).toBeInTheDocument();
  });

  it("keeps the Mark paid confirmation open, shows the message and refetches", async () => {
    let invoice = buildPartlyPaid();
    renderDetailPage(invoice);
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(invoice)),
      http.post("*/api/invoices/:id/mark-paid", () => {
        invoice = buildPartlyPaid({ amountPaid: 75, balanceDue: 25 });
        return HttpResponse.json({ title }, { status: 400 });
      }),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Mark paid" }));
    const dialog = within(screen.getByRole("alertdialog"));
    await user.click(dialog.getByRole("button", { name: "Mark paid" }));

    expect(await dialog.findByText(title)).toBeInTheDocument();
    expect(await screen.findByText(money(25))).toBeInTheDocument();
    expect(screen.getByRole("alertdialog")).toBeInTheDocument();

    // The message stays on the page once the confirmation is dismissed.
    await user.click(dialog.getByRole("button", { name: "Cancel" }));
    expect(screen.getByText("Action failed")).toBeInTheDocument();
    expect(screen.getByText(title)).toBeInTheDocument();
  });

  it("shows the invoice's tax rate with up to 4 decimals", async () => {
    renderDetailPage(buildInvoice({ taxRate: 0.07125 }));

    expect(await screen.findByText("Tax (7.125%)")).toBeInTheDocument();
  });
});

describe("InvoiceDetailPage — Void payment", () => {
  it("is not offered to Staff", async () => {
    seedAuthenticatedSession({
      userId: "user-2",
      businessId: "business-1",
      email: "staff@example.com",
      role: "Staff",
      mustChangePassword: false,
    });
    renderDetailPage(buildPartlyPaid());

    expect(await screen.findByText("Payment history")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /void/i })).not.toBeInTheDocument();
  });

  it("lets the Owner void only with a reason", async () => {
    seedAuthenticatedSession();
    const reasons: unknown[] = [];
    renderDetailPage(buildPartlyPaid());
    server.use(
      http.post("*/api/invoices/:id/payments/payment-1/void", async ({ request }) => {
        reasons.push(await request.json());
        return HttpResponse.json(buildInvoice({ status: "Unpaid" }));
      }),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: /^void payment of/i }));
    const dialog = within(screen.getByRole("dialog"));
    await user.click(dialog.getByRole("button", { name: "Void payment" }));
    expect(await dialog.findByText("Reason is required.")).toBeInTheDocument();
    expect(reasons).toHaveLength(0);

    await user.type(dialog.getByLabelText("Reason"), "Entered twice");
    await user.click(dialog.getByRole("button", { name: "Void payment" }));

    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(reasons).toEqual([{ reason: "Entered twice" }]);
  });
});
