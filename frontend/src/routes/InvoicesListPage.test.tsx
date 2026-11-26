import { QueryClientProvider } from "@tanstack/react-query";
import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { http, HttpResponse } from "msw";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it } from "vitest";
import { AuthProvider } from "@/context/AuthContext";
import { InvoicesListPage } from "@/routes/InvoicesListPage";
import { server } from "@/test/server";
import { createTestQueryClient, seedAuthenticatedSession } from "@/test/test-utils";
import type { PaginatedResult } from "@/types/common";
import type { Invoice } from "@/types/invoice";

const EMPTY_INVOICES: PaginatedResult<Invoice> = {
  items: [],
  totalCount: 0,
  pageNumber: 1,
  pageSize: 20,
  totalPages: 1,
};

const EMPTY_CLIENTS = {
  items: [
    { id: "client-1", name: "Acme Co", email: "a@acme.test", phone: "", address: "", createdAtDate: "2026-01-01T00:00:00Z", lastModifiedDate: "2026-01-01T00:00:00Z", status: "Active", statusChangedAt: "2026-01-01T00:00:00Z" },
  ],
  totalCount: 1,
  pageNumber: 1,
  pageSize: 100,
  totalPages: 1,
};

function renderInvoicesListPage(capturedUrls: string[], items: Invoice[] = []) {
  server.use(
    http.get("*/api/invoices", ({ request }) => {
      capturedUrls.push(request.url);
      return HttpResponse.json({ ...EMPTY_INVOICES, items, totalCount: items.length });
    }),
    http.get("*/api/clients", () => HttpResponse.json(EMPTY_CLIENTS)),
  );

  const queryClient = createTestQueryClient();
  return render(
    <QueryClientProvider client={queryClient}>
      <AuthProvider>
        <MemoryRouter initialEntries={["/invoices"]}>
          <Routes>
            <Route path="/invoices" element={<InvoicesListPage />} />
          </Routes>
        </MemoryRouter>
      </AuthProvider>
    </QueryClientProvider>,
  );
}

function searchParamsOf(url: string): URLSearchParams {
  return new URL(url).searchParams;
}

describe("InvoicesListPage status filter", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("sends no status param on initial load", async () => {
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls);

    await waitFor(() => expect(capturedUrls).toHaveLength(1));
    expect(searchParamsOf(capturedUrls[0]).get("status")).toBeNull();
  });

  it("includes ?status=<value> once a specific status is selected", async () => {
    const user = userEvent.setup();
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls);

    await waitFor(() => expect(capturedUrls).toHaveLength(1));

    await user.click(screen.getByRole("combobox", { name: /status/i }));
    const listbox = await screen.findByRole("listbox");
    await user.click(within(listbox).getByRole("option", { name: "Overdue" }));

    await waitFor(() => expect(capturedUrls).toHaveLength(2));
    expect(searchParamsOf(capturedUrls[1]).get("status")).toBe("Overdue");
  });

  it("removes the status param (not an empty string) when switching back to All statuses", async () => {
    const user = userEvent.setup();
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls);

    await waitFor(() => expect(capturedUrls).toHaveLength(1));

    await user.click(screen.getByRole("combobox", { name: /status/i }));
    let listbox = await screen.findByRole("listbox");
    await user.click(within(listbox).getByRole("option", { name: "Paid" }));
    await waitFor(() => expect(capturedUrls).toHaveLength(2));
    expect(searchParamsOf(capturedUrls[1]).get("status")).toBe("Paid");

    await user.click(screen.getByRole("combobox", { name: /status/i }));
    listbox = await screen.findByRole("listbox");
    await user.click(within(listbox).getByRole("option", { name: "All statuses" }));

    await waitFor(() => expect(capturedUrls).toHaveLength(3));
    const finalParams = searchParamsOf(capturedUrls[2]);
    expect(finalParams.has("status")).toBe(false);
    expect(finalParams.get("status")).not.toBe("");
  });
});

describe("InvoicesListPage navigation-state seeding (from Dashboard status cards)", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  function renderWithInitialStatusState(capturedUrls: string[]) {
    server.use(
      http.get("*/api/invoices", ({ request }) => {
        capturedUrls.push(request.url);
        return HttpResponse.json(EMPTY_INVOICES);
      }),
      http.get("*/api/clients", () => HttpResponse.json(EMPTY_CLIENTS)),
    );

    const queryClient = createTestQueryClient();
    return render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter
            initialEntries={[{ pathname: "/invoices", state: { initialStatus: "Overdue" } }]}
          >
            <Routes>
              <Route path="/invoices" element={<InvoicesListPage />} />
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );
  }

  it("seeds the status filter from location.state.initialStatus and resets to page 1", async () => {
    const capturedUrls: string[] = [];
    renderWithInitialStatusState(capturedUrls);

    // The eventual, filtered request is what matters here — an earlier unfiltered request
    // triggered by the first render (before the mount effect applies the seed) is expected.
    await waitFor(() => {
      const last = capturedUrls[capturedUrls.length - 1];
      expect(last).toBeDefined();
      expect(searchParamsOf(last).get("status")).toBe("Overdue");
    });

    const lastParams = searchParamsOf(capturedUrls[capturedUrls.length - 1]);
    expect(lastParams.get("pageNumber")).toBe("1");

    // The Select control itself reflects the seeded status.
    expect(screen.getByRole("combobox", { name: /status/i })).toHaveTextContent("Overdue");
  });

  it("does not re-seed the filter on a plain navigation with no state (default unfiltered)", async () => {
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls);

    await waitFor(() => expect(capturedUrls).toHaveLength(1));
    expect(searchParamsOf(capturedUrls[0]).get("status")).toBeNull();
    expect(screen.getByRole("combobox", { name: /status/i })).toHaveTextContent(
      "All statuses",
    );
  });
});

describe("InvoicesListPage empty-state copy", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows the 'no invoices yet' message when unfiltered and the business has none", async () => {
    renderInvoicesListPage([]);

    expect(
      await screen.findByText("No invoices yet. Create your first invoice to get started."),
    ).toBeInTheDocument();
  });

  it("shows the 'no invoices match these filters' message once a filter is applied", async () => {
    const user = userEvent.setup();
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls);

    await screen.findByText("No invoices yet. Create your first invoice to get started.");

    await user.click(screen.getByRole("combobox", { name: /status/i }));
    const listbox = await screen.findByRole("listbox");
    await user.click(within(listbox).getByRole("option", { name: "Overdue" }));

    expect(
      await screen.findByText(
        "No invoices match these filters. Try a different status or date range.",
      ),
    ).toBeInTheDocument();
  });
});

describe("InvoicesListPage denormalized client name", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("renders the list response's clientName directly, without fetching the client by id", async () => {
    let clientDetailFetched = false;
    const invoicesResponse: PaginatedResult<Invoice> = {
      items: [
        {
          id: "invoice-1",
          clientId: "client-1",
          clientName: "Acme Co",
          invoiceNumber: "INV-0001",
          createdAtDate: "2026-01-01T00:00:00Z",
          issueDate: null,
          dueDate: "2026-02-01T00:00:00.000Z",
          status: "Draft",
          subtotal: 100,
          taxRate: 0,
          taxAmount: 0,
          total: 100,
          amountPaid: 0,
          balanceDue: 100,
          notes: "",
          lastModifiedDate: "2026-01-01T00:00:00Z",
          archivedAt: null,
          lineItems: [],
        },
      ],
      totalCount: 1,
      pageNumber: 1,
      pageSize: 20,
      totalPages: 1,
    };

    server.use(
      http.get("*/api/invoices", () => HttpResponse.json(invoicesResponse)),
      http.get("*/api/clients", () => HttpResponse.json(EMPTY_CLIENTS)),
      http.get("*/api/clients/:id", () => {
        clientDetailFetched = true;
        return HttpResponse.json({ id: "client-1", name: "Acme Co" });
      }),
    );

    const queryClient = createTestQueryClient();
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/invoices"]}>
            <Routes>
              <Route path="/invoices" element={<InvoicesListPage />} />
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText("Acme Co")).toBeInTheDocument();
    expect(clientDetailFetched).toBe(false);
  });

  it("falls back to 'Unknown client' when clientName is null", async () => {
    const invoicesResponse: PaginatedResult<Invoice> = {
      items: [
        {
          id: "invoice-2",
          clientId: "client-2",
          clientName: null,
          invoiceNumber: "INV-0002",
          createdAtDate: "2026-01-01T00:00:00Z",
          issueDate: null,
          dueDate: "2026-02-01T00:00:00.000Z",
          status: "Draft",
          subtotal: 50,
          taxRate: 0,
          taxAmount: 0,
          total: 50,
          amountPaid: 0,
          balanceDue: 50,
          notes: "",
          lastModifiedDate: "2026-01-01T00:00:00Z",
          archivedAt: null,
          lineItems: [],
        },
      ],
      totalCount: 1,
      pageNumber: 1,
      pageSize: 20,
      totalPages: 1,
    };

    server.use(
      http.get("*/api/invoices", () => HttpResponse.json(invoicesResponse)),
      http.get("*/api/clients", () => HttpResponse.json(EMPTY_CLIENTS)),
    );

    const queryClient = createTestQueryClient();
    render(
      <QueryClientProvider client={queryClient}>
        <AuthProvider>
          <MemoryRouter initialEntries={["/invoices"]}>
            <Routes>
              <Route path="/invoices" element={<InvoicesListPage />} />
            </Routes>
          </MemoryRouter>
        </AuthProvider>
      </QueryClientProvider>,
    );

    expect(await screen.findByText("Unknown client")).toBeInTheDocument();
  });
});

describe("InvoicesListPage — archive 409 conflict", () => {
  beforeEach(() => {
    seedAuthenticatedSession();
  });

  it("shows the server's title and refetches the list", async () => {
    const title = "This invoice was changed. Review it and try again.";
    const invoice = {
      id: "invoice-1",
      clientId: "client-1",
      clientName: "Acme Co",
      invoiceNumber: "INV-0001",
      dueDate: "2026-02-01T00:00:00Z",
      status: "Draft",
      total: 100,
      amountPaid: 0,
      balanceDue: 100,
      lineItems: [],
    } as unknown as Invoice;
    const capturedUrls: string[] = [];
    renderInvoicesListPage(capturedUrls, [invoice]);
    server.use(
      http.delete("*/api/invoices/:id", () => HttpResponse.json({ title }, { status: 409 })),
    );

    const user = userEvent.setup();
    await user.click(await screen.findByRole("button", { name: "Actions for INV-0001" }));
    await user.click(await screen.findByRole("menuitem", { name: "Remove" }));
    const fetchesBefore = capturedUrls.length;
    await user.click(
      within(screen.getByRole("alertdialog")).getByRole("button", { name: "Remove" }),
    );

    expect(await screen.findByText(title)).toBeInTheDocument();
    await waitFor(() => expect(capturedUrls.length).toBeGreaterThan(fetchesBefore));
    expect(screen.queryByRole("alertdialog")).not.toBeInTheDocument();
  });
});
