import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { listOrders, listRecommendations, ORDER_STATUSES, type OrderStatus, type OrderSummary } from '../../api/orders';
import type { SessionUser } from '../../auth/types';
import { hrefOf } from '../../auth/views';
import { useLoad } from '../../hooks/useLoad';
import { formatMoney } from '../../utils/format';
import { messageOf } from '../account/form';
import { Badge } from '../common/Badges';
import { Page, Panel } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { OrderDetailPanel } from './OrderDetailPanel';
import { OrderTable } from './OrderTable';
import { OutcomeNotice } from './OutcomeNotice';
import { REQUESTER_STATUS_TEXT, STATUS_TEXT, waitingDays, when } from './parts';
import { SubmitOrder } from './SubmitOrder';

const INTRO: Record<SessionUser['role'], string> = {
  Requester: 'Your recommendations and orders. A recommendation becomes an order only when you submit it, and an order needs a human approval before it can be executed.',
  Approver: 'Orders within your approval authority, and those you have decided. Read the order and the result of the required checks before you decide.',
  Auditor: 'Orders in your scope, read only, with their evidence.',
  Administrator: 'The progress of orders, for operations. You cannot see their evidence, approve them or change them.',
};

const SHORT = { Ready: 'Ready', CostCentreNeeded: 'Cost centre needed', CannotProceed: 'Could not proceed', NotVerified: 'Could not be checked', Outdated: 'Needs to be refreshed' };

/** What a status means where its name alone could be read as something else. */
const MEANING: Partial<Record<OrderStatus, string>> = {
  GovernanceDenied:
    'Orders that governance stopped: when they were submitted, when they were to be approved, or after the approval and before the execution. Orders that a person rejected are under Rejected. A recommendation that was blocked never became an order, so it is not here; the Auditor finds it in the ledger events.',
  Rejected: 'Orders that a person rejected. Orders that governance stopped are under Denied by governance.',
  ExecutionFailed: 'Approved orders whose simulated execution had a technical failure. They passed their checks, and the checks run again with the next attempt.',
};

interface Props {
  user: SessionUser;
  /** The order to show; null shows the list. */
  orderId: number | null;
  onOpen: (orderId: number | null) => void;
}

/** The list the signed-in role is allowed to see (the server decides), with filters, and one order at a time. */
export function OrdersPage({ user, orderId, onOpen }: Props) {
  const [status, setStatus] = useState<OrderStatus | ''>(user.role === 'Approver' ? 'PendingApproval' : '');
  const [typed, setTyped] = useState('');
  const [search, setSearch] = useState('');
  const [orders, setOrders] = useState<OrderSummary[] | null>(null);
  const [nextBefore, setNextBefore] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(
    async (before?: number, signal?: AbortSignal) => {
      try {
        const page = await listOrders({ status, search, before }, signal);
        if (signal?.aborted) return;
        setOrders((old) => (before ? [...(old ?? []), ...page.orders] : page.orders));
        setNextBefore(page.nextBefore);
        setError(null);
      } catch (e) {
        if (!signal?.aborted) setError(messageOf(e));
      }
    },
    [status, search],
  );

  useEffect(() => {
    if (orderId !== null) return;
    const abort = new AbortController();
    setOrders(null);
    void load(undefined, abort.signal);
    return () => abort.abort();
  }, [load, orderId]);

  const find = (event: FormEvent) => {
    event.preventDefault();
    setSearch(typed.trim());
  };

  if (orderId !== null) return <OrderDetailPanel key={orderId} orderId={orderId} role={user.role} onBack={() => onOpen(null)} />;

  const urgent = orders?.filter((o) => waitingDays(o.status, o.submittedAtUtc) !== null).length ?? 0;
  const waiting = orders?.filter((o) => o.status === 'PendingApproval').length ?? 0;

  return (
    <Page name="orders" title="Orders" intro={INTRO[user.role]}>
      {user.role === 'Requester' && <Recommendations user={user} onSubmitted={() => void load()} />}

      {user.role === 'Approver' && (
        <div className="seg" role="group" aria-label="Which orders">
          <button type="button" className="seg__btn" aria-pressed={status === 'PendingApproval'} onClick={() => setStatus('PendingApproval')}>
            Waiting for approval
          </button>
          <button type="button" className="seg__btn" aria-pressed={status === ''} onClick={() => setStatus('')}>
            All, with decided orders
          </button>
        </div>
      )}

      <form className="filters" onSubmit={find} role="search" aria-label="Find orders">
        <label className="field">
          Status
          <select className="input" value={status} onChange={(e) => setStatus(e.target.value as OrderStatus | '')}>
            <option value="">All statuses</option>
            {ORDER_STATUSES.map((s) => (
              <option key={s} value={s}>
                {(user.role === 'Requester' ? REQUESTER_STATUS_TEXT : STATUS_TEXT)[s]}
              </option>
            ))}
          </select>
        </label>
        <label className="field filters__search">
          Search
          <input className="input" type="search" value={typed} maxLength={100} onChange={(e) => setTyped(e.target.value)} placeholder={user.role === 'Administrator' ? 'Number, department, cost centre' : 'Number, supplier, product, cost centre'} />
        </label>
        <div className="actions">
          <button type="submit" className="btn btn--secondary">
            Search
          </button>
        </div>
      </form>

      {user.role !== 'Requester' && status !== '' && MEANING[status] && <p className="muted">{MEANING[status]}</p>}

      {error && (
        <StateMessage kind="error" title="The orders could not be loaded" onRetry={() => void load()}>
          {error}
        </StateMessage>
      )}
      {!orders && !error && <StateMessage kind="loading" title="Loading orders…" />}
      {orders && orders.length === 0 && (
        <StateMessage kind="empty" title={status === 'PendingApproval' && user.role === 'Approver' ? 'Nothing is waiting for your decision' : status === 'GovernanceDenied' && search === '' && user.role !== 'Requester' ? 'Governance has not stopped any order that you may see' : 'No orders to show'}>
          {search !== '' || (status !== '' && user.role !== 'Approver') ? 'Try another status or other words.' : null}
        </StateMessage>
      )}
      {orders && orders.length > 0 && (
        <>
          {waiting > 0 && (
            <p className="notice notice--warn" role="status">
              {waiting} waiting for approval{urgent > 0 ? `, ${urgent} of them for 2 days or more` : ''}
              {nextBefore !== null ? ' (more below)' : ''}.
            </p>
          )}
          <OrderTable label="Orders" own={user.role === 'Requester'} orders={orders} onOpen={onOpen} />
        </>
      )}
      {nextBefore !== null && orders && (
        <button type="button" className="btn btn--secondary more" onClick={() => void load(nextBefore)}>
          Show older orders
        </button>
      )}
    </Page>
  );
}

/** The requester's saved recommendations that are not orders yet. */
function Recommendations({ user, onSubmitted }: { user: SessionUser; onSubmitted: () => void }) {
  const { data, error, reload } = useLoad(listRecommendations);
  const open = data?.filter((r) => r.orderId === null) ?? [];
  const costCentres = [...new Set(user.scopes.map((s) => s.costCentreCode).filter((c) => c !== '*'))];

  return (
    <Panel title="Recommendations not yet submitted">
      {error && (
        <StateMessage kind="error" title="The recommendations could not be loaded" onRetry={reload}>
          {error}
        </StateMessage>
      )}
      {!data && !error && <StateMessage kind="loading" title="Loading recommendations…" />}
      {data && open.length === 0 && <p className="muted">None. Ask the assistant for something to buy.</p>}
      {open.map((r) => (
        <details key={r.id}>
          <summary>
            {r.quantity} × {r.productName} from {r.supplierName}, {formatMoney(r.totalCents, r.currency)}{' '}
            {!r.outcome.canSubmit && <Badge tone={r.outcome.state === 'CannotProceed' ? 'red' : 'amber'}>{SHORT[r.outcome.state]}</Badge>}
          </summary>
          <div className="stack">
            <p className="muted">
              You asked: {r.originalRequest} ({when(r.createdAtUtc)}
              {r.costCentreCode ? `, cost centre ${r.costCentreCode}` : ''})
            </p>
            <OutcomeNotice {...r.outcome} tone={r.outcome.canSubmit ? undefined : 'warn'} />
            {r.outcome.canSubmit ? (
              <SubmitOrder
                recommendationId={r.id}
                costCentreCode={r.costCentreCode}
                costCentres={costCentres}
                onOutdated={reload}
                onSubmitted={() => {
                  reload();
                  onSubmitted();
                }}
              />
            ) : (
              <a href={hrefOf('chat')}>Ask the assistant for a new recommendation</a>
            )}
          </div>
        </details>
      ))}
    </Panel>
  );
}
