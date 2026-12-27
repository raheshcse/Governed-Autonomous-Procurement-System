import { useCallback, useEffect, useState } from 'react';
import { command, getJson } from '../../api/client';
import type { Role, Scope } from '../../auth/types';
import { StateMessage } from '../common/StateMessage';
import { ActionForm, messageOf, TextField } from './form';
import { ScopeList } from './ScopeList';

interface Account {
  id: string;
  email: string;
  role: Role | null;
  status: 'Active' | 'Disabled' | 'LockedOut' | 'SignInPaused' | 'NoPassword';
  passwordSet: boolean;
  lastSignInAtUtc: string | null;
  isMe: boolean;
  scopes: Scope[];
}

const ROLES: Role[] = ['Administrator', 'Requester', 'Approver', 'Auditor'];
const STATUS = { Active: 'Active', Disabled: 'Disabled', LockedOut: 'Locked out', SignInPaused: 'New devices paused', NoPassword: 'No password yet' };
const BASE = '/api/admin/accounts';

function RoleSelect({ value, onChange, label }: { value: Role; onChange: (role: Role) => void; label: string }) {
  return (
    <div className="field">
      <label>
        {label}
        <select value={value} onChange={(e) => onChange(e.target.value as Role)}>
          {ROLES.map((r) => (
            <option key={r}>{r}</option>
          ))}
        </select>
      </label>
    </div>
  );
}

export function AccountsPage() {
  const [accounts, setAccounts] = useState<Account[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [email, setEmail] = useState('');
  const [role, setRole] = useState<Role>('Requester');

  const load = useCallback(async () => {
    try {
      setAccounts(await getJson<Account[]>(BASE));
      setError(null);
    } catch (e) {
      setError(messageOf(e));
    }
  }, []);
  useEffect(() => void load(), [load]);

  const create = async () => {
    await command(BASE, { email, role });
    setEmail('');
    await load();
  };

  return (
    <main className="page" id="panel-accounts">
      <h1 className="page__title">Accounts</h1>
      <p className="muted">Passwords are not set here. The operator sets them on the server with the identity tool. Until then nobody can sign in to a new account.</p>
      {error && (
        <StateMessage kind="error" title="The accounts could not be loaded" onRetry={load}>
          {error}
        </StateMessage>
      )}
      {!accounts && !error && <StateMessage kind="loading" title="Loading accounts…" />}
      <ul className="accounts">{accounts?.map((a) => <AccountCard key={a.id} account={a} onChanged={load} />)}</ul>
      <section className="panel" aria-labelledby="new-account">
        <h2 id="new-account">New account</h2>
        <ActionForm submit="Create account" onSubmit={create} disabled={!email.trim()}>
          <TextField label="Email address" type="email" autoComplete="off" value={email} onChange={setEmail} />
          <RoleSelect label="Role" value={role} onChange={setRole} />
        </ActionForm>
      </section>
    </main>
  );
}

function AccountCard({ account, onChanged }: { account: Account; onChanged: () => Promise<void> }) {
  const [error, setError] = useState<string | null>(null);
  const [asking, setAsking] = useState<{ text: string; path: string } | null>(null);
  const [role, setRole] = useState<Role>(account.role ?? 'Requester');
  const path = `${BASE}/${encodeURIComponent(account.id)}`;

  const run = async (to: string, body: unknown = {}) => {
    setError(null);
    setAsking(null);
    try {
      await command(`${path}/${to}`, body);
      await onChanged();
    } catch (e) {
      setError(messageOf(e));
    }
  };

  return (
    <li className="panel">
      <h2>
        {account.email} <span className="badge">{account.role ?? 'No role'}</span> <span className={`badge badge--account-${account.status.toLowerCase()}`}>{STATUS[account.status]}</span>
      </h2>
      <p className="muted">
        Last sign-in: {account.lastSignInAtUtc ? new Date(account.lastSignInAtUtc).toLocaleString('en-NZ') : 'never'}.
      </p>
      {account.role && account.role !== 'Administrator' && <ScopeList scopes={account.scopes} onRemove={account.isMe ? undefined : (s) => void run('scopes/remove', s)} />}
      {account.isMe ? (
        <p className="muted">This is your own account. Another administrator has to change it.</p>
      ) : (
        <>
          <div className="actions">
            {account.status === 'Disabled' ? (
              <button type="button" className="btn btn--secondary btn--small" onClick={() => void run('enable')}>Enable</button>
            ) : (
              <button type="button" className="btn btn--secondary btn--small" onClick={() => setAsking({ text: 'Disable this account and end its sessions?', path: 'disable' })}>Disable</button>
            )}
            {(account.status === 'LockedOut' || account.status === 'SignInPaused') && <button type="button" className="btn btn--secondary btn--small" onClick={() => void run('unlock')}>Unlock</button>}
            <button type="button" className="btn btn--secondary btn--small" onClick={() => void run('end-sessions')}>End sessions</button>
          </div>
          {asking && (
            <div className="confirm" role="group" aria-label="Please confirm">
              <span>{asking.text}</span>
              <button type="button" className="btn btn--danger btn--small" onClick={() => void run(asking.path)}>Yes</button>
              <button type="button" className="btn btn--ghost btn--small" onClick={() => setAsking(null)}>Cancel</button>
            </div>
          )}
          {error && <p className="form__error" role="alert">{error}</p>}
          <details>
            <summary>Role and scope</summary>
            <ActionForm
              submit="Change role"
              disabled={role === account.role}
              onSubmit={async () => {
                await command(`${path}/role`, { role }, 'PUT');
                await onChanged();
              }}
            >
              <RoleSelect label="Role (a new role removes all scopes)" value={role} onChange={setRole} />
            </ActionForm>
            {account.role && account.role !== 'Administrator' && <ScopeForm key={account.role} path={path} role={account.role} onChanged={onChanged} />}
          </details>
        </>
      )}
    </li>
  );
}

function ScopeForm({ path, role, onChanged }: { path: string; role: Role; onChanged: () => Promise<void> }) {
  const [department, setDepartment] = useState('');
  const [costCentreCode, setCostCentre] = useState('');
  const [limit, setLimit] = useState('');
  const amount = Number(limit);
  const needsLimit = role === 'Approver';

  const add = async () => {
    await command(`${path}/scopes`, { department, costCentreCode, maxTransactionCents: needsLimit ? Math.round(amount * 100) : null });
    setDepartment('');
    setCostCentre('');
    setLimit('');
    await onChanged();
  };

  return (
    <ActionForm submit="Add scope" onSubmit={add} disabled={!department.trim() || !costCentreCode.trim() || (needsLimit && !(amount > 0))}>
      <TextField label="Department" value={department} onChange={setDepartment} />
      <TextField label="Cost centre" value={costCentreCode} onChange={setCostCentre} hint="* means all cost centres of the department." />
      {needsLimit && <TextField label="Largest transaction (NZD)" inputMode="decimal" value={limit} onChange={setLimit} />}
    </ActionForm>
  );
}
