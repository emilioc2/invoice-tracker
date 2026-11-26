import { Badge } from "@/components/ui/badge";
import { cn } from "@/lib/utils";
import type { InvoiceStatus } from "@/types/invoice";

// Pure status -> variant/label/color mapping, nothing stateful — kept this simple and
// side-effect-free on purpose since it's also the unit the step-12 test plan targets directly.
// shadcn's Badge only ships default/secondary/destructive/outline/ghost/link variants, none of
// which read as "amber" or "green," so Overdue/Paid layer a small extra className on top of the
// closest base variant rather than inventing new Badge variants.
const STATUS_CONFIG: Record<InvoiceStatus, { label: string; className: string }> = {
  Draft: { label: "Draft", className: "" }, // secondary variant alone reads fine for Draft
  Unpaid: {
    label: "Unpaid",
    className: "border-transparent bg-blue-100 text-blue-800 dark:bg-blue-500/20 dark:text-blue-300",
  },
  PartiallyPaid: {
    label: "Partially paid",
    className: "border-transparent bg-teal-100 text-teal-800 dark:bg-teal-500/20 dark:text-teal-300",
  },
  Overdue: {
    label: "Overdue",
    className: "border-transparent bg-amber-100 text-amber-800 dark:bg-amber-500/20 dark:text-amber-300",
  },
  Paid: {
    label: "Paid",
    className: "border-transparent bg-green-100 text-green-800 dark:bg-green-500/20 dark:text-green-300",
  },
  Cancelled: { label: "Cancelled", className: "" }, // outline variant alone reads fine for Cancelled
};

function StatusBadge({ status }: { status: InvoiceStatus }) {
  const config = STATUS_CONFIG[status];
  const variant = status === "Draft" ? "secondary" : status === "Cancelled" ? "outline" : "default";

  return (
    <Badge variant={variant} className={cn(config.className)}>
      {config.label}
    </Badge>
  );
}

interface InvoiceStatusBadgeProps {
  status: InvoiceStatus;
  /** Pass both amounts to also flag a partly paid invoice (e.g. an `Overdue` one). */
  amountPaid?: number;
  total?: number;
}

export function InvoiceStatusBadge({ status, amountPaid = 0, total = 0 }: InvoiceStatusBadgeProps) {
  const showPartlyPaid = status !== "PartiallyPaid" && amountPaid > 0 && amountPaid < total;

  return (
    <span className="inline-flex flex-wrap items-center gap-1">
      <StatusBadge status={status} />
      {showPartlyPaid && <StatusBadge status="PartiallyPaid" />}
    </span>
  );
}
