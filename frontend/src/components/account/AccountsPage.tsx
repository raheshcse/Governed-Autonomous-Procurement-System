import { UserPlus } from 'lucide-react';
import { useState } from 'react';
import { actOnAccount, addScope, changeRole, createAccount, listAccounts, removeScope, type Account } from '../../api/accounts';
import type { Role } from '../../auth/types';
import { useLoad } from '../../hooks/useLoad';
import { Badge, type Tone } from '../common/Badges';
import { ConfirmDialog, Modal } from '../common/Modal';
import { Page } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { when } from '../orders/parts';
import { ActionForm, messageOf, TextField } from './form';
import { ScopeList } from './ScopeList';

const ROLES: Role[] = ['Administrator', 'Requester', 'Approver', 'Auditor'];
const STATUS: Record<Account['status'], { text: string; tone: Tone }> = {
  Active: { text: 'Active', tone: 'green' },
  Disabled: { text: 'Disabled', tone: 'grey' },
  LockedOut: { text: 'Locked out', tone: 'red' },
  SignInPaused: { text: 'New devices paused', tone: 'red' },
  NoPassword: { text: 'No password yet', tone: 'amber' },
};

function RoleSelect({ value, onChange, label }: { value: Role; onChange: (role: Role) => void; label: string }) {
  return (
    <label className="field">
      {label}
      <select className="input" value={value} onChange={(e) => onChange(e.target.value as Role)}>
        {ROLES.map((r) => (
          <option key={r}>{r}</option>
        ))}
      </select>
    </label>
  );
}

export function AccountsPage() {
  const { data: accounts, error, reload } = useLoad(listAccounts);
  const [creating, setCreating] = useState(false);
  const [search, setSearch] = useState('');
  const [role, setRole] = useState<Role | ''>('');
  const shown = accounts?.filter((a) => (role === '' || a.role === role) && a.email.toLowerCase().includes(search.trim().toLowerCase()));

  return (
    <Page
      name="accounts"
      title="Accounts"
      intro="Who can sign in, with which role and for which cost centres. Passwords are not set here: the operator sets them on the server with the identity tool. Until then nobody can sign in to a new account."
      actions={
        <button type="button" className="btn btn--primary" onClick={() => setCreating(true)}>
          <UserPlus size={16} aria-hidden="true" /> New account
        </button>
      }
    >
      <div className="filters">
        <label className="field filters__search">
          Find an account
          <input className="input" type="search" value={search} onChange={(e) => setSearch(e.target.value)} placeholder="Part of the email address" />
        </label>
        <label className="field">
          Role of the accounts
          <select className="input" value={role} onChange={(e) => setRole(e.target.value as Role | '')}>
            <option value="">All roles</option>
            {ROLES.map((r) => (
              <option key={r}>{r}</option>
            ))}
          </select>
        </label>
      </div>
      {error && (
        <StateMessage kind="error" title="The accounts could not be loaded" onRetry={reload}>
          {error}
        </StateMessage>
      )}
      {!accounts && !error && <StateMessage kind="loading" title="Loading accounts…" />}
      {shown?.length === 0 && <StateMessage kind="empty" title="No matching accounts" />}
      <ul className="accounts" aria-label="Accounts">
        {shown?.map((a) => (
          <AccountCard key={a.id} account={a} onChanged={reload} />
        ))}
      </ul>
      {creating && <NewAccount onClose={() => setCreating(false)} onCreated={reload} />}
    </Page>
  );
}

function NewAccount({ onClose, onCreated }: { onClose: () => void; onCreated: () => void }) {
  const [email, setEmail] = useState('');
  const [role, setRole] = useState<Role>('Requester');
  return (
    <Modal title="New account" onClose={onClose}>
      <ActionForm
        submit="Create account"
        disabled={!email.trim()}
        onSubmit={async () => {
          await createAccount(email, role);
          onCreated();
          onClose();
        }}
      >
        <TextField label="Email address" type="email" autoComplete="off" data-autofocus value={email} onChange={setEmail} />
        <RoleSelect label="Role" value={role} onChange={setRole} />
        <p className="field__hint">Add the cost centres after you have created the account.</p>
      </ActionForm>
    </Modal>
  );
}

function AccountCard({ account, onChanged }: { account: Account; onChanged: () => void }) {
  const [error, setError] = useState<string | null>(null);
  const [disabling, setDisabling] = useState(false);
  const [role, setRole] = useState<Role>(account.role ?? 'Requester');
  const status = STATUS[account.status];
  const scoped = account.role !== null && account.role !== 'Administrator';

  const run = async (change: () => Promise<void>) => {
    setError(null);
    try {
      await change();
      onChanged();
    } catch (e) {
      setError(messageOf(e));
    }
  };
  const act = (action: Parameters<typeof actOnAccount>[1]) => void run(() => actOnAccount(account.id, action));

  return (
    <li className="panel">
      <div className="panel__head">
        <h2 className="panel__title">
          {account.email} <Badge tone="blue">{account.role ?? 'No role'}</Badge> <Badge tone={status.tone}>{status.text}</Badge>
        </h2>
        {!account.isMe && (
          <div className="actions">
            {(account.status === 'LockedOut' || account.status === 'SignInPaused') && <button type="button" className="btn btn--secondary btn--small" onClick={() => act('unlock')}>Unlock</button>}
            <button type="button" className="btn btn--secondary btn--small" onClick={() => act('end-sessions')}>End sessions</button>
            {account.status === 'Disabled' ? (
              <button type="button" className="btn btn--secondary btn--small" onClick={() => act('enable')}>Enable</button>
            ) : (
              <button type="button" className="btn btn--danger-quiet btn--small" onClick={() => setDisabling(true)}>Disable</button>
            )}
          </div>
        )}
      </div>
      <p className="account__facts">Last sign-in: {account.lastSignInAtUtc ? when(account.lastSignInAtUtc) : 'never'}</p>
      {scoped && <ScopeList scopes={account.scopes} onRemove={account.isMe ? undefined : (s) => void run(() => removeScope(account.id, s))} />}
      {error && <p className="form__error" role="alert">{error}</p>}
      {account.isMe ? (
        <p className="muted">This is your own account. Another administrator has to change it.</p>
      ) : (
        <details>
          <summary>Role and scope</summary>
          <div className="account__forms">
            <ActionForm
              submit="Change role"
              disabled={role === account.role}
              onSubmit={async () => {
                await changeRole(account.id, role);
                onChanged();
              }}
            >
              <RoleSelect label="Role (a new role removes all scopes)" value={role} onChange={setRole} />
            </ActionForm>
            {scoped && <ScopeForm key={account.role} id={account.id} role={account.role!} onChanged={onChanged} />}
          </div>
        </details>
      )}
      {disabling && (
        <ConfirmDialog
          title="Disable this account?"
          confirm="Disable account"
          danger
          onClose={() => setDisabling(false)}
          onConfirm={async () => {
            await actOnAccount(account.id, 'disable');
            onChanged();
          }}
        >
          <p>{account.email} is signed out everywhere and cannot sign in until you enable the account again. Orders and evidence stay as they are.</p>
        </ConfirmDialog>
      )}
    </li>
  );
}

function ScopeForm({ id, role, onChanged }: { id: string; role: Role; onChanged: () => void }) {
  const [department, setDepartment] = useState('');
  const [costCentreCode, setCostCentre] = useState('');
  const [limit, setLimit] = useState('');
  const amount = Number(limit);
  const needsLimit = role === 'Approver';

  const add = async () => {
    await addScope(id, { department, costCentreCode, maxTransactionCents: needsLimit ? Math.round(amount * 100) : null });
    setDepartment('');
    setCostCentre('');
    setLimit('');
    onChanged();
  };

  return (
    <ActionForm submit="Add scope" onSubmit={add} disabled={!department.trim() || !costCentreCode.trim() || (needsLimit && !(amount > 0))}>
      <TextField label="Department" value={department} onChange={setDepartment} />
      <TextField label="Cost centre" value={costCentreCode} onChange={setCostCentre} hint="* means all cost centres of the department." />
      {needsLimit && <TextField label="Largest transaction (NZD)" inputMode="decimal" value={limit} onChange={setLimit} />}
    </ActionForm>
  );
}
