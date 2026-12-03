import type { SupplierComplianceStatus } from '../api/types';

/** Formats integer cents (for example 899) as currency (NZ$8.99). */
export function formatMoney(cents: number, currency: string): string {
  try {
    return new Intl.NumberFormat('en-NZ', { style: 'currency', currency, currencyDisplay: 'narrowSymbol' }).format(cents / 100);
  } catch {
    return `${(cents / 100).toFixed(2)} ${currency}`;
  }
}

export function formatTime(date: Date): string {
  return new Intl.DateTimeFormat('en-NZ', { hour: 'numeric', minute: '2-digit' }).format(date);
}

export function formatDate(iso: string): string {
  const date = new Date(iso);
  if (Number.isNaN(date.getTime())) return iso;
  return new Intl.DateTimeFormat('en-NZ', { day: 'numeric', month: 'short', year: 'numeric' }).format(date);
}

export const STATUS_LABEL: Record<SupplierComplianceStatus, string> = {
  Approved: 'Approved',
  Pending: 'Pending review',
  Suspended: 'Suspended',
  Blocked: 'Blocked',
};
