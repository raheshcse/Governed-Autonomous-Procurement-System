import { useState } from 'react';
import { changePassword } from '../../auth/api';
import type { Session } from '../../auth/types';
import { ActionForm, TextField } from './form';
import { ApiError } from '../../api/client';

export function PasswordForm({ onSession }: { onSession: (session: Session) => void }) {
  const [current, setCurrent] = useState('');
  const [next, setNext] = useState('');
  const [again, setAgain] = useState('');

  const submit = async () => {
    if (next !== again) throw new ApiError('The two new passwords are different.');
    onSession(await changePassword(current, next));
  };

  return (
    <ActionForm submit="Change password" onSubmit={submit} disabled={!current || !next || !again}>
      <TextField label="Current password" type="password" autoComplete="current-password" value={current} onChange={setCurrent} />
      <TextField
        label="New password"
        type="password"
        autoComplete="new-password"
        value={next}
        onChange={setNext}
        hint="At least 12 characters, with upper and lower case letters, a digit and a symbol. Not your account name."
      />
      <TextField label="New password again" type="password" autoComplete="new-password" value={again} onChange={setAgain} />
    </ActionForm>
  );
}
