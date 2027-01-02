import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import type { OrderDetail, OrderEvidence, OrderSummary, Recommendation } from '../api/orders';
import { EvidenceBadge, waitingDays } from '../components/orders/parts';
import type { Role, Session } from '../auth/types';
import { INTERNAL } from './fixtures';

const session = (role: Role): Session => ({
  stage: 'Full',
  csrfToken: `csrf-${role}`,
  user: { id: `id-${role}`, email: `${role.toLowerCase()}@example.test`, role, scopes: [{ department: 'Manufacturing', costCentreCode: 'MFG-001', maxTransactionCents: null }] },
});

const summary = (over: Partial<OrderSummary> = {}): OrderSummary => ({
  id: 7, orderNumber: 'PO-000007', status: 'PendingApproval', version: 1, snapshotHash: 'a'.repeat(64), requesterName: 'requester@example.test',
  supplierName: 'Pacific Office Supplies Ltd', categoryName: 'Office Supplies', productName: 'A4 copy paper, 500 sheets', quantity: 10, unitPriceCents: 899, totalCents: 8990,
  currency: 'NZD', department: 'Manufacturing', costCentreCode: 'MFG-001', submittedAtUtc: new Date().toISOString(), updatedAtUtc: new Date().toISOString(),
  governanceOutcome: 'Allowed', actions: [], ...over,
});

const detail = (over: Partial<OrderSummary> = {}, more: Partial<OrderDetail> = {}): OrderDetail => ({
  summary: summary(over), purpose: 'Office supplies for the quarter', itemDescription: 'A4 copy paper', sku: 'OFF-PAPER-A4-500', unitOfMeasure: 'ream', deadline: null,
  originalRequest: 'I need 10 reams of A4 copy paper',
  governance: { decisionId: 'd-1', outcome: 'Allowed', cleared: true, stage: 'submission', evaluatedAtUtc: new Date().toISOString(), conditions: [{ code: 'PRE-01', passed: true, outcome: 'Passed', findings: ['The budget is enough.'], gamma: 1.75, requiredGamma: 1.05 }] },
  decisions: [], budget: { allocatedCents: 10_000_000, committedCents: 3_000_000, remainingCents: 7_000_000, currency: 'NZD', periodEnd: '2027-03-31' },
  simulationReference: null, rejectionReason: null, history: [], notice: 'Execution is a simulation. No supplier is contacted, nothing is ordered and no money moves.', ...more,
});

const evidence = (over: Partial<OrderEvidence> = {}): OrderEvidence => ({
  orderNumber: 'PO-000007', snapshotHash: 'a'.repeat(64), snapshot: '{}', snapshotIntegrity: 'Verified', queueBinding: 'Verified',
  ledger: { sound: true, problem: null, entries: 5, checkpointSequence: 4 }, events: [], ledgerOnlyEntries: [], approvals: [], governanceDecisions: [], completeness: [],
  overall: 'Verified', problems: [], checkedAtUtc: new Date().toISOString(), ...over,
});

interface Fake {
  orders?: OrderSummary[];
  recommendations?: Recommendation[];
  detail?: OrderDetail;
  evidence?: OrderEvidence;
  post?: (path: string) => { status: number; body?: unknown } | undefined;
  listStatus?: number;
}

/** A fake of the order endpoints. The real rules are tested on the server; here: what is shown, and what is sent. */
function server(role: Role, fake: Fake = {}) {
  const requests: { method: string; path: string; body: Record<string, unknown>; csrf: string | null }[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input);
      const method = init?.method ?? 'GET';
      requests.push({ method, path, body: JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>, csrf: new Headers(init?.headers).get('X-CSRF-Token') });
      const json = (body: unknown, status = 200) => new Response(status === 204 ? null : JSON.stringify(body), { status });
      if (path === '/api/auth/session') return json(session(role));
      if (method === 'POST') {
        const special = fake.post?.(path);
        if (special) return json(special.body ?? {}, special.status);
        return path.endsWith('/review') ? json(null, 204) : json(fake.detail ?? detail());
      }
      if (path === '/api/recommendations') return json(fake.recommendations ?? []);
      if (path.endsWith('/evidence')) return json(fake.evidence ?? evidence());
      if (/^\/api\/orders\/\d+$/.test(path)) return json(fake.detail ?? detail());
      if (path.startsWith('/api/orders')) return fake.listStatus ? json({}, fake.listStatus) : json({ orders: fake.orders ?? [], nextBefore: null });
      return json([], 404);
    }),
  );
  return { requests, posts: () => requests.filter((r) => r.method === 'POST') };
}

const show = async () => {
  window.location.hash = '#/orders';
  render(<App />);
  expect(await screen.findByRole('heading', { name: 'Orders' })).toBeInTheDocument();
};

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

describe('what governance stopped', () => {
  it('explains the filter and tells an approver that the order was stopped after the approval', async () => {
    const denied = { status: 'GovernanceDenied', governanceOutcome: 'Denied' } as const;
    const api = server('Approver', {
      orders: [summary(denied)],
      detail: detail(denied, {
        governance: { decisionId: null, outcome: 'Denied', cleared: false, stage: 'execution', evaluatedAtUtc: new Date().toISOString(), conditions: [] },
        checks: [{ name: 'Supplier', passed: false, message: 'The supplier is currently suspended.' }],
        decisions: [{ decision: 'Approved', approverName: 'approver@example.test', approverRole: 'Approver', reason: 'Within the plan', decidedAtUtc: new Date().toISOString(), authorityLimitCents: null, superseded: true }],
        denial: { occurredAtUtc: new Date().toISOString(), afterApproval: true, message: 'The supplier is currently suspended.' },
      }),
    });
    await show();
    await userEvent.selectOptions(screen.getByLabelText('Status'), 'Denied by governance');

    await waitFor(() => expect(api.requests.some((r) => r.path.includes('status=GovernanceDenied'))).toBe(true));
    expect(screen.getByText(/after the approval and before the execution/)).toHaveTextContent('A recommendation that was blocked never became an order, so it is not here');
    expect(screen.getByRole('button', { name: 'All, with decided orders' })).toHaveAttribute('aria-pressed', 'false');

    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));
    const progress = await screen.findByRole('region', { name: 'Progress' });
    expect(progress).toHaveTextContent('Governance stopped this order after it was approved.');
    expect(progress).toHaveTextContent('The approval stays on record, but it no longer counts.');
    expect(within(progress).getByText('Blocked by governance')).toBeInTheDocument();
    expect(screen.getByText(/no longer counts\)/)).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /^(Approve|Reject|Execute)/ })).not.toBeInTheDocument();
  });

  it('says that there is none, instead of leaving the list empty', async () => {
    server('Approver', { orders: [] });
    await show();
    await userEvent.selectOptions(screen.getByLabelText('Status'), 'Denied by governance');
    expect(await screen.findByText('Governance has not stopped any order that you may see')).toBeInTheDocument();
  });
});

describe('the requester', () => {
  const recommendation: Recommendation = {
    id: 'run-1', createdAtUtc: new Date().toISOString(), productName: 'A4 copy paper, 500 sheets', supplierName: 'Pacific Office Supplies Ltd', quantity: 10,
    unitPriceCents: 899, totalCents: 8990, currency: 'NZD', costCentreCode: 'MFG-001', originalRequest: 'I need 10 reams', outcome: { state: 'Ready', title: 'Your recommendation is ready!', message: 'You can submit this request for approval.', reasons: [], nextSteps: [], canSubmit: true }, orderId: null, orderNumber: null,
  };

  it('submits a recommendation only by their own action, with a purpose', async () => {
    const api = server('Requester', { recommendations: [recommendation] });
    await show();
    await userEvent.click(await screen.findByText(/10 × A4 copy paper/));
    const submit = screen.getByRole('button', { name: 'Submit for approval' });
    expect(submit).toBeDisabled();
    expect(api.posts()).toEqual([]);

    await userEvent.type(screen.getByLabelText('What is it for?'), 'Quarterly supplies');
    await userEvent.click(submit);

    await waitFor(() => expect(api.posts()).toHaveLength(1));
    expect(api.posts()[0]).toMatchObject({ path: '/api/orders', csrf: 'csrf-Requester', body: { recommendationId: 'run-1', costCentreCode: 'MFG-001', purpose: 'Quarterly supplies' } });
  });

  it('sees why an order was rejected and has nothing to approve', async () => {
    server('Requester', { orders: [summary({ status: 'Rejected' })], detail: detail({ status: 'Rejected' }, { rejectionReason: 'Use existing stock first' }) });
    await show();
    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));
    expect(await screen.findByText('Use existing stock first')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /approve|reject|execute/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Audit evidence' })).not.toBeInTheDocument();
  });

  it('is told why a request could not proceed and what to do, and nothing about the internal checks', async () => {
    const api = server('Requester', {
      orders: [summary({ status: 'GovernanceDenied', governanceOutcome: null })],
      detail: detail({ status: 'GovernanceDenied', governanceOutcome: null, snapshotHash: '' }, {
        governance: null, budget: null,
        progress: {
          title: 'This request could not proceed.', message: 'It is closed and nothing was ordered.', wasSentForApproval: false, nextSteps: ['Choose an alternative product from an approved supplier.'],
          reasons: [
            { area: 'Supplier', title: 'The supplier is currently suspended.', message: 'Pacific Office Supplies Ltd cannot be used for procurement.' },
            { area: 'Budget', title: 'This purchase exceeds your available budget.', message: 'The requested total is NZ$89.90, but cost centre MFG-001 has NZ$50.00 remaining.' },
          ],
        },
        history: [{ occurredAtUtc: new Date().toISOString(), eventType: 'Could not proceed', category: '', actor: 'system', actorRole: null, outcome: 'Failed', reasonCode: null, summary: 'The supplier is currently suspended.' }],
      }),
    });
    await show();
    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));

    const progress = await screen.findByRole('group', { name: 'This request could not proceed.' });
    expect(within(progress).getByRole('list', { name: 'Reasons' }).children).toHaveLength(2);
    expect(within(progress).getByRole('list', { name: 'Next steps' })).toHaveTextContent('approved supplier');
    expect(screen.getByRole('list', { name: 'Stages of this order' })).toHaveTextContent('Required checks');
    expect(document.querySelector('main')?.innerHTML).not.toMatch(INTERNAL);
    expect(screen.queryByRole('region', { name: 'Governance result' })).not.toBeInTheDocument();
    expect(api.requests.some((r) => /evidence|audit|governance/.test(r.path))).toBe(false);
  });

  it('cannot submit a saved recommendation that failed or is out of date', async () => {
    const stopped = { ...recommendation, outcome: { ...recommendation.outcome, state: 'Outdated' as const, title: 'This recommendation needs to be refreshed.', message: 'The price has changed.', canSubmit: false } };
    server('Requester', { recommendations: [stopped] });
    await show();
    await userEvent.click(await screen.findByText(/10 × A4 copy paper/));
    expect(screen.getByText('Needs to be refreshed')).toBeInTheDocument();
    expect(screen.getByRole('group', { name: 'This recommendation needs to be refreshed.' })).toHaveTextContent('The price has changed.');
    expect(screen.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Ask the assistant for a new recommendation' })).toHaveAttribute('href', '#/chat');
  });

  it('runs a simulated execution only after confirming it', async () => {
    const approved = { status: 'Approved', actions: ['execute', 'cancel'] } as const;
    const api = server('Requester', { orders: [summary({ ...approved, actions: [...approved.actions] })], detail: detail({ ...approved, actions: [...approved.actions] }) });
    await show();
    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Execute (simulated)' }));
    expect(screen.getByRole('alertdialog')).toHaveTextContent('Nothing real is bought or paid');
    expect(api.posts()).toEqual([]);

    await userEvent.click(screen.getByRole('button', { name: 'Yes, execute (simulated)' }));

    await waitFor(() => expect(api.posts()).toHaveLength(1));
    expect(api.posts()[0]).toMatchObject({ path: '/api/orders/7/execute', body: { version: 1, snapshotHash: 'a'.repeat(64) } });
  });
});

describe('the approver', () => {
  const waiting = { actions: ['approve', 'reject'] as OrderSummary['actions'] };
  const open = async (fake: Fake = {}) => {
    const api = server('Approver', { orders: [summary(waiting)], detail: detail(waiting), ...fake });
    await show();
    await userEvent.click(await screen.findByRole('button', { name: 'Review and decide order PO-000007' }));
    await screen.findByRole('region', { name: 'Your actions' });
    return api;
  };

  it('starts with what is waiting and points out orders that have waited long', async () => {
    const api = server('Approver', { orders: [summary({ ...waiting, submittedAtUtc: new Date(Date.now() - 3 * 86_400_000).toISOString() })] });
    await show();
    expect(await screen.findByText('Waiting 3 days')).toBeInTheDocument();
    expect(api.requests.some((r) => r.path === '/api/orders?status=PendingApproval')).toBe(true);
    expect(screen.getByRole('button', { name: 'Review and decide order PO-000007' })).toHaveTextContent('Review and decide');
  });

  it('sees the order, its governance result and budget, and the review is recorded', async () => {
    const api = await open();
    expect(screen.getByText('Pacific Office Supplies Ltd')).toBeInTheDocument();
    expect(screen.getByText('Office supplies for the quarter')).toBeInTheDocument();
    expect(screen.getByRole('region', { name: 'Governance result' })).toHaveTextContent('Cleared');
    expect(screen.getByRole('region', { name: 'Governance result' })).toHaveTextContent('not a human approval');
    const budget = screen.getByRole('region', { name: 'Budget of MFG-001' });
    expect(within(budget).getByText('Not yet committed').parentElement).toHaveTextContent('$70,000.00');
    expect(within(budget).getByText('Left if approved').parentElement).toHaveTextContent('$69,910.10');
    await waitFor(() => expect(api.posts().map((r) => r.path)).toEqual(['/api/orders/7/review']));
  });

  it('reads the required checks in words, and is not offered the technical evidence', async () => {
    const checks = [
      { name: 'Stock', passed: false, message: 'Not enough stock is currently available. You requested 10 units, but only 8 are available.' },
      { name: 'Supplier', passed: true, message: 'The supplier is approved.' },
    ];
    const given = detail(waiting);
    const api = await open({ detail: { ...given, governance: { ...given.governance!, decisionId: null, conditions: [] }, checks } });
    const list = within(screen.getByRole('region', { name: 'Governance result' })).getByRole('list', { name: 'Required checks' });
    expect(list).toHaveTextContent('Stock: Not passed. Not enough stock is currently available.');
    expect(list).toHaveTextContent('Supplier: Passed. The supplier is approved.');
    expect(screen.getByRole('region', { name: 'Before you decide' })).toHaveTextContent('only 8 are available');
    expect(screen.queryByRole('region', { name: 'Audit evidence' })).not.toBeInTheDocument();
    expect(document.querySelector('main')?.innerHTML).not.toMatch(/\b(INV|PRE)-\d|gamma|ledger|signature/i);
    expect(api.requests.some((r) => /evidence|ledger/.test(r.path))).toBe(false);
  });

  it('approves only after confirming, naming the content that was on screen', async () => {
    const api = await open();
    await userEvent.click(screen.getByRole('button', { name: 'Approve' }));
    expect(api.posts().filter((r) => r.path.endsWith('/approve'))).toEqual([]);
    await userEvent.click(screen.getByRole('button', { name: 'No, go back' }));
    await userEvent.click(screen.getByRole('button', { name: 'Approve' }));
    await userEvent.click(screen.getByRole('button', { name: 'Yes, approve' }));

    await waitFor(() => expect(api.posts().filter((r) => r.path.endsWith('/approve'))).toHaveLength(1));
    expect(api.posts().at(-1)).toMatchObject({ csrf: 'csrf-Approver', body: { version: 1, snapshotHash: 'a'.repeat(64), reason: null } });
  });

  it('cannot reject without a reason', async () => {
    const api = await open();
    await userEvent.click(screen.getByRole('button', { name: 'Reject' }));
    expect(screen.getByRole('alert')).toHaveTextContent('Give a reason');
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument();

    await userEvent.type(screen.getByLabelText(/Reason/), 'Use existing stock first');
    await userEvent.click(screen.getByRole('button', { name: 'Reject' }));
    await userEvent.click(screen.getByRole('button', { name: 'Yes, reject' }));

    await waitFor(() => expect(api.posts().at(-1)).toMatchObject({ path: '/api/orders/7/reject', body: { reason: 'Use existing stock first' } }));
  });

  it('is told why the server refused, and sees no success', async () => {
    await open({ post: (path) => (path.endsWith('/approve') ? { status: 503, body: { code: 'EVIDENCE_UNAVAILABLE', detail: 'The evidence ledger cannot be verified, so this action is stopped.' } } : undefined) });
    await userEvent.click(screen.getByRole('button', { name: 'Approve' }));
    await userEvent.click(screen.getByRole('button', { name: 'Yes, approve' }));

    expect(await screen.findByRole('alert')).toHaveTextContent('evidence ledger cannot be verified');
    expect(screen.queryByText(/Done:/)).not.toBeInTheDocument();
  });
});

describe('the auditor and the administrator', () => {
  it('the auditor reads and checks the evidence, and can act on nothing', async () => {
    const api = server('Auditor', {
      orders: [summary({ status: 'Executed' })], detail: detail({ status: 'Executed' }),
      evidence: evidence({ overall: 'NotVerified', queueBinding: 'Altered', problems: ['The order differs from the content that governance cleared.'] }),
    });
    await show();
    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));
    const panel = await screen.findByRole('region', { name: 'Audit evidence' });
    // The recorded conditions stay complete for the auditor: code, reason and Gamma.
    expect(screen.getByRole('region', { name: 'Governance result' })).toHaveTextContent('PRE-01 Budget headroom: Passed. The budget is enough.');
    expect(screen.getByRole('region', { name: 'Governance result' })).toHaveTextContent('Gamma 1.75 (must be greater than 1.05)');
    expect(screen.getByRole('region', { name: 'Governance result' })).toHaveTextContent('Evaluation id d-1');
    expect(screen.queryByRole('region', { name: 'Your actions' })).not.toBeInTheDocument();
    expect(panel).not.toHaveTextContent('Verified');

    await userEvent.click(within(panel).getByRole('button', { name: 'Show and check the evidence' }));

    expect(await within(panel).findByText('The order differs from the content that governance cleared.')).toBeInTheDocument();
    expect(within(panel).getByText('Altered')).toHaveClass('badge--tone-red');
    expect(within(panel).getByText('Not verified')).toHaveClass('badge--tone-red');
    expect(api.posts()).toEqual([]);
  });

  it('the administrator sees progress without contents or actions', async () => {
    const hidden = { supplierName: '', categoryName: '', productName: '', quantity: 0, unitPriceCents: 0, snapshotHash: '' };
    server('Administrator', { orders: [summary(hidden)], detail: detail(hidden, { purpose: '', originalRequest: '', governance: null, budget: null }) });
    await show();
    expect(screen.queryByText(/from/, { selector: 'p' })).not.toBeInTheDocument();
    await userEvent.click(await screen.findByRole('button', { name: 'Open order PO-000007' }));

    expect(await screen.findByRole('region', { name: 'Order PO-000007' })).not.toHaveTextContent('Supplier');
    expect(screen.queryByRole('region', { name: 'Your actions' })).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Audit evidence' })).not.toBeInTheDocument();
  });
});

describe('states', () => {
  it('shows an empty queue as empty', async () => {
    server('Approver');
    await show();
    expect(await screen.findByText('Nothing is waiting for your decision')).toBeInTheDocument();
  });

  it('shows a failed load as an error with a retry, not as an empty list', async () => {
    server('Requester', { listStatus: 500 });
    await show();
    expect(await screen.findByText('The orders could not be loaded')).toBeInTheDocument();
    expect(screen.queryByText('No orders to show')).not.toBeInTheDocument();
  });

  it('colours a state green only when the server says it is verified', () => {
    for (const [state, tone] of [['Verified', 'green'], ['Recorded', 'green'], ['Missing', 'red'], ['NotVerified', 'red'], ['LedgerUnavailable', 'red'], ['NotApplicable', 'neutral'], ['', 'red']]) {
      const { container, unmount } = render(<EvidenceBadge state={state} />);
      expect(container.firstElementChild).toHaveClass(`badge--tone-${tone}`);
      unmount();
    }
  });

  it('calls only an order that has waited 2 days or more urgent', () => {
    const now = Date.parse('2027-01-10T00:00:00Z');
    expect(waitingDays('PendingApproval', '2027-01-07T00:00:00Z', now)).toBe(3);
    expect(waitingDays('PendingApproval', '2027-01-09T00:00:00Z', now)).toBeNull();
    expect(waitingDays('Approved', '2027-01-01T00:00:00Z', now)).toBeNull();
  });
});
