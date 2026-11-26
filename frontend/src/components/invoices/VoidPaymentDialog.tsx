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
import { Label } from "@/components/ui/label";
import { Textarea } from "@/components/ui/textarea";
import { applyApiErrorToForm } from "@/lib/apiErrors";
import { formatCurrency, formatDateOnly } from "@/lib/utils";
import { voidPaymentSchema, type VoidPaymentFormValues } from "@/schemas/paymentSchema";
import type { Payment } from "@/types/invoice";

const FIELD_MAP = { Reason: "reason" } as const;

interface VoidPaymentDialogProps {
  payment: Payment;
  /** Rejects to keep the dialog open with the error shown. */
  onSubmit: (reason: string) => Promise<void>;
  onClose: () => void;
}

export function VoidPaymentDialog({ payment, onSubmit, onClose }: VoidPaymentDialogProps) {
  const [formError, setFormError] = useState<string | null>(null);
  const form = useForm<VoidPaymentFormValues>({
    resolver: zodResolver(voidPaymentSchema),
    defaultValues: { reason: "" },
  });
  const { errors, isSubmitting } = form.formState;

  const handleSubmit = async ({ reason }: VoidPaymentFormValues) => {
    setFormError(null);
    try {
      await onSubmit(reason);
    } catch (error) {
      setFormError(applyApiErrorToForm(error, form, FIELD_MAP));
    }
  };

  return (
    <Dialog
      open
      onOpenChange={(open) => {
        if (!open && !isSubmitting) onClose();
      }}
    >
      <DialogContent className="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>Void payment?</DialogTitle>
          <DialogDescription>
            Voids the payment of {formatCurrency(payment.amount)} dated{" "}
            {formatDateOnly(payment.paidAt)}. It stays in the history and can&apos;t be restored.
          </DialogDescription>
        </DialogHeader>

        <form className="space-y-4" onSubmit={form.handleSubmit(handleSubmit)} noValidate>
          {formError && (
            <Alert variant="destructive">
              <AlertTitle>Unable to void payment</AlertTitle>
              <AlertDescription>{formError}</AlertDescription>
            </Alert>
          )}

          <div className="space-y-1.5">
            <Label htmlFor="void-reason">Reason</Label>
            <Textarea
              id="void-reason"
              aria-invalid={!!errors.reason}
              aria-describedby={errors.reason ? "void-reason-error" : undefined}
              {...form.register("reason")}
            />
            {errors.reason && (
              <p id="void-reason-error" className="text-sm text-destructive">
                {errors.reason.message}
              </p>
            )}
          </div>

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
            <Button
              type="submit"
              variant="destructive"
              className="h-11 md:h-8"
              disabled={isSubmitting}
            >
              {isSubmitting ? "Voiding…" : "Void payment"}
            </Button>
          </div>
        </form>
      </DialogContent>
    </Dialog>
  );
}
