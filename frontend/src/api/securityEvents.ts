import { query } from './client';
import { startOfDay } from './ledgerEvents';

export interface SecurityEvent {
  id: number;
  atUtc: string;
  type: string;
  account: string | null;
  actor: string | null;
  detail: string | null;
  remoteAddress: string | null;
}

export interface SecuritySummary {
  total: number;
  alertsLast7Days: number;
  byType: { type: string; count: number; alert: boolean }[];
}

export interface SecurityEventFilter {
  type?: string;
  account?: string;
  /** Only refused and suspicious events. */
  alertsOnly?: boolean;
  /** Local calendar days; both are included. */
  fromDay?: string;
  toDay?: string;
}

export const SECURITY_PAGE = 100;

export function listSecurityEvents(filter: SecurityEventFilter = {}, before?: number, signal?: AbortSignal, take = SECURITY_PAGE) {
  const params = new URLSearchParams({ take: String(take) });
  if (before) params.set('before', String(before));
  if (filter.type) params.set('type', filter.type);
  if (filter.account?.trim()) params.set('account', filter.account.trim());
  if (filter.alertsOnly) params.set('alertsOnly', 'true');
  if (filter.fromDay) params.set('from', startOfDay(filter.fromDay));
  if (filter.toDay) params.set('to', startOfDay(filter.toDay, 1));
  return query<SecurityEvent[]>(`/api/audit/security-events?${params}`, signal);
}

export const getSecuritySummary = (signal?: AbortSignal) => query<SecuritySummary>('/api/audit/security-events/summary', signal);
