import { API_BASE_URL } from '../config/app';
import { command, query } from './client';
import type { GovernanceCondition, OutcomeReason, ProcurementOutcome } from './types';

// These types mirror Procurement.Api/Orders/OrderContracts.cs, OrderEvidence.cs and ComplianceReport.cs.

export const ORDER_STATUSES = [
  'Draft',
  'Submitted',
  'GovernancePending',
  'GovernanceDenied',
  'PendingApproval',
  'Approved',
  'Rejected',
  'ExecutionPending',
  'Executing',
  'Executed',
  'ExecutionFailed',
  'Cancelled',
] as const;
export type OrderStatus = (typeof ORDER_STATUSES)[number];

export type OrderAction = 'evaluate' | 'approve' | 'reject' | 'execute' | 'cancel';

export interface OrderSummary {
  id: number;
  orderNumber: string;
  status: OrderStatus;
  version: number;
  snapshotHash: string;
  requesterName: string;
  supplierName: string;
  categoryName: string;
  productName: string;
  quantity: number;
  unitPriceCents: number;
  totalCents: number;
  currency: string;
  department: string;
  costCentreCode: string;
  submittedAtUtc: string | null;
  updatedAtUtc: string;
  governanceOutcome: string | null;
  actions: OrderAction[];
}

export interface OrderHistoryEntry {
  occurredAtUtc: string;
  eventType: string;
  category: string;
  actor: string;
  actorRole: string | null;
  outcome: string;
  reasonCode: string | null;
  summary: string;
}

export interface OrderDecision {
  decision: 'Approved' | 'Rejected';
  approverName: string;
  approverRole: string | null;
  reason: string | null;
  decidedAtUtc: string;
  authorityLimitCents: number | null;
  superseded: boolean;
}

export interface OrderDetail {
  summary: OrderSummary;
  purpose: string;
  itemDescription: string;
  sku: string;
  unitOfMeasure: string;
  deadline: string | null;
  originalRequest: string;
  /** The recorded result with its conditions is for the Auditor. An approver gets whether it cleared; a requester gets null. */
  governance: { decisionId: string | null; outcome: string; cleared: boolean; conditions: GovernanceCondition[]; evaluatedAtUtc: string; stage: string } | null;
  decisions: OrderDecision[];
  budget: { allocatedCents: number; committedCents: number; remainingCents: number; currency: string; periodEnd: string } | null;
  simulationReference: string | null;
  rejectionReason: string | null;
  history: OrderHistoryEntry[];
  notice: string;
  /** For the requester: where the request is, why, and what to do next. */
  progress?: { title: string; message: string; reasons: OutcomeReason[]; nextSteps: string[]; wasSentForApproval: boolean } | null;
  /** For the approver: the required checks in words. */
  checks?: { name: string; passed: boolean; message: string }[] | null;
  /** For the approver and the Auditor, when governance stopped the order. `afterApproval`: a person had approved it before, and that approval no longer counts. */
  denial?: { occurredAtUtc: string; afterApproval: boolean; message: string } | null;
  /** Only in the answer to a submission: this order existed already, and nothing was created or changed. */
  alreadySubmitted?: boolean;
}

export interface Recommendation {
  id: string;
  createdAtUtc: string;
  productName: string;
  supplierName: string;
  quantity: number;
  unitPriceCents: number;
  totalCents: number;
  currency: string;
  costCentreCode: string | null;
  originalRequest: string;
  outcome: ProcurementOutcome;
  orderId: number | null;
  orderNumber: string | null;
}

export interface LedgerStatus {
  sound: boolean;
  problem: string | null;
  entries: number;
  checkpointSequence: number | null;
}

export interface OrderEvidence {
  orderNumber: string;
  snapshotHash: string;
  snapshot: string;
  snapshotIntegrity: string;
  queueBinding: string;
  ledger: LedgerStatus;
  events: {
    eventId: string | null;
    eventType: string;
    occurredAtUtc: string;
    actor: string;
    outcome: string;
    correlationId: string | null;
    governanceDecisionId: string | null;
    ledgerSequence: number | null;
    integrity: string;
  }[];
  ledgerOnlyEntries: string[];
  approvals: { decision: string; approver: string; decidedAtUtc: string; signature: string; signingKeyId: string | null; superseded: boolean }[];
  governanceDecisions: { decisionId: string; stage: string; outcome: string; specificationName: string | null; specificationVersion: string | null; register: string; conditions: GovernanceCondition[] }[];
  completeness: { evidence: string; present: boolean }[];
  overall: string;
  problems: string[];
  checkedAtUtc: string;
}

export interface Count {
  name: string;
  count: number;
}

export interface ComplianceReport {
  generatedAtUtc: string;
  ledger: LedgerStatus;
  truncated: boolean;
  orderCount: number;
  byStatus: Count[];
  decisions: Count[];
  failedConditions: Count[];
  cryptographicResults: Count[];
  evidenceResults: Count[];
  executionFailures: number;
  securityIncidents: { occurredAtUtc: string; orderNumber: string; reasonCode: string | null; actor: string; summary: string }[];
  policyExceptions: string[];
  orders: { orderId: number; orderNumber: string; status: OrderStatus; requester: string; totalCents: number; currency: string; approver: string | null; decision: string | null; evidence: string; problems: string[] }[];
  notice: string;
}

export interface OrderFilter {
  status?: OrderStatus | '';
  search?: string;
  before?: number;
}

export function listOrders(filter: OrderFilter = {}, signal?: AbortSignal) {
  const params = new URLSearchParams();
  if (filter.status) params.set('status', filter.status);
  if (filter.search) params.set('search', filter.search);
  if (filter.before) params.set('before', String(filter.before));
  const text = params.toString();
  return query<{ orders: OrderSummary[]; nextBefore: number | null }>(`/api/orders${text ? `?${text}` : ''}`, signal);
}

/** The numbers of the start page, over every order that this person may see. */
export interface OrderOverview {
  total: number;
  truncated: boolean;
  byStatus: { status: OrderStatus; count: number }[];
  needsYou: number;
  needsYouCents: number;
  oldestWaitingSinceUtc: string | null;
  needsYouOrders: OrderSummary[];
  recent: OrderSummary[];
}

export const getOrderOverview = (signal?: AbortSignal) => query<OrderOverview>('/api/orders/overview', signal);
export const getOrder = (id: number, signal?: AbortSignal) => query<OrderDetail>(`/api/orders/${id}`, signal);
export const getEvidence = (id: number) => query<OrderEvidence>(`/api/orders/${id}/evidence`);
export const listRecommendations = (signal?: AbortSignal) => query<Recommendation[]>('/api/recommendations', signal);

export const submitOrder = (recommendationId: string, costCentreCode: string | null, purpose: string) =>
  command<OrderDetail>('/api/orders', { recommendationId, costCentreCode, purpose });

export const startReview = (id: number) => command(`/api/orders/${id}/review`, {});
export const evaluateOrder = (id: number) => command<OrderDetail>(`/api/orders/${id}/evaluate`, {});

/** Every decision and action says which version of the order the person was looking at. */
export const actOnOrder = (order: OrderSummary, action: 'approve' | 'reject' | 'execute' | 'cancel', reason?: string) =>
  command<OrderDetail>(`/api/orders/${order.id}/${action}`, { version: order.version, snapshotHash: order.snapshotHash, reason: reason?.trim() || null });

export interface ReportFilter {
  from: string;
  to: string;
  costCentre: string;
  status: OrderStatus | '';
}

function reportParams(filter: ReportFilter) {
  const params = new URLSearchParams();
  if (filter.from) params.set('from', filter.from);
  if (filter.to) params.set('to', filter.to);
  if (filter.costCentre.trim()) params.set('costCentre', filter.costCentre.trim());
  if (filter.status) params.set('status', filter.status);
  return params;
}

export const getComplianceReport = (filter: ReportFilter) => query<ComplianceReport>(`/api/audit/compliance-report?${reportParams(filter)}`);

export function complianceCsvUrl(filter: ReportFilter) {
  const params = reportParams(filter);
  params.set('format', 'csv');
  return `${API_BASE_URL}/api/audit/compliance-report?${params}`;
}
