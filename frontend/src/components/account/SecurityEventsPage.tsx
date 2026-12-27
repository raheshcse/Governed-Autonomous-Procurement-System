import { useCallback, useEffect, useState } from 'react';
import { getJson } from '../../api/client';
import { StateMessage } from '../common/StateMessage';
import { messageOf } from './form';

interface SecurityEvent {
  id: number;
  atUtc: string;
  type: string;
  account: string | null;
  actor: string | null;
  detail: string | null;
}

const PAGE = 100;

/** "SignInFailed" becomes "Sign in failed". */
const words = (type: string) => type.replace(/(?!^)([A-Z])/g, (letter) => ` ${letter.toLowerCase()}`);

export function SecurityEventsPage() {
  const [events, setEvents] = useState<SecurityEvent[] | null>(null);
  const [more, setMore] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = useCallback(async (before?: number) => {
    try {
      const page = await getJson<SecurityEvent[]>(`/api/audit/security-events?take=${PAGE}${before ? `&before=${before}` : ''}`);
      setEvents((old) => (before ? [...(old ?? []), ...page] : page));
      setMore(page.length === PAGE);
      setError(null);
    } catch (e) {
      setError(messageOf(e));
    }
  }, []);
  useEffect(() => void load(), [load]);

  return (
    <main className="page" id="panel-events">
      <h1 className="page__title">Security events</h1>
      <p className="muted">Sign-ins and changes to accounts, newest first. Read only. Governance decisions are kept separately, in the governance register and ledger.</p>
      {error && (
        <StateMessage kind="error" title="The events could not be loaded" onRetry={() => void load()}>
          {error}
        </StateMessage>
      )}
      {!events && !error && <StateMessage kind="loading" title="Loading events…" />}
      {events && (
        <div className="table-wrap">
          <table className="table">
            <thead>
              <tr>
                <th scope="col">Time</th>
                <th scope="col">Event</th>
                <th scope="col">Account</th>
                <th scope="col">Done by</th>
                <th scope="col">Detail</th>
              </tr>
            </thead>
            <tbody>
              {events.map((e) => (
                <tr key={e.id}>
                  <td>{new Date(e.atUtc).toLocaleString('en-NZ')}</td>
                  <td>{words(e.type)}</td>
                  <td>{e.account ?? '–'}</td>
                  <td>{e.actor ?? '–'}</td>
                  <td>{e.detail ?? ''}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {more && events && (
        <button type="button" className="btn btn--secondary" onClick={() => void load(events[events.length - 1].id)}>
          Show older events
        </button>
      )}
    </main>
  );
}
