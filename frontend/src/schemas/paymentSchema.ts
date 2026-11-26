import { z } from "zod";
import { formatCurrency, todayLocalDateOnly } from "@/lib/utils";

// Mirrors `RecordPaymentCommandValidator`: amount > 0 with at most 2 decimal places and no more
// than the balance due; paidAt required and not in the future; method max 50;
// reference max 200. A factory because the upper bound is the invoice's balance.
export function recordPaymentSchema(balanceDue: number) {
  return z.object({
    // Validated as the typed string so the decimal places aren't lost to float rounding.
    amount: z
      .string()
      .trim()
      .min(1, "Amount is required.")
      .refine((value) => Number(value) > 0, {
        message: "Amount must be greater than 0.",
        abort: true,
      })
      .regex(/^\d*(\.\d{0,2})?$/, "Amount can have at most 2 decimal places.")
      .refine((value) => Number(value) <= balanceDue, {
        message: `Amount can't exceed the balance due of ${formatCurrency(balanceDue)}.`,
      })
      .transform(Number),
    paidAt: z
      .string()
      .min(1, "Payment date is required.")
      // The user's local date; the server allows up to UTC today + 1 day, so every local date
      // passes there. `YYYY-MM-DD` strings order the same way the dates do.
      .refine((value) => value <= todayLocalDateOnly(), {
        message: "Payment date can't be later than today.",
      }),
    method: z.string().trim().max(50, "Method must be 50 characters or fewer."),
    reference: z.string().trim().max(200, "Reference must be 200 characters or fewer."),
  });
}
export type RecordPaymentFormInput = z.input<ReturnType<typeof recordPaymentSchema>>;
export type RecordPaymentFormValues = z.output<ReturnType<typeof recordPaymentSchema>>;

// Mirrors `VoidPaymentCommandValidator`: reason required, max 500.
export const voidPaymentSchema = z.object({
  reason: z
    .string()
    .trim()
    .min(1, "Reason is required.")
    .max(500, "Reason must be 500 characters or fewer."),
});
export type VoidPaymentFormValues = z.infer<typeof voidPaymentSchema>;
