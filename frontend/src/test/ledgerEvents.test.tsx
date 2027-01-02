import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { LedgerEventsPage } from '../components/audit/LedgerEventsPage';

const event = (sequence: number, evidenceState: 'Verified' | 'Altered' | 'Unconfirmed' = 'Verified') => ({
  sequence,
  entryId: `entry-${sequence}`,
  eventId: `00000000-0000-0000-0000-${String(sequence).padStart(12, '0')}`,
  orderNumber: 'PO-000001',
  orderId: 41,
  eventType: 'OrderSubmitted',
  occurredAtUtc: '2026-12-28T00:00:00Z',
  evidenceState,
  outcome: evidenceState === 'Verified' ? 'Recorded' : null,
  reasonCode: null,
  actor: evidenceState === 'Verified' ? 'Requester' : null,
  governanceDecisionId: null,
});

const summary = {
  ledgerEvents: 12, verified: 10, altered: 1, unconfirmed: 1, unavailable: 0, relatedOrders: 3, unavailableEvents: [],
  eventTypes: ['OrderApproved', 'OrderSubmitted'], outcomes: ['Approved', 'Recorded'], actors: ['Approver', 'Requester', 'System'],
};

const pageOf = (over: object = {}) => ({
  ledgerState: 'Verified', verificationProblem: null, events: [event(8)], nextBeforeSequence: null, nextAfterSequence: null, matchingEvents: 1, summary, ...over,
});

const check = { state: 'Verified', keyId: 'k'.repeat(64), algorithm: 'ECDSA P-256 with SHA-256', signs: 'the last entry' };
const detailOf = (over: object = {}) => ({
  ledgerState: 'Verified', verificationProblem: null, event: event(8),
  recorded: { eventType: 'OrderSubmitted', outcome: 'Recorded', reasonCode: null, actorRole: 'Requester', occurredAt: '2026-12-28T00:00:00Z' },
  information: { actor: 'requester@example.test', actorType: 'Human', actorRole: 'Requester', category: 'HumanAction', summary: 'Submitted for governance review.', correlationId: 'c1', orderVersion: 1 },
  integrity: {
    hashChain: 'Verified', recordHash: 'a'.repeat(64), currentRecordHash: 'a'.repeat(64), differences: [], entryHash: 'b'.repeat(64), previousEntryHash: 'c'.repeat(64), snapshotHash: null,
    entrySignature: 'NotSigned', checkpoint: check, checkpointSequence: 11, coveredByCheckpoint: true, decision: null, limits: 'It cannot show a change by somebody who controls the server.',
  },
  governance: {
    decisionId: 'd1', register: 'Recorded', outcome: 'Allowed', outcomeMatchesRegister: true, specificationName: 'Procurement Governance Specification', specificationVersion: '1.0.0',
    policyConfigurationHash: null, evaluatedAtUtc: '2026-12-28T00:00:00Z', ledgerPersistence: 'NotAttempted', stage: 'submission', conditionsEvidence: 'Verified',
    conditions: [{ code: 'PRE-01', passed: true, outcome: 'Allowed', findings: [], gamma: 18.43, requiredGamma: 1.1 }],
  },
  ...over,
});

function serve(answer: (url: string) => object) {
  const calls: string[] = [];
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    calls.push(String(input));
    return new Response(JSON.stringify(answer(String(input))), { status: 200 });
  }));
  return calls;
}

const isDetail = (url: string) => /ledger-events\/\d+$/.test(url);

afterEach(() => vi.unstubAllGlobals());

describe('LedgerEventsPage', () => {
  it('loads a verified page, applies filters and follows the sequence cursor', async () => {
    const calls = serve((url) => url.includes('before=8') ? pageOf({ events: [event(4, 'Unconfirmed')] }) : pageOf({ nextBeforeSequence: 8 }));
    const user = userEvent.setup();
    render(<LedgerEventsPage />);

    expect(await screen.findByText('Ledger:', { exact: false })).toBeInTheDocument();
    expect(screen.getAllByText('Verified').length).toBeGreaterThan(0);
    await user.click(screen.getByRole('button', { name: 'Show older events' }));
    expect(await within(screen.getByRole('table')).findByText('Unconfirmed')).toBeInTheDocument();
    expect(calls.some((url) => url.includes('before=8'))).toBe(true);

    await user.selectOptions(screen.getByLabelText('Event type'), 'OrderSubmitted');
    await user.type(screen.getByLabelText('Order number'), 'PO-000001');
    await user.click(screen.getByRole('button', { name: 'Apply filters' }));
    await waitFor(() => expect(calls.some((url) => url.includes('orderNumber=PO-000001') && url.includes('eventType=OrderSubmitted'))).toBe(true));
  });

  it('sends every other filter and the order of events to the server', async () => {
    const calls = serve((url) => url.includes('after=8') ? pageOf({ events: [event(9)] }) : pageOf({ nextAfterSequence: url.includes('sort=oldest') ? 8 : null }));
    const user = userEvent.setup();
    render(<LedgerEventsPage />);
    await screen.findByRole('table');

    await user.selectOptions(screen.getByLabelText('Actor'), 'Approver');
    await user.selectOptions(screen.getByLabelText('Outcome'), 'Approved');
    await user.selectOptions(screen.getByLabelText('Evidence'), 'Altered');
    await user.type(screen.getByLabelText('From'), '2026-12-01');
    await user.type(screen.getByLabelText('To'), '2026-12-28');
    await user.selectOptions(screen.getByLabelText('Order of events'), 'oldest');
    await user.click(screen.getByRole('button', { name: 'Apply filters' }));

    await waitFor(() => expect(calls).toHaveLength(2));
    const sent = new URL(calls[1], 'http://localhost').searchParams;
    expect(Object.fromEntries(sent)).toEqual({
      take: '50', sort: 'oldest', actor: 'Approver', outcome: 'Approved', evidence: 'Altered',
      from: new Date(2026, 11, 1).toISOString(), to: new Date(2026, 11, 29).toISOString(), // the whole last day
    });
    await user.click(await screen.findByRole('button', { name: 'Show newer events' }));
    await waitFor(() => expect(calls[2]).toContain('after=8'));
  });

  it('shows the counts of the server and says unknown for what could not be established', async () => {
    serve(() => pageOf());
    const { unmount } = render(<LedgerEventsPage />);
    const tile = (name: string) => within(screen.getByRole('region', { name: 'Overview' })).getByText(name).parentElement;
    await screen.findByRole('region', { name: 'Overview' });
    expect(tile('Ledger events')).toHaveTextContent('12');
    expect(tile('Altered')).toHaveTextContent('1');
    unmount();

    serve(() => pageOf({ ledgerState: 'Altered', verificationProblem: 'LEDGER_INVALID', events: [], matchingEvents: null, summary: { ...summary, ledgerEvents: null, verified: null, altered: null, unconfirmed: null, unavailable: 12 } }));
    render(<LedgerEventsPage />);
    await screen.findByText('Ledger verification found altered evidence');
    expect(tile('Verified')).toHaveTextContent('Unknown');
    expect(tile('Unavailable')).toHaveTextContent('12');
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });

  it('opens one event with its integrity and governance and leads to the order', async () => {
    const open = vi.fn();
    serve((url) => isDetail(url) ? detailOf() : pageOf());
    const user = userEvent.setup();
    render(<LedgerEventsPage onOpenOrder={open} />);

    await user.click(await screen.findByRole('button', { name: 'Inspect event 8' }));

    const panel = await screen.findByRole('region', { name: 'Ledger event 8' });
    expect(await within(panel).findByText('requester@example.test (Requester)')).toBeInTheDocument();
    expect(panel).toHaveTextContent('None. Single entries are not signed.');
    expect(panel).toHaveTextContent('Procurement Governance Specification, version 1.0.0');
    expect(panel).toHaveTextContent('Gamma 18.43 (must be greater than 1.10)');
    expect(panel).toHaveTextContent('cannot show a change by somebody who controls the server');
    await user.click(within(panel).getByRole('button', { name: 'Open order PO-000001' }));
    expect(open).toHaveBeenCalledWith(41);
    await user.click(within(panel).getByRole('button', { name: 'Close' }));
    expect(screen.queryByRole('region', { name: 'Ledger event 8' })).not.toBeInTheDocument();
  });

  it('shows a blocked request that has no order, with its rule, product and supplier', async () => {
    const requestId = `REQ-${'1a2b3c4d'.repeat(4)}`;
    const blocked = { ...event(3), eventType: 'RecommendationBlocked', outcome: 'Blocked', reasonCode: 'INV-01', actor: 'System', orderNumber: null, orderId: null, requestId, governanceDecisionId: 'd9' };
    const detail = detailOf({ event: blocked, recorded: { eventType: 'RecommendationBlocked', outcome: 'Blocked', reasonCode: 'INV-01', actorRole: null, occurredAt: '2026-12-30T00:00:00Z' } });
    detail.information = {
      ...detail.information, actor: 'system', actorRole: null,
      subject: {
        requestId, department: 'Manufacturing', costCentreCode: 'MFG-001', sku: 'CLN-MOPHEAD', productName: 'Microfibre mop head', supplierName: 'Northland Cleaning Co', supplierStatus: 'Suspended',
        quantity: 2, totalCents: 3000, currency: 'NZD',
      },
    } as never;
    detail.governance = {
      ...detail.governance, outcome: 'Denied', stage: 'recommendation', conditions: [{ code: 'INV-01', passed: false, outcome: 'Denied', findings: ['Supplier 7 is Suspended.'], gamma: null, requiredGamma: null }],
    } as never;
    const calls = serve((url) => isDetail(url) ? detail : pageOf({ events: [blocked, event(2)], summary: { ...summary, eventTypes: ['OrderSubmitted', 'RecommendationBlocked'] } }));
    const user = userEvent.setup();
    render(<LedgerEventsPage onOpenOrder={vi.fn()} />);

    const row = (await screen.findByText('REQ-1a2b3c4d')).closest('tr')!;
    expect(row).toHaveTextContent('Recommendation blocked');
    expect(row).toHaveTextContent('INV-01');
    expect(within(row).getByText('Blocked')).toHaveClass('badge--tone-red');
    expect(within(row).getByText('Verified')).toBeInTheDocument(); // the refusal is bad news, its evidence is not

    await user.selectOptions(screen.getByLabelText('Event type'), screen.getByRole('option', { name: 'Recommendation blocked' }));
    await user.type(screen.getByLabelText('Order number'), 'REQ-1a2b3c4d');
    await user.click(screen.getByRole('button', { name: 'Apply filters' }));
    await waitFor(() => expect(calls.some((url) => url.includes('orderNumber=REQ-1a2b3c4d') && url.includes('eventType=RecommendationBlocked'))).toBe(true));

    await user.click(await screen.findByRole('button', { name: 'Inspect event 3' }));
    const panel = await screen.findByRole('region', { name: 'Ledger event 3' });
    await within(panel).findByText(requestId);
    expect(panel).toHaveTextContent('No order was made from this request.');
    expect(panel).toHaveTextContent('Microfibre mop head (CLN-MOPHEAD), quantity 2');
    expect(panel).toHaveTextContent('Northland Cleaning Co (Suspended at the time)');
    expect(panel).toHaveTextContent('INV-01 Supplier eligibility: Failed. Supplier 7 is Suspended.');
    expect(within(panel).queryByRole('button', { name: /Open order/ })).not.toBeInTheDocument();
  });

  it('warns about an altered event and never offers a way to change it', async () => {
    const altered = detailOf({ event: event(8, 'Altered'), governance: null });
    altered.integrity = { ...altered.integrity, differences: ['outcome'], currentRecordHash: 'f'.repeat(64) } as never;
    serve((url) => isDetail(url) ? altered : pageOf({ events: [event(8, 'Altered')] }));
    const user = userEvent.setup();
    render(<LedgerEventsPage />);
    await user.click(await screen.findByRole('button', { name: 'Inspect event 8' }));

    const panel = await screen.findByRole('region', { name: 'Ledger event 8' });
    expect(await within(panel).findByRole('alert')).toHaveTextContent('Different from the ledger entry: outcome.');
    expect(panel).toHaveTextContent('Do not rely on the stored text');
    expect(screen.queryByRole('button', { name: /repair|delete|edit|approve/i })).not.toBeInTheDocument();
  });

  it('shows nothing about an event when the ledger does not verify', async () => {
    serve((url) => isDetail(url) ? { ledgerState: 'Unavailable', verificationProblem: 'LEDGER_BUSY', event: null, recorded: null, information: null, integrity: null, governance: null } : pageOf());
    const user = userEvent.setup();
    render(<LedgerEventsPage />);
    await user.click(await screen.findByRole('button', { name: 'Inspect event 8' }));

    expect(await screen.findByText(/nothing is shown about this event/)).toBeInTheDocument();
    expect(screen.getByText('LEDGER_BUSY')).toBeInTheDocument();
  });

  it('clearly reports unavailable verification instead of presenting events as verified', async () => {
    serve(() => pageOf({ ledgerState: 'Unavailable', verificationProblem: 'LEDGER_MISSING', events: [], matchingEvents: null, summary: null }));
    render(<LedgerEventsPage />);

    expect(await screen.findByText('Ledger evidence is unavailable')).toBeInTheDocument();
    expect(screen.getByText('LEDGER_MISSING')).toBeInTheDocument();
    expect(screen.queryByRole('table')).not.toBeInTheDocument();
  });
});
