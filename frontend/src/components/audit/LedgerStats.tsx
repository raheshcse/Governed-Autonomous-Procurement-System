import type { LedgerSummary } from '../../api/ledgerEvents';
import { Stats } from '../common/Page';
import { when, words } from '../orders/parts';

const SHORT_REQUEST = 'REQ-'.length + 8;

/** The order number, or for a request the beginning of its reference. The filter finds the request by exactly this. */
export const referenceOf = (e: { orderNumber: string | null; requestId?: string | null }) => e.requestId?.slice(0, SHORT_REQUEST) ?? e.orderNumber ?? '–';

const badWhenAny = (value: number | null) => (value ? 'red' : undefined);

/** Every number is the server's. One that could not be established is said to be unknown, never shown as zero. */
export function LedgerStats({ summary }: { summary: LedgerSummary }) {
  return (
    <Stats
      label="Overview"
      stats={[
        { name: 'Ledger events', value: summary.ledgerEvents },
        { name: 'Verified', value: summary.verified },
        { name: 'Altered', value: summary.altered, tone: badWhenAny(summary.altered) },
        { name: 'Unconfirmed', value: summary.unconfirmed, tone: badWhenAny(summary.unconfirmed) },
        { name: 'Unavailable', value: summary.unavailable, tone: badWhenAny(summary.unavailable) },
        { name: 'Related orders', value: summary.relatedOrders },
      ]}
    />
  );
}

/** Stored events that the ledger does not have. */
export function UnrecordedEvents({ summary }: { summary: LedgerSummary }) {
  if (summary.ledgerEvents === null || summary.unavailableEvents.length === 0) return null;
  return (
    <div className="form__error" role="alert">
      Stored events without a ledger entry
      {summary.unavailable > summary.unavailableEvents.length && ` (the latest ${summary.unavailableEvents.length} of ${summary.unavailable})`}:
      <ul>
        {summary.unavailableEvents.map((e, i) => (
          <li key={i}>
            {referenceOf(e)}, {words(e.eventType)}, {when(e.occurredAtUtc)}
          </li>
        ))}
      </ul>
    </div>
  );
}
