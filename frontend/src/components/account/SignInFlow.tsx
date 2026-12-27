import { useState } from 'react';
import { signIn, signOut } from '../../auth/api';
import type { Session, Stage } from '../../auth/types';
import { PRODUCT_NAME } from '../../config/app';
import { BrandMark } from '../layout/Sidebar';
import { ActionForm, TextField } from './form';
import { PasswordForm } from './PasswordForm';

interface Props {
  session: Session;
  notice?: string;
  onSession: (session: Session) => void;
}

const TITLES: Record<Stage, string> = {
  SignedOut: 'Sign in',
  PasswordChangeRequired: 'Choose a new password',
  Full: '',
};

/** Everything between "nobody" and "completely signed in". The server says which step is next. */
export function SignInFlow({ session, notice, onSession }: Props) {
  return (
    <main className="centred">
      <section className="sign-in" aria-labelledby="sign-in-title">
        <div className="sign-in__brand">
          <BrandMark />
          <span>{PRODUCT_NAME}</span>
        </div>
        <h1 id="sign-in-title" className="sign-in__title">
          {TITLES[session.stage]}
        </h1>
        {notice && (
          <p className="notice" role="status">
            {notice}
          </p>
        )}
        {session.stage === 'SignedOut' && <Password onSession={onSession} />}
        {session.stage === 'PasswordChangeRequired' && <PasswordForm onSession={onSession} />}
        {session.stage === 'SignedOut' ? (
          <p className="sign-in__help">No account, or a forgotten password? Ask your administrator.</p>
        ) : (
          <button type="button" className="link link--block" onClick={() => signOut().then(onSession, () => window.location.reload())}>
            Cancel and sign in as somebody else
          </button>
        )}
      </section>
    </main>
  );
}

function Password({ onSession }: { onSession: (session: Session) => void }) {
  const [email, setEmail] = useState('');
  const [password, setPassword] = useState('');

  const submit = async () => {
    try {
      onSession(await signIn(email, password));
    } catch (error) {
      setPassword('');
      throw error;
    }
  };

  return (
    <ActionForm submit="Sign in" onSubmit={submit} disabled={!email.trim() || !password}>
      <TextField label="Email address" type="email" autoComplete="username" autoCapitalize="none" spellCheck={false} value={email} onChange={setEmail} />
      <TextField label="Password" type="password" autoComplete="current-password" value={password} onChange={setPassword} />
    </ActionForm>
  );
}
