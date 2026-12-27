import type { Role } from './types';

export type View = 'chat' | 'catalogue' | 'accounts' | 'events' | 'account';

export const VIEW_NAMES: Record<View, string> = { chat: 'Assistant', catalogue: 'Catalogue', accounts: 'Accounts', events: 'Security events', account: 'My account' };

/**
 * Which pages each role sees. This is for convenience only: it hides what would not work. The server decides about every request by itself.
 */
const VIEWS: Record<Role, View[]> = {
  Administrator: ['accounts', 'account'],
  Requester: ['chat', 'catalogue', 'account'],
  Approver: ['catalogue', 'account'],
  Auditor: ['catalogue', 'events', 'account'],
};

export const viewsFor = (role: Role): View[] => VIEWS[role] ?? ['account'];

/** The page in the address, for example "#/catalogue". Null when there is none; "unknown" when it is not a page. */
export function viewFromHash(hash: string): View | 'unknown' | null {
  const name = hash.replace(/^#\/?/, '');
  return name === '' ? null : name in VIEW_NAMES ? (name as View) : 'unknown';
}
