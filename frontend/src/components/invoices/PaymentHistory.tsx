import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { cn, formatCurrency, formatDateOnly } from "@/lib/utils";
import type { Payment } from "@/types/invoice";

interface PaymentHistoryProps {
  payments: Payment[];
  /** Omit when the viewer may not void payments — no Void button is rendered then. */
  onVoid?: (payment: Payment) => void;
}

export function PaymentHistory({ payments, onVoid }: PaymentHistoryProps) {
  return (
    <section className="space-y-3" aria-labelledby="payment-history-heading">
      <h2 id="payment-history-heading" className="text-lg font-medium">
        Payment history
      </h2>
      {payments.length === 0 ? (
        <p className="text-sm text-muted-foreground">No payments recorded.</p>
      ) : (
        <ul className="divide-y divide-border rounded-lg border border-border text-sm">
          {payments.map((payment) => (
            <li key={payment.id} className="flex items-start justify-between gap-4 p-3">
              <div className="min-w-0 space-y-1 break-words">
                <p className="flex flex-wrap items-center gap-2">
                  <span className={cn("font-medium", payment.voidedAt && "line-through")}>
                    {formatCurrency(payment.amount)}
                  </span>
                  <span className="text-muted-foreground">{formatDateOnly(payment.paidAt)}</span>
                  {payment.voidedAt && <Badge variant="outline">Voided</Badge>}
                </p>
                {payment.method && (
                  <p className="text-muted-foreground">Method: {payment.method}</p>
                )}
                {payment.reference && (
                  <p className="text-muted-foreground">Reference: {payment.reference}</p>
                )}
                {payment.voidedAt && (
                  <p className="text-muted-foreground">
                    Voided on {new Date(payment.voidedAt).toLocaleDateString()}:{" "}
                    {payment.voidReason}
                  </p>
                )}
              </div>
              {onVoid && !payment.voidedAt && (
                <Button
                  variant="outline"
                  className="h-11 md:h-8"
                  aria-label={`Void payment of ${formatCurrency(payment.amount)} dated ${formatDateOnly(payment.paidAt)}`}
                  onClick={() => onVoid(payment)}
                >
                  Void
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
