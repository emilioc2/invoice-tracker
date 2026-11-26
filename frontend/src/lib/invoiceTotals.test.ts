import { describe, expect, it } from "vitest";
import { calculateInvoiceTotals } from "@/lib/invoiceTotals";

describe("calculateInvoiceTotals", () => {
  it("rounds midpoints away from zero, including ones float math gets wrong", () => {
    const totals = calculateInvoiceTotals([{ quantity: 1, unitPrice: 1.005 }], 0);
    expect(totals.lineTotals).toEqual([1.01]);
  });

  it("sums the rounded line totals", () => {
    const line = { quantity: 0.5, unitPrice: 0.01 };
    // Unrounded the two lines sum to 0.01; rounded individually they are 0.01 each.
    expect(calculateInvoiceTotals([line, line], 0).subtotal).toBe(0.02);
  });

  it("rounds the tax and adds it to the subtotal", () => {
    const totals = calculateInvoiceTotals([{ quantity: 1, unitPrice: 0.1 }], 0.15);
    expect(totals).toMatchObject({ subtotal: 0.1, taxAmount: 0.02, total: 0.12 });
  });
});
