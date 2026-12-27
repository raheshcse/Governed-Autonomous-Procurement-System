import { useState } from 'react';
import type { Session, SessionUser } from '../../auth/types';
import { PasswordForm } from './PasswordForm';
import { ScopeList } from './ScopeList';

export function MyAccountPage({ user, onSession }: { user: SessionUser; onSession: (session: Session) => void }) {
  const [changed, setChanged] = useState(0);

  return (
    <main className="page" id="panel-account">
      <h1 className="page__title">My account</h1>
      <section className="panel" aria-labelledby="what">
        <h2 id="what">What you may do</h2>
        <p>
          {user.email} <span className="badge">{user.role}</span>
        </p>
        {user.role === 'Administrator' && <p>You manage accounts. This role has no access to procurement and approves nothing.</p>}
        {user.role === 'Approver' && <p>There is nothing to approve yet: approvals are planned for a later phase.</p>}
        {user.role === 'Auditor' && <p>You can read. You cannot change anything.</p>}
        {user.role !== 'Administrator' && <ScopeList scopes={user.scopes} />}
      </section>
      <section className="panel" aria-labelledby="password">
        <h2 id="password">Password</h2>
        {changed > 0 && (
          <p className="notice" role="status">
            Your password is changed. Other devices are signed out.
          </p>
        )}
        <PasswordForm
          key={changed}
          onSession={(session) => {
            setChanged(changed + 1);
            onSession(session);
          }}
        />
      </section>
    </main>
  );
}
