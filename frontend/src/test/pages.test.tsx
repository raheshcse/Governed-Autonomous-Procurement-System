import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import type { Role } from '../auth/types';
import { routeFromHash } from '../auth/views';
import { orderStages } from '../components/orders/parts';
import type { OrderDetail, OrderOverview, OrderStatus, OrderSummary } from '../api/orders';
import { clarificationRun, mockApi, proposalRun } from './fixtures';

const at = '2026-12-28T00:00:00Z';
const order = (over: Partial<OrderSummary> = {}): OrderSummary => ({
  id: 7, orderNumber: 'PO-000007', status: 'PendingApproval', version: 1, snapshotHash: 'a'.repeat(64), requesterName: 'requester@example.test',
  supplierName: 'Pacific Office Supplies Ltd', categoryName: 'Office Supplies', productName: 'A4 copy paper', quantity: 10, unitPriceCents: 899, totalCents: 8990,
  currency: 'NZD', department: 'Manufacturing', costCentreCode: 'MFG-001', submittedAtUtc: at, updatedAtUtc: at, governanceOutcome: 'Allowed', actions: [], ...over,
});
const overview = (over: Partial<OrderOverview> = {}): OrderOverview => ({
  total: 4, truncated: false, byStatus: [{ status: 'PendingApproval', count: 3 }, { status: 'Executed', count: 1 }], needsYou: 0, needsYouCents: 0, oldestWaitingSinceUtc: null, needsYouOrders: [], recent: [order()], ...over,
});
const centre = {
  specification: { name: 'Procurement Governance Specification', version: '1.0.0', authority: 'Procurement Governance Authority', escalationRole: 'Procurement Compliance Owner', activatedAtUtc: at, verifiedBeforeActivation: true },
  gates: [
    { code: 'INV-01', id: 'supplier-eligibility', kind: 'Invariant', title: 'Supplier eligibility', rule: 'Only Approved suppliers.', gamma: null },
    { code: 'PRE-01', id: 'budget-headroom', kind: 'Precondition', title: 'Budget headroom', rule: 'There must be room.', gamma: { formula: '(allocated budget - committed budget) / cost of the order', threshold: 1.1, delta: 0, mustExceed: 1.1 } },
  ],
  terminalStates: [{ name: 'proposal-integrity-halt', description: 'Reserved.', anyGateEntersIt: false, needsHumanToLeave: true }],
  outcomes: { orders: 4, truncated: false, checks: 6, allowed: 5, denied: 1, notCompleted: 0, failedConditions: [{ name: 'PRE-01', count: 1 }] },
  assurance: { orderLedger: 'Verified', orderLedgerProblem: null, governanceLedgerOn: false, signature: 'ECDSA P-256 with SHA-256', limits: 'It cannot show a change by somebody who controls the server.' },
  recentChecks: null as object[] | null,
};
const ledgerEvent = (sequence: number, evidenceState: string) => ({
  sequence, entryId: `e${sequence}`, eventId: `id${sequence}`, orderNumber: 'PO-000007', orderId: 7, eventType: 'OrderSubmitted', occurredAtUtc: at, evidenceState, outcome: null, reasonCode: null, actor: null, governanceDecisionId: null,
});
const ledger = {
  ledgerState: 'Verified', verificationProblem: null, events: [ledgerEvent(9, 'Verified'), ledgerEvent(8, 'Altered')], nextBeforeSequence: null, nextAfterSequence: null, matchingEvents: 2,
  summary: { ledgerEvents: 9, verified: 8, altered: 1, unconfirmed: 0, unavailable: 0, relatedOrders: 1, unavailableEvents: [], eventTypes: ['OrderSubmitted'], outcomes: [], actors: [] },
};
const securityEvent = { id: 5, atUtc: at, type: 'SignInFailed', account: 'approver@example.test', actor: null, detail: 'wrong password', remoteAddress: '203.0.113.9' };

function serve(role: Role, answers: Record<string, unknown> = {}, page = 'home') {
  window.location.hash = `#/${page}`;
  const calls: string[] = [];
  const all: Record<string, unknown> = {
    '/api/auth/session': { stage: 'Full', csrfToken: 'c', user: { id: `id-${role}`, email: `${role.toLowerCase()}@example.test`, role, scopes: [{ department: 'Manufacturing', costCentreCode: 'MFG-001', maxTransactionCents: null }] } },
    '/api/orders/overview': overview(),
    '/api/recommendations': [],
    '/api/governance': centre,
    '/api/admin/accounts': [{ id: 'a', email: 'locked@example.test', role: 'Approver', status: 'LockedOut', passwordSet: true, lastSignInAtUtc: null, isMe: false, scopes: [] }],
    '/api/audit/ledger-events': ledger,
    '/api/audit/security-events/summary': { total: 40, alertsLast7Days: 2, byType: [{ type: 'SignInFailed', count: 2, alert: true }, { type: 'SignedIn', count: 38, alert: false }] },
    '/api/audit/security-events': [securityEvent],
    '/api/orders': { orders: [order()], nextBefore: null },
    ...answers,
  };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    calls.push(String(input));
    const path = String(input).split('?')[0];
    return path in all && all[path] !== 500 ? new Response(JSON.stringify(all[path]), { status: 200 }) : new Response('{}', { status: all[path] === 500 ? 500 : 404 });
  }));
  render(<App />);
  return calls;
}

const stat = async (name: string) => (await screen.findByText(name, { selector: 'dt' })).parentElement;

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

describe('the start pages', () => {
  it('shows the requester what waits, and says that a recommendation is not an order', async () => {
    serve('Requester', { '/api/orders/overview': overview({ needsYou: 1, needsYouOrders: [order({ status: 'Approved', actions: ['execute', 'cancel'] })] }) });
    expect(await stat('Waiting for approval')).toHaveTextContent('3');
    expect(await stat('Waiting for you')).toHaveTextContent('1');
    expect(await stat('Recommendations to submit')).toHaveTextContent('Not ordered yet');
    expect(within(screen.getByRole('table', { name: 'Orders waiting for you' })).getByText('Approved')).toBeInTheDocument();
  });

  it('says unknown, not zero, when the recommendations cannot be loaded', async () => {
    serve('Requester', { '/api/recommendations': 500 });
    expect(await screen.findByText('Your recommendations could not be loaded')).toBeInTheDocument();
    expect(await stat('Recommendations to submit')).toHaveTextContent('Unknown');
  });

  it('leads the approver from the queue to the order', async () => {
    serve('Approver', { '/api/orders/overview': overview({ needsYou: 1, needsYouCents: 8990, needsYouOrders: [order({ actions: ['approve', 'reject'] })] }) });
    expect(await stat('Value waiting')).toHaveTextContent('$89.90');
    await userEvent.click(within(screen.getByRole('table', { name: 'Orders waiting for your decision' })).getByRole('button', { name: 'Review and decide order PO-000007' }));
    expect(window.location.hash).toBe('#/orders/7');
  });

  it('gives the administrator accounts, progress and the governance state, and asks for no evidence', async () => {
    const calls = serve('Administrator');
    expect(await stat('Locked or paused')).toHaveTextContent('1');
    expect(await screen.findByText(/Procurement Governance Specification, version 1\.0\.0/)).toBeInTheDocument();
    await screen.findByRole('region', { name: 'Orders by status' });
    expect(calls.filter((c) => c.startsWith('/api/audit/') || c.includes('/evidence') || c.startsWith('/api/assistant'))).toEqual([]);
  });

  it('shows the auditor evidence that does not hold apart from the latest activity', async () => {
    serve('Auditor');
    const bad = await screen.findByRole('table', { name: 'Events whose evidence does not hold' });
    expect(within(bad).getAllByRole('row')).toHaveLength(2); // the heading and one event
    expect(within(bad).getByText('Altered')).toBeInTheDocument();
    expect(await screen.findByText('2 in the last 7 days.')).toBeInTheDocument();
    expect(screen.getByText('203.0.113.9')).toBeInTheDocument();
  });

  it('never presents a ledger that failed its check as sound', async () => {
    serve('Auditor', { '/api/audit/ledger-events': { ...ledger, ledgerState: 'Altered', verificationProblem: 'LEDGER_INVALID', events: [], summary: { ...ledger.summary, ledgerEvents: null, verified: null } } });
    expect(await screen.findByText('The ledger has been altered')).toBeInTheDocument();
    expect(await stat('Verified')).toHaveTextContent('Unknown');
  });
});

describe('the Governance Centre', () => {
  it('shows the active rules, their Gamma and results, and offers no change', async () => {
    serve('Administrator', {}, 'governance');
    expect(await screen.findByText('Procurement Governance Specification')).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Preconditions with Gamma' })).toHaveTextContent('must be greater than 1.10');
    expect(screen.getByRole('region', { name: 'Preconditions with Gamma' })).toHaveTextContent('Failed 1 time');
    expect(await stat('Cleared')).toHaveTextContent('Cleared is not approved');
    expect(screen.getByText(/only for the Auditor/)).toBeInTheDocument();
    expect(within(screen.getByRole('main')).queryAllByRole('button')).toEqual([]);
  });

  it('gives the auditor the latest checks with a way to the order', async () => {
    serve('Auditor', { '/api/governance': { ...centre, recentChecks: [{ orderId: 7, orderNumber: 'PO-000007', occurredAtUtc: at, stage: 'submission', outcome: 'Denied', decisionId: 'd-9', failedConditions: ['PRE-01'] }] } }, 'governance');
    const table = await screen.findByRole('table', { name: /Latest checks/ });
    expect(within(table).getByRole('link', { name: 'PO-000007' })).toHaveAttribute('href', '#/orders/7');
    expect(within(table).getByText('Not cleared')).toBeInTheDocument();
    expect(within(table).getByText('d-9')).toBeInTheDocument();
  });
});

describe('investigation', () => {
  it('sends the filters of the security events to the server', async () => {
    const calls = serve('Auditor', {}, 'events');
    await screen.findByRole('option', { name: 'Sign in failed (2)' });
    await userEvent.selectOptions(screen.getByLabelText('Event type'), 'SignInFailed');
    await userEvent.type(screen.getByLabelText('Account or person'), 'approver');
    await userEvent.click(screen.getByLabelText('Only refused or suspicious'));
    await userEvent.type(screen.getByLabelText('From'), '2026-12-01');
    await userEvent.click(screen.getByRole('button', { name: 'Apply filters' }));
    await waitFor(() => expect(calls.at(-1)).toContain('type=SignInFailed'));
    const sent = new URL(calls.at(-1)!, 'http://localhost').searchParams;
    expect(Object.fromEntries(sent)).toEqual({ take: '100', type: 'SignInFailed', account: 'approver', alertsOnly: 'true', from: new Date(2026, 11, 1).toISOString() });
  });

  it('opens the ledger events of one order from the address', async () => {
    const calls = serve('Auditor', {}, 'ledger-events/PO-000007');
    expect(await screen.findByLabelText('Order number')).toHaveValue('PO-000007');
    expect(calls.some((c) => c.includes('orderNumber=PO-000007'))).toBe(true);
  });

  it('reads the page and what it should open from the address', () => {
    expect(routeFromHash('#/orders/7')).toEqual({ view: 'orders', item: '7' });
    expect(routeFromHash('#/toString')).toEqual({ view: 'unknown', item: null });
    expect(routeFromHash('')).toEqual({ view: null, item: null });
  });
});

describe('the stages of an order', () => {
  const stages = (status: OrderStatus, cleared = true, approved = false) =>
    orderStages({ summary: order({ status, governanceOutcome: cleared ? 'Allowed' : 'Denied' }), governance: { cleared }, decisions: approved ? [{ decision: 'Approved', superseded: false }] : [] } as unknown as OrderDetail).map((s) => s.state);

  it('never shows a cleared order as approved, or an approved one as executed', () => {
    expect(stages('PendingApproval')).toEqual(['done', 'done', 'current', 'todo']);
    expect(stages('Approved', true, true)).toEqual(['done', 'done', 'done', 'current']);
    expect(stages('GovernanceDenied', false)).toEqual(['done', 'stopped', 'todo', 'todo']);
    expect(stages('Rejected')).toEqual(['done', 'done', 'stopped', 'todo']);
    expect(stages('ExecutionFailed', true, true)).toEqual(['done', 'done', 'done', 'stopped']);
    expect(stages('Executed', true, true)).toEqual(['done', 'done', 'done', 'done']);
  });

  it('shows an order that governance stopped after its approval as approved, and not as never decided', () => {
    const of = (status: OrderStatus, superseded: boolean) =>
      orderStages({ summary: order({ status, governanceOutcome: 'Denied' }), governance: { cleared: false }, decisions: [{ decision: 'Approved', superseded }] } as unknown as OrderDetail);
    expect(of('GovernanceDenied', true).map((s) => s.state)).toEqual(['done', 'done', 'done', 'stopped']);
    expect(of('GovernanceDenied', true).map((s) => s.note)).toEqual(['By the requester', 'Cleared', 'Approved', 'Blocked by governance']);
  });

  it('stops a cancelled order where it was', () => {
    expect(stages('Cancelled', false)).toEqual(['done', 'stopped', 'todo', 'todo']);
    expect(stages('Cancelled')).toEqual(['done', 'done', 'stopped', 'todo']);
    expect(stages('Cancelled', true, true)).toEqual(['done', 'done', 'done', 'stopped']);
  });
});

describe('dialogs and the menu', () => {
  it('keeps the keyboard inside a confirmation, starts on the safe choice, and gives the focus back', async () => {
    const user = userEvent.setup();
    mockApi();
    window.location.hash = '#/chat';
    render(<App />);
    const opener = await screen.findByRole('button', { name: 'Clear Chat History' });
    await user.click(opener);
    const dialog = screen.getByRole('alertdialog');
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus();
    await user.tab();
    expect(within(dialog).getByRole('button', { name: 'Delete all history' })).toHaveFocus();
    await user.tab();
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus();
    fireEvent.mouseDown(document.querySelector('.overlay')!);
    expect(dialog).toBeInTheDocument(); // a click beside it is no answer
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument();
    expect(opener).toHaveFocus();
  });

  it('opens the menu on a small screen and closes it with Escape or by choosing a page', async () => {
    const user = userEvent.setup();
    serve('Approver');
    const button = await screen.findByRole('button', { name: 'Open menu' });
    await user.click(button);
    expect(button).toHaveAttribute('aria-expanded', 'true');
    expect(screen.getByRole('button', { name: 'Close menu' })).toHaveFocus();
    await user.keyboard('{Escape}');
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(button).toHaveFocus();
    await user.click(button);
    await user.click(within(screen.getByRole('navigation', { name: 'Workspace views' })).getByRole('button', { name: 'Orders' }));
    expect(button).toHaveAttribute('aria-expanded', 'false');
    expect(await screen.findByRole('heading', { level: 1, name: 'Orders' })).toBeInTheDocument();
  });
});

describe('sending an unanswered message again', () => {
  const ask = async (options: Parameters<typeof mockApi>[0]) => {
    const user = userEvent.setup();
    const api = mockApi(options);
    window.location.hash = '#/chat';
    render(<App />);
    await user.type(await screen.findByLabelText('Message'), 'I need masks{Enter}');
    return { user, api };
  };
  const idOf = (post: unknown) => (post as { clientMessageId: string }).clientMessageId;

  it('uses the same message id, so the server cannot take it for a second request', async () => {
    const options: Parameters<typeof mockApi>[0] = { runs: 'network' };
    const { user, api } = await ask(options);
    await screen.findByText('Agent unavailable');
    options.runs = proposalRun;
    await user.click(screen.getByRole('button', { name: 'Try again' }));
    await screen.findByText('Recommended option');
    expect(api.posts).toHaveLength(2);
    expect(idOf(api.posts[1])).toBe(idOf(api.posts[0]));
    expect(api.posts[1]).toMatchObject({ message: 'I need masks', conversationId: 'conv-1' });
    expect(screen.queryByText('Agent unavailable')).not.toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Conversation' })).getAllByText('I need masks')).toHaveLength(1);
  });

  it('does not offer to repeat a message that was refused as invalid', async () => {
    await ask({ runs: { status: 400 } });
    await screen.findByText('Agent unavailable');
    expect(screen.queryByRole('button', { name: 'Try again' })).not.toBeInTheDocument();
  });

  it('can stop waiting, and then send the message again', async () => {
    const options: Parameters<typeof mockApi>[0] = { runs: clarificationRun, delayMs: 60_000 };
    const { user, api } = await ask(options);
    await user.click(await screen.findByRole('button', { name: 'Stop' }));
    expect(await screen.findByText(/This message was not answered/)).toBeInTheDocument();
    options.delayMs = 0;
    await user.click(screen.getByRole('button', { name: 'Send it again' }));
    expect(await screen.findByText('Questions before I search')).toBeInTheDocument();
    expect(idOf(api.posts[1])).toBe(idOf(api.posts[0]));
  });
});

describe('the assistant and the catalogue', () => {
  it('are two pages, and a look into the catalogue does not lose the open chat', async () => {
    const user = userEvent.setup();
    const api = mockApi();
    window.location.hash = '#/chat';
    render(<App />);
    await user.type(await screen.findByLabelText('Message'), 'I need masks{Enter}');
    await screen.findByText('Recommended option');
    expect(screen.queryByRole('heading', { name: 'Catalogue' })).not.toBeInTheDocument();
    const menu = within(screen.getByRole('navigation', { name: 'Workspace views' }));
    await user.click(menu.getByRole('button', { name: 'Catalogue' }));
    expect(screen.getByRole('heading', { name: 'Catalogue' })).toBeVisible();
    expect(screen.getByText('Recommended option')).not.toBeVisible();
    await user.click(menu.getByRole('button', { name: 'Assistant' }));
    expect(screen.getByText('Recommended option')).toBeVisible();
    expect(api.posts).toHaveLength(1);
    await act(async () => undefined);
  });
});
