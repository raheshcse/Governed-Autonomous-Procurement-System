import { useCallback, useEffect, useState, type FormEvent } from 'react';
import { getSecuritySummary, listSecurityEvents, SECURITY_PAGE, type SecurityEvent, type SecurityEventFilter } from '../../api/securityEvents';
import { useLoad } from '../../hooks/useLoad';
import { DataTable, type Column } from '../common/DataTable';
import { Page, Stats } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { whenExactly, words } from '../orders/parts';
import { messageOf } from './form';

export const SECURITY_COLUMNS: Column<SecurityEvent>[] = [
  { name: 'Time', kind: 'fixed', cell: (e) => whenExactly(e.atUtc) },
  { name: 'Event', cell: (e) => words(e.type) },
  { name: 'Account', cell: (e) => e.account },
  { name: 'Done by', cell: (e) => e.actor },
  { name: 'Detail', kind: 'wide', cell: (e) => e.detail },
  { name: 'Network address', cell: (e) => e.remoteAddress },
];

export function SecurityEventsPage() {
  const summary = useLoad(getSecuritySummary);
  const [draft, setDraft] = useState<SecurityEventFilter>({});
  const [filter, setFilter] = useState<SecurityEventFilter>({});
  const [events, setEvents] = useState<SecurityEvent[] | null>(null);
  const [more, setMore] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const change = (part: SecurityEventFilter) => setDraft((d) => ({ ...d, ...part }));

  const load = useCallback(
    async (before?: number, signal?: AbortSignal) => {
      try {
        const page = await listSecurityEvents(filter, before, signal);
        if (signal?.aborted) return;
        setEvents((old) => (before ? [...(old ?? []), ...page] : page));
        setMore(page.length === SECURITY_PAGE);
        setError(null);
      } catch (e) {
        if (!signal?.aborted) setError(messageOf(e));
      }
    },
    [filter],
  );
  useEffect(() => {
    const abort = new AbortController();
    setEvents(null);
    void load(undefined, abort.signal);
    return () => abort.abort();
  }, [load]);

  const apply = (event: FormEvent) => {
    event.preventDefault();
    setFilter(draft);
  };

  const s = summary.data;
  const count = (type: string) => s?.byType.find((t) => t.type === type)?.count ?? 0;
  return (
    <Page name="events" title="Security events" intro="Sign-ins, refused access and changes to accounts, newest first. Read only. What happened to orders is in the ledger events.">
      {s && (
        <Stats
          label="Security events in numbers"
          stats={[
            { name: 'All events', value: s.total },
            { name: 'Refused or suspicious', value: s.alertsLast7Days, note: 'In the last 7 days', tone: s.alertsLast7Days > 0 ? 'amber' : undefined },
            { name: 'Failed sign-ins', value: count('SignInFailed') },
            { name: 'Access refused', value: count('AccessDenied') },
            { name: 'Accounts locked', value: count('AccountLockedOut') },
            { name: 'Order or ledger failures', value: count('OrderSecurityFailure') + count('EvidenceLedgerFailure'), tone: count('OrderSecurityFailure') + count('EvidenceLedgerFailure') > 0 ? 'red' : undefined },
          ]}
        />
      )}
      <form className="filters" onSubmit={apply} aria-label="Filter security events">
        <label className="field">
          Event type
          <select className="input" value={draft.type ?? ''} onChange={(e) => change({ type: e.target.value || undefined })}>
            <option value="">All</option>
            {s?.byType.map((t) => (
              <option key={t.type} value={t.type}>
                {words(t.type)} ({t.count})
              </option>
            ))}
          </select>
        </label>
        <label className="field">
          Account or person
          <input className="input" type="search" maxLength={256} value={draft.account ?? ''} onChange={(e) => change({ account: e.target.value })} placeholder="Part of the email address" />
        </label>
        <label className="field">
          From
          <input className="input" type="date" value={draft.fromDay ?? ''} max={draft.toDay} onChange={(e) => change({ fromDay: e.target.value || undefined })} />
        </label>
        <label className="field">
          To
          <input className="input" type="date" value={draft.toDay ?? ''} min={draft.fromDay} onChange={(e) => change({ toDay: e.target.value || undefined })} />
        </label>
        <label className="check">
          <input type="checkbox" checked={draft.alertsOnly ?? false} onChange={(e) => change({ alertsOnly: e.target.checked })} />
          Only refused or suspicious
        </label>
        <div className="actions">
          <button type="submit" className="btn btn--primary">Apply filters</button>
          <button type="button" className="btn btn--ghost" onClick={() => { setDraft({}); setFilter({}); }}>Clear filters</button>
        </div>
      </form>
      {error && (
        <StateMessage kind="error" title="The events could not be loaded" onRetry={() => void load()}>
          {error}
        </StateMessage>
      )}
      {!events && !error && <StateMessage kind="loading" title="Loading events…" />}
      {events?.length === 0 && <StateMessage kind="empty" title="No matching security events" />}
      {events && events.length > 0 && <DataTable label="Security events" rows={events} rowKey={(e) => e.id} columns={SECURITY_COLUMNS} />}
      {more && events && (
        <button type="button" className="btn btn--secondary more" onClick={() => void load(events[events.length - 1].id)}>
          Show older events
        </button>
      )}
    </Page>
  );
}
