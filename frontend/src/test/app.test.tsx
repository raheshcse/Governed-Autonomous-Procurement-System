import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import { clarificationRun, INTERNAL, mockApi, proposalRun, stoppedRun } from './fixtures';

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

async function renderApp(options?: Parameters<typeof mockApi>[0], page = 'chat') {
  const api = mockApi(options);
  window.location.hash = `#/${page}`;
  render(<App />);
  await screen.findByRole('button', { name: 'Sign out' }); // Phase 10: the application appears after the session check
  // Wait for the catalogue request to settle so no state update happens after the test body.
  await waitFor(() => expect(screen.queryByText('Loading catalogue…')).not.toBeInTheDocument());
  return api;
}

describe('app shell and industry selector', () => {
  it('shows the product name and all seven industries', async () => {
    await renderApp();
    expect(screen.getAllByText('Governed Autonomous Procurement System').length).toBeGreaterThan(0);
    const select = screen.getByLabelText('Industry');
    const options = within(select).getAllByRole('option').map((o) => o.textContent);
    expect(options).toHaveLength(7);
    expect(options[0]).toBe('General Procurement');
    expect(options[3]).toBe('Manufacturing (not yet configured)');
    expect(select).toHaveValue('general');
  });

  it('calls the API under the same-origin /api path', async () => {
    const { calls } = await renderApp();
    await screen.findByText(/A4 copy paper/);
    expect(calls.sort()).toEqual([
      '/api/assistant/conversations?take=50&skip=0',
      '/api/auth/session',
      '/api/categories',
      '/api/products',
      '/api/suppliers',
    ]);
  });

  it('filters the catalogue by industry and flags industries without data', async () => {
    const user = userEvent.setup();
    await renderApp(undefined, 'catalogue');
    await screen.findByText(/A4 copy paper/);

    await user.selectOptions(screen.getByLabelText('Industry'), 'healthcare');
    expect(await screen.findByText(/Surgical face masks/)).toBeInTheDocument();
    expect(screen.queryByText(/A4 copy paper/)).not.toBeInTheDocument();

    await user.selectOptions(screen.getByLabelText('Industry'), 'manufacturing');
    const notices = await screen.findAllByText(/not yet configured/i);
    expect(notices.length).toBeGreaterThan(0);
    expect(screen.queryByText(/Surgical face masks/)).not.toBeInTheDocument();
  });
});

describe('catalogue states', () => {
  it('shows a clear error and recovers on retry', async () => {
    const user = userEvent.setup();
    await renderApp({ failing: true }, 'catalogue');
    expect(await screen.findByText('The catalogue could not be loaded')).toBeInTheDocument();
    expect(screen.getByText(/Could not reach the catalogue API/)).toBeInTheDocument();

    mockApi();
    await user.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByText(/A4 copy paper/)).toBeInTheDocument();
  });

  it('shows a server error message for an HTTP failure', async () => {
    await renderApp({ status: 500 }, 'catalogue');
    expect(await screen.findByText(/server error \(500\)/)).toBeInTheDocument();
  });

  it('shows an empty state when filters match nothing, and can clear them', async () => {
    const user = userEvent.setup();
    await renderApp(undefined, 'catalogue');
    await screen.findByText(/A4 copy paper/);
    await user.type(screen.getByLabelText('Search products'), 'zzzz');
    expect(screen.getByText('No matching products')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Clear filters' }));
    expect(screen.getByText(/A4 copy paper/)).toBeInTheDocument();
  });

  it('opens product details with labelled attributes and closes with Escape', async () => {
    const user = userEvent.setup();
    await renderApp(undefined, 'catalogue');
    await user.selectOptions(screen.getByLabelText('Industry'), 'healthcare');
    await user.click(await screen.findByRole('button', { name: /Surgical face masks/ }));
    const dialog = screen.getByRole('dialog');
    expect(within(dialog).getByText('PPE type')).toBeInTheDocument();
    expect(within(dialog).getByText('Mask')).toBeInTheDocument();
    expect(within(dialog).getByText(/reorder level 150/)).toBeInTheDocument();
    await user.keyboard('{Escape}');
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
  });
});

async function goOffline(user: ReturnType<typeof userEvent.setup>) {
  await user.click(screen.getByLabelText(/offline demo mode/i));
}

describe('chat workspace (offline demo mode)', () => {
  it('starts in agent mode, and the offline toggle says it is a demonstration', async () => {
    const user = userEvent.setup();
    await renderApp();
    expect(screen.getByText(/^procurement agent\.$/i, { selector: 'strong' })).toBeInTheDocument();
    await goOffline(user);
    expect(screen.getByText(/offline catalogue-only demonstration/i, { selector: 'strong' })).toBeInTheDocument();
  });

  it('disables Send for empty or blank messages', async () => {
    const user = userEvent.setup();
    await renderApp();
    const send = screen.getByRole('button', { name: /send/i });
    expect(send).toBeDisabled();
    await user.type(screen.getByLabelText('Message'), '   ');
    expect(send).toBeDisabled();
    await user.type(screen.getByLabelText('Message'), 'paper');
    expect(send).toBeEnabled();
  });

  it('sends on Enter, adds a new line on Shift+Enter, and shows a labelled catalogue reply', async () => {
    const user = userEvent.setup();
    await renderApp();
    await screen.findByText(/A4 copy paper/);
    await goOffline(user);
    const box = screen.getByLabelText('Message');

    await user.type(box, 'line one{Shift>}{Enter}{/Shift}line two');
    expect(box).toHaveValue('line one\nline two');

    await user.clear(box);
    await user.type(box, 'a4 paper{Enter}');
    expect(box).toHaveValue('');
    const conversation = screen.getByRole('list', { name: 'Conversation' });
    expect(within(conversation).getByText('a4 paper')).toBeInTheDocument();
    expect(await screen.findByText('Searching the loaded catalogue…')).toBeInTheDocument();

    await waitFor(() => expect(within(conversation).getAllByText('Catalogue-only demonstration').length).toBe(1));
    expect(within(conversation).getByText(/No autonomous agent is running/)).toBeInTheDocument();
    expect(within(conversation).getByRole('button', { name: /A4 copy paper/ })).toBeInTheDocument();
  });

  it('asks for confirmation before clearing all saved history', async () => {
    const user = userEvent.setup();
    const api = await renderApp();
    await goOffline(user);
    await user.type(screen.getByLabelText('Message'), 'paper{Enter}');
    await screen.findByText('Catalogue-only demonstration', { selector: 'p' });

    await user.click(screen.getByRole('button', { name: 'Clear Chat History' }));
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(screen.getByRole('list', { name: 'Conversation' })).toBeInTheDocument();
    expect(api.deletes).toHaveLength(0);

    const historyListCalls = () => api.calls.filter((url) => url.startsWith('/api/assistant/conversations?')).length;
    const previousRefreshCount = historyListCalls();
    await user.click(screen.getByRole('button', { name: 'Clear Chat History' }));
    expect(screen.getByRole('alertdialog')).toHaveTextContent(/all conversations and messages saved to your account/i);
    await user.click(screen.getByRole('button', { name: 'Delete all history' }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
    expect(await screen.findByText(/No saved conversations/i)).toBeInTheDocument();
    await waitFor(() => expect(historyListCalls()).toBe(previousRefreshCount + 1));
    expect(api.deletes).toHaveLength(1);
  });
});

describe('chat workspace (procurement agent mode)', () => {
  async function ask(text: string, options?: Parameters<typeof mockApi>[0]) {
    const user = userEvent.setup();
    const api = await renderApp(options);
    await user.selectOptions(screen.getByLabelText('Industry'), 'healthcare');
    await user.type(screen.getByLabelText('Message'), `${text}{Enter}`);
    return { user, api };
  }

  it('sends the request and industry to the backend and shows a loading state', async () => {
    const { api } = await ask('I need 10 boxes of masks', { delayMs: 150 });
    expect(await screen.findByText('The procurement agent is working…')).toBeInTheDocument();
    await screen.findByText('Recommended option');
    expect(api.posts[0]).toEqual(expect.objectContaining({
      message: 'I need 10 boxes of masks',
      industryCode: 'healthcare',
      conversationId: 'conv-1',
      costCentreCode: 'MFG-001',
    }));
    expect((api.posts[0] as { clientMessageId: string }).clientMessageId).toEqual(expect.any(String));
  });

  it('shows a structured proposal, validation checks, warnings and the no-order notice', async () => {
    await ask('I need 10 boxes of masks');
    const conversation = await screen.findByRole('list', { name: 'Conversation' });
    await within(conversation).findByText('Recommended option');
    expect(within(conversation).getAllByText(/Surgical face masks/).length).toBeGreaterThan(0);
    expect(within(conversation).getByText('Total')).toBeInTheDocument();
    expect(within(conversation).getAllByText(/129\.00/).length).toBeGreaterThan(0);
    expect(within(conversation).getByText(/is an approved supplier/)).toBeInTheDocument();
    expect(within(conversation).getByText(/no delivery times/)).toBeInTheDocument();
    expect(within(conversation).getByRole('note', { name: 'Please note' })).toHaveTextContent('No delivery location was given');
    const ready = within(conversation).getByRole('group', { name: 'Your recommendation is ready!' });
    expect(ready).toHaveTextContent('You can submit this request for approval.');
    expect(within(conversation).getByText('Within your available budget.')).toBeInTheDocument();
    expect(within(conversation).getByText('MFG-001 (Manufacturing)')).toBeInTheDocument();
    expect(within(conversation).getByText('Your request will be sent to an authorised approver. Nothing will be ordered until it is approved.')).toBeInTheDocument();
    expect(conversation.innerHTML).not.toMatch(INTERNAL);
    expect(within(conversation).queryByText(/budget check was not applied/)).not.toBeInTheDocument();
    expect(within(conversation).getByText(/No purchase order has been created or submitted/)).toBeInTheDocument();
    expect(within(conversation).getByText('Procurement agent', { selector: 'p' })).toBeInTheDocument();
    expect(within(conversation).queryByText('Catalogue-only demonstration')).not.toBeInTheDocument();
  });

  it.each([
    ['CannotProceed', 'This purchase exceeds your available budget.'],
    ['NotVerified', 'The budget could not be verified.'],
    ['Outdated', 'The price has changed.'],
  ] as const)('never offers to submit a recommendation that is %s, and never says it is within budget', async (state, title) => {
    await ask('I need 10 boxes of masks', { runs: stoppedRun(state, [{ area: 'Budget', title, message: 'Details.' }], ['Contact your manager.']) });
    const result = await screen.findByRole('group', { name: "We couldn't proceed with this recommendation." });
    expect(within(result).getByRole('list', { name: 'Reasons' })).toHaveTextContent(title);
    expect(within(result).getByRole('list', { name: 'Next steps' })).toHaveTextContent('Contact your manager.');
    expect(screen.queryByText('Within your available budget.')).not.toBeInTheDocument();
    expect(screen.queryByText('Best match that passed validation.')).not.toBeInTheDocument(); // what the AI thought before the checks
    expect(screen.queryByRole('button', { name: 'Submit for approval' })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('What is it for?')).not.toBeInTheDocument();
  });

  it('shows every reason together', async () => {
    const reasons = ['The supplier is currently suspended.', 'This purchase exceeds your available budget.', 'Stock availability could not be verified.'].map((title, i) => ({ area: String(i), title, message: '' }));
    await ask('I need 10 boxes of masks', { runs: stoppedRun('CannotProceed', reasons) });
    expect(within(await screen.findByRole('list', { name: 'Reasons' })).getAllByRole('listitem').map((r) => r.textContent?.trim())).toEqual(reasons.map((r) => r.title));
  });

  it('explains why nothing could be recommended', async () => {
    const run = { ...stoppedRun('CannotProceed', [{ area: 'Product', title: 'The product is not available.', message: 'Masks are not available for procurement.' }]), status: 'NoEligibleCandidates' as const, proposal: null, recommendationId: null };
    await ask('I need 10 boxes of masks', { runs: run });
    expect(await screen.findByRole('list', { name: 'Reasons' })).toHaveTextContent('Masks are not available for procurement.');
    expect(screen.queryByText('Recommended option')).not.toBeInTheDocument();
  });

  it('asks for the cost centre only, in the form, when that is all that is missing', async () => {
    await ask('I need 10 boxes of masks', { runs: { ...proposalRun, costCentre: null, outcome: { ...proposalRun.outcome!, state: 'CostCentreNeeded', title: 'One more detail is needed.', message: 'Choose the cost centre that pays, so that its budget can be checked.' } } });
    expect(await screen.findByText(/Choose the cost centre that pays, so that/)).toBeInTheDocument();
    expect(screen.queryByText('Within your available budget.')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Submit for approval' })).toBeInTheDocument();
  });

  it('gets an updated recommendation in the same conversation and keeps the old one', async () => {
    const { user, api } = await ask('I need 10 boxes of masks', { runs: stoppedRun('Outdated', [], [], 'This recommendation needs to be refreshed.') });
    await user.click(await screen.findByRole('button', { name: 'Get an updated recommendation' }));
    await waitFor(() => expect(api.posts).toHaveLength(2));
    expect(api.posts[1]).toEqual(expect.objectContaining({ message: 'Recommend 10 Surgical face masks, 3-ply, box of 50', conversationId: 'conv-1' }));
    expect(screen.getAllByText('The option we found').length).toBeGreaterThan(0); // the first one stays
  });

  it('shows clarification questions and continues the same conversation', async () => {
    const { user, api } = await ask('I need masks', { runs: clarificationRun });
    await screen.findByText('Questions before I search');
    expect(screen.getAllByText(/How many units do you need\?/).length).toBeGreaterThan(0);

    await user.type(screen.getByLabelText('Message'), '10{Enter}');
    await waitFor(() => expect(api.posts).toHaveLength(2));
    expect(api.posts[1]).toEqual(expect.objectContaining({ message: '10', industryCode: 'healthcare', conversationId: 'conv-1', costCentreCode: 'MFG-001' }));
  });

  it('shows the backend error text when the agent is unavailable, never as a demo answer', async () => {
    await ask('I need masks', { runs: { status: 503, detail: 'The procurement assistant is temporarily unavailable.' } });
    expect(await screen.findByRole('alert')).toHaveTextContent('The procurement assistant is temporarily unavailable.');
    expect(screen.getByText('Agent unavailable')).toBeInTheDocument();
    expect(screen.queryByText('Catalogue-only demonstration', { selector: 'p' })).not.toBeInTheDocument();
  });

  it('shows a friendly message for a network failure and for a rejected request', async () => {
    await ask('I need masks', { runs: 'network' });
    expect(await screen.findByRole('alert')).toHaveTextContent('The procurement assistant could not be reached. Your request has not been submitted.');
    expect(screen.getByRole('button', { name: 'Try again' })).toBeInTheDocument();
  });

  it('explains a 400 rejection without raw server text', async () => {
    await ask('I need masks', { runs: { status: 400 } });
    expect(await screen.findByRole('alert')).toHaveTextContent(/not accepted/);
  });

  it('keeps the Clear History confirmation working in agent mode', async () => {
    const { user } = await ask('I need 10 boxes of masks');
    await screen.findByText('Recommended option');
    await user.click(screen.getByRole('button', { name: 'Clear Chat History' }));
    expect(screen.getByRole('alertdialog')).toHaveTextContent(/permanently delete all conversations and messages/i);
    await user.click(screen.getByRole('button', { name: 'Delete all history' }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
  });
});

describe('persistent assistant conversations', () => {
  it('shows an empty history state and a loading state while conversations are fetched', async () => {
    await renderApp({ historyDelayMs: 500 });
    expect(screen.getByText('Loading conversations…')).toBeInTheDocument();
    expect(await screen.findByText(/No saved conversations/i)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Clear Chat History' })).toBeInTheDocument();
  });

  it('reports history API failures', async () => {
    renderApp({ historyStatus: 500 });
    expect(await screen.findByRole('alert')).toHaveTextContent(/could not be loaded/i);
  });

  it('starts a clean new chat without removing or mixing earlier conversations', async () => {
    const user = userEvent.setup();
    const api = await renderApp();

    await user.type(screen.getByLabelText('Message'), 'I need 10 boxes of masks{Enter}');
    await screen.findByText('Recommended option');
    await screen.findByRole('button', { name: /I need 10 boxes of masks/ });

    await user.click(screen.getByRole('button', { name: /new chat/i }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /I need 10 boxes of masks/ })).toBeInTheDocument();

    await user.type(screen.getByLabelText('Message'), 'I need a different item{Enter}');
    await screen.findByText('Recommended option');
    expect(api.posts[1]).toEqual(expect.objectContaining({ conversationId: 'conv-2', message: 'I need a different item' }));
    expect(screen.queryByText('I need 10 boxes of masks', { selector: '.message__text' })).not.toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /I need 10 boxes of masks/ }));
    const conversation = await screen.findByRole('list', { name: 'Conversation' });
    expect(within(conversation).getByText('I need 10 boxes of masks')).toBeInTheDocument();
    expect(within(conversation).queryByText('I need a different item')).not.toBeInTheDocument();
  });

  it('confirms before deleting one chat, preserves other chats, and clears the active chat', async () => {
    const user = userEvent.setup();
    const api = await renderApp();

    await user.type(screen.getByLabelText('Message'), 'first conversation{Enter}');
    await screen.findByText('Recommended option');
    await user.click(screen.getByRole('button', { name: /new chat/i }));
    await user.type(screen.getByLabelText('Message'), 'active conversation{Enter}');
    await screen.findByText('Recommended option');

    await user.click(screen.getAllByRole('button', { name: 'Delete chat' })[1]);
    expect(screen.getByRole('alertdialog', { name: 'Confirm deleting chat' })).toHaveTextContent(/first conversation/i);
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(screen.getAllByRole('button', { name: 'Delete chat' })).toHaveLength(2);
    expect(api.deletes).toHaveLength(0);

    await user.click(screen.getAllByRole('button', { name: 'Delete chat' })[0]);
    await user.click(within(screen.getByRole('alertdialog', { name: 'Confirm deleting chat' })).getByRole('button', { name: 'Delete chat' }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Delete chat' })).toBeInTheDocument();
    await waitFor(() => expect(api.deletes).toContain('/api/assistant/conversations/conv-2'));
  });

  async function twoChats(options?: Parameters<typeof mockApi>[0]) {
    const user = userEvent.setup();
    const api = await renderApp(options);
    await user.type(screen.getByLabelText('Message'), 'first conversation{Enter}');
    await screen.findByText('Recommended option');
    await user.click(screen.getByRole('button', { name: /new chat/i }));
    await user.type(screen.getByLabelText('Message'), 'second conversation{Enter}');
    await screen.findByText('Recommended option');
    await screen.findByRole('button', { name: /^second conversation/ });
    const deleteFirst = async () => {
      await user.click(screen.getAllByRole('button', { name: 'Delete chat' })[1]);
      await user.click(within(screen.getByRole('alertdialog', { name: 'Confirm deleting chat' })).getByRole('button', { name: 'Delete chat' }));
    };
    return { api, deleteFirst };
  }

  it('says so when a reopened message was never answered', async () => {
    const user = userEvent.setup();
    await renderApp({ runs: 'network' });
    await user.type(screen.getByLabelText('Message'), 'interrupted request{Enter}');
    await screen.findByText('Agent unavailable');
    expect(screen.queryByText(/was not answered/)).not.toBeInTheDocument();
    await user.click(within(screen.getByLabelText('Conversation history')).getByRole('button', { name: 'New Chat' }));

    // The second row is the first conversation: the server has the message, but no answer to it.
    await user.click(within(screen.getByRole('list', { name: 'Previous conversations' })).getAllByRole('button', { name: /Updated/ })[1]);

    expect(await screen.findByText(/This message was not answered/)).toBeInTheDocument();
  });

  it('deletes a chat that is not open by its own id and leaves the open chat on screen', async () => {
    const { api, deleteFirst } = await twoChats();
    await deleteFirst();

    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument());
    expect(api.deletes).toEqual(['/api/assistant/conversations/conv-1']);
    expect(screen.queryByRole('button', { name: /^first conversation/ })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^second conversation/ })).toBeInTheDocument();
    expect(within(screen.getByRole('list', { name: 'Conversation' })).getByText('second conversation')).toBeInTheDocument();
  });

  it('removes a chat from the list when it was already deleted in another tab', async () => {
    const { api, deleteFirst } = await twoChats();
    await fetch('/api/assistant/conversations/conv-1', { method: 'DELETE' }); // the other tab
    await deleteFirst();

    await waitFor(() => expect(screen.queryByRole('button', { name: /^first conversation/ })).not.toBeInTheDocument());
    expect(api.deletes).toHaveLength(2);
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: /^second conversation/ })).toBeInTheDocument();
  });

  it.each([404, 405, 500])('keeps the chat and shows an error when the delete fails with %i and the chat still exists', async (deleteStatus) => {
    const { deleteFirst } = await twoChats({ deleteStatus });
    await deleteFirst();

    expect(await screen.findByRole('alert')).toHaveTextContent(/not found|could not be completed/i);
    expect(screen.getByRole('button', { name: /^first conversation/ })).toBeInTheDocument();
    expect(screen.getByRole('alertdialog', { name: 'Confirm deleting chat' })).toBeInTheDocument();
  });
});
