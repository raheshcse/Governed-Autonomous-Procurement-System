import { useCallback, useEffect, useState } from 'react';
import { getLedgerEvents, type LedgerEvent, type LedgerEventsFilter, type LedgerEventsPage as LedgerPage } from '../../api/ledgerEvents';
import { messageOf } from '../account/form';
import { DataTable } from '../common/DataTable';
import { Page } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { EvidenceBadge, OutcomeBadge, whenExactly, words } from '../orders/parts';
import { LedgerEventPanel } from './LedgerEventPanel';
import { LedgerStats, referenceOf, UnrecordedEvents } from './LedgerStats';

function Choice({ label, value, options, onChange }: { label: string; value?: string; options: string[]; onChange: (value: string) => void }) {
  return (
    <label className="field">
      {label}
      <select className="input" value={value ?? ''} onChange={(e) => onChange(e.target.value)}>
        <option value="">All</option>
        {options.map((o) => (
          <option key={o} value={o}>
            {words(o)}
          </option>
        ))}
      </select>
    </label>
  );
}

/** One code to a line, and no line inside "INV-01". */
const ReasonCodes = ({ text }: { text: string }) => text.split(', ').map((code) => <span key={code} className="table__code">{code}</span>);

interface Props {
  /** Starts with the events of this order or request. */
  orderNumber?: string;
  onOpenOrder?: (orderId: number) => void;
}

export function LedgerEventsPage({ orderNumber, onOpenOrder }: Props) {
  const [draft, setDraft] = useState<LedgerEventsFilter>({ orderNumber });
  const [filter, setFilter] = useState<LedgerEventsFilter>({ orderNumber });
  const [events, setEvents] = useState<LedgerEvent[]>([]);
  const [page, setPage] = useState<LedgerPage | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [selected, setSelected] = useState<number | null>(null);

  const load = useCallback(async (wanted: LedgerEventsFilter, cursor?: number, signal?: AbortSignal) => {
    setLoading(true);
    setError(null);
    try {
      const result = await getLedgerEvents(wanted, cursor, signal);
      if (signal?.aborted) return;
      setPage(result);
      setEvents((previous) => (cursor !== undefined && result.ledgerState === 'Verified' ? [...previous, ...result.events] : result.events));
    } catch (failure) {
      if (!signal?.aborted) setError(messageOf(failure));
    } finally {
      if (!signal?.aborted) setLoading(false);
    }
  }, []);

  useEffect(() => {
    const abort = new AbortController();
    void load(filter, undefined, abort.signal);
    return () => abort.abort();
  }, [filter, load]);

  const show = (next: LedgerEventsFilter) => {
    setSelected(null);
    setEvents([]);
    setFilter(next);
  };
  const apply = (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    show({ ...draft, orderNumber: draft.orderNumber?.trim() || undefined });
  };
  const change = (key: keyof LedgerEventsFilter) => (value: string) => setDraft((current) => ({ ...current, [key]: value || undefined }));

  const summary = page?.summary ?? null;
  const next = page?.nextBeforeSequence ?? page?.nextAfterSequence ?? null;
  const verified = page?.ledgerState === 'Verified';
  return (
    <Page
      name="ledger-events"
      title="Ledger events"
      intro="Read-only entries of the evidence ledger: what happened to orders, and what governance decided about requests for a recommendation, also when no order was made. The security events are separate. Each time, the whole ledger is checked against its signed checkpoint, and each entry against the stored event. “Recorded” is what an event says about itself; “Verified” is the result of that check."
    >
      {summary && <LedgerStats summary={summary} />}
      {summary && <UnrecordedEvents summary={summary} />}

      <form className="filters" onSubmit={apply} aria-label="Filter ledger events">
        <label className="field">
          Order number
          <input className="input" value={draft.orderNumber ?? ''} maxLength={40} placeholder="PO-000001 or REQ-1a2b3c4d" onChange={(e) => change('orderNumber')(e.target.value)} />
        </label>
        <Choice label="Event type" value={draft.eventType} options={summary?.eventTypes ?? []} onChange={change('eventType')} />
        <Choice label="Actor" value={draft.actor} options={summary?.actors ?? []} onChange={change('actor')} />
        <Choice label="Outcome" value={draft.outcome} options={summary?.outcomes ?? []} onChange={change('outcome')} />
        <Choice label="Evidence" value={draft.evidence} options={['Verified', 'Altered', 'Unconfirmed']} onChange={change('evidence')} />
        <label className="field">
          From
          <input className="input" type="date" value={draft.fromDay ?? ''} max={draft.toDay} onChange={(e) => change('fromDay')(e.target.value)} />
        </label>
        <label className="field">
          To
          <input className="input" type="date" value={draft.toDay ?? ''} min={draft.fromDay} onChange={(e) => change('toDay')(e.target.value)} />
        </label>
        <label className="field">
          Order of events
          <select className="input" value={draft.sort ?? 'newest'} onChange={(e) => change('sort')(e.target.value)}>
            <option value="newest">Newest first</option>
            <option value="oldest">Oldest first</option>
          </select>
        </label>
        <div className="actions">
          <button type="submit" className="btn btn--primary" disabled={loading}>Apply filters</button>
          <button type="button" className="btn btn--ghost" disabled={loading} onClick={() => { setDraft({}); show({}); }}>Clear filters</button>
        </div>
      </form>

      {error && <StateMessage kind="error" title="Ledger events could not be loaded" onRetry={() => void load(filter)}>{error}</StateMessage>}
      {loading && <StateMessage kind="loading" title="Verifying and loading ledger events…" />}
      {page?.ledgerState === 'Altered' && (
        <StateMessage kind="error" title="Ledger verification found altered evidence">
          {page.verificationProblem ?? 'The ledger or its checkpoint did not verify.'}
        </StateMessage>
      )}
      {page?.ledgerState === 'Unavailable' && (
        <StateMessage kind="error" title="Ledger evidence is unavailable">
          {page.verificationProblem ?? 'The ledger could not be verified.'}
        </StateMessage>
      )}
      {verified && (
        <p role="status" className="muted">
          Ledger: <EvidenceBadge state={page.ledgerState} />
          {page.matchingEvents !== null && ` Showing ${events.length} of ${page.matchingEvents} matching events.`}
        </p>
      )}

      {selected !== null && <LedgerEventPanel sequence={selected} onClose={() => setSelected(null)} onOpenOrder={onOpenOrder} />}

      {verified && events.length === 0 && !loading && <StateMessage kind="empty" title="No matching ledger events" />}
      {verified && events.length > 0 && (
        <DataTable
          label="Ledger events"
          rows={events}
          rowKey={(e) => e.sequence}
          selected={(e) => e.sequence === selected}
          columns={[
            { name: 'Sequence', kind: 'number', cell: (e) => e.sequence },
            { name: 'Time', kind: 'fixed', cell: (e) => whenExactly(e.occurredAtUtc) },
            {
              name: 'Order or request',
              kind: 'fixed',
              cell: (e) => (
                <>
                  {referenceOf(e)}
                  {e.requestId && e.orderNumber && <span className="table__sub">{e.orderNumber}</span>}
                </>
              ),
            },
            { name: 'Event', cell: (e) => words(e.eventType) },
            { name: 'Actor', cell: (e) => e.actor },
            { name: 'Outcome', cell: (e) => <OutcomeBadge outcome={e.outcome} /> },
            { name: 'Reason', cell: (e) => e.reasonCode && <ReasonCodes text={e.reasonCode} /> },
            { name: 'Evidence', cell: (e) => <EvidenceBadge state={e.evidenceState} /> },
            {
              name: 'Details',
              kind: 'action',
              cell: (e) => (
                <button type="button" className="btn btn--secondary btn--small" onClick={() => setSelected(e.sequence)} aria-label={`Inspect event ${e.sequence}`}>
                  Inspect
                </button>
              ),
            },
          ]}
        />
      )}
      {verified && next !== null && (
        <button type="button" className="btn btn--secondary more" onClick={() => void load(filter, next)} disabled={loading}>
          {filter.sort === 'oldest' ? 'Show newer events' : 'Show older events'}
        </button>
      )}
    </Page>
  );
}
