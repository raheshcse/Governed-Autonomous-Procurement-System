import { Check, CircleCheck, CircleHelp, CircleMinus, CircleX, X } from 'lucide-react';
import type { ReactNode } from 'react';
import type { OrderDetail, OrderStatus } from '../../api/orders';
import type { GovernanceCondition, ValidationStatus } from '../../api/types';
import { Badge, type Tone } from '../common/Badges';

export const STATUS_TEXT: Record<OrderStatus, string> = {
  Draft: 'Draft',
  Submitted: 'Submitted',
  GovernancePending: 'Waiting for governance',
  GovernanceDenied: 'Denied by governance',
  PendingApproval: 'Waiting for approval',
  Approved: 'Approved',
  Rejected: 'Rejected',
  ExecutionPending: 'Execution pending',
  Executing: 'Executing (simulated)',
  Executed: 'Executed (simulated)',
  ExecutionFailed: 'Execution failed',
  Cancelled: 'Cancelled',
};

/** The words for a requester. How a check is done inside is not their concern. */
export const REQUESTER_STATUS_TEXT: Record<OrderStatus, string> = { ...STATUS_TEXT, GovernancePending: 'Checks not finished', GovernanceDenied: 'Could not proceed' };

export const STATUS_TONE: Record<OrderStatus, Tone> = {
  Draft: 'neutral',
  Submitted: 'blue',
  GovernancePending: 'amber',
  GovernanceDenied: 'red',
  PendingApproval: 'amber',
  Approved: 'green',
  Rejected: 'red',
  ExecutionPending: 'blue',
  Executing: 'blue',
  Executed: 'green',
  ExecutionFailed: 'red',
  Cancelled: 'grey',
};

export function OrderStatusBadge({ status, own = false }: { status: OrderStatus; own?: boolean }) {
  return <Badge tone={STATUS_TONE[status]}>{(own ? REQUESTER_STATUS_TEXT : STATUS_TEXT)[status]}</Badge>;
}

/** "Verified" is green only when the server said exactly that. */
export function EvidenceBadge({ state }: { state: string }) {
  return <Badge tone={state === 'Verified' || state === 'Recorded' ? 'green' : state === 'NotApplicable' || state === 'NothingRecorded' ? 'neutral' : 'red'}>{words(state)}</Badge>;
}

const BAD_OUTCOMES = ['Denied', 'Blocked', 'Refused', 'Rejected', 'Failed'];
const GOOD_OUTCOMES = ['Allowed', 'Approved', 'Authorised', 'Verified', 'Completed'];

/** What a recorded event says about itself. It is separate from whether its evidence holds. */
export function OutcomeBadge({ outcome }: { outcome: string | null }) {
  if (!outcome) return <>–</>;
  return <Badge tone={BAD_OUTCOMES.includes(outcome) ? 'red' : GOOD_OUTCOMES.includes(outcome) ? 'green' : outcome === 'Unavailable' ? 'amber' : 'neutral'}>{words(outcome)}</Badge>;
}

/** What governance said, as the server reports it for an order. */
export function GovernanceBadge({ outcome }: { outcome: string | null }) {
  if (!outcome) return <span className="muted">Not checked</span>;
  return outcome === 'Allowed' ? <Badge tone="green">Cleared</Badge> : <Badge tone="red">{outcome === 'Denied' || outcome === 'TerminalState' ? 'Not cleared' : 'Not available'}</Badge>;
}

/** "OrderSubmitted" becomes "Order submitted". */
export const words = (text: string) => text.replace(/(?!^)([A-Z])/g, (letter) => ` ${letter.toLowerCase()}`);

export const when = (iso: string | null) => (iso ? new Date(iso).toLocaleString('en-NZ', { dateStyle: 'medium', timeStyle: 'short' }) : '–');

/** With seconds, for evidence: many events of an order happen within one minute. */
export const whenExactly = (iso: string | null) => (iso ? new Date(iso).toLocaleString('en-NZ', { dateStyle: 'medium', timeStyle: 'medium' }) : '–');

const URGENT_AFTER_DAYS = 2;

/** Whole days an order has been waiting, when that is long enough to point out. */
export function waitingDays(status: OrderStatus, submittedAtUtc: string | null, now = Date.now()): number | null {
  if (status !== 'PendingApproval' || !submittedAtUtc) return null;
  const days = Math.floor((now - Date.parse(submittedAtUtc)) / 86_400_000);
  return days >= URGENT_AFTER_DAYS ? days : null;
}

type WithGamma = { gamma?: number | null; requiredGamma?: number | null };

/** Gamma is the room there is, as a ratio. The mark shows the value that it has to be greater than. Nothing is shown when the server computed none. */
export function GammaMeter({ of: { gamma, requiredGamma } }: { of: WithGamma }) {
  if (gamma === null || gamma === undefined || requiredGamma === null || requiredGamma === undefined) return null;
  const end = requiredGamma * 2; // the scale ends at twice what is needed: more room than that makes no difference
  const at = (value: number) => `${Math.min(value / end, 1) * 100}%`;
  return (
    <div className={`gamma${gamma > requiredGamma ? '' : ' gamma--short'}`}>
      <div className="gamma__scale" aria-hidden="true">
        <span className="gamma__fill" style={{ width: at(gamma) }} />
        <span className="gamma__needed" style={{ left: at(requiredGamma) }} />
      </div>
      <p className="gamma__text">
        Gamma {gamma.toFixed(2)} (must be greater than {requiredGamma.toFixed(2)})
      </p>
    </div>
  );
}

/** The approved names of the governance conditions. */
export const CONDITION_NAME: Record<string, string> = {
  'INV-01': 'Supplier eligibility',
  'INV-02': 'Product relevance',
  'INV-03': 'Proposal integrity',
  'INV-04': 'Data validity',
  'PRE-01': 'Budget headroom',
  'PRE-02': 'Stock headroom',
};

const CHECK_ICON: Record<ValidationStatus, typeof CircleCheck> = { Passed: CircleCheck, Failed: CircleX, Unknown: CircleHelp, NotApplicable: CircleMinus };

/** One result in a list of checks. */
export function CheckRow({ status, children }: { status: ValidationStatus; children: ReactNode }) {
  const Icon = CHECK_ICON[status];
  return (
    <li>
      <Icon size={16} className={`check__icon--${status.toLowerCase()}`} aria-hidden="true" />
      <div>{children}</div>
    </li>
  );
}

/** Invariants and preconditions with their results, the failed ones first. */
export function Conditions({ conditions, label }: { conditions: GovernanceCondition[]; label?: string }) {
  return (
    <ul className="checks" aria-label={label}>
      {[...conditions]
        .sort((a, b) => Number(a.passed) - Number(b.passed) || a.code.localeCompare(b.code))
        .map((c) => (
          <CheckRow key={c.code} status={c.passed ? 'Passed' : 'Failed'}>
            <strong>
              {c.code} {CONDITION_NAME[c.code]}: {c.passed ? 'Passed' : 'Failed'}.
            </strong>{' '}
            {c.findings.join(' ')}
            <GammaMeter of={c} />
          </CheckRow>
        ))}
    </ul>
  );
}

export interface Stage {
  name: string;
  state: 'done' | 'current' | 'stopped' | 'todo';
  note: string;
}

const STAGE_WORDS = { done: 'finished', current: 'now', stopped: 'stopped', todo: 'not yet' };

/** How far a purchase is. Clearance, approval and execution are separate stages, so that none is mistaken for another. */
export function StageTrack({ stages, label }: { stages: Stage[]; label: string }) {
  return (
    <ol className="stages" aria-label={label}>
      {stages.map((s) => (
        <li key={s.name} className={`stage stage--${s.state}`} aria-current={s.state === 'current' ? 'step' : undefined}>
          <span className="stage__mark" aria-hidden="true">
            {s.state === 'done' && <Check size={13} strokeWidth={3} />}
            {s.state === 'stopped' && <X size={13} strokeWidth={3} />}
          </span>
          <span className="stage__name">
            {s.name}
            <span className="sr-only"> ({STAGE_WORDS[s.state]})</span>
          </span>
          <span className="stage__note">{s.note}</span>
        </li>
      ))}
    </ol>
  );
}

/** The stages of an order, only from what the server said about it. */
export function orderStages(order: OrderDetail): Stage[] {
  return stagesOfStatus(
    order.summary.status,
    // An order that governance stopped after its approval was approved all the same. Only for the others does an approval that no longer counts mean nothing.
    order.decisions.some((d) => d.decision === 'Approved' && (!d.superseded || order.summary.status === 'GovernanceDenied')),
    order.progress?.wasSentForApproval ?? order.governance?.cleared ?? order.summary.governanceOutcome === 'Allowed',
    Boolean(order.progress),
  );
}

/** `own` gives the words for the requester. Whether it was approved and cleared only matters for an order that was cancelled or stopped by governance: the status does not say how far it had come. */
export function stagesOfStatus(status: OrderStatus, approved = false, cleared = false, own = false): Stage[] {
  const names = ['Submitted', own ? 'Required checks' : 'Governance check', 'Human approval', 'Simulated execution'];
  const passed = own ? 'Passed' : 'Cleared';
  const build = (at: number, state: Stage['state'], note: string): Stage[] =>
    names.map((name, i) => ({
      name,
      state: i < at ? 'done' : i === at ? state : 'todo',
      note: i === at ? note : i > at ? (state === 'stopped' ? 'Not reached' : 'Not yet') : [own ? 'By you' : 'By the requester', passed, 'Approved', 'Finished'][i],
    }));

  switch (status) {
    case 'Draft':
      return build(0, 'current', 'Not submitted');
    case 'Submitted':
    case 'GovernancePending':
      return build(1, 'current', 'Waiting for the check');
    case 'GovernanceDenied':
      return approved ? build(3, 'stopped', own ? 'Checks not passed' : 'Blocked by governance') : build(1, 'stopped', own ? 'Not passed' : 'Not cleared');
    case 'PendingApproval':
      return build(2, 'current', 'Waiting for an approver');
    case 'Rejected':
      return build(2, 'stopped', 'Rejected');
    case 'Approved':
      return build(3, 'current', 'Checked again when started');
    case 'ExecutionPending':
    case 'Executing':
      return build(3, 'current', STATUS_TEXT[status]);
    case 'ExecutionFailed':
      return build(3, 'stopped', 'Failed');
    case 'Executed':
      return build(4, 'done', '');
    case 'Cancelled':
      return build(approved ? 3 : cleared ? 2 : 1, 'stopped', 'Order cancelled');
  }
}
