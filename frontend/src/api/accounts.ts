import type { Role, Scope } from '../auth/types';
import { command, query } from './client';

export interface Account {
  id: string;
  email: string;
  role: Role | null;
  status: 'Active' | 'Disabled' | 'LockedOut' | 'SignInPaused' | 'NoPassword';
  passwordSet: boolean;
  lastSignInAtUtc: string | null;
  isMe: boolean;
  scopes: Scope[];
}

const BASE = '/api/admin/accounts';

export const listAccounts = (signal?: AbortSignal) => query<Account[]>(BASE, signal);
export const createAccount = (email: string, role: Role) => command(BASE, { email, role });

const changeAccount = (id: string, what: string, body: unknown = {}, method: 'POST' | 'PUT' = 'POST') => command(`${BASE}/${encodeURIComponent(id)}/${what}`, body, method);

export const actOnAccount = (id: string, action: 'enable' | 'disable' | 'unlock' | 'end-sessions') => changeAccount(id, action);
export const changeRole = (id: string, role: Role) => changeAccount(id, 'role', { role }, 'PUT');
export const addScope = (id: string, scope: Scope) => changeAccount(id, 'scopes', scope);
export const removeScope = (id: string, scope: Scope) => changeAccount(id, 'scopes/remove', scope);
