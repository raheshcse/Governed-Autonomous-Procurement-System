import type { Role } from './types';

export type View = 'home' | 'chat' | 'catalogue' | 'orders' | 'accounts' | 'governance' | 'ledger-events' | 'events' | 'report' | 'account';

export const VIEW_NAMES: Record<View, string> = {
  home: 'Overview',
  chat: 'Assistant',
  catalogue: 'Catalogue',
  orders: 'Orders',
  accounts: 'Accounts',
  governance: 'Governance Centre',
  'ledger-events': 'Ledger events',
  events: 'Security events',
  report: 'Compliance report',
  account: 'My account',
};

/**
 * Which pages each role sees. This is for convenience only: it hides what would not work. The server decides about every request by itself.
 */
const VIEWS: Record<Role, View[]> = {
  Administrator: ['home', 'accounts', 'orders', 'governance', 'account'],
  Requester: ['home', 'chat', 'orders', 'catalogue', 'account'],
  Approver: ['home', 'orders', 'catalogue', 'account'],
  Auditor: ['home', 'orders', 'catalogue', 'governance', 'ledger-events', 'events', 'report', 'account'],
};

export const viewsFor = (role: Role): View[] => VIEWS[role] ?? ['account'];

const GROUPS: [name: string, views: View[]][] = [
  ['Procurement', ['home', 'chat', 'orders', 'catalogue']],
  ['Administration', ['accounts']],
  ['Governance and evidence', ['governance', 'ledger-events', 'events', 'report']],
  ['You', ['account']],
];

/** The pages of the menu under their headings. */
export const groupViews = (views: View[]) => GROUPS.map(([name, all]) => ({ name, views: views.filter((v) => all.includes(v)) })).filter((g) => g.views.length > 0);

export interface Route {
  /** Null when the address names no page; "unknown" when it names something that is not a page. */
  view: View | 'unknown' | null;
  /** What the page should open, for example the order in "#/orders/7". */
  item: string | null;
}

/** What the address asks for, for example "#/catalogue". */
export function routeFromHash(hash: string): Route {
  const [name, item] = hash.replace(/^#\/?/, '').split('/');
  return { view: name === '' ? null : Object.hasOwn(VIEW_NAMES, name) ? (name as View) : 'unknown', item: item ? decodeURIComponent(item) : null };
}

export const hrefOf = (view: View, item?: string | number | null) => `#/${view}${item === undefined || item === null ? '' : `/${encodeURIComponent(item)}`}`;
