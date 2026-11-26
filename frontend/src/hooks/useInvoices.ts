import { useMutation, useQuery, useQueryClient, type QueryClient } from "@tanstack/react-query";
import * as invoicesApi from "@/api/invoicesApi";
import type { InvoiceListParams } from "@/api/invoicesApi";
import { isConflictError } from "@/lib/apiErrors";
import type { InvoiceInput, RecordPaymentInput } from "@/types/invoice";

// The invoice and the lists/dashboard it feeds. The ["invoices"] prefix covers the detail query.
function invalidateInvoiceData(queryClient: QueryClient) {
  queryClient.invalidateQueries({ queryKey: ["invoices"] });
  queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
}

// architecture.md's "Conflict (409) handling": a write that lost to a concurrent change refetches
// so the user reviews the current state. The request itself is never retried.
function refetchOnConflict(queryClient: QueryClient) {
  return (error: Error) => {
    if (isConflictError(error)) invalidateInvoiceData(queryClient);
  };
}

export function useInvoicesQuery(filters: InvoiceListParams) {
  return useQuery({
    queryKey: ["invoices", filters],
    queryFn: () => invoicesApi.list(filters),
  });
}

export function useInvoiceQuery(id: string | undefined) {
  return useQuery({
    queryKey: ["invoices", id],
    queryFn: () => invoicesApi.getById(id as string),
    enabled: !!id,
    retry: false,
  });
}

export function useCreateInvoiceMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (input: InvoiceInput) => invoicesApi.create(input),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

export function useUpdateInvoiceMutation(id: string) {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (input: InvoiceInput) => invoicesApi.update(id, input),
    onError: refetchOnConflict(queryClient),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
    },
  });
}

export function useSendInvoiceMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => invoicesApi.send(id),
    onError: refetchOnConflict(queryClient),
    onSuccess: (_data, id) => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

// Resend never changes invoice status (and thus never changes dashboard counts), so it only
// invalidates the invoice-scoped keys — unlike the status-changing mutations below, there's no
// ['dashboard', 'summary'] invalidation here since there's nothing on that query it could affect.
export function useResendInvoiceEmailMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => invoicesApi.resendEmail(id),
    onSuccess: (_data, id) => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
    },
  });
}

export function useMarkInvoicePaidMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => invoicesApi.markPaid(id),
    // Any rejection, not only 409, can mean the balance on screen is stale.
    onError: () => invalidateInvoiceData(queryClient),
    onSuccess: (_data, id) => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

export function useRecordPaymentMutation(id: string) {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (input: RecordPaymentInput) => invoicesApi.recordPayment(id, input),
    onError: () => invalidateInvoiceData(queryClient),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

export function useVoidPaymentMutation(id: string) {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: ({ paymentId, reason }: { paymentId: string; reason: string }) =>
      invoicesApi.voidPayment(id, paymentId, reason),
    onError: refetchOnConflict(queryClient),
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

export function useCancelInvoiceMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => invoicesApi.cancel(id),
    onError: refetchOnConflict(queryClient),
    onSuccess: (_data, id) => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}

export function useArchiveInvoiceMutation() {
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (id: string) => invoicesApi.archive(id),
    onError: refetchOnConflict(queryClient),
    onSuccess: (_data, id) => {
      queryClient.invalidateQueries({ queryKey: ["invoices"] });
      queryClient.invalidateQueries({ queryKey: ["invoices", id] });
      queryClient.invalidateQueries({ queryKey: ["dashboard", "summary"] });
    },
  });
}
