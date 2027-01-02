import { ArrowLeft } from 'lucide-react';
import { useEffect, useRef, useState } from 'react';
import { actOnOrder, evaluateOrder, getOrder, startReview, type OrderDetail, type OrderStatus } from '../../api/orders';
import type { Role } from '../../auth/types';
import { hrefOf } from '../../auth/views';
import { formatMoney } from '../../utils/format';
import { messageOf } from '../account/form';
import { Badge } from '../common/Badges';
import { ConfirmDialog } from '../common/Modal';
import { Facts, Page, Panel } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { EvidenceView } from './EvidenceView';
import { OutcomeNotice } from './OutcomeNotice';
import { CheckRow, Conditions, OrderStatusBadge, orderStages, StageTrack, waitingDays, when, whenExactly, words } from './parts';

type Decision = 'approve' | 'reject' | 'execute' | 'cancel';

const TEXT: Record<Decision, { button: string; title: string; explain: string; confirm: string }> = {
  approve: { button: 'Approve', title: 'Approve this order?', explain: 'The required checks run now, and once more before the order is executed. If it passes them now, it is approved and its cost is committed to the budget.', confirm: 'Yes, approve' },
  reject: { button: 'Reject', title: 'Reject this order?', explain: 'The order ends here. The requester sees your reason.', confirm: 'Yes, reject' },
  execute: { button: 'Execute (simulated)', title: 'Run the simulated execution?', explain: 'The required checks run again first. If one no longer passes, the order is closed and the approval no longer counts. Nothing real is bought or paid.', confirm: 'Yes, execute (simulated)' },
  cancel: { button: 'Cancel order', title: 'Cancel this order?', explain: 'The order ends here. Its record stays.', confirm: 'Yes, cancel the order' },
};

const PROGRESS_TONE: Partial<Record<OrderStatus, 'ok' | 'warn' | 'bad'>> = {
  GovernancePending: 'warn', GovernanceDenied: 'bad', Rejected: 'bad', ExecutionFailed: 'bad', Approved: 'ok', Executed: 'ok',
};

interface Props {
  orderId: number;
  role: Role;
  onBack: () => void;
}

/** One order: what is asked for, what governance said, what people decided, and what the signed-in person may do now. */
export function OrderDetailPanel({ orderId, role, onBack }: Props) {
  const [order, setOrder] = useState<OrderDetail | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [done, setDone] = useState<string | null>(null);
  const [asking, setAsking] = useState<Decision | null>(null);
  const [reason, setReason] = useState('');
  const [busy, setBusy] = useState(false);
  const [reload, setReload] = useState(0);
  const reviewed = useRef(false);

  useEffect(() => {
    const abort = new AbortController();
    getOrder(orderId, abort.signal)
      .then((loaded) => {
        setOrder(loaded);
        setError(null);
        // Recorded once: that an approver opened this order to decide about it. It decides nothing.
        if (loaded.summary.actions.includes('approve') && !reviewed.current) {
          reviewed.current = true;
          startReview(orderId).catch(() => undefined);
        }
      })
      .catch((e: unknown) => {
        if (!abort.signal.aborted) setError(messageOf(e));
      });
    return () => abort.abort();
  }, [orderId, reload]);

  const run = async (action: () => Promise<OrderDetail>, success: string) => {
    setBusy(true);
    setActionError(null);
    setDone(null);
    try {
      setOrder(await action());
      setDone(success);
      setReason('');
    } catch (e) {
      setActionError(messageOf(e));
      setReload((n) => n + 1); // the refusal may have changed the order: show what is true now
    } finally {
      setBusy(false);
    }
  };

  const ask = (action: Decision) => {
    setActionError(null);
    setDone(null);
    if (action === 'reject' && !reason.trim()) {
      setActionError('Give a reason for rejecting the order.');
      return;
    }
    setAsking(action);
  };

  const back = (
    <button type="button" className="btn btn--secondary btn--small" onClick={onBack}>
      <ArrowLeft size={14} aria-hidden="true" /> Back to the list
    </button>
  );

  if (!order) {
    return (
      <Page name="orders" title="Order" actions={back}>
        {error ? (
          <StateMessage kind="error" title="The order could not be loaded" onRetry={() => setReload((n) => n + 1)}>
            {error}
          </StateMessage>
        ) : (
          <StateMessage kind="loading" title="Loading the order…" />
        )}
      </Page>
    );
  }

  const s = order.summary;
  const contents = role !== 'Administrator';
  const own = role === 'Requester';
  const decisions = s.actions.filter((a): a is Decision => a !== 'evaluate');

  return (
    <Page
      name="orders"
      title={
        <>
          {s.orderNumber} <OrderStatusBadge status={s.status} own={own} />
        </>
      }
      intro={order.notice}
      actions={back}
    >
      {done && (
        <p className="notice notice--ok" role="status">
          {done}
        </p>
      )}

      <section className="panel" aria-label="Progress">
        {order.denial && (
          <div className="notice notice--bad" role="status">
            <strong>{order.denial.afterApproval ? 'Governance stopped this order after it was approved.' : 'Governance stopped this order before it was approved.'}</strong>
            <p>{order.denial.message}</p>
            <p className="muted">
              {when(order.denial.occurredAtUtc)}. Nothing was ordered.
              {order.denial.afterApproval && ' The approval stays on record, but it no longer counts.'} The requester needs a new recommendation, with its own checks and approval.
            </p>
          </div>
        )}
        {order.progress && <OutcomeNotice {...order.progress} tone={PROGRESS_TONE[s.status]} />}
        <StageTrack label="Stages of this order" stages={orderStages(order)} />
      </section>

      <div className={order.budget || s.actions.length > 0 || actionError ? 'split' : 'stack'}>
        <div className="stack">
          <Panel
            label={`Order ${s.orderNumber}`}
            title={contents ? `${s.quantity} × ${s.productName}` : 'Order'}
            actions={<span className="order-head__total">{formatMoney(s.totalCents, s.currency)}</span>}
          >
            <Facts
              rows={[
                contents && ['Supplier', s.supplierName],
                contents && order.sku !== '' && ['SKU', order.sku],
                contents && ['Category', s.categoryName],
                contents && ['Quantity', `${s.quantity}${order.unitOfMeasure && ` × ${order.unitOfMeasure}`}`],
                contents && ['Unit price', formatMoney(s.unitPriceCents, s.currency)],
                ['Total', `${formatMoney(s.totalCents, s.currency)} (${s.currency})`],
                ['Requester', s.requesterName],
                ['Department and cost centre', `${s.department}, ${s.costCentreCode}`],
                ['Submitted', when(s.submittedAtUtc)],
                contents && order.deadline !== null && ['Needed by', order.deadline],
                order.simulationReference !== null && ['Simulation reference', order.simulationReference],
                contents && ['Purpose', order.purpose, true],
                contents && order.originalRequest !== '' && ['Original request', order.originalRequest, true],
                order.rejectionReason !== null && ['Reason for rejection', order.rejectionReason, true],
              ]}
            />
          </Panel>

          {order.governance && (
            <Panel
              label="Governance result"
              title={
                <>
                  Governance <Badge tone={order.governance.cleared ? 'green' : 'red'}>{order.governance.cleared ? 'Cleared' : order.governance.outcome === 'Denied' || order.governance.outcome === 'TerminalState' ? 'Not cleared' : 'Not available'}</Badge>
                </>
              }
            >
              <p className="muted">
                Checked at {order.governance.stage}, {when(order.governance.evaluatedAtUtc)}. Governance clearance is not a human approval.
              </p>
              {order.checks ? (
                <ul className="checks" aria-label="Required checks">
                  {order.checks.map((c) => (
                    <CheckRow key={c.name} status={c.passed ? 'Passed' : 'Failed'}>
                      <strong>
                        {c.name}: {c.passed ? 'Passed' : 'Not passed'}.
                      </strong>{' '}
                      {c.message}
                    </CheckRow>
                  ))}
                </ul>
              ) : (
                <Conditions conditions={order.governance.conditions} />
              )}
              {role === 'Auditor' && order.governance.decisionId && (
                <p className="muted">
                  Evaluation id <code>{order.governance.decisionId}</code>
                </p>
              )}
            </Panel>
          )}

          {order.decisions.length > 0 && (
            <Panel title="Human decisions">
              <ol className="timeline">
                {order.decisions.map((d) => (
                  <li key={d.decidedAtUtc} className={d.superseded ? undefined : `timeline--${d.decision === 'Approved' ? 'green' : 'red'}`}>
                    <strong>{d.decision}</strong> by {d.approverName}
                    {d.superseded && ' (no longer counts)'}
                    {d.reason && <p>“{d.reason}”</p>}
                    <p className="timeline__meta">
                      <span>{when(d.decidedAtUtc)}</span>
                      {d.authorityLimitCents !== null && <span>Authority up to {formatMoney(d.authorityLimitCents, s.currency)}</span>}
                    </p>
                  </li>
                ))}
              </ol>
            </Panel>
          )}
        </div>

        <div className="stack">
          {order.budget && <Budget order={order} budget={order.budget} />}

          {s.actions.includes('approve') && <PointsToCheck order={order} />}

          {(s.actions.length > 0 || actionError) && (
            <Panel title="Your actions">
              {(s.actions.includes('reject') || s.actions.includes('cancel')) && (
                <label className="field">
                  {s.actions.includes('reject') ? 'Reason (required to reject)' : 'Reason (optional)'}
                  <textarea className="input" rows={3} maxLength={500} value={reason} onChange={(e) => setReason(e.target.value)} />
                </label>
              )}
              {actionError && (
                <p className="form__error" role="alert">
                  {actionError}
                </p>
              )}
              <div className="actions">
                {s.actions.includes('evaluate') && (
                  <button type="button" className="btn btn--primary" disabled={busy} onClick={() => void run(() => evaluateOrder(s.id), 'The checks were run again.')}>
                    Run the checks again
                  </button>
                )}
                {decisions.map((a) => (
                  <button key={a} type="button" className={`btn ${a === 'approve' || a === 'execute' ? 'btn--approve' : 'btn--danger-quiet'}`} disabled={busy} onClick={() => ask(a)}>
                    {TEXT[a].button}
                  </button>
                ))}
              </div>
            </Panel>
          )}
        </div>
      </div>

      {role === 'Auditor' && <EvidenceView orderId={s.id} ledgerHref={hrefOf('ledger-events', s.orderNumber)} />}

      <Panel title="History">
        <ol className="timeline">
          {order.history.map((h, i) => (
            <li key={i} className={/denied|failed|rejected|refused/i.test(h.outcome + h.eventType) ? 'timeline--red' : /approved|allowed|executed|succeeded/i.test(h.outcome) ? 'timeline--green' : undefined}>
              <strong>{words(h.eventType)}</strong>
              {h.summary && <p>{h.summary}</p>}
              <p className="timeline__meta">
                <span>{whenExactly(h.occurredAtUtc)}</span>
                <span>
                  {h.actor}
                  {h.actorRole && ` (${h.actorRole})`}
                </span>
                {h.reasonCode && <span>Reason: {h.reasonCode}</span>}
              </p>
            </li>
          ))}
        </ol>
      </Panel>

      {asking && (
        <ConfirmDialog
          title={TEXT[asking].title}
          confirm={TEXT[asking].confirm}
          cancel="No, go back"
          danger={asking === 'reject' || asking === 'cancel'}
          onClose={() => setAsking(null)}
          onConfirm={() => run(() => actOnOrder(s, asking, reason), `Done: ${TEXT[asking].button.toLowerCase()}.`)}
        >
          <p>
            <strong>
              {s.orderNumber}
              {contents && `, ${s.quantity} × ${s.productName}`}, {formatMoney(s.totalCents, s.currency)}
            </strong>
          </p>
          {reason.trim() && (asking === 'reject' || asking === 'approve' || asking === 'cancel') && <p>Reason: “{reason.trim()}”</p>}
          <p>{TEXT[asking].explain}</p>
        </ConfirmDialog>
      )}
    </Page>
  );
}

/** The budget of the cost centre now. What would be left is only worked out while the cost is not committed yet. */
function Budget({ order, budget }: { order: OrderDetail; budget: NonNullable<OrderDetail['budget']> }) {
  const { summary: s } = order;
  const money = (cents: number) => formatMoney(cents, budget.currency);
  const undecided = s.status === 'PendingApproval' && s.currency === budget.currency;
  return (
    <Panel title={`Budget of ${s.costCentreCode}`}>
      <dl className="budget">
        <div><dt>Allocated until {budget.periodEnd}</dt><dd>{money(budget.allocatedCents)}</dd></div>
        <div><dt>Committed</dt><dd>{money(budget.committedCents)}</dd></div>
        <div className="budget__sum"><dt>Not yet committed</dt><dd>{money(budget.remainingCents)}</dd></div>
        {undecided && (
          <>
            <div><dt>This order</dt><dd>{money(s.totalCents)}</dd></div>
            <div className="budget__sum"><dt>Left if approved</dt><dd>{money(budget.remainingCents - s.totalCents)}</dd></div>
          </>
        )}
      </dl>
      {undecided && <p className="muted">An order commits its cost when it is approved, not before. Other waiting orders are not counted here.</p>}
    </Panel>
  );
}

/** What an approver should notice before deciding, only from facts about this order. */
function PointsToCheck({ order }: { order: OrderDetail }) {
  const { summary: s, governance, budget } = order;
  const failed = order.checks?.filter((c) => !c.passed) ?? [];
  const days = waitingDays(s.status, s.submittedAtUtc);
  const points = [
    !governance && 'There is no governance result for this order.',
    governance && !governance.cleared && (governance.outcome === 'Denied' || governance.outcome === 'TerminalState'
      ? 'Governance has not cleared this order. It cannot be approved.'
      : 'The last check could not be finished. It runs again when you approve.'),
    ...failed.map((c) => c.message),
    !budget && 'The budget of the cost centre could not be shown.',
    budget && budget.currency === s.currency && budget.remainingCents < s.totalCents && 'The order costs more than the budget that is not yet committed.',
    days !== null && `The order has waited ${days} days. Prices and stock may have changed.`,
    order.decisions.some((d) => d.superseded) && 'An earlier decision about this order no longer counts.',
    order.deadline && `It is needed by ${order.deadline}.`,
  ].filter((p) => typeof p === 'string');
  return (
    <Panel title="Before you decide">
      {points.length > 0 ? (
        <ul className="list">
          {points.map((p) => (
            <li key={p}>{p}</li>
          ))}
        </ul>
      ) : (
        <p>All required checks passed when the order was submitted. They run again when you approve.</p>
      )}
      <p className="muted">Governance does not judge whether the purchase is needed. That is your decision.</p>
    </Panel>
  );
}
