import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import type { ProcurementRunResponse, SubmittedOrder } from '../api/types';
import { RunResponseCard } from '../components/chat/RunResponseCard';
import { proposalRun, requesterSession } from './fixtures';

const cleared: ProcurementRunResponse = proposalRun;
const order: SubmittedOrder = { id: 2, orderNumber: 'PO-000002', status: 'PendingApproval', submittedAtUtc: '2026-12-29T04:44:38Z' };

/** A small server with one saved chat. As the real one, it keeps one order for the recommendation, whatever the page sends. */
function server(message: ProcurementRunResponse = cleared) {
  const state = { orders: 0, posts: [] as { recommendationId: string; purpose: string }[] };
  const conversation = { id: 'conv-1', title: 'Recommend 2 business laptops', industryCode: 'general', createdAtUtc: '2026-12-29T04:42:53Z', lastUpdatedAtUtc: '2026-12-29T04:43:09Z', messageCount: 2 };
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const path = String(input);
    const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });
    if (path === '/api/auth/session') return json(requesterSession);
    if (path === '/api/orders' && init?.method === 'POST') {
      state.posts.push(JSON.parse(String(init.body)));
      const alreadySubmitted = state.orders > 0;
      state.orders = 1;
      return json({ summary: { id: 2, orderNumber: 'PO-000002', status: 'PendingApproval', submittedAtUtc: order.submittedAtUtc }, alreadySubmitted });
    }
    if (path.startsWith('/api/assistant/conversations?')) return json({ conversations: [conversation], hasMore: false, nextSkip: 1 });
    if (path.startsWith('/api/assistant/conversations/conv-1')) {
      const saved = { createdAtUtc: conversation.lastUpdatedAtUtc, costCentreCode: 'MFG-001', matchedProductIds: null };
      return json({
        conversation, hasMore: false, nextBeforeMessageId: null,
        messages: [
          { ...saved, id: 1, role: 'User', content: 'Recommend 2 business laptops', source: null, run: null },
          { ...saved, id: 2, role: 'Assistant', content: message.message, source: 'agent', run: state.orders > 0 ? { ...message, submittedOrder: order, purchaseOrderCreated: true } : message },
        ],
      });
    }
    return json([]);
  }));
  return state;
}

const openChat = async () => {
  window.location.hash = '#/chat';
  render(<App />);
  await userEvent.click(await screen.findByRole('button', { name: /^Recommend 2 business laptops/ }));
  return within(await screen.findByRole('list', { name: 'Conversation' }));
};

const submit = async () => {
  await userEvent.type(screen.getByLabelText('What is it for?'), 'Laptop equipment');
  await userEvent.click(screen.getByRole('button', { name: 'Submit for approval' }));
};

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

describe('a recommendation that was submitted', () => {
  it('stays submitted after a refresh and cannot be submitted again', async () => {
    const state = server();
    await openChat();
    await submit();
    expect(await screen.findByRole('link', { name: 'PO-000002' })).toBeInTheDocument();
    expect(screen.queryByText(/No purchase order has been created/)).not.toBeInTheDocument();

    cleanup(); // the page is loaded again: nothing is left in the browser
    const chat = await openChat();

    expect(chat.getByRole('link', { name: 'PO-000002' })).toHaveAttribute('href', '#/orders/2');
    expect(chat.getAllByText('Waiting for approval').length).toBeGreaterThan(0);
    expect(chat.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument();
    expect(chat.queryByLabelText('What is it for?')).not.toBeInTheDocument();
    expect(chat.queryByText(/no purchase order (has been|was) created/i)).not.toBeInTheDocument();
    expect(chat.getByText(/One recommendation can become one order only/)).toBeInTheDocument();
    expect(state.posts).toHaveLength(1);
  });

  it('says so when it was already submitted somewhere else, for example in another tab', async () => {
    const state = server();
    await openChat();
    state.orders = 1; // the other tab was faster
    await submit();

    expect(await screen.findByText(/already submitted, so no second order was made/)).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'PO-000002' })).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument());
  });

  it.each([
    ['PendingApproval', 'Waiting for approval', 'Your request has been submitted successfully.'],
    ['Rejected', 'Rejected', 'Your request was submitted.'],
    ['Approved', 'Approved', 'Your request was submitted.'],
    ['GovernanceDenied', 'Could not proceed', 'It was not sent to an approver and nothing was ordered.'],
    ['GovernancePending', 'Checks not finished', 'it is not with an approver yet'],
  ] as const)('shows the status %s of its order in business words, with a link and without a form', (status, text, sentence) => {
    const { container } = render(<RunResponseCard run={{ ...cleared, submittedOrder: { ...order, status } }} costCentreCode="MFG-001" />);
    expect(screen.getByRole('status')).toHaveTextContent(text);
    expect(screen.getByRole('status')).toHaveTextContent(sentence);
    expect(screen.getByRole('link', { name: 'PO-000002' })).toHaveAttribute('href', '#/orders/2');
    expect(screen.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument();
    expect(screen.queryByText('Your recommendation is ready!')).not.toBeInTheDocument();
    expect(container.innerHTML).not.toMatch(/governance/i);
    if (status !== 'PendingApproval') expect(screen.queryByText(/successfully|now with an authorised approver/)).not.toBeInTheDocument();
  });

  it('offers a refresh and no form when the server finds the recommendation out of date', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ code: 'RECOMMENDATION_STALE', detail: 'This recommendation needs to be refreshed.' }), { status: 409 })));
    const asked: string[] = [];
    render(<RunResponseCard run={cleared} costCentreCode="MFG-001" onAsk={(text) => asked.push(text)} />);
    await submit();
    expect(await screen.findByRole('group', { name: 'This recommendation needs to be refreshed.' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Get an updated recommendation' }));
    expect(asked).toEqual(['Recommend 10 Surgical face masks, 3-ply, box of 50']);
  });

  it('shows the reasons when the checks stop the request at submission', async () => {
    const progress = { title: 'This request could not proceed.', message: 'It is closed.', reasons: [{ area: 'Stock', title: 'The product is out of stock.', message: 'You requested 10 units, but none is available.' }], nextSteps: [], wasSentForApproval: false };
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ summary: { id: 2, orderNumber: 'PO-000002', status: 'GovernanceDenied', submittedAtUtc: null }, progress, alreadySubmitted: false }), { status: 200 })));
    render(<RunResponseCard run={cleared} costCentreCode="MFG-001" />);
    await submit();
    expect(await screen.findByRole('list', { name: 'Reasons' })).toHaveTextContent('The product is out of stock.');
    expect(screen.queryByText(/submitted successfully/)).not.toBeInTheDocument();
  });

  it('keeps the form for a recommendation that has no order', () => {
    render(<RunResponseCard run={cleared} costCentreCode="MFG-001" />);
    expect(screen.getByRole('button', { name: 'Submit for approval' })).toBeDisabled();
    expect(screen.getByText(/No purchase order has been created or submitted/)).toBeInTheDocument();
  });
});

it('shows an answer to a question without questions, form or stages', () => {
  render(<RunResponseCard run={{ ...proposalRun, status: 'Answered', proposal: null, outcome: null, costCentre: null, recommendationId: null, warnings: [], notice: 'This is an explanation only.' }} />);
  expect(screen.getByText('This is an explanation only.')).toBeInTheDocument();
  expect(screen.queryByText('Questions before I search')).not.toBeInTheDocument();
  expect(screen.queryByRole('button')).not.toBeInTheDocument();
  expect(screen.queryByRole('list')).not.toBeInTheDocument();
});
