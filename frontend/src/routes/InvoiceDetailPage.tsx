import { useState } from "react";
import { useNavigate, useParams } from "react-router-dom";
import { ApiError } from "@/api/client";
import * as invoicesApi from "@/api/invoicesApi";
import { ClientName } from "@/components/invoices/ClientName";
import { InvoiceStatusBadge } from "@/components/invoices/InvoiceStatusBadge";
import { PaymentHistory } from "@/components/invoices/PaymentHistory";
import { RecordPaymentDialog } from "@/components/invoices/RecordPaymentDialog";
import { VoidPaymentDialog } from "@/components/invoices/VoidPaymentDialog";
import { ConfirmDialog } from "@/components/common/ConfirmDialog";
import { Alert, AlertDescription, AlertTitle } from "@/components/ui/alert";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { useAuth } from "@/hooks/useAuth";
import {
  useArchiveInvoiceMutation,
  useCancelInvoiceMutation,
  useInvoiceQuery,
  useMarkInvoicePaidMutation,
  useRecordPaymentMutation,
  useResendInvoiceEmailMutation,
  useSendInvoiceMutation,
  useVoidPaymentMutation,
} from "@/hooks/useInvoices";
import { extractErrorTitle, isConflictError } from "@/lib/apiErrors";
import { fractionToPercent } from "@/lib/taxRate";
import { formatCurrency } from "@/lib/utils";
import type { EmailDeliveryResult, Payment, RecordPaymentInput } from "@/types/invoice";

type PendingAction = "send" | "resendEmail" | "markPaid" | "cancel" | "archive" | null;

const ACTION_CONFIG: Record<
  Exclude<PendingAction, null>,
  { title: string; description: string; confirmLabel: string }
> = {
  send: {
    title: "Send invoice?",
    description:
      "This moves the invoice from Draft to Unpaid, sets its issue date, and locks it from further editing.",
    confirmLabel: "Send",
  },
  resendEmail: {
    title: "Resend invoice email?",
    description: "Re-sends the invoice PDF and details to the client.",
    confirmLabel: "Resend",
  },
  markPaid: {
    title: "Mark invoice as paid?",
    description:
      "This records a payment for any balance due, dated today, and marks the invoice as Paid.",
    confirmLabel: "Mark paid",
  },
  cancel: {
    title: "Cancel invoice?",
    description: "This cancels the invoice. This can't be undone from here.",
    confirmLabel: "Cancel invoice",
  },
  archive: {
    title: "Remove invoice?",
    description: "This hides the invoice from the invoices list. This can't be undone from here.",
    confirmLabel: "Remove",
  },
};

// The Send/Resend action itself always succeeds independently of email delivery (per
// architecture.md's "Invoice send/resend email delivery" section) — a `Failed` outcome here is
// an expected possible result, not an action failure, so it's surfaced via a non-destructive
// info Alert rather than the destructive `actionError` one. `Sent` needs no special message —
// the existing success flow (dialog closes, status badge updates) is enough.
function emailDeliveryMessage(
  action: "send" | "resendEmail",
  emailDelivery: EmailDeliveryResult,
): string | null {
  if (emailDelivery.status !== "Failed") return null;
  return action === "send"
    ? "Invoice sent, but email delivery failed. You can try resending it below."
    : "Email delivery failed. You can try resending it again below.";
}

export function InvoiceDetailPage() {
  const { invoiceId } = useParams<{ invoiceId: string }>();
  const navigate = useNavigate();
  const [pendingAction, setPendingAction] = useState<PendingAction>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [emailInfoMessage, setEmailInfoMessage] = useState<string | null>(null);
  const [isDownloading, setIsDownloading] = useState(false);
  const [isRecordingPayment, setIsRecordingPayment] = useState(false);
  const [voidTarget, setVoidTarget] = useState<Payment | null>(null);
  const { user } = useAuth();

  const { data: invoice, isLoading, error } = useInvoiceQuery(invoiceId);
  const sendMutation = useSendInvoiceMutation();
  const resendEmailMutation = useResendInvoiceEmailMutation();
  const markPaidMutation = useMarkInvoicePaidMutation();
  const cancelMutation = useCancelInvoiceMutation();
  const archiveMutation = useArchiveInvoiceMutation();
  const recordPaymentMutation = useRecordPaymentMutation(invoiceId ?? "");
  const voidPaymentMutation = useVoidPaymentMutation(invoiceId ?? "");

  if (isLoading) {
    return <p className="text-sm text-muted-foreground">Loading…</p>;
  }

  if (error instanceof ApiError && error.status === 404) {
    return (
      <div className="space-y-2">
        <h1 className="text-2xl font-semibold">Invoice not found</h1>
        <p className="text-sm text-muted-foreground">
          This invoice doesn&apos;t exist, or it belongs to another business.
        </p>
        <Button variant="outline" onClick={() => navigate("/invoices")}>
          Back to invoices
        </Button>
      </div>
    );
  }

  // Only when there's nothing to show: a failed background refetch (e.g. after a 409) keeps the
  // cached invoice and the action error on screen.
  if (!invoice) {
    return <p className="text-sm text-destructive">Something went wrong loading this invoice.</p>;
  }

  const isArchived = !!invoice.archivedAt;
  const canTakePayment =
    !isArchived &&
    (invoice.status === "Unpaid" ||
      invoice.status === "PartiallyPaid" ||
      invoice.status === "Overdue");
  const canCancel =
    invoice.amountPaid === 0 &&
    (invoice.status === "Draft" || invoice.status === "Unpaid" || invoice.status === "Overdue");
  const canVoidPayments = !isArchived && user?.role === "Owner";
  const isConfirming =
    sendMutation.isPending ||
    resendEmailMutation.isPending ||
    markPaidMutation.isPending ||
    cancelMutation.isPending ||
    archiveMutation.isPending;

  const runAction = async () => {
    if (!pendingAction || !invoiceId) return;
    setActionError(null);
    setEmailInfoMessage(null);
    try {
      if (pendingAction === "send") {
        const { emailDelivery } = await sendMutation.mutateAsync(invoiceId);
        setEmailInfoMessage(emailDeliveryMessage("send", emailDelivery));
      }
      if (pendingAction === "resendEmail") {
        const { emailDelivery } = await resendEmailMutation.mutateAsync(invoiceId);
        setEmailInfoMessage(emailDeliveryMessage("resendEmail", emailDelivery));
      }
      if (pendingAction === "markPaid") await markPaidMutation.mutateAsync(invoiceId);
      if (pendingAction === "cancel") await cancelMutation.mutateAsync(invoiceId);
      if (pendingAction === "archive") await archiveMutation.mutateAsync(invoiceId);
      setPendingAction(null);
    } catch (actionErr) {
      setActionError(extractErrorTitle(actionErr));
      // The invoice changed underneath the user: close the dialog so they review the refetched
      // invoice before choosing an action again.
      if (isConflictError(actionErr)) setPendingAction(null);
    }
  };

  // A rejected "Mark paid" confirmation stays open (except on 409), so it shows the message itself.
  const confirmError = pendingAction === "markPaid" ? actionError : null;

  const openAction = (action: Exclude<PendingAction, null>) => {
    setActionError(null);
    setEmailInfoMessage(null);
    setPendingAction(action);
  };

  const clearMessages = () => {
    setActionError(null);
    setEmailInfoMessage(null);
  };

  // Payment dialogs show their own errors, except a 409: like the other actions, close the dialog
  // so the user reviews the refetched invoice next to the server's message.
  const runPaymentSubmit = async (submit: () => Promise<unknown>, close: () => void) => {
    try {
      await submit();
    } catch (submitError) {
      if (!isConflictError(submitError)) throw submitError;
      setActionError(extractErrorTitle(submitError));
    }
    close();
  };

  const handleRecordPayment = (input: RecordPaymentInput) =>
    runPaymentSubmit(
      () => recordPaymentMutation.mutateAsync(input),
      () => setIsRecordingPayment(false),
    );

  const handleVoidPayment = (paymentId: string, reason: string) =>
    runPaymentSubmit(
      () => voidPaymentMutation.mutateAsync({ paymentId, reason }),
      () => setVoidTarget(null),
    );

  const handleDownloadPdf = async () => {
    setActionError(null);
    setIsDownloading(true);
    try {
      await invoicesApi.downloadPdf(invoice.id, invoice.invoiceNumber);
    } catch (downloadError) {
      setActionError(extractErrorTitle(downloadError));
    } finally {
      setIsDownloading(false);
    }
  };

  return (
    <div className="space-y-6">
      <div className="flex items-center justify-between">
        <div className="flex items-center gap-3">
          <h1 className="font-display text-2xl font-semibold">{invoice.invoiceNumber}</h1>
          <InvoiceStatusBadge
            status={invoice.status}
            amountPaid={invoice.amountPaid}
            total={invoice.total}
          />
          {isArchived && <Badge variant="secondary">Archived</Badge>}
        </div>
        <div className="flex flex-wrap justify-end gap-2">
          {invoice.status === "Draft" && (
            <Button variant="outline" onClick={() => navigate(`/invoices/${invoice.id}/edit`)}>
              Edit
            </Button>
          )}
          {invoice.status === "Draft" && (
            <Button onClick={() => openAction("send")}>Send</Button>
          )}
          {canTakePayment && (
            <>
              <Button
                onClick={() => {
                  clearMessages();
                  setIsRecordingPayment(true);
                }}
              >
                Record payment
              </Button>
              <Button variant="outline" onClick={() => openAction("markPaid")}>
                Mark paid
              </Button>
            </>
          )}
          {canCancel && (
            <Button variant="destructive" onClick={() => openAction("cancel")}>
              Cancel invoice
            </Button>
          )}
          {!isArchived && (
            <Button variant="destructive" onClick={() => openAction("archive")}>
              Remove
            </Button>
          )}
          {invoice.status !== "Draft" && (
            <Button variant="outline" onClick={() => openAction("resendEmail")}>
              Resend email
            </Button>
          )}
          <Button variant="outline" onClick={handleDownloadPdf} disabled={isDownloading}>
            {isDownloading ? "Downloading…" : "Download PDF"}
          </Button>
        </div>
      </div>

      {actionError && !confirmError && (
        <Alert variant="destructive">
          <AlertTitle>Action failed</AlertTitle>
          <AlertDescription>{actionError}</AlertDescription>
        </Alert>
      )}

      {/* Email delivery is a best-effort side effect of Send/Resend, reported separately from
          the (always independent) action's own success — a `Failed` outcome is an expected
          possible result, not an action failure, so it gets this non-destructive info Alert
          rather than the destructive `actionError` one above. */}
      {emailInfoMessage && (
        <Alert>
          <AlertTitle>Email delivery</AlertTitle>
          <AlertDescription>{emailInfoMessage}</AlertDescription>
        </Alert>
      )}

      <dl className="grid grid-cols-1 gap-4 rounded-lg border border-border p-6 sm:grid-cols-2">
        <div>
          <dt className="text-sm text-muted-foreground">Client</dt>
          <dd className="text-sm">
            <ClientName clientId={invoice.clientId} linkToDetail />
          </dd>
        </div>
        <div>
          <dt className="text-sm text-muted-foreground">Created</dt>
          <dd className="text-sm">{new Date(invoice.createdAtDate).toLocaleString()}</dd>
        </div>
        <div>
          <dt className="text-sm text-muted-foreground">Issue date</dt>
          <dd className="text-sm">
            {invoice.issueDate ? new Date(invoice.issueDate).toLocaleDateString() : "— (not yet sent)"}
          </dd>
        </div>
        <div>
          <dt className="text-sm text-muted-foreground">Due date</dt>
          <dd className="text-sm">{new Date(invoice.dueDate).toLocaleDateString()}</dd>
        </div>
        {isArchived && invoice.archivedAt && (
          <div>
            <dt className="text-sm text-muted-foreground">Archived</dt>
            <dd className="text-sm">{new Date(invoice.archivedAt).toLocaleString()}</dd>
          </div>
        )}
      </dl>

      <div className="space-y-3">
        <h2 className="text-lg font-medium">Line items</h2>
        <table className="w-full text-sm">
          <thead>
            <tr className="border-b border-border text-left text-muted-foreground">
              <th className="py-2">Description</th>
              <th className="py-2 text-right">Quantity</th>
              <th className="py-2 text-right">Unit price</th>
              <th className="py-2 text-right">Line total</th>
            </tr>
          </thead>
          <tbody>
            {invoice.lineItems.map((item) => (
              <tr key={item.id} className="border-b border-border/50">
                <td className="py-2">{item.description}</td>
                <td className="py-2 text-right">{item.quantity}</td>
                <td className="py-2 text-right">{formatCurrency(item.unitPrice)}</td>
                <td className="py-2 text-right">{formatCurrency(item.lineTotal)}</td>
              </tr>
            ))}
          </tbody>
        </table>

        <div className="flex flex-col items-end gap-1 text-sm">
          <div className="flex w-48 justify-between">
            <span className="text-muted-foreground">Subtotal</span>
            <span>{formatCurrency(invoice.subtotal)}</span>
          </div>
          <div className="flex w-48 justify-between">
            <span className="text-muted-foreground">Tax ({fractionToPercent(invoice.taxRate)}%)</span>
            <span>{formatCurrency(invoice.taxAmount)}</span>
          </div>
          <div className="flex w-48 justify-between font-medium">
            <span>Total</span>
            <span>{formatCurrency(invoice.total)}</span>
          </div>
          <div className="flex w-48 justify-between">
            <span className="text-muted-foreground">Amount paid</span>
            <span>{formatCurrency(invoice.amountPaid)}</span>
          </div>
          <div className="flex w-48 justify-between font-medium">
            <span>Balance due</span>
            <span>{formatCurrency(invoice.balanceDue)}</span>
          </div>
        </div>
      </div>

      <PaymentHistory
        payments={invoice.payments ?? []}
        onVoid={
          canVoidPayments
            ? (payment) => {
                clearMessages();
                setVoidTarget(payment);
              }
            : undefined
        }
      />

      {invoice.notes && (
        <div className="space-y-1">
          <h2 className="text-lg font-medium">Notes</h2>
          <p className="whitespace-pre-wrap text-sm text-muted-foreground">{invoice.notes}</p>
        </div>
      )}

      {invoice.paymentDetails && (
        <div className="space-y-1">
          <h2 className="text-lg font-medium">Payment details</h2>
          <p className="whitespace-pre-wrap text-sm text-muted-foreground">
            {invoice.paymentDetails}
          </p>
        </div>
      )}

      <ConfirmDialog
        open={!!pendingAction}
        onOpenChange={(open) => {
          if (!open) setPendingAction(null);
        }}
        title={pendingAction ? ACTION_CONFIG[pendingAction].title : ""}
        description={pendingAction ? ACTION_CONFIG[pendingAction].description : ""}
        confirmLabel={pendingAction ? ACTION_CONFIG[pendingAction].confirmLabel : "Confirm"}
        isConfirming={isConfirming}
        error={confirmError}
        onConfirm={runAction}
      />

      {/* Mounted only while open, so each opening starts a fresh form and idempotency key. */}
      {isRecordingPayment && (
        <RecordPaymentDialog
          balanceDue={invoice.balanceDue}
          onSubmit={handleRecordPayment}
          onClose={() => setIsRecordingPayment(false)}
        />
      )}

      {voidTarget && (
        <VoidPaymentDialog
          payment={voidTarget}
          onSubmit={(reason) => handleVoidPayment(voidTarget.id, reason)}
          onClose={() => setVoidTarget(null)}
        />
      )}
    </div>
  );
}
