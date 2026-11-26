import { z } from "zod";
import { calculateInvoiceTotals, decimalPlaces } from "@/lib/invoiceTotals";
import { percentToFraction } from "@/lib/taxRate";

// Mirrors `CreateInvoiceCommandValidator`/`UpdateInvoiceCommandValidator` (identical rules for
// both, see InvoiceLineItemRequestValidator too): ClientId required; DueDate required; TaxRate in
// [0, 1] inclusive (a fraction, e.g. 0.08 for 8% — NOT a percentage); Notes optional max 2000;
// LineItems non-empty, each with Description required max 500, Quantity strictly > 0, UnitPrice
// >= 0 (zero-price line items are valid, e.g. goodwill/comped items). Quantity and UnitPrice allow
// at most 2 decimal places, TaxRate at most 6 (4 as the percentage entered here). Quantity,
// UnitPrice and the total including tax also have inclusive maximums.
const MAX_QUANTITY = 1_000_000;
const MAX_UNIT_PRICE = 1_000_000_000;
const MAX_TOTAL = 999_999_999_999.99;

export const invoiceLineItemSchema = z.object({
  description: z
    .string()
    .min(1, "Description is required.")
    .max(500, "Description must be 500 characters or fewer."),
  quantity: z.coerce
    .number({ message: "Quantity is required." })
    .gt(0, "Quantity must be greater than 0.")
    .max(MAX_QUANTITY, "Quantity can be at most 1,000,000.")
    .refine((value) => decimalPlaces(value) <= 2, "Quantity can have at most 2 decimal places."),
  unitPrice: z.coerce
    .number({ message: "Unit price is required." })
    .nonnegative("Unit price can't be negative.")
    .max(MAX_UNIT_PRICE, "Unit price can be at most 1,000,000,000.")
    .refine((value) => decimalPlaces(value) <= 2, "Unit price can have at most 2 decimal places."),
});
export type InvoiceLineItemFormValues = z.infer<typeof invoiceLineItemSchema>;

export const invoiceSchema = z.object({
  clientId: z.string().min(1, "Client is required."),
  dueDate: z.string().min(1, "Due date is required."),
  // The form displays this as a whole-number percentage (e.g. "8" for 8%) and converts to/from
  // the backend's 0-1 fraction at the form boundary — see InvoiceFormPage.
  taxRatePercent: z.coerce
    .number({ message: "Tax rate is required." })
    .min(0, "Tax rate can't be negative.")
    .max(100, "Tax rate can't exceed 100%.")
    .refine((value) => decimalPlaces(value) <= 4, "Tax rate can have at most 4 decimal places."),
  notes: z.string().max(2000, "Notes must be 2000 characters or fewer."),
  // `CreateInvoiceCommandValidator`/`UpdateInvoiceCommandValidator` both have
  // `MaximumLength(2000)` on `PaymentDetails`, same limit as `Notes` above.
  paymentDetails: z.string().max(2000, "Payment details must be 2000 characters or fewer."),
  lineItems: z
    .array(invoiceLineItemSchema)
    .min(1, "At least one line item is required."),
}).superRefine(({ lineItems, taxRatePercent }, context) => {
  // As on the server, the total is only checked once every value it is built from is in range.
  const inRange =
    taxRatePercent >= 0 &&
    taxRatePercent <= 100 &&
    lineItems.every(
      (item) =>
        item.quantity > 0 &&
        item.quantity <= MAX_QUANTITY &&
        item.unitPrice >= 0 &&
        item.unitPrice <= MAX_UNIT_PRICE,
    );
  if (inRange && calculateInvoiceTotals(lineItems, percentToFraction(taxRatePercent)).total > MAX_TOTAL) {
    context.addIssue({
      code: "custom",
      path: ["lineItems"],
      message: "Invoice total can be at most 999,999,999,999.99.",
    });
  }
});
export type InvoiceFormValues = z.infer<typeof invoiceSchema>;
// The numeric fields use `z.coerce`, so the *input* shape RHF registers against (raw strings
// from text/number inputs, pre-coercion) differs from the *output* shape zodResolver produces
// after validation (actual numbers) — `InvoiceFormValues` above is the output; this is the input,
// wired into `useForm`'s 3-generic-argument form (input, context, transformed-output) so
// `onSubmit` still receives real numbers while registered inputs stay untyped/`unknown` pre-parse.
export type InvoiceFormInput = z.input<typeof invoiceSchema>;
