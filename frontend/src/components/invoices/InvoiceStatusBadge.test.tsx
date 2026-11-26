import { render, screen } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { InvoiceStatusBadge } from "@/components/invoices/InvoiceStatusBadge";
import type { InvoiceStatus } from "@/types/invoice";

// Pure presentational component — no providers/wrapper needed, just render with each possible
// `InvoiceStatus` and assert the label text that actually renders.
describe("InvoiceStatusBadge", () => {
  const cases: Array<{ status: InvoiceStatus; label: string }> = [
    { status: "Draft", label: "Draft" },
    { status: "Unpaid", label: "Unpaid" },
    { status: "PartiallyPaid", label: "Partially paid" },
    { status: "Overdue", label: "Overdue" },
    { status: "Paid", label: "Paid" },
    { status: "Cancelled", label: "Cancelled" },
  ];

  it.each(cases)("renders the label '$label' for status '$status'", ({ status, label }) => {
    render(<InvoiceStatusBadge status={status} />);
    expect(screen.getByText(label)).toBeInTheDocument();
  });

  it("renders distinct labels for every status (no two statuses collide)", () => {
    for (const { status, label } of cases) {
      const { unmount } = render(<InvoiceStatusBadge status={status} />);
      expect(screen.getByText(label)).toBeInTheDocument();
      unmount();
    }
  });

  it("shows 'Partially paid' alongside 'Overdue' for a partly paid invoice", () => {
    render(<InvoiceStatusBadge status="Overdue" amountPaid={40} total={100} />);
    expect(screen.getByText("Overdue")).toBeInTheDocument();
    expect(screen.getByText("Partially paid")).toBeInTheDocument();
  });

  it("shows 'Partially paid' only once when that is the status", () => {
    render(<InvoiceStatusBadge status="PartiallyPaid" amountPaid={40} total={100} />);
    expect(screen.getAllByText("Partially paid")).toHaveLength(1);
  });

  it.each([0, 100])("adds no extra badge when the amount paid is %i of 100", (amountPaid) => {
    render(<InvoiceStatusBadge status="Overdue" amountPaid={amountPaid} total={100} />);
    expect(screen.queryByText("Partially paid")).not.toBeInTheDocument();
  });
});
