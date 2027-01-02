import { MessageSquarePlus } from 'lucide-react';
import { listAccounts, type Account } from '../../api/accounts';
import { getGovernance } from '../../api/governance';
import { getLedgerEvents, type LedgerEvent } from '../../api/ledgerEvents';
import { getOrderOverview, listRecommendations, type OrderOverview } from '../../api/orders';
import { getSecuritySummary, listSecurityEvents } from '../../api/securityEvents';
import type { Role, SessionUser } from '../../auth/types';
import { hrefOf } from '../../auth/views';
import { useLoad } from '../../hooks/useLoad';
import { formatMoney } from '../../utils/format';
import { DataTable } from '../common/DataTable';
import { Bars, Page, Panel, Stats } from '../common/Page';
import { Loaded, StateMessage } from '../common/StateMessage';
import { ScopeList } from '../account/ScopeList';
import { LedgerStats, referenceOf, UnrecordedEvents } from '../audit/LedgerStats';
import { SECURITY_COLUMNS } from '../account/SecurityEventsPage';
import { OrderTable } from '../orders/OrderTable';
import { EvidenceBadge, REQUESTER_STATUS_TEXT, STATUS_TEXT, STATUS_TONE, when, whenExactly, words } from '../orders/parts';

const INTRO: Record<Role, string> = {
  Requester: 'What you asked for, how far it is, and what waits for you.',
  Approver: 'The orders that wait for your decision, the longest waiting first.',
  Administrator: 'Accounts, the progress of orders and the state of governance. You approve nothing here.',
  Auditor: 'The state of the evidence, the latest activity and what needs a closer look. Everything is read only.',
};

const openOrder = (id: number) => {
  window.location.hash = hrefOf('orders', id);
};

/** The start page of each role. Every number comes from the server at this moment, and covers only what this person may see. */
export function HomePage({ user }: { user: SessionUser }) {
  return (
    <Page
      name="home"
      title="Overview"
      intro={INTRO[user.role]}
      actions={
        user.role === 'Requester' && (
          <a className="btn btn--primary" href={hrefOf('chat')}>
            <MessageSquarePlus size={16} aria-hidden="true" /> Ask the assistant
          </a>
        )
      }
    >
      {user.role === 'Requester' && <RequesterHome user={user} />}
      {user.role === 'Approver' && <ApproverHome user={user} />}
      {user.role === 'Administrator' && <AdministratorHome />}
      {user.role === 'Auditor' && <AuditorHome />}
    </Page>
  );
}

const countOf = (overview: OrderOverview, ...statuses: string[]) => overview.byStatus.filter((s) => statuses.includes(s.status)).reduce((sum, s) => sum + s.count, 0);

function StatusBars({ overview, own = false }: { overview: OrderOverview; own?: boolean }) {
  return (
    <Panel title="Orders by status">
      <Bars empty="There are no orders yet." rows={overview.byStatus.map((s) => ({ key: s.status, name: (own ? REQUESTER_STATUS_TEXT : STATUS_TEXT)[s.status], count: s.count, tone: STATUS_TONE[s.status] }))} />
      {overview.truncated && <p className="muted">Only the newest 1,000 orders are counted.</p>}
    </Panel>
  );
}

function RecentOrders({ overview, title = 'Latest orders', own = false }: { overview: OrderOverview; title?: string; own?: boolean }) {
  return (
    <Panel title={title} actions={<a href={hrefOf('orders')}>All orders</a>}>
      {overview.recent.length === 0 ? <p className="muted">There are no orders yet.</p> : <OrderTable label={title} short own={own} orders={overview.recent} onOpen={openOrder} />}
    </Panel>
  );
}

function RequesterHome({ user }: { user: SessionUser }) {
  const overview = useLoad(getOrderOverview);
  const recommendations = useLoad(listRecommendations);
  const open = recommendations.data?.filter((r) => r.orderId === null && r.outcome.canSubmit);
  return (
    <Loaded from={overview} loading="Loading your orders…" failed="Your orders could not be loaded">
      {(o) => (
        <>
          <Stats
            label="Your orders in numbers"
            stats={[
              { name: 'Recommendations to submit', value: open?.length ?? null, note: 'Not ordered yet' },
              { name: 'Waiting for approval', value: countOf(o, 'PendingApproval'), note: 'An approver decides' },
              { name: 'Waiting for you', value: o.needsYou, note: 'Approved or stopped orders', tone: o.needsYou > 0 ? 'amber' : undefined },
              { name: 'Stopped or rejected', value: countOf(o, 'GovernanceDenied', 'Rejected') },
              { name: 'Executed (simulated)', value: countOf(o, 'Executed') },
            ]}
          />
          {recommendations.error && <StateMessage kind="error" title="Your recommendations could not be loaded" onRetry={recommendations.reload}>{recommendations.error}</StateMessage>}
          {o.needsYouOrders.length > 0 && (
            <Panel title="Waiting for you">
              <OrderTable label="Orders waiting for you" short own orders={o.needsYouOrders} onOpen={openOrder} />
            </Panel>
          )}
          {open && open.length > 0 && (
            <Panel title="Recommendations you have not submitted" actions={<a href={hrefOf('orders')}>Review and submit</a>}>
              <DataTable
                label="Recommendations you have not submitted"
                rows={open.slice(0, 5)}
                rowKey={(r) => r.id}
                columns={[
                  { name: 'Item', cell: (r) => <div>{r.quantity} × {r.productName}<span className="table__sub">{r.supplierName}</span></div> },
                  { name: 'You asked', cell: (r) => r.originalRequest },
                  { name: 'Recommended', kind: 'fixed', cell: (r) => when(r.createdAtUtc) },
                  { name: 'Total', kind: 'number', cell: (r) => formatMoney(r.totalCents, r.currency) },
                ]}
              />
            </Panel>
          )}
          {o.total === 0 ? (
            <StateMessage kind="empty" title="You have no orders yet">
              Tell the assistant what you need. It searches the catalogue, checks stock and budget, and recommends an option. You decide whether to submit it.
            </StateMessage>
          ) : (
            <RecentOrders overview={o} own />
          )}
          <div className="halves">
            {o.total > 0 && <StatusBars overview={o} own />}
            <Panel title="Where you can order for">
              <ScopeList scopes={user.scopes} />
            </Panel>
          </div>
        </>
      )}
    </Loaded>
  );
}

/** Whole days, or that it is less than one. */
function wait(sinceUtc: string) {
  const days = Math.floor((Date.now() - Date.parse(sinceUtc)) / 86_400_000);
  return days < 1 ? 'Under 1 day' : days === 1 ? '1 day' : `${days} days`;
}

function ApproverHome({ user }: { user: SessionUser }) {
  const overview = useLoad(getOrderOverview);
  return (
    <Loaded from={overview} loading="Loading the queue…" failed="The queue could not be loaded">
      {(o) => (
        <>
          <Stats
            label="Your queue in numbers"
            stats={[
              { name: 'Waiting for your decision', value: o.needsYou, tone: o.needsYou > 0 ? 'amber' : undefined },
              { name: 'Value waiting', value: formatMoney(o.needsYouCents, 'NZD') },
              { name: 'Longest wait', value: o.oldestWaitingSinceUtc ? wait(o.oldestWaitingSinceUtc) : 'None', note: o.oldestWaitingSinceUtc && `Since ${when(o.oldestWaitingSinceUtc)}` },
              { name: 'Approved, not executed', value: countOf(o, 'Approved', 'ExecutionPending', 'Executing', 'ExecutionFailed') },
              { name: 'Rejected', value: countOf(o, 'Rejected'), note: 'By a person' },
              { name: 'Denied by governance', value: countOf(o, 'GovernanceDenied'), note: 'Before or after approval' },
            ]}
          />
          <Panel title="Waiting for your decision" actions={<a href={hrefOf('orders')}>Whole queue</a>}>
            {o.needsYouOrders.length === 0 ? <p className="muted">Nothing is waiting for your decision.</p> : <OrderTable label="Orders waiting for your decision" orders={o.needsYouOrders} onOpen={openOrder} />}
          </Panel>
          <RecentOrders overview={o} title="Latest orders in your scope" />
          <div className="halves">
            <StatusBars overview={o} />
            <Panel title="Your approval authority">
              <ScopeList scopes={user.scopes} />
              <p className="muted">You cannot approve an order that you requested, or one above your limit. The server checks this for each decision.</p>
            </Panel>
          </div>
        </>
      )}
    </Loaded>
  );
}

const inState = (accounts: Account[], ...states: Account['status'][]) => accounts.filter((a) => states.includes(a.status)).length;

function AdministratorHome() {
  const accounts = useLoad(listAccounts);
  const overview = useLoad(getOrderOverview);
  const governance = useLoad(getGovernance);
  return (
    <>
      <Loaded from={accounts} loading="Loading the accounts…" failed="The accounts could not be loaded">
        {(all) => (
          <Stats
            label="Accounts in numbers"
            stats={[
              { name: 'Accounts', value: all.length },
              { name: 'Active', value: inState(all, 'Active') },
              { name: 'Locked or paused', value: inState(all, 'LockedOut', 'SignInPaused'), tone: inState(all, 'LockedOut', 'SignInPaused') > 0 ? 'red' : undefined },
              { name: 'No password yet', value: inState(all, 'NoPassword'), tone: inState(all, 'NoPassword') > 0 ? 'amber' : undefined },
              { name: 'Disabled', value: inState(all, 'Disabled') },
            ]}
          />
        )}
      </Loaded>
      <div className="halves">
        <div className="stack">
          <Loaded from={overview} loading="Loading the orders…" failed="The orders could not be loaded">
            {(o) => <StatusBars overview={o} />}
          </Loaded>
          <Loaded from={governance} loading="Checking the governance state…" failed="The governance state could not be loaded">
            {(g) => (
              <Panel title="Governance state" actions={<a href={hrefOf('governance')}>Governance Centre</a>}>
                <p>
                  {g.specification.name}, version {g.specification.version}
                </p>
                <p>
                  Order evidence ledger: <EvidenceBadge state={g.assurance.orderLedger} />
                </p>
                {g.assurance.orderLedgerProblem && <p className="form__error">Approvals and executions stop until this is solved: {g.assurance.orderLedgerProblem}</p>}
              </Panel>
            )}
          </Loaded>
        </div>
        {accounts.data && (
          <Panel title="Accounts by role" actions={<a href={hrefOf('accounts')}>Manage accounts</a>}>
            <Bars empty="There are no accounts." rows={(['Administrator', 'Requester', 'Approver', 'Auditor'] as const).map((r) => ({ key: r, name: r, count: accounts.data!.filter((a) => a.role === r).length }))} />
          </Panel>
        )}
      </div>
      {overview.data && <RecentOrders overview={overview.data} />}
    </>
  );
}

function LedgerRows({ label, events }: { label: string; events: LedgerEvent[] }) {
  return (
    <DataTable
      label={label}
      rows={events}
      rowKey={(e) => e.sequence}
      columns={[
        { name: 'Time', kind: 'fixed', cell: (e) => whenExactly(e.occurredAtUtc) },
        { name: 'Order or request', kind: 'fixed', cell: (e) => <a href={hrefOf('ledger-events', referenceOf(e))}>{referenceOf(e)}</a> },
        { name: 'Event', cell: (e) => words(e.eventType) },
        { name: 'Actor', cell: (e) => e.actor },
        { name: 'Outcome', cell: (e) => e.outcome },
        { name: 'Evidence', cell: (e) => <EvidenceBadge state={e.evidenceState} /> },
      ]}
    />
  );
}

const latestLedgerEvents = (signal: AbortSignal) => getLedgerEvents({}, undefined, signal);
const latestAlerts = (signal: AbortSignal) => listSecurityEvents({ alertsOnly: true }, undefined, signal, 5);

function AuditorHome() {
  const ledger = useLoad(latestLedgerEvents);
  const overview = useLoad(getOrderOverview);
  const security = useLoad(getSecuritySummary);
  const alerts = useLoad(latestAlerts);
  return (
    <>
      <Loaded from={ledger} loading="Verifying the ledger…" failed="The ledger could not be read">
        {(page) => {
          const problems = page.events.filter((e) => e.evidenceState !== 'Verified');
          return (
            <>
              {page.ledgerState !== 'Verified' && (
                <StateMessage kind="error" title={page.ledgerState === 'Altered' ? 'The ledger has been altered' : 'The ledger cannot be verified'}>
                  {page.verificationProblem}
                </StateMessage>
              )}
              {page.summary && <LedgerStats summary={page.summary} />}
              {page.summary && <UnrecordedEvents summary={page.summary} />}
              {problems.length > 0 && (
                <Panel title="Events whose evidence does not hold">
                  <LedgerRows label="Events whose evidence does not hold" events={problems.slice(0, 6)} />
                </Panel>
              )}
              <Panel title="Latest ledger events" actions={<a href={hrefOf('ledger-events')}>All ledger events</a>}>
                {page.events.length === 0 ? <p className="muted">There is no event to show.</p> : <LedgerRows label="Latest ledger events" events={page.events.slice(0, 6)} />}
              </Panel>
            </>
          );
        }}
      </Loaded>
      <Loaded from={alerts} loading="Loading security events…" failed="The security events could not be loaded">
        {(events) => (
          <Panel title="Latest refused or suspicious security events" actions={<a href={hrefOf('events')}>All security events</a>}>
            {security.data && events.length > 0 && <p>{security.data.alertsLast7Days} in the last 7 days.</p>}
            {events.length === 0 ? <p className="muted">None are recorded.</p> : <DataTable label="Latest refused or suspicious security events" rows={events} rowKey={(e) => e.id} columns={SECURITY_COLUMNS} />}
          </Panel>
        )}
      </Loaded>
      {overview.error && <StateMessage kind="error" title="The orders could not be loaded" onRetry={overview.reload}>{overview.error}</StateMessage>}
      {overview.data && <StatusBars overview={overview.data} />}
    </>
  );
}
