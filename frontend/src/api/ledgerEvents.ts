import { query } from './client';
import type { GovernanceCondition } from './types';

export type LedgerEvidenceState = 'Verified' | 'Altered' | 'Unavailable' | 'Unconfirmed';

export interface LedgerEvent {
  sequence: number;
  entryId: string;
  eventId: string | null;
  /** Null for a request for a recommendation that no order was made from. */
  orderNumber: string | null;
  orderId: number | null;
  /** "REQ-…" for an event of such a request, null for an event of an order. */
  requestId?: string | null;
  eventType: string;
  occurredAtUtc: string | null;
  evidenceState: LedgerEvidenceState;
  /** Shown by the server only for a verified event. */
  outcome: string | null;
  reasonCode: string | null;
  /** The kind of actor (a role, or "System"), not a person. */
  actor: string | null;
  governanceDecisionId: string | null;
}

/** Counts over everything in the Auditor's scope. Null means "could not be established", which is not zero. */
export interface LedgerSummary {
  ledgerEvents: number | null;
  verified: number | null;
  altered: number | null;
  unconfirmed: number | null;
  unavailable: number;
  relatedOrders: number;
  unavailableEvents: { orderNumber: string | null; eventType: string; occurredAtUtc: string; requestId?: string | null }[];
  eventTypes: string[];
  outcomes: string[];
  actors: string[];
}

export interface LedgerEventsPage {
  ledgerState: Exclude<LedgerEvidenceState, 'Unconfirmed'>;
  verificationProblem: string | null;
  events: LedgerEvent[];
  nextBeforeSequence: number | null;
  nextAfterSequence: number | null;
  matchingEvents: number | null;
  summary: LedgerSummary | null;
}

export interface SignatureCheck {
  state: string;
  keyId: string | null;
  algorithm: string;
  signs: string;
}

/** What a request was about. */
export interface RequestSubject {
  requestId: string;
  department: string | null;
  costCentreCode: string | null;
  sku: string | null;
  productName: string | null;
  supplierName: string | null;
  supplierStatus: string | null;
  quantity: number | null;
  totalCents: number | null;
  currency: string | null;
}

export interface LedgerEventDetail {
  ledgerState: Exclude<LedgerEvidenceState, 'Unconfirmed'>;
  verificationProblem: string | null;
  event: LedgerEvent | null;
  recorded: { eventType: string | null; outcome: string | null; reasonCode: string | null; actorRole: string | null; occurredAt: string | null } | null;
  information: { actor: string; actorType: string; actorRole: string | null; category: string; summary: string; correlationId: string | null; orderVersion: number | null; subject?: RequestSubject | null } | null;
  integrity: {
    hashChain: string;
    recordHash: string;
    currentRecordHash: string | null;
    differences: string[];
    entryHash: string;
    previousEntryHash: string;
    snapshotHash: string | null;
    entrySignature: string;
    checkpoint: SignatureCheck;
    checkpointSequence: number | null;
    coveredByCheckpoint: boolean;
    decision: SignatureCheck | null;
    limits: string;
  } | null;
  governance: {
    decisionId: string;
    register: string;
    outcome: string | null;
    outcomeMatchesRegister: boolean | null;
    specificationName: string | null;
    specificationVersion: string | null;
    policyConfigurationHash: string | null;
    evaluatedAtUtc: string | null;
    ledgerPersistence: string | null;
    stage: string;
    conditionsEvidence: string;
    conditions: GovernanceCondition[];
  } | null;
}

export interface LedgerEventsFilter {
  orderNumber?: string;
  eventType?: string;
  actor?: string;
  outcome?: string;
  evidence?: string;
  /** Local calendar days, as the date fields give them. Both days are included. */
  fromDay?: string;
  toDay?: string;
  sort?: 'newest' | 'oldest';
}

/** The start of a local calendar day, as the server wants it. */
export function startOfDay(day: string, plusDays = 0) {
  const [year, month, date] = day.split('-').map(Number);
  return new Date(year, month - 1, date + plusDays).toISOString();
}

export function getLedgerEvents(filter: LedgerEventsFilter, cursor?: number, signal?: AbortSignal) {
  const params = new URLSearchParams({ take: '50' });
  if (filter.sort === 'oldest') params.set('sort', 'oldest');
  if (cursor !== undefined) params.set(filter.sort === 'oldest' ? 'after' : 'before', String(cursor));
  for (const key of ['orderNumber', 'eventType', 'actor', 'outcome', 'evidence'] as const) {
    const value = filter[key];
    if (value) params.set(key, value);
  }
  if (filter.fromDay) params.set('from', startOfDay(filter.fromDay));
  if (filter.toDay) params.set('to', startOfDay(filter.toDay, 1));
  return query<LedgerEventsPage>(`/api/audit/ledger-events?${params.toString()}`, signal);
}

export function getLedgerEvent(sequence: number, signal?: AbortSignal) {
  return query<LedgerEventDetail>(`/api/audit/ledger-events/${sequence}`, signal);
}
