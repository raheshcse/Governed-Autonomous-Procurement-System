import { useState } from 'react';
import type { Role, Session, SessionUser } from '../../auth/types';
import { Badge } from '../common/Badges';
import { Facts, Page, Panel } from '../common/Page';
import { PasswordForm } from './PasswordForm';
import { ScopeList } from './ScopeList';

const MAY: Record<Role, string> = {
  Administrator: 'You manage accounts, and see the progress of orders and the governance rules. This role has no access to procurement and approves nothing.',
  Requester: 'You ask the assistant, submit orders for your cost centres, and run the simulated execution of your approved orders. You cannot approve an order.',
  Approver: 'You approve or reject orders in your scope and up to your limit, but not orders that you requested.',
  Auditor: 'You read orders, evidence, ledger events and security events. You cannot change anything.',
};

export function MyAccountPage({ user, onSession }: { user: SessionUser; onSession: (session: Session) => void }) {
  const [changed, setChanged] = useState(0);

  return (
    <Page name="account" title="My account">
      <div className="halves">
        <Panel title="What you may do">
          <Facts rows={[['Signed in as', user.email], ['Role', <Badge tone="blue">{user.role}</Badge>]]} />
          <p>{MAY[user.role]}</p>
          {user.role !== 'Administrator' && (
            <>
              <h3>Departments and cost centres</h3>
              <ScopeList scopes={user.scopes} />
            </>
          )}
          <p className="muted">An administrator changes your role and cost centres.</p>
        </Panel>
        <Panel title="Password">
          {changed > 0 && (
            <p className="notice notice--ok" role="status">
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
        </Panel>
      </div>
    </Page>
  );
}
