import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import { clarificationRun, mockApi } from './fixtures';

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

async function renderApp(options?: Parameters<typeof mockApi>[0]) {
  const api = mockApi(options);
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
    expect(calls.sort()).toEqual(['/api/auth/session', '/api/categories', '/api/products', '/api/suppliers']);
  });

  it('filters the catalogue by industry and flags industries without data', async () => {
    const user = userEvent.setup();
    await renderApp();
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
    await renderApp({ failing: true });
    expect(await screen.findByText('The catalogue could not be loaded')).toBeInTheDocument();
    expect(screen.getByText(/Could not reach the catalogue API/)).toBeInTheDocument();

    mockApi();
    await user.click(screen.getByRole('button', { name: /try again/i }));
    expect(await screen.findByText(/A4 copy paper/)).toBeInTheDocument();
  });

  it('shows a server error message for an HTTP failure', async () => {
    await renderApp({ status: 500 });
    expect(await screen.findByText(/server error \(500\)/)).toBeInTheDocument();
  });

  it('shows an empty state when filters match nothing, and can clear them', async () => {
    const user = userEvent.setup();
    await renderApp();
    await screen.findByText(/A4 copy paper/);
    await user.type(screen.getByLabelText('Search products'), 'zzzz');
    expect(screen.getByText('No matching products')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Clear filters' }));
    expect(screen.getByText(/A4 copy paper/)).toBeInTheDocument();
  });

  it('opens product details with labelled attributes and closes with Escape', async () => {
    const user = userEvent.setup();
    await renderApp();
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
    expect(screen.getByText(/procurement agent \(phase 5\)/i, { selector: 'strong' })).toBeInTheDocument();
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

  it('asks for confirmation before clearing the conversation', async () => {
    const user = userEvent.setup();
    await renderApp();
    await goOffline(user);
    await user.type(screen.getByLabelText('Message'), 'paper{Enter}');
    await screen.findByText('Catalogue-only demonstration', { selector: 'p' });

    await user.click(screen.getByRole('button', { name: /clear conversation/i }));
    await user.click(screen.getByRole('button', { name: 'Cancel' }));
    expect(screen.getByRole('list', { name: 'Conversation' })).toBeInTheDocument();

    await user.click(screen.getByRole('button', { name: /clear conversation/i }));
    await user.click(screen.getByRole('button', { name: 'Clear' }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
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
    expect(api.posts[0]).toEqual({ message: 'I need 10 boxes of masks', industryCode: 'healthcare' });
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
    expect(within(conversation).getByRole('note', { name: 'Validation warnings' })).toHaveTextContent('No budget was given');
    expect(within(conversation).getByText(/No purchase order has been created or submitted/)).toBeInTheDocument();
    expect(within(conversation).getByText('Procurement agent', { selector: 'p' })).toBeInTheDocument();
    expect(within(conversation).queryByText('Catalogue-only demonstration')).not.toBeInTheDocument();
  });

  it('shows clarification questions and continues the same conversation', async () => {
    const { user, api } = await ask('I need masks', { runs: clarificationRun });
    await screen.findByText('Questions before I search');
    expect(screen.getAllByText(/How many units do you need\?/).length).toBeGreaterThan(0);

    await user.type(screen.getByLabelText('Message'), '10{Enter}');
    await waitFor(() => expect(api.posts).toHaveLength(2));
    expect(api.posts[1]).toEqual({ message: '10', industryCode: 'healthcare', conversationId: 'conv-1' });
  });

  it('shows the backend error text when the agent is unavailable, never as a demo answer', async () => {
    await ask('I need masks', { runs: { status: 503, detail: 'The OpenAI API key is not configured.' } });
    expect(await screen.findByRole('alert')).toHaveTextContent('The OpenAI API key is not configured.');
    expect(screen.getByText('Agent unavailable')).toBeInTheDocument();
    expect(screen.queryByText('Catalogue-only demonstration', { selector: 'p' })).not.toBeInTheDocument();
  });

  it('shows a friendly message for a network failure and for a rejected request', async () => {
    await ask('I need masks', { runs: 'network' });
    expect(await screen.findByRole('alert')).toHaveTextContent(/Could not reach the API/);
  });

  it('explains a 400 rejection without raw server text', async () => {
    await ask('I need masks', { runs: { status: 400 } });
    expect(await screen.findByRole('alert')).toHaveTextContent(/not accepted/);
  });

  it('keeps the clear-conversation confirmation working in agent mode', async () => {
    const { user } = await ask('I need 10 boxes of masks');
    await screen.findByText('Recommended option');
    await user.click(screen.getByRole('button', { name: /clear conversation/i }));
    await user.click(screen.getByRole('button', { name: 'Clear' }));
    expect(screen.queryByRole('list', { name: 'Conversation' })).not.toBeInTheDocument();
  });
});
