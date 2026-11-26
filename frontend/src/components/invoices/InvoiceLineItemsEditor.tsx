import { PlusIcon, TrashIcon } from "lucide-react";
import { useEffect } from "react";
import {
  useFieldArray,
  useWatch,
  type Control,
  type FieldErrors,
  type UseFormRegister,
  type UseFormTrigger,
} from "react-hook-form";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { calculateInvoiceTotals } from "@/lib/invoiceTotals";
import { percentToFraction } from "@/lib/taxRate";
import { formatCurrency } from "@/lib/utils";
import type { InvoiceFormInput } from "@/schemas/invoiceSchema";

interface InvoiceLineItemsEditorProps {
  control: Control<InvoiceFormInput>;
  register: UseFormRegister<InvoiceFormInput>;
  trigger: UseFormTrigger<InvoiceFormInput>;
  errors: FieldErrors<InvoiceFormInput>;
}

/**
 * Dynamic add/remove line-item rows (`useFieldArray`) with a live, client-side-computed total
 * per row and a running subtotal/tax/total preview below — display-only math (see
 * `lib/invoiceTotals.ts`) so users see what they're about to submit, but the server always has
 * the final say.
 */
export function InvoiceLineItemsEditor({
  control,
  register,
  trigger,
  errors,
}: InvoiceLineItemsEditorProps) {
  const { fields, append, remove } = useFieldArray({ control, name: "lineItems" });
  const lineItems = useWatch({ control, name: "lineItems" });
  const taxRatePercent = useWatch({ control, name: "taxRatePercent" });

  const {
    lineTotals: rowTotals,
    subtotal,
    taxAmount,
    total,
  } = calculateInvoiceTotals(
    (lineItems ?? []).map((item) => ({
      quantity: Number(item?.quantity) || 0,
      unitPrice: Number(item?.unitPrice) || 0,
    })),
    // The same number the form submits as `taxRate`.
    percentToFraction(Number(taxRatePercent) || 0),
  );

  // An error about the line items as a whole sits under `root` once the rows are registered.
  const rootLineItemsMessage = errors.lineItems?.root?.message ?? errors.lineItems?.message;

  // RHF revalidates only the field being edited, so while such an error is shown, re-check it
  // when a value the total is built from changes. Deliberately not run when the error appears,
  // which would clear a server error straight away.
  const totalInputs = JSON.stringify([
    taxRatePercent,
    lineItems?.map((item) => [item?.quantity, item?.unitPrice]),
  ]);
  useEffect(() => {
    if (rootLineItemsMessage) void trigger("lineItems");
    // oxlint-disable-next-line react-hooks/exhaustive-deps
  }, [totalInputs]);

  return (
    <div className="space-y-3">
      <div className="flex items-center justify-between">
        <Label>Line items</Label>
        <Button
          type="button"
          variant="outline"
          size="sm"
          // 44px-tall tap target below the ~768px breakpoint; unchanged (size="sm" => h-7) at md+.
          className="h-11 md:h-7"
          onClick={() => append({ description: "", quantity: 1, unitPrice: 0 })}
        >
          <PlusIcon className="size-3.5" />
          Add line item
        </Button>
      </div>

      <div className="space-y-3 rounded-lg border border-border p-4">
        {fields.length === 0 ? (
          <p className="text-sm text-muted-foreground">No line items yet.</p>
        ) : (
          fields.map((field, index) => {
            const rowErrors = errors.lineItems?.[index];
            return (
              <div
                key={field.id}
                // Below the ~768px breakpoint, a 12-column grid leaves quantity/unit price/line
                // total at 2/12 of the row (well under a usable number-input width on a phone),
                // so each row becomes its own 2-column card instead: description spans the full
                // row, then quantity/unit price share a row, then line total/remove share a row.
                // At md+ this reverts to the original flat 12-column row with no card framing —
                // the unchanged desktop layout.
                className="grid grid-cols-2 items-start gap-3 rounded-md border border-border p-3 md:grid-cols-12 md:gap-2 md:rounded-none md:border-0 md:p-0"
              >
                <div className="col-span-2 space-y-1 md:col-span-5">
                  {index === 0 && <Label htmlFor={`line-item-${index}-description`}>Description</Label>}
                  <Input
                    id={`line-item-${index}-description`}
                    className="h-11 md:h-8"
                    placeholder="Description"
                    aria-invalid={!!rowErrors?.description}
                    aria-describedby={
                      rowErrors?.description ? `line-item-${index}-description-error` : undefined
                    }
                    {...register(`lineItems.${index}.description`)}
                  />
                  {rowErrors?.description && (
                    <p id={`line-item-${index}-description-error`} className="text-xs text-destructive">
                      {rowErrors.description.message}
                    </p>
                  )}
                </div>

                <div className="col-span-1 space-y-1 md:col-span-2">
                  {index === 0 && <Label htmlFor={`line-item-${index}-quantity`}>Quantity</Label>}
                  <Input
                    id={`line-item-${index}-quantity`}
                    className="h-11 md:h-8"
                    type="number"
                    step="any"
                    aria-invalid={!!rowErrors?.quantity}
                    aria-describedby={
                      rowErrors?.quantity ? `line-item-${index}-quantity-error` : undefined
                    }
                    {...register(`lineItems.${index}.quantity`)}
                  />
                  {rowErrors?.quantity && (
                    <p id={`line-item-${index}-quantity-error`} className="text-xs text-destructive">
                      {rowErrors.quantity.message}
                    </p>
                  )}
                </div>

                <div className="col-span-1 space-y-1 md:col-span-2">
                  {index === 0 && <Label htmlFor={`line-item-${index}-unitPrice`}>Unit price</Label>}
                  <Input
                    id={`line-item-${index}-unitPrice`}
                    className="h-11 md:h-8"
                    type="number"
                    step="any"
                    aria-invalid={!!rowErrors?.unitPrice}
                    aria-describedby={
                      rowErrors?.unitPrice ? `line-item-${index}-unitPrice-error` : undefined
                    }
                    {...register(`lineItems.${index}.unitPrice`)}
                  />
                  {rowErrors?.unitPrice && (
                    <p id={`line-item-${index}-unitPrice-error`} className="text-xs text-destructive">
                      {rowErrors.unitPrice.message}
                    </p>
                  )}
                </div>

                <div className="col-span-1 space-y-1 md:col-span-2">
                  {index === 0 && <Label>Line total</Label>}
                  {/* `break-all`: an out-of-range amount can be hundreds of digits long. */}
                  <p className="flex min-h-11 items-center break-all text-sm md:min-h-8">
                    {formatCurrency(rowTotals[index] ?? 0)}
                  </p>
                </div>

                <div className="col-span-1 flex items-center justify-end md:col-span-1 md:items-end">
                  <Button
                    type="button"
                    variant="ghost"
                    size="icon-sm"
                    // Highest-risk touch target in the form: a 44x44 tap area below the
                    // breakpoint, unchanged (icon-sm/size-7) at md+.
                    className="size-11 md:size-7"
                    aria-label={`Remove line item ${index + 1}`}
                    onClick={() => remove(index)}
                  >
                    <TrashIcon className="size-4" />
                  </Button>
                </div>
              </div>
            );
          })
        )}
      </div>

      <div className="flex flex-col items-end gap-1 text-sm break-all">
        <div className="flex min-w-48 justify-between gap-4">
          <span className="text-muted-foreground">Subtotal</span>
          <span>{formatCurrency(subtotal)}</span>
        </div>
        <div className="flex min-w-48 justify-between gap-4">
          <span className="text-muted-foreground">Tax</span>
          <span>{formatCurrency(taxAmount)}</span>
        </div>
        <div className="flex min-w-48 justify-between gap-4 font-medium">
          <span>Total</span>
          <span>{formatCurrency(total)}</span>
        </div>
      </div>

      {/* Below the totals, next to Save, since there is no input for RHF to focus. */}
      {rootLineItemsMessage && (
        <p role="alert" className="text-right text-sm text-destructive">
          {rootLineItemsMessage}
        </p>
      )}
    </div>
  );
}
