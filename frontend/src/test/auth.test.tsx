import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import type { Role, Session, Stage } from '../auth/types';
import { routeFromHash, viewsFor } from '../auth/views';
import { categories, products, suppliers } from './fixtures';

const user = (role: Role, over: Partial<NonNullable<Session['user']>> = {}): Session => ({
  stage: 'Full',
  csrfToken: `csrf-${role}`,
  user: { id: `id-${role}`, email: `${role.toLowerCase()}@example.test`, role, scopes: [], ...over },
});
const at = (stage: Stage, csrfToken = `csrf-${stage}`): Session => ({ stage, user: null, csrfToken });

type Answer = { status?: number; body?: unknown } | undefined;

// Nothing here is a real password: the values are made up on every run.
const [typed, chosen] = [`t-${crypto.randomUUID()}`, `n-${crypto.randomUUID()}`];

/** A fake server. Each test says what the interesting addresses answer; everything is recorded. */
function server(start: Session, answers: (method: string, path: string, body: Record<string, unknown>) => Answer = () => undefined) {
  const requests: { method: string; path: string; body: Record<string, unknown>; csrf: string | null }[] = [];
  let session = start;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input);
      const method = init?.method ?? 'GET';
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      requests.push({ method, path, body, csrf: new Headers(init?.headers).get('X-CSRF-Token') });
      const special = answers(method, path, body);
      if (special) return new Response(special.status === 204 ? null : JSON.stringify(special.body ?? {}), { status: special.status ?? 200 });
      if (path === '/api/auth/session') return new Response(JSON.stringify(session), { status: 200 });
      const lists: Record<string, unknown> = { '/api/products': products, '/api/categories': categories, '/api/suppliers': suppliers };
      return new Response(JSON.stringify(lists[path] ?? []), { status: path in lists ? 200 : 404 });
    }),
  );
  return { requests, becomes: (s: Session) => (session = s) };
}

const problem = (status: number, code: string, detail: string): Answer => ({ status, body: { code, detail } });
const signIn = async (email = 'a@example.test', password = typed) => {
  await userEvent.type(await screen.findByLabelText('Email address'), email);
  await userEvent.type(screen.getByLabelText('Password'), password);
  await userEvent.click(screen.getByRole('button', { name: 'Sign in' }));
};
const navigation = () => within(screen.getByRole('navigation', { name: 'Workspace views' })).getAllByRole('button').map((b) => b.textContent?.trim());

afterEach(() => {
  vi.unstubAllGlobals();
  window.location.hash = '';
});

describe('before the sign-in', () => {
  it('shows only the sign-in form and asks the server for nothing else', async () => {
    window.location.hash = '#/accounts';
    const api = server(at('SignedOut'));
    render(<App />);
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(screen.queryByRole('navigation')).not.toBeInTheDocument();
    expect(api.requests.map((r) => r.path)).toEqual(['/api/auth/session']);
  });

  it('sends the sign-in with the CSRF token and then opens the application', async () => {
    const api = server(at('SignedOut', 'first-token'), (_, path) => (path === '/api/auth/login' ? { body: user('Requester') } : undefined));
    render(<App />);
    await signIn('requester@example.test', typed);
    expect(await screen.findByRole('button', { name: 'Sign out' })).toBeInTheDocument();
    const login = api.requests.find((r) => r.path === '/api/auth/login')!;
    expect(login).toMatchObject({ method: 'POST', csrf: 'first-token', body: { email: 'requester@example.test', password: typed } });
    expect(localStorage.length + sessionStorage.length).toBe(0);
  });

  it('shows the refusal, empties the password field and stays signed out', async () => {
    server(at('SignedOut'), (_, path) => (path === '/api/auth/login' ? problem(401, 'SIGN_IN_FAILED', 'The email address or password is not correct, or the account cannot be used.') : undefined));
    render(<App />);
    await signIn();
    expect(await screen.findByRole('alert')).toHaveTextContent('not correct');
    expect(screen.getByLabelText('Password')).toHaveValue('');
    expect(screen.queryByText(/session has ended/)).not.toBeInTheDocument();
  });

  it('explains a rate limit and never shows a server error text', async () => {
    let status = 429;
    server(at('SignedOut'), (_, path) => (path === '/api/auth/login' ? { status, body: { detail: 'stack trace at Foo.Bar' } } : undefined));
    render(<App />);
    await signIn();
    expect(await screen.findByRole('alert')).toHaveTextContent('Too many attempts');
    status = 500;
    await userEvent.type(screen.getByLabelText('Password'), 'x');
    await userEvent.click(screen.getByRole('button', { name: 'Sign in' }));
    await waitFor(() => expect(screen.getByRole('alert')).toHaveTextContent('could not be completed'));
    expect(screen.queryByText(/stack trace/)).not.toBeInTheDocument();
  });

  it('does not open anything when the server cannot be asked', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => Promise.reject(new TypeError('down'))));
    render(<App />);
    expect(await screen.findByRole('alert')).toHaveTextContent('could not be checked');
    expect(screen.queryByRole('button', { name: 'Sign out' })).not.toBeInTheDocument();
  });
});

describe('the steps between password and application', () => {
  it.each<Role>(['Administrator', 'Requester', 'Approver', 'Auditor'])('opens the application for the %s straight after email and password', async (role) => {
    const api = server(at('SignedOut'), (_, path) => (path === '/api/auth/login' ? { body: user(role) } : undefined));
    render(<App />);
    await signIn(`${role.toLowerCase()}@example.test`, typed);
    expect(await screen.findByRole('button', { name: 'Sign out' })).toBeInTheDocument();
    expect(screen.queryByText(/second factor|authenticator|recovery code/i)).not.toBeInTheDocument();
    expect(api.requests.filter((r) => r.method === 'POST').map((r) => r.path)).toEqual(['/api/auth/login']);
  });

  it('offers no second factor under "My account"', async () => {
    window.location.hash = '#/account';
    server(user('Administrator'));
    render(<App />);
    expect(await screen.findByRole('heading', { name: 'My account' })).toBeInTheDocument();
    expect(screen.queryByText(/second factor|authenticator|recovery code/i)).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Start' })).not.toBeInTheDocument();
  });

  it('makes the person choose a new password, typed twice', async () => {
    const api = server(at('PasswordChangeRequired'), (_, path) => (path === '/api/auth/password' ? { body: user('Requester') } : undefined));
    render(<App />);
    await userEvent.type(await screen.findByLabelText('Current password'), 'old-one');
    await userEvent.type(screen.getByLabelText('New password'), chosen);
    await userEvent.type(screen.getByLabelText('New password again'), 'different');
    await userEvent.click(screen.getByRole('button', { name: 'Change password' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('different');
    expect(api.requests.some((r) => r.path === '/api/auth/password')).toBe(false);
    await userEvent.clear(screen.getByLabelText('New password again'));
    await userEvent.type(screen.getByLabelText('New password again'), chosen);
    await userEvent.click(screen.getByRole('button', { name: 'Change password' }));
    expect(await screen.findByRole('button', { name: 'Sign out' })).toBeInTheDocument();
  });
});

describe('signed in', () => {
  it.each<[Role, string[]]>([
    ['Administrator', ['Overview', 'Orders', 'Accounts', 'Governance Centre', 'My account']],
    ['Requester', ['Overview', 'Assistant', 'Orders', 'Catalogue', 'My account']],
    ['Approver', ['Overview', 'Orders', 'Catalogue', 'My account']],
    ['Auditor', ['Overview', 'Orders', 'Catalogue', 'Governance Centre', 'Ledger events', 'Security events', 'Compliance report', 'My account']],
  ])('shows the %s only the pages of that role', async (role, pages) => {
    server(user(role));
    render(<App />);
    await screen.findByRole('button', { name: 'Sign out' });
    expect(navigation()).toEqual(pages);
    expect(screen.getByRole('heading', { level: 1, name: 'Overview' })).toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Ask the assistant' }) !== null).toBe(role === 'Requester');
  });

  it('refuses a page of another role without asking for its data, and says when a page does not exist', async () => {
    window.location.hash = '#/accounts';
    const api = server(user('Requester'));
    render(<App />);
    expect(await screen.findByText('You are not allowed to see this page')).toBeInTheDocument();
    expect(api.requests.map((r) => r.path)).toEqual(['/api/auth/session']);
    act(() => {
      window.location.hash = '#/nothing';
      window.dispatchEvent(new HashChangeEvent('hashchange'));
    });
    expect(await screen.findByText('There is no such page')).toBeInTheDocument();
  });

  it('does not request Ledger Events for an unauthorized direct URL', async () => {
    window.location.hash = '#/ledger-events';
    const api = server(user('Requester'));
    render(<App />);
    expect(await screen.findByText('You are not allowed to see this page')).toBeInTheDocument();
    expect(api.requests.map((r) => r.path)).toEqual(['/api/auth/session']);
  });

  it('signs out with the token of the session and goes back to the sign-in form', async () => {
    const api = server(user('Auditor'), (_, path) => (path === '/api/auth/logout' ? { body: at('SignedOut') } : undefined));
    render(<App />);
    await userEvent.click(await screen.findByRole('button', { name: 'Sign out' }));
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(api.requests.find((r) => r.path === '/api/auth/logout')!.csrf).toBe('csrf-Auditor');
    expect(screen.queryByText('auditor@example.test')).not.toBeInTheDocument();
  });

  it('says so when the sign-out did not reach the server', async () => {
    window.location.hash = '#/account';
    server(user('Auditor'), (_, path) => (path === '/api/auth/logout' ? { status: 500 } : undefined));
    render(<App />);
    await userEvent.click(await screen.findByRole('button', { name: 'Sign out' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('still signed in');
  });

  it('returns to the sign-in form as soon as any request finds the session ended', async () => {
    let over = false;
    const api = server(user('Auditor'), (_, path) => (over && path.startsWith('/api/audit/') ? problem(401, 'SIGN_IN_REQUIRED', 'Please sign in.') : undefined));
    render(<App />);
    await screen.findByRole('button', { name: 'Sign out' });
    over = true;
    api.becomes(at('SignedOut'));
    await userEvent.click(screen.getByRole('button', { name: 'Security events' }));
    expect(await screen.findByRole('heading', { name: 'Sign in' })).toBeInTheDocument();
    expect(screen.getByText(/Your session has ended/)).toBeInTheDocument();
  });

  it('lets the Administrator manage others after a confirmation, but not the own account', async () => {
    window.location.hash = '#/accounts';
    const account = (id: string, isMe: boolean) => ({ id, email: `${id}@example.test`, role: 'Approver', status: 'Active', passwordSet: true, lastSignInAtUtc: null, isMe, scopes: [] });
    const api = server(user('Administrator'), (method, path) =>
      path === '/api/admin/accounts' && method === 'GET' ? { body: [account('me', true), account('other', false)] } : path.startsWith('/api/admin/accounts/') ? { status: 204 } : undefined,
    );
    render(<App />);
    const mine = (await screen.findByText('me@example.test')).closest('li')!;
    expect(within(mine).queryByRole('button')).not.toBeInTheDocument();
    const other = screen.getByText('other@example.test').closest('li')!;
    expect(screen.queryByText(/second factor/i)).not.toBeInTheDocument();
    await userEvent.click(within(other).getByRole('button', { name: 'Disable' }));
    expect(api.requests.some((r) => r.path.endsWith('/disable'))).toBe(false);
    await userEvent.click(within(screen.getByRole('alertdialog', { name: 'Disable this account?' })).getByRole('button', { name: 'Disable account' }));
    await waitFor(() => expect(api.requests.find((r) => r.path === '/api/admin/accounts/other/disable')?.csrf).toBe('csrf-Administrator'));
    await userEvent.click(within(other).getByText('Role and scope'));
    await userEvent.type(within(other).getByLabelText('Department'), 'Manufacturing');
    await userEvent.type(within(other).getByLabelText('Cost centre'), 'MFG-001');
    expect(within(other).getByRole('button', { name: 'Add scope' })).toBeDisabled();
    await userEvent.type(within(other).getByLabelText('Largest transaction (NZD)'), '1234.56');
    await userEvent.click(within(other).getByRole('button', { name: 'Add scope' }));
    await waitFor(() => expect(api.requests.find((r) => r.path.endsWith('/other/scopes'))?.body).toEqual({ department: 'Manufacturing', costCentreCode: 'MFG-001', maxTransactionCents: 123456 }));
    expect(screen.queryByLabelText(/^password/i)).not.toBeInTheDocument();
  });
});

describe('page rules', () => {
  it('reads the page from the address', () => {
    expect(['', '#/', '#/events', '#/root'].map((hash) => routeFromHash(hash).view)).toEqual([null, null, 'events', 'unknown']);
    expect(viewsFor('Nobody' as Role)).toEqual(['account']);
  });
});
