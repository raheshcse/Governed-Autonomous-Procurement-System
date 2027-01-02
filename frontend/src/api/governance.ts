import { query } from './client';
import type { Count } from './orders';

// These types mirror Procurement.Api/Orders/GovernanceCentre.cs.

export interface GovernanceGate {
  code: string;
  id: string;
  kind: 'Invariant' | 'Precondition';
  title: string;
  rule: string;
  gamma: { formula: string; threshold: number; delta: number; mustExceed: number } | null;
}

export interface GovernanceCentre {
  specification: { name: string; version: string; authority: string; escalationRole: string; activatedAtUtc: string | null; verifiedBeforeActivation: boolean };
  gates: GovernanceGate[];
  terminalStates: { name: string; description: string; anyGateEntersIt: boolean; needsHumanToLeave: boolean }[];
  outcomes: { orders: number; truncated: boolean; checks: number; allowed: number; denied: number; notCompleted: number; failedConditions: Count[] };
  assurance: { orderLedger: string; orderLedgerProblem: string | null; governanceLedgerOn: boolean; signature: string; limits: string };
  /** Only an Auditor gets this. */
  recentChecks: { orderId: number; orderNumber: string; occurredAtUtc: string; stage: string; outcome: string; decisionId: string | null; failedConditions: string[] }[] | null;
}

export const getGovernance = (signal?: AbortSignal) => query<GovernanceCentre>('/api/governance', signal);
