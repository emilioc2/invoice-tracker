import { QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it } from "vitest";
import { AuthProvider } from "@/context/AuthContext";
import { formatCurrency } from "@/lib/utils";
import { InvoiceFormPage } from "@/routes/InvoiceFormPage";
import { server } from "@/test/server";
import { createTestQueryClient, seedAuthenticatedSession } from "@/test/test-utils";
import type { BusinessProfile } from "@/types/business";
import type { Invoice } from "@/types/invoice";

const BUSINESS_PROFILE: BusinessProfile = {
  id: "business-1",
  name: "Acme Business",
  email: "business@acme.test",
  paymentDetails: "Pay by bank transfer to Acme Business, acct 12345.",
};

const CLIENTS_RESPONSE = {
  items: [
    {
      id: "client-1",
      name: "Acme Co",
      email: "billing@acme.test",
      phone: "",
      address: "",
      createdAtDate: "2026-01-01T00:00:00Z",
      lastModifiedDate: "2026-01-01T00:00:00Z",
      status: "Active",
      statusChangedAt: "2026-01-01T00:00:00Z",
    },
  ],
  totalCount: 1,
  pageNumber: 1,
  pageSize: 100,
  totalPages: 1,
};

const CREATED_INVOICE: Invoice = {
  id: "invoice-123",
  clientId: "client-1",
  invoiceNumber: "INV-0001",
  createdAtDate: "2026-01-01T00:00:00Z",
  issueDate: null,
  dueDate: "2026-02-01T00:00:00.000Z",
  status: "Draft",
  subtotal: 100,
  taxRate: 0,
  taxAmount: 0,
  total: 100,
  notes: "",
  paymentDetails: null,
  lastModifiedDate: "2026-01-01T00:00:00Z",
  archivedAt: null,
  lineItems: [{ id: "line-1", description: "Consulting services", quantity: 1, unitPrice: 100, lineTotal: 100 }],
};

function renderInvoiceFormPage(initialRoute = "/invoices/new") {
  const queryClient = createTestQueryClient();
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={[initialRoute]}>
          <Routes>
            <Route path="/invoices/new" element={<InvoiceFormPage />} />
            <Route path="/invoices/:invoiceId/edit" element={<InvoiceFormPage />} />
            <Route
              path="/invoices/:invoiceId"
              element={<div>Invoice detail page</div>}
            />
          </Routes>
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

/** Selects a client option from the (Radix) client `Select` by its visible name. */
async function selectClient(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByRole("combobox", { name: /client/i }));
  const option = await screen.findByRole("option", { name: "Acme Co" });
  await user.click(option);
}

describe("InvoiceFormPage validation (create mode)", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
  });

  it("blocks submission and shows inline errors when a line item has quantity 0", async () => {
    let postInvoiceCalled = false;
    server.use(
      http.post("*/api/invoices", () => {
        postInvoiceCalled = true;
        return HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage();

    await selectClient(user);
    fireEvent.change(screen.getByLabelText(/due date/i), { target: { value: "2026-02-01" } });
    await user.type(screen.getByLabelText(/description/i), "Consulting services");

    const quantityInput = screen.getByLabelText(/quantity/i);
    await user.clear(quantityInput);
    await user.type(quantityInput, "0");

    await user.click(screen.getByRole("button", { name: /create invoice/i }));

    expect(await screen.findByText("Quantity must be greater than 0.")).toBeInTheDocument();
    expect(postInvoiceCalled).toBe(false);
    expect(screen.queryByText("Invoice detail page")).not.toBeInTheDocument();
  });

  it("blocks submission and shows inline errors when required fields are left empty", async () => {
    let postInvoiceCalled = false;
    server.use(
      http.post("*/api/invoices", () => {
        postInvoiceCalled = true;
        return HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage();

    // Submit with nothing filled in at all: empty client, empty due date, empty description.
    await user.click(screen.getByRole("button", { name: /create invoice/i }));

    expect(await screen.findByText("Client is required.")).toBeInTheDocument();
    expect(screen.getByText("Due date is required.")).toBeInTheDocument();
    expect(screen.getByText("Description is required.")).toBeInTheDocument();
    expect(postInvoiceCalled).toBe(false);
  });

  it("submits successfully and navigates to the created invoice when input is valid", async () => {
    let postInvoiceCalled = false;
    server.use(
      http.post("*/api/invoices", async ({ request }) => {
        postInvoiceCalled = true;
        const body = (await request.json()) as Record<string, unknown>;
        expect(body.clientId).toBe("client-1");
        return HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage();

    await selectClient(user);
    fireEvent.change(screen.getByLabelText(/due date/i), { target: { value: "2026-02-01" } });
    await user.type(screen.getByLabelText(/description/i), "Consulting services");
    // Quantity (1) and unit price (0) already satisfy validation via the row's defaults.

    await user.click(screen.getByRole("button", { name: /create invoice/i }));

    await waitFor(() => expect(postInvoiceCalled).toBe(true));
    expect(await screen.findByText("Invoice detail page")).toBeInTheDocument();
  });
});

// user_testing_defects.md item #18 (mobile forms/dialogs pass): the line-item row's icon-only
// remove button was the highest-risk touch target in the app (a size-7/28px button by default) —
// confirms it now carries a 44px-minimum mobile hit area, reverting to the existing desktop
// sizing at the ~768px breakpoint.
describe("InvoiceFormPage line-item editor mobile touch targets", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
  });

  it("gives the remove-line-item button a 44px-minimum mobile hit area", () => {
    renderInvoiceFormPage();

    const removeButton = screen.getByRole("button", { name: /remove line item 1/i });
    expect(removeButton.className).toContain("size-11");
    // Unchanged at md+ (icon-sm's size-7) — the desktop layout this mobile pass must not alter.
    expect(removeButton.className).toContain("md:size-7");
  });

  it("gives the quantity/unit price inputs a 44px-minimum mobile height", () => {
    renderInvoiceFormPage();

    expect(screen.getByLabelText(/quantity/i).className).toContain("h-11");
    expect(screen.getByLabelText(/unit price/i).className).toContain("h-11");
  });
});

// requirements.md/architecture.md's "Business payment details" section: the create form
// pre-fills `paymentDetails` from the business's current default as an editable starting point;
// the edit form (Draft-only) pre-fills from the invoice's own value instead, never the business
// default, and submits whatever the user actually leaves in the field either way.
describe("InvoiceFormPage — payment details field", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
  });

  it("pre-fills the field from the business's current default in create mode", async () => {
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
    renderInvoiceFormPage();

    expect(
      await screen.findByDisplayValue(BUSINESS_PROFILE.paymentDetails as string),
    ).toBeInTheDocument();
  });

  it("submits a user-edited payment details value, not the untouched business default", async () => {
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
    let capturedBody: Record<string, unknown> = {};
    server.use(
      http.post("*/api/invoices", async ({ request }) => {
        capturedBody = (await request.json()) as Record<string, unknown>;
        return HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage();

    await screen.findByDisplayValue(BUSINESS_PROFILE.paymentDetails as string);
    const paymentDetailsField = screen.getByLabelText(/payment details/i);
    await user.clear(paymentDetailsField);
    await user.type(paymentDetailsField, "Pay via Venmo @acme-business");

    await selectClient(user);
    fireEvent.change(screen.getByLabelText(/due date/i), { target: { value: "2026-02-01" } });
    await user.type(screen.getByLabelText(/description/i), "Consulting services");

    await user.click(screen.getByRole("button", { name: /create invoice/i }));

    await waitFor(() =>
      expect(capturedBody.paymentDetails).toBe("Pay via Venmo @acme-business"),
    );
  });

  it("pre-fills the field from the invoice's own value, not the business default, in edit mode", async () => {
    const draftInvoice: Invoice = {
      ...CREATED_INVOICE,
      id: "invoice-edit-1",
      status: "Draft",
      paymentDetails: "Pay by cheque to Invoice Co.",
    };
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json(draftInvoice)),
      // A business default is deliberately present here too, to prove it's ignored in edit mode.
      http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)),
    );

    renderInvoiceFormPage(`/invoices/${draftInvoice.id}/edit`);

    expect(await screen.findByDisplayValue("Pay by cheque to Invoice Co.")).toBeInTheDocument();
    expect(
      screen.queryByDisplayValue(BUSINESS_PROFILE.paymentDetails as string),
    ).not.toBeInTheDocument();
  });

  it("does not show edit affordances for payment details on a non-Draft invoice", async () => {
    const sentInvoice: Invoice = {
      ...CREATED_INVOICE,
      id: "invoice-sent-1",
      status: "Unpaid",
      issueDate: "2026-01-02T00:00:00Z",
      paymentDetails: "Pay by cheque to Invoice Co.",
    };
    server.use(http.get("*/api/invoices/:id", () => HttpResponse.json(sentInvoice)));

    renderInvoiceFormPage(`/invoices/${sentInvoice.id}/edit`);

    expect(await screen.findByText("This invoice can no longer be edited")).toBeInTheDocument();
    expect(screen.queryByLabelText(/payment details/i)).not.toBeInTheDocument();
  });
});

// Testing Library collapses the formatter's non-breaking spaces in the DOM text, not in matchers.
const money = (amount: number) => formatCurrency(amount).replace(/\s/g, " ");

describe("InvoiceFormPage — input precision", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
  });

  async function fillForm(quantity: string, unitPrice: string, taxRate: string) {
    const bodies: Array<Record<string, unknown>> = [];
    server.use(
      http.post("*/api/invoices", async ({ request }) => {
        bodies.push((await request.json()) as Record<string, unknown>);
        return HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );
    const user = userEvent.setup();
    renderInvoiceFormPage();
    await selectClient(user);
    fireEvent.change(screen.getByLabelText(/due date/i), { target: { value: "2026-02-01" } });
    await user.type(screen.getByLabelText(/description/i), "Consulting services");
    fireEvent.change(screen.getByLabelText(/quantity/i), { target: { value: quantity } });
    fireEvent.change(screen.getByLabelText(/unit price/i), { target: { value: unitPrice } });
    fireEvent.change(screen.getByLabelText(/tax rate/i), { target: { value: taxRate } });
    const submit = () => user.click(screen.getByRole("button", { name: /create invoice/i }));
    return { bodies, submit };
  }

  it.each([
    ["1.005", "10", "0", "Quantity can have at most 2 decimal places."],
    ["1", "10.001", "0", "Unit price can have at most 2 decimal places."],
    ["1", "10", "7.12345", "Tax rate can have at most 4 decimal places."],
  ])("blocks quantity %s, unit price %s, tax %s%%", async (quantity, unitPrice, tax, message) => {
    const { bodies, submit } = await fillForm(quantity, unitPrice, tax);
    await submit();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(bodies).toHaveLength(0);
  });

  // Expected totals are the server's: each amount rounded to 2 decimals, away from zero.
  // 1.5 x 666.67 = 1000.005, so the subtotal is 1000.01.
  it.each([
    ["7.125", 0.07125, 71.25, 1071.26],
    ["14.975", 0.14975, 149.75, 1149.76],
  ])("previews and submits %s%% exactly", async (percent, fraction, tax, total) => {
    const { bodies, submit } = await fillForm("1.500", "666.67", percent);

    expect(screen.getByText(money(tax))).toBeInTheDocument();
    expect(screen.getByText(money(total))).toBeInTheDocument();

    await submit();
    await waitFor(() => expect(bodies).toHaveLength(1));
    expect(bodies[0].taxRate).toBe(fraction);
  });

  it.each([
    [0.07125, "7.125"],
    [0.14975, "14.975"],
  ])("pre-fills a stored rate of %s as %s and saves it unchanged", async (fraction, percent) => {
    let body: Record<string, unknown> = {};
    server.use(
      http.get("*/api/invoices/:id", () => HttpResponse.json({ ...CREATED_INVOICE, taxRate: fraction })),
      http.put("*/api/invoices/:id", async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>;
        return HttpResponse.json(CREATED_INVOICE);
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage("/invoices/invoice-123/edit");
    expect(await screen.findByDisplayValue(percent)).toBe(screen.getByLabelText(/tax rate/i));
    await user.click(screen.getByRole("button", { name: /save changes/i }));

    await waitFor(() => expect(body.taxRate).toBe(fraction));
  });
});

describe("InvoiceFormPage — maximum values", () => {
  const totalMessage = "Invoice total can be at most 999,999,999,999.99.";

  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
    server.use(http.get("*/api/business", () => HttpResponse.json(BUSINESS_PROFILE)));
  });

  async function fillForm(quantity: string, unitPrice: string, taxRate = "0", response?: Response) {
    const bodies: Array<Record<string, unknown>> = [];
    server.use(
      http.post("*/api/invoices", async ({ request }) => {
        bodies.push((await request.json()) as Record<string, unknown>);
        return response ?? HttpResponse.json(CREATED_INVOICE, { status: 201 });
      }),
    );
    const user = userEvent.setup();
    renderInvoiceFormPage();
    await selectClient(user);
    fireEvent.change(screen.getByLabelText(/due date/i), { target: { value: "2026-02-01" } });
    await user.type(screen.getByLabelText(/description/i), "Consulting services");
    const change = (label: RegExp, value: string) =>
      fireEvent.change(screen.getByLabelText(label), { target: { value } });
    change(/quantity/i, quantity);
    change(/unit price/i, unitPrice);
    change(/tax rate/i, taxRate);
    const submit = () => user.click(screen.getByRole("button", { name: /create invoice/i }));
    return { bodies, submit, change, user };
  }

  it.each([
    ["1000000.01", "1", "Quantity can be at most 1,000,000."],
    ["1e308", "1", "Quantity can be at most 1,000,000."],
    ["1", "1000000000.01", "Unit price can be at most 1,000,000,000."],
    ["1", "1e308", "Unit price can be at most 1,000,000,000."],
  ])("blocks quantity %s, unit price %s", async (quantity, unitPrice, message) => {
    const { bodies, submit } = await fillForm(quantity, unitPrice);
    await submit();

    expect(await screen.findByText(message)).toBeInTheDocument();
    expect(screen.queryByText(totalMessage)).not.toBeInTheDocument();
    expect(bodies).toHaveLength(0);
  });

  it.each([
    ["1000000", "1000000", "0"],
    // 999,999,999,999.99 before tax is fine; 0.0001% of tax puts it over.
    ["999.99", "1000000000", "0.0011"],
  ])("blocks a total above the maximum (%s x %s, tax %s%%)", async (quantity, unitPrice, tax) => {
    const { bodies, submit } = await fillForm(quantity, unitPrice, tax);
    await submit();

    expect(await screen.findByRole("alert")).toHaveTextContent(totalMessage);
    expect(screen.getAllByText(totalMessage)).toHaveLength(1);
    expect(bodies).toHaveLength(0);
  });

  it("blocks a total that is only too large as a sum of lines", async () => {
    const { bodies, submit, change, user } = await fillForm("500", "1000000000");
    await user.click(screen.getByRole("button", { name: /add line item/i }));
    fireEvent.change(document.getElementById("line-item-1-description")!, {
      target: { value: "More" },
    });
    change(/^quantity$/i, "500");
    for (const [field, value] of [["quantity", "500"], ["unitPrice", "1000000000"]]) {
      fireEvent.change(document.getElementById(`line-item-1-${field}`)!, { target: { value } });
    }
    await submit();

    expect(await screen.findByText(totalMessage)).toBeInTheDocument();
    expect(bodies).toHaveLength(0);
  });

  it.each([
    ["1000000", "1", "0"],
    ["1", "1000000000", "0"],
    ["1000", "999999999.99", "0"],
  ])("submits %s x %s at the maximums", async (quantity, unitPrice, tax) => {
    const { bodies, submit } = await fillForm(quantity, unitPrice, tax);
    await submit();

    await waitFor(() => expect(bodies).toHaveLength(1));
  });

  it("submits a total of exactly 999,999,999,999.99", async () => {
    const { bodies, submit, user } = await fillForm("999.99", "1000000000");
    await user.click(screen.getByRole("button", { name: /add line item/i }));
    const second = { description: "Rest", quantity: "1", unitPrice: "9999999.99" };
    for (const [field, value] of Object.entries(second)) {
      fireEvent.change(document.getElementById(`line-item-1-${field}`)!, { target: { value } });
    }
    expect(screen.getByText("Total").nextSibling?.textContent?.replace(/\s/g, " ")).toBe(
      money(999_999_999_999.99),
    );
    await submit();

    await waitFor(() => expect(bodies).toHaveLength(1));
  });

  it.each([
    [/quantity/i, "1"],
    [/unit price/i, "1"],
  ])("clears the total error once %s is lowered", async (label, value) => {
    const { bodies, submit, change } = await fillForm("1000000", "1000000");
    await submit();
    expect(await screen.findByText(totalMessage)).toBeInTheDocument();

    change(label, value);
    await waitFor(() => expect(screen.queryByText(totalMessage)).not.toBeInTheDocument());

    await submit();
    await waitFor(() => expect(bodies).toHaveLength(1));
  });

  it("clears the total error once the tax rate is lowered", async () => {
    const { submit, change } = await fillForm("999.99", "1000000000", "1");
    await submit();
    expect(await screen.findByText(totalMessage)).toBeInTheDocument();

    change(/tax rate/i, "0");
    await waitFor(() => expect(screen.queryByText(totalMessage)).not.toBeInTheDocument());
  });

  it("shows a server error keyed LineItems with the line items, and clears it on a change", async () => {
    const serverMessage = "The invoice total is too large.";
    const { submit, change } = await fillForm(
      "1",
      "10",
      "0",
      HttpResponse.json(
        { title: "Validation failed.", errors: { LineItems: [serverMessage] } },
        { status: 400 },
      ),
    );
    await submit();

    expect(await screen.findByRole("alert")).toHaveTextContent(serverMessage);
    // Still there after the form has settled.
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByText(serverMessage)).toBeInTheDocument();

    change(/quantity/i, "2");
    await waitFor(() => expect(screen.queryByText(serverMessage)).not.toBeInTheDocument());
  });

  it.each(["1e308", "1.7976931348623157e308", "5e-324", "1e309", "-1e308"])(
    "keeps previewing without throwing on %s in every number field",
    async (value) => {
      const { bodies, submit } = await fillForm(value, value, value);
      expect(screen.getByText("Total")).toBeInTheDocument();
      expect(document.body.textContent).not.toContain("NaN");
      await submit();

      expect(screen.getByLabelText(/quantity/i)).toHaveAttribute("aria-invalid", "true");
      expect(bodies).toHaveLength(0);
    },
  );
});

describe("InvoiceFormPage — 409 conflict on save", () => {
  const title = "This invoice was changed. Review it and try again.";
  const draft: Invoice = { ...CREATED_INVOICE, notes: "Original notes" };

  beforeEach(() => {
    seedAuthenticatedSession();
    server.use(http.get("*/api/clients", () => HttpResponse.json(CLIENTS_RESPONSE)));
  });

  /** Saves an edit that conflicts; `afterConflict` is what the refetch then returns. */
  async function saveIntoConflict(afterConflict: Invoice) {
    let current = draft;
    let failReload = false;
    const bodies: Array<Record<string, unknown>> = [];
    const calls = { get: 0, put: 0 };
    server.use(
      http.get("*/api/invoices/:id", () => {
        calls.get += 1;
        return failReload
          ? HttpResponse.json({ title: "Server unavailable." }, { status: 500 })
          : HttpResponse.json(current);
      }),
      // Only the first save conflicts.
      http.put("*/api/invoices/:id", async ({ request }) => {
        calls.put += 1;
        bodies.push((await request.json()) as Record<string, unknown>);
        if (calls.put > 1) return HttpResponse.json(current);
        current = afterConflict;
        return HttpResponse.json({ title }, { status: 409 });
      }),
    );

    const user = userEvent.setup();
    renderInvoiceFormPage(`/invoices/${draft.id}/edit`);
    const notes = await screen.findByDisplayValue("Original notes");
    await user.clear(notes);
    await user.type(notes, "My typed notes");
    await user.click(screen.getByRole("button", { name: /save changes/i }));
    expect(await screen.findByText(title)).toBeInTheDocument();
    await waitFor(() => expect(calls.get).toBe(2));
    const breakReload = () => {
      failReload = true;
    };
    return { calls, bodies, user, breakReload };
  }

  const theirs: Invoice = {
    ...draft,
    notes: "Someone else's notes",
    dueDate: "2026-03-15T00:00:00Z",
  };
  const saveButton = () => screen.getByRole("button", { name: /save changes/i });
  const reloadButton = () => screen.getByRole("button", { name: "Reload current invoice" });
  const keepButton = () => screen.getByRole("button", { name: "Keep my changes" });

  it("shows the title, refetches, and keeps what the user typed without retrying", async () => {
    const { calls } = await saveIntoConflict(theirs);

    // Give the refetched data a chance to render before asserting the form ignored it.
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.getByLabelText(/notes/i)).toHaveValue("My typed notes");
    expect(screen.getByLabelText(/due date/i)).toHaveValue("2026-02-01");
    expect(calls.put).toBe(1);
  });

  it("blocks saving until a choice is made", async () => {
    const { calls } = await saveIntoConflict(theirs);

    expect(saveButton()).toBeDisabled();
    expect(reloadButton()).toBeEnabled();
    expect(keepButton()).toBeEnabled();
    // Submitting the form directly, as the Enter key would.
    fireEvent.submit(saveButton().closest("form") as HTMLFormElement);
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(calls.put).toBe(1);
    expect(screen.getByText(title)).toBeInTheDocument();
  });

  it("loads the server values on Reload current invoice", async () => {
    const { calls, bodies, user } = await saveIntoConflict(theirs);
    await user.click(reloadButton());

    expect(await screen.findByDisplayValue("Someone else's notes")).toBeInTheDocument();
    expect(screen.getByLabelText(/due date/i)).toHaveValue("2026-03-15");
    expect(screen.queryByText(title)).not.toBeInTheDocument();
    expect(calls.get).toBe(3);

    await user.click(saveButton());
    await waitFor(() => expect(bodies).toHaveLength(2));
    expect(bodies[1].notes).toBe("Someone else's notes");
  });

  it("keeps the typed values and the warning when the reload fails", async () => {
    const { calls, user, breakReload } = await saveIntoConflict(theirs);
    breakReload();
    await user.click(reloadButton());

    await waitFor(() => expect(calls.get).toBe(3));
    await waitFor(() => expect(reloadButton()).toBeEnabled());
    expect(screen.getByLabelText(/notes/i)).toHaveValue("My typed notes");
    expect(screen.getByText(title)).toBeInTheDocument();
    expect(saveButton()).toBeDisabled();
  });

  it("keeps the typed values on Keep my changes and sends them on the next save", async () => {
    const { bodies, user } = await saveIntoConflict(theirs);
    await user.click(keepButton());

    expect(screen.queryByText(title)).not.toBeInTheDocument();
    expect(screen.getByLabelText(/notes/i)).toHaveValue("My typed notes");
    expect(bodies).toHaveLength(1);

    await user.click(saveButton());
    expect(await screen.findByText("Invoice detail page")).toBeInTheDocument();
    expect(bodies[1]).toMatchObject({
      notes: "My typed notes",
      dueDate: "2026-02-01T00:00:00.000Z",
    });
  });

  it("says the changes were not saved when the invoice is no longer Draft", async () => {
    await saveIntoConflict({ ...draft, status: "Cancelled" });

    expect(await screen.findByText("This invoice can no longer be edited")).toBeInTheDocument();
    expect(screen.getByText("Your changes were not saved")).toBeInTheDocument();
    expect(screen.getByText(title)).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /save changes/i })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /reload|keep my changes/i })).not.toBeInTheDocument();
  });
});
