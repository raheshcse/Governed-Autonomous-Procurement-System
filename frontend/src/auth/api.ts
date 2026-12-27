import { command, getJson, setCsrfToken } from '../api/client';
import type { Session } from './types';

/** Every answer with a session also brings the CSRF token that belongs to it. It is kept in memory only, never in browser storage. */
function keep(session: Session): Session {
  setCsrfToken(session.csrfToken);
  return session;
}

export const loadSession = async (signal?: AbortSignal) => keep(await getJson<Session>('/api/auth/session', signal));
export const signIn = async (email: string, password: string) => keep(await command<Session>('/api/auth/login', { email, password }));
export const signOut = async () => keep(await command<Session>('/api/auth/logout', {}));
export const changePassword = async (currentPassword: string, newPassword: string) => keep(await command<Session>('/api/auth/password', { currentPassword, newPassword }));
