import { LogOut } from 'lucide-react';
import { useEffect, useState } from 'react';
import { signOut } from './auth/api';
import type { Session, SessionUser } from './auth/types';
import { useSession } from './auth/useSession';
import { viewFromHash, viewsFor, type View } from './auth/views';
import { AccountsPage } from './components/account/AccountsPage';
import { MyAccountPage } from './components/account/MyAccountPage';
import { SecurityEventsPage } from './components/account/SecurityEventsPage';
import { SignInFlow } from './components/account/SignInFlow';
import { StateMessage } from './components/common/StateMessage';
import { IndustrySelector } from './components/industry/IndustrySelector';
import { BrandMark, Sidebar, ViewTabs } from './components/layout/Sidebar';
import { ProcurementWorkspace } from './components/workspace/ProcurementWorkspace';
import { PRODUCT_NAME } from './config/app';
import { DEFAULT_INDUSTRY_CODE, findIndustry } from './config/industries';

/** Nothing of the application is rendered, and no data is requested, before the server has said that the sign-in is complete. */
export default function App() {
  const { state, update, retry } = useSession();
  if (state.status === 'loading') return <Centred><StateMessage kind="loading" title="Checking your sign-in…" /></Centred>;
  if (state.status === 'error') return <Centred><StateMessage kind="error" title="The server cannot be reached" onRetry={retry}>Your sign-in could not be checked.</StateMessage></Centred>;
  const { session, notice } = state;
  if (session.stage !== 'Full' || !session.user) return <SignInFlow session={session} notice={notice} onSession={update} />;
  // The key gives every person a fresh page: nothing of the one before stays on the screen or in memory.
  return <Shell key={session.user.id} user={session.user} notice={notice} onSession={update} />;
}

function Centred({ children }: { children: React.ReactNode }) {
  return <main className="centred">{children}</main>;
}

function Shell({ user, notice, onSession }: { user: SessionUser; notice?: string; onSession: (session: Session) => void }) {
  const views = viewsFor(user.role);
  const [industryCode, setIndustryCode] = useState(DEFAULT_INDUSTRY_CODE);
  const [wanted, setWanted] = useState(() => viewFromHash(window.location.hash) ?? views[0]);
  const [signOutError, setSignOutError] = useState<string | null>(null);

  useEffect(() => {
    const follow = () => setWanted(viewFromHash(window.location.hash) ?? views[0]);
    window.addEventListener('hashchange', follow);
    return () => window.removeEventListener('hashchange', follow);
  }, [views]);

  const show = (view: View) => {
    window.location.hash = `/${view}`;
    setWanted(view);
  };
  const view = views.find((v) => v === wanted) ?? null;
  const industry = findIndustry(industryCode);

  const leave = async () => {
    setSignOutError(null);
    try {
      const session = await signOut();
      window.location.hash = '';
      onSession(session);
    } catch {
      setSignOutError('You are still signed in: the server could not be reached. Please try again.');
    }
  };

  return (
    <div className="app">
      <Sidebar views={views} view={view} onViewChange={show} />
      <div className="main">
        <header className="topbar">
          <div className="topbar__brand">
            <BrandMark />
            <span className="topbar__name">{PRODUCT_NAME}</span>
          </div>
          {(view === 'chat' || view === 'catalogue') && <IndustrySelector value={industry} onChange={setIndustryCode} />}
          <div className="who">
            <span className="who__name">
              {user.email} <span className="badge">{user.role}</span>
            </span>
            <button type="button" className="btn btn--secondary btn--small" onClick={leave}>
              <LogOut size={14} aria-hidden="true" /> Sign out
            </button>
          </div>
        </header>
        <ViewTabs views={views} view={view} onViewChange={show} />
        {(signOutError ?? notice) && (
          <p className="notice notice--bar" role={signOutError ? 'alert' : 'status'}>
            {signOutError ?? notice}
          </p>
        )}
        {(view === 'chat' || view === 'catalogue') && <ProcurementWorkspace industry={industry} view={view} withChat={views.includes('chat')} />}
        {view === 'accounts' && <AccountsPage />}
        {view === 'events' && <SecurityEventsPage />}
        {view === 'account' && <MyAccountPage user={user} onSession={onSession} />}
        {view === null && (
          <main className="page">
            <StateMessage kind="error" title={wanted === 'unknown' ? 'There is no such page' : 'You are not allowed to see this page'}>
              {wanted === 'unknown' ? 'Choose a page from the menu.' : `Your role (${user.role}) does not include it. Choose a page from the menu.`}
            </StateMessage>
          </main>
        )}
      </div>
    </div>
  );
}
