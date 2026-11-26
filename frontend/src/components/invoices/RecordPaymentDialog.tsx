import { zodResolver } from "@hookform/resolvers/zod";
import { useState } from "react";
import { useForm } from "react-hook-form";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import {
  Dialog,
  DialogContent,
  DialogDescription,
  DialogHeader,
  DialogTitle,
} from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { applyApiErrorToForm } from "@/lib/apiErrors";
import { formatCurrency, todayLocalDateOnly } from "@/lib/utils";
import {
  recordPaymentSchema,
  type RecordPaymentFormInput,
  type RecordPaymentFormValues,
} from "@/schemas/paymentSchema";
import type { RecordPaymentInput } from "@/types/invoice";

// Backend validator property names -> form fields.
const FIELD_MAP = {
  Amount: "amount",
  PaidAt: "paidAt",
  Method: "method",
  Reference: "reference",
} as const;

const FIELDS = [
  { name: "amount", label: "Amount", type: "number" },
  { name: "paidAt", label: "Payment date", type: "date" },
  { name: "method", label: "Method (optional)", type: "text" },
  { name: "reference", label: "Reference (optional)", type: "text" },
] as const;

interface RecordPaymentDialogProps {
  balanceDue: number;
  /** Rejects to keep the dialog open with the error shown. */
  onSubmit: (input: RecordPaymentInput) => Promise<void>;
  onClose: () => void;
}

/** Mount it to open it: the idempotency key lives as long as this instance does. */
export function RecordPaymentDialog({ balanceDue, onSubmit, onClose }: RecordPaymentDialogProps) {
  const [idempotencyKey] = useState(() => crypto.randomUUID());
  const [formError, setFormError] = useState<string | null>(null);

  const form = useForm<RecordPaymentFormInput, unknown, RecordPaymentFormValues>({
    resolver: zodResolver(recordPaymentSchema(balanceDue)),
    defaultValues: { amount: "", paidAt: todayLocalDateOnly(), method: "", reference: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const handleSubmit = async ({ amount, paidAt, method, reference }: RecordPaymentFormValues) => {
    setFormError(null);
    try {
      await onSubmit({
        amount,
        paidAt,
        method: method || undefined,
        reference: reference || undefined,
        idempotencyKey,
      });
    } catch (error) {
      setFormError(applyApiErrorToForm(error, form, FIELD_MAP));
    }
  };

  return (
    <Dialog
      open
      onOpenChange={(open) => {
        // Closing mid-request would let a reopened dialog resubmit under a new key.
        if (!open && !isSubmitting) onClose();
      }}
    >
      <DialogContent className="max-h-[90vh] overflow-y-auto sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Record payment</DialogTitle>
          <DialogDescription>Balance due: {formatCurrency(balanceDue)}</DialogDescription>
        </DialogHeader>

        <form className="space-y-4" onSubmit={form.handleSubmit(handleSubmit)} noValidate>
          {formError && (
            <Alert variant="destructive">
              <AlertTitle>Unable to record payment</AlertTitle>
              <AlertDescription>{formError}</AlertDescription>
            </Alert>
          )}

          {FIELDS.map(({ name, label, type }) => (
            <div key={name} className="space-y-1.5">
              <Label htmlFor={`payment-${name}`}>{label}</Label>
              <Input
                id={`payment-${name}`}
                type={type}
                step={name === "amount" ? "0.01" : undefined}
                inputMode={name === "amount" ? "decimal" : undefined}
                max={name === "paidAt" ? todayLocalDateOnly() : undefined}
                className="h-11 md:h-8"
                aria-invalid={!!errors[name]}
                aria-describedby={errors[name] ? `payment-${name}-error` : undefined}
                {...form.register(name)}
              />
              {errors[name] && (
                <p id={`payment-${name}-error`} className="text-sm text-destructive">
                  {errors[name].message}
                </p>
              )}
            </div>
          ))}

          <div className="flex justify-end gap-3 pt-2 md:gap-2">
            <Button
              type="button"
              variant="outline"
              className="h-11 md:h-8"
              onClick={onClose}
              disabled={isSubmitting}
            >
              Cancel
            </Button>
            <Button type="submit" className="h-11 md:h-8" disabled={isSubmitting}>
              {isSubmitting ? "Saving…" : "Record payment"}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}
