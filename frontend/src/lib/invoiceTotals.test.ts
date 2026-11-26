import { describe, expect, it } from "vitest";
import { calculateInvoiceTotals, decimalPlaces } from "@/lib/invoiceTotals";
import { fractionToPercent, percentToFraction } from "@/lib/taxRate";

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

describe("huge and tiny input", () => {
  it.each([1e21, 1e308, Number.MAX_VALUE, 5e-324, -1e308, Infinity, NaN])(
    "returns without throwing or producing NaN for %s",
    (value) => {
      const lines = Array.from({ length: 50 }, () => ({ quantity: value, unitPrice: value }));
      const totals = calculateInvoiceTotals(lines, value);
      expect([totals.subtotal, totals.taxAmount, totals.total].some(Number.isNaN)).toBe(false);
    },
  );
});

describe("input precision", () => {
  it("counts decimal places on the value, including exponent notation", () => {
    expect([1.5, 100, 0.29, 1.005, 1e-7, 1e21].map(decimalPlaces)).toEqual([1, 0, 2, 3, 7, 0]);
  });

  it("converts every 4-decimal percentage to its exact fraction and back", () => {
    // 0% to 100% in steps of 0.0001; collected so a failure names the values.
    const wrong: number[] = [];
    for (let step = 0; step <= 1_000_000; step += 1) {
      const percent = step / 10000;
      const fraction = percentToFraction(percent);
      if (fraction !== step / 1000000 || fractionToPercent(fraction) !== percent) wrong.push(percent);
    }
    expect(wrong.slice(0, 5)).toEqual([]);
  });
});
