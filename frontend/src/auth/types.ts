export type Role = 'Administrator' | 'Requester' | 'Approver' | 'Auditor';
export type Stage = 'SignedOut' | 'PasswordChangeRequired' | 'Full';

export interface Scope {
  department: string;
  costCentreCode: string;
  maxTransactionCents: number | null;
}

export interface SessionUser {
  id: string;
  email: string;
  role: Role;
  scopes: Scope[];
}

/** What the server says about this browser. The user is only named when the sign-in is complete. */
export interface Session {
  stage: Stage;
  user: SessionUser | null;
  csrfToken: string;
}
