import { LogOut, Menu } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import { signOut } from './auth/api';
import type { Session, SessionUser } from './auth/types';
import { useSession } from './auth/useSession';
import { hrefOf, routeFromHash, VIEW_NAMES, viewsFor, type View } from './auth/views';
import { AccountsPage } from './components/account/AccountsPage';
import { MyAccountPage } from './components/account/MyAccountPage';
import { SecurityEventsPage } from './components/account/SecurityEventsPage';
import { SignInFlow } from './components/account/SignInFlow';
import { LedgerEventsPage } from './components/audit/LedgerEventsPage';
import { Badge } from './components/common/Badges';
import { Page } from './components/common/Page';
import { StateMessage } from './components/common/StateMessage';
import { GovernancePage } from './components/governance/GovernancePage';
import { HomePage } from './components/home/HomePage';
import { Sidebar } from './components/layout/Sidebar';
import { ComplianceReportPanel } from './components/orders/ComplianceReportPanel';
import { OrdersPage } from './components/orders/OrdersPage';
import { ProcurementWorkspace } from './components/workspace/ProcurementWorkspace';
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
  const [route, setRoute] = useState(() => routeFromHash(window.location.hash));
  const [menuOpen, setMenuOpen] = useState(false);
  const [signOutError, setSignOutError] = useState<string | null>(null);
  const menuButton = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    const follow = () => setRoute(routeFromHash(window.location.hash));
    window.addEventListener('hashchange', follow);
    return () => window.removeEventListener('hashchange', follow);
  }, []);

  const show = useCallback((view: View, item: string | number | null = null) => {
    window.location.hash = hrefOf(view, item);
    setRoute({ view, item: item === null ? null : String(item) });
    setMenuOpen(false);
  }, []);
  const closeMenu = useCallback(() => {
    setMenuOpen(false);
    menuButton.current?.focus();
  }, []);

  const wanted = route.view ?? views[0];
  const view = views.find((v) => v === wanted) ?? null;
  const industry = findIndustry(industryCode);
  const orderId = view === 'orders' && /^\d+$/.test(route.item ?? '') ? Number(route.item) : null;

  useEffect(() => {
    document.title = `${view ? VIEW_NAMES[view] : 'Page'} | Procurement`;
  }, [view]);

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
      {view && (
        <a
          className="skip"
          href={`#panel-${view}`}
          onClick={(e) => {
            e.preventDefault(); // the address holds the page, so the jump is made here
            document.getElementById(`panel-${view}`)?.focus();
          }}
        >
          Skip to the content
        </a>
      )}
      <Sidebar views={views} view={view} open={menuOpen} onClose={closeMenu} onViewChange={show} />
      <div className="main">
        <header className="topbar">
          <button ref={menuButton} type="button" className="icon-btn topbar__menu" aria-label="Open menu" aria-expanded={menuOpen} aria-controls="menu" onClick={() => setMenuOpen(true)}>
            <Menu size={18} aria-hidden="true" />
          </button>
          <Crumbs home={views[0]} view={view} item={orderId === null ? null : 'Order'} />
          <div className="who">
            <span className="who__name">{user.email}</span>
            <Badge tone="blue">{user.role}</Badge>
            <button type="button" className="btn btn--secondary btn--small" onClick={leave}>
              <LogOut size={14} aria-hidden="true" /> Sign out
            </button>
          </div>
        </header>
        {(signOutError ?? notice) && (
          <p className={`notice notice--bar${signOutError ? ' notice--bad' : ''}`} role={signOutError ? 'alert' : 'status'}>
            {signOutError ?? notice}
          </p>
        )}
        {view === 'home' && <HomePage user={user} />}
        {(view === 'chat' || view === 'catalogue') && <ProcurementWorkspace industry={industry} view={view} withChat={views.includes('chat')} scopes={user.scopes} onIndustryChange={setIndustryCode} />}
        {view === 'orders' && <OrdersPage user={user} orderId={orderId} onOpen={(id) => show('orders', id)} />}
        {view === 'accounts' && <AccountsPage />}
        {view === 'governance' && <GovernancePage />}
        {view === 'ledger-events' && <LedgerEventsPage key={route.item} orderNumber={route.item ?? undefined} onOpenOrder={(id) => show('orders', id)} />}
        {view === 'events' && <SecurityEventsPage />}
        {view === 'report' && <ComplianceReportPanel />}
        {view === 'account' && <MyAccountPage user={user} onSession={onSession} />}
        {view === null && (
          <Page
            name="none"
            title={wanted === 'unknown' ? 'There is no such page' : 'You are not allowed to see this page'}
            intro={wanted === 'unknown' ? 'Choose a page from the menu.' : `Your role (${user.role}) does not include it. Choose a page from the menu.`}
          >
            {null}
          </Page>
        )}
      </div>
    </div>
  );
}

/** Where the person is, and the way back. */
function Crumbs({ home, view, item }: { home: View; view: View | null; item: string | null }) {
  if (view === null) return null;
  const path: { name: string; href: string }[] = [{ name: VIEW_NAMES[home], href: hrefOf(home) }];
  if (view !== home) path.push({ name: VIEW_NAMES[view], href: hrefOf(view) });
  if (item) path.push({ name: item, href: '' });
  return (
    <nav className="crumbs" aria-label="Where you are">
      <ol>
        {path.map((p, i) => (
          <li key={p.name}>{i === path.length - 1 ? <span aria-current="location">{p.name}</span> : <a href={p.href}>{p.name}</a>}</li>
        ))}
      </ol>
    </nav>
  );
}
