import { useCallback, useEffect, useState } from 'react';
import { onSessionLost } from '../api/client';
import { loadSession } from './api';
import type { Session } from './types';

export type SessionState = { status: 'loading' } | { status: 'error' } | { status: 'ready'; session: Session; notice?: string };

export function useSession() {
  const [state, setState] = useState<SessionState>({ status: 'loading' });

  const load = useCallback((notice?: string, signal?: AbortSignal) => {
    loadSession(signal)
      .then((session) => setState({ status: 'ready', session, notice }))
      .catch(() => {
        if (!signal?.aborted) setState({ status: 'error' });
      });
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    load(undefined, controller.signal);
    // Any request can find out that the session has ended, or that somebody else signed in in another tab.
    const stop = onSessionLost((reason) => load(reason === 'ended' ? 'Your session has ended. Please sign in again.' : 'The sign-in changed in another tab. The page was updated.', controller.signal));
    return () => {
      stop();
      controller.abort();
    };
  }, [load]);

  const update = useCallback((session: Session) => setState({ status: 'ready', session }), []);
  const retry = useCallback(() => {
    setState({ status: 'loading' });
    load();
  }, [load]);
  return { state, update, retry };
}
