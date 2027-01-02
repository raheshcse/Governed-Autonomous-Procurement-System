import { RefreshCw } from 'lucide-react';
import { useState } from 'react';
import type { OutcomeState, ProcurementOutcome, ProcurementRunResponse, ProposalOffer, SubmittedOrder, ValidationStatus } from '../../api/types';
import { formatMoney } from '../../utils/format';
import { SupplierStatusBadge } from '../common/Badges';
import { Facts } from '../common/Page';
import { OutcomeNotice } from '../orders/OutcomeNotice';
import { CheckRow } from '../orders/parts';
import { SubmitOrder, SubmittedNotice } from '../orders/SubmitOrder';

const CHECK_LABEL: Record<ValidationStatus, string> = {
  Passed: 'Passed',
  Failed: 'Failed',
  Unknown: 'Unknown',
  NotApplicable: 'Not applicable',
};

const TONE: Record<OutcomeState, 'ok' | 'warn' | 'bad'> = { Ready: 'ok', CostCentreNeeded: 'warn', NotVerified: 'warn', Outdated: 'warn', CannotProceed: 'bad' };

/** The server refused the submission because the catalogue is different by now. The next time the chat is opened, the server says the same. */
const OUTDATED: ProcurementOutcome = {
  state: 'Outdated', title: 'This recommendation needs to be refreshed.', message: 'The product, its price or its supplier has changed since it was made, so it can no longer be submitted.',
  reasons: [], nextSteps: ['Get an updated recommendation.'], canSubmit: false,
};

function Checks({ offer }: { offer: ProposalOffer }) {
  return (
    <ul className="checks" aria-label={`Checks of ${offer.productName}`}>
      {offer.checks.map((c) => (
        <CheckRow key={c.code} status={c.status}>
          <strong>{CHECK_LABEL[c.status]}:</strong> {c.message}
        </CheckRow>
      ))}
    </ul>
  );
}

function List({ title, items }: { title: string; items: string[] }) {
  if (items.length === 0) return null;
  return (
    <div className="run__section">
      <h2 className="run__heading">{title}</h2>
      <ul className="list">
        {items.map((text) => (
          <li key={text}>{text}</li>
        ))}
      </ul>
    </div>
  );
}

const money = (offer: ProposalOffer, cents: number | null) => (cents === null ? 'Unknown' : formatMoney(cents, offer.currency));

/** What, from whom, how many and for how much. The rest can be opened. */
function Offer({ offer, run }: { offer: ProposalOffer; run: ProcurementRunResponse }) {
  const { costCentre } = run;
  return (
    <>
      <p className="run__name">{offer.productName}</p>
      <Facts
        rows={[
          ['Supplier', offer.supplierName],
          ['Quantity', offer.requestedQuantity ?? 'Unknown'],
          ['Total', <strong>{money(offer, offer.totalCents)}</strong>],
          run.outcome?.state === 'Ready' && ['Budget', 'Within your available budget.'],
          Boolean(costCentre) && ['Cost centre', `${costCentre?.code}${costCentre?.department ? ` (${costCentre.department})` : ''}`],
        ]}
      />
      <details>
        <summary>Product details</summary>
        <Facts
          rows={[
            ['Unit price', `${money(offer, offer.unitPriceCents)} / ${offer.unitOfMeasure}`],
            ['Stock on hand', !offer.tracksStock ? 'Not tracked' : offer.stockQuantity === null ? 'Unknown' : String(offer.stockQuantity)],
            ['Supplier status', <SupplierStatusBadge status={offer.supplierStatus} />],
            ['Category', offer.categoryName],
            ['SKU', offer.sku],
          ]}
        />
        <Checks offer={offer} />
      </details>
    </>
  );
}

interface Props {
  run: ProcurementRunResponse;
  costCentreCode?: string | null;
  costCentres?: string[];
  /** Sends a new message in this conversation. Missing while the agent is working. */
  onAsk?: (text: string) => void;
}

/** Shows the result of an agent run to its requester: what is recommended, whether it can go on, and the next step. Everything is backend data; this component decides nothing. */
export function RunResponseCard({ run, costCentreCode = null, costCentres = [], onAsk }: Props) {
  const { proposal } = run;
  // From the server when a saved chat is read again, and from the submission itself until then. Either way there is no form for a recommendation that has an order.
  const [justSubmitted, setJustSubmitted] = useState<SubmittedOrder | null>(null);
  const [outdated, setOutdated] = useState(false);
  const order = justSubmitted ?? run.submittedOrder ?? null;
  const outcome = order ? null : outdated ? OUTDATED : run.outcome ?? null;
  const stopped = outcome !== null && !outcome.canSubmit;
  const again = proposal && outcome && (outcome.state === 'Outdated' || outcome.state === 'NotVerified') ? `Recommend ${proposal.recommended.requestedQuantity ?? ''} ${proposal.recommended.productName}` : null;
  return (
    <div className="run" data-status={run.status}>
      {run.status === 'ClarificationNeeded' && <List title="Questions before I search" items={run.missingInformation.map((m) => m.question)} />}

      {outcome && <OutcomeNotice title={outcome.title} message={outcome.message} reasons={outcome.reasons} nextSteps={outcome.nextSteps} tone={TONE[outcome.state]} />}
      {again && onAsk && (
        <div className="actions">
          <button type="button" className="btn btn--primary btn--small" onClick={() => onAsk(again)}>
            <RefreshCw size={14} aria-hidden="true" /> {outcome?.state === 'Outdated' ? 'Get an updated recommendation' : 'Check again'}
          </button>
        </div>
      )}

      {proposal && (
        <div className="run__section">
          <h2 className="run__heading">{stopped ? 'The option we found' : 'Recommended option'}</h2>
          <Offer offer={proposal.recommended} run={{ ...run, outcome }} />
        </div>
      )}

      {proposal && run.recommendationId && (order || outcome?.canSubmit) && (
        <div className="run__section">
          <h2 className="run__heading">{order ? 'Your order' : 'Submit this request'}</h2>
          {!justSubmitted && order ? (
            <SubmittedNotice {...order} />
          ) : (
            <SubmitOrder
              recommendationId={run.recommendationId}
              costCentreCode={run.costCentre?.code ?? costCentreCode}
              costCentres={costCentres}
              onSubmitted={({ summary }) => setJustSubmitted({ id: summary.id, orderNumber: summary.orderNumber, status: summary.status, submittedAtUtc: summary.submittedAtUtc })}
              onOutdated={() => setOutdated(true)}
            />
          )}
        </div>
      )}

      {proposal && (
        <>
          {/* The AI wrote why it chose this before the checks. Beside a result that stops it, that would only confuse. */}
          {!stopped && (
            <div className="run__section">
              <h2 className="run__heading">Why this option</h2>
              <p>{proposal.explanation}</p>
              <p className="muted">The AI wrote this explanation. The server calculated the prices and totals and did the checks.</p>
            </div>
          )}
          <List title="Alternatives" items={proposal.alternatives.map((a) => `${a.productName}, ${a.supplierName}, ${a.totalCents === null ? 'total unknown' : formatMoney(a.totalCents, a.currency)}`)} />
        </>
      )}

      {run.warnings.length > 0 && (
        <div className="notice notice--warn" role="note" aria-label="Please note">
          <strong>Please note</strong>
          <ul>
            {run.warnings.map((w) => (
              <li key={w}>{w}</li>
            ))}
          </ul>
        </div>
      )}
      {proposal && <List title="Not known" items={proposal.unknowns} />}
      <List title="Assumptions" items={run.assumptions} />

      {run.rejectedCandidates.length > 0 && (
        <details className="run__section">
          <summary>
            {run.rejectedCandidates.length} {run.rejectedCandidates.length === 1 ? 'option' : 'options'} that could not be recommended
          </summary>
          <div className="stack">
            {run.rejectedCandidates.map((r) => (
              <div key={r.productId}>
                <strong>{r.productName}</strong> ({r.supplierName})
                <Checks offer={r} />
              </div>
            ))}
          </div>
        </details>
      )}

      <p className="run__notice">
        {order ? `This recommendation was submitted as ${order.orderNumber}. One recommendation can become one order only. For another order, ask for a new recommendation.` : run.notice}
      </p>
    </div>
  );
}
