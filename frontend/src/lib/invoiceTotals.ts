// Preview-only copy of the backend's `InvoiceTotalsCalculator`: each line total is rounded to 2
// decimals (away from zero), subtotal sums the rounded lines, tax is rounded, total = subtotal +
// tax. The server uses `decimal`, so this works on exact scaled integers — float math would round
// midpoints such as 1.005 the wrong way.

interface Decimal {
  units: bigint;
  scale: number;
}

// `String(number)` is the same text JSON sends to the server.
function toDecimal(value: number): Decimal {
  if (!Number.isFinite(value)) return { units: 0n, scale: 0 };
  const [mantissa, exponent = "0"] = String(value).split("e");
  const [whole, fraction = ""] = mantissa.split(".");
  const scale = fraction.length - Number(exponent);
  const units = BigInt(whole + fraction);
  return scale >= 0 ? { units, scale } : { units: units * 10n ** BigInt(-scale), scale: 0 };
}

/** Decimal places of a number, counted on its digits rather than with float arithmetic. */
export function decimalPlaces(value: number): number {
  // `String(number)` has no trailing zeros, so the scale is the number of decimal places.
  return toDecimal(value).scale;
}

/** The product of two decimals in whole cents, midpoints rounded away from zero. */
function productInCents(a: Decimal, b: Decimal): bigint {
  const units = a.units * b.units;
  const scale = a.scale + b.scale;
  if (scale <= 2) return units * 10n ** BigInt(2 - scale);

  const divisor = 10n ** BigInt(scale - 2);
  const magnitude = units < 0n ? -units : units;
  const cents = magnitude / divisor + ((magnitude % divisor) * 2n >= divisor ? 1n : 0n);
  return units < 0n ? -cents : cents;
}

export function calculateInvoiceTotals(
  lineItems: { quantity: number; unitPrice: number }[],
  taxRate: number,
) {
  const lineCents = lineItems.map((item) =>
    productInCents(toDecimal(item.quantity), toDecimal(item.unitPrice)),
  );
  const subtotalCents = lineCents.reduce((sum, cents) => sum + cents, 0n);
  const taxCents = productInCents({ units: subtotalCents, scale: 2 }, toDecimal(taxRate));
  const toAmount = (cents: bigint) => Number(cents) / 100;

  return {
    lineTotals: lineCents.map(toAmount),
    subtotal: toAmount(subtotalCents),
    taxAmount: toAmount(taxCents),
    total: toAmount(subtotalCents + taxCents),
  };
}
