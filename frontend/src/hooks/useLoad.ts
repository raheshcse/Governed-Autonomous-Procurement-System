import { useCallback, useEffect, useState } from 'react';
import { messageOf } from '../components/account/form';

/** Loads something when the page opens, and again on request. What was shown before stays until the new answer is there. Give it a stable function. */
export function useLoad<T>(read: (signal: AbortSignal) => Promise<T>) {
  const [data, setData] = useState<T | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const abort = new AbortController();
    read(abort.signal)
      .then((result) => {
        if (abort.signal.aborted) return;
        setData(result);
        setError(null);
      })
      .catch((failure: unknown) => {
        if (!abort.signal.aborted) setError(messageOf(failure));
      });
    return () => abort.abort();
  }, [read, attempt]);

  const reload = useCallback(() => setAttempt((n) => n + 1), []);
  return { data, error, reload };
}
