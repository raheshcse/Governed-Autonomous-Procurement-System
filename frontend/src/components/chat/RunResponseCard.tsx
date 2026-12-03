import type { ProcurementRunResponse, ProposalOffer, ValidationStatus } from '../../api/types';
import { formatMoney } from '../../utils/format';
import { SupplierStatusBadge } from '../common/Badges';

const CHECK_LABEL: Record<ValidationStatus, string> = {
  Passed: 'Passed',
  Failed: 'Failed',
  Unknown: 'Unknown',
  NotApplicable: 'Not applicable',
};

function Checks({ offer }: { offer: ProposalOffer }) {
  return (
    <ul className="checks" aria-label={`Validation checks for ${offer.productName}`}>
      {offer.checks.map((c) => (
        <li key={c.code} className={`check check--${c.status.toLowerCase()}`}>
          <strong>{CHECK_LABEL[c.status]}:</strong> {c.message}
        </li>
      ))}
    </ul>
  );
}

function OfferSummary({ offer }: { offer: ProposalOffer }) {
  return (
    <dl className="offer">
      <div><dt>Supplier</dt><dd>{offer.supplierName} <SupplierStatusBadge status={offer.supplierStatus} /></dd></div>
      <div><dt>SKU</dt><dd>{offer.sku}</dd></div>
      <div><dt>Quantity</dt><dd>{offer.requestedQuantity ?? 'Unknown'}</dd></div>
      <div><dt>Unit price</dt><dd>{formatMoney(offer.unitPriceCents, offer.currency)} / {offer.unitOfMeasure}</dd></div>
      <div><dt>Subtotal</dt><dd>{offer.subtotalCents === null ? 'Unknown' : formatMoney(offer.subtotalCents, offer.currency)}</dd></div>
      <div><dt>Total</dt><dd>{offer.totalCents === null ? 'Unknown' : formatMoney(offer.totalCents, offer.currency)}</dd></div>
    </dl>
  );
}

/** Shows the structured result of an agent run. Everything shown is backend data; this component calculates nothing. */
export function RunResponseCard({ run }: { run: ProcurementRunResponse }) {
  const proposal = run.proposal;
  return (
    <div className="run" data-status={run.status}>
      {run.status === 'ClarificationNeeded' && (
        <div className="run__section">
          <h3 className="run__heading">Questions before I search</h3>
          <ul className="run__list">
            {run.missingInformation.map((m) => (
              <li key={m.field}>{m.question}</li>
            ))}
          </ul>
        </div>
      )}

      {proposal && (
        <div className="run__section">
          <h3 className="run__heading">Recommended option</h3>
          <p className="run__name">{proposal.recommended.productName}</p>
          <OfferSummary offer={proposal.recommended} />
          <Checks offer={proposal.recommended} />
          <p className="run__explanation">
            <strong>AI explanation</strong> (prices and totals above are calculated by the backend): {proposal.explanation}
          </p>

          {proposal.alternatives.length > 0 && (
            <>
              <h3 className="run__heading">Alternatives</h3>
              <ul className="run__list">
                {proposal.alternatives.map((a) => (
                  <li key={a.productId}>
                    {a.productName}, {a.supplierName}, {a.totalCents === null ? 'total unknown' : formatMoney(a.totalCents, a.currency)}
                  </li>
                ))}
              </ul>
            </>
          )}

          {proposal.unknowns.length > 0 && (
            <>
              <h3 className="run__heading">Not known</h3>
              <ul className="run__list">
                {proposal.unknowns.map((u) => (
                  <li key={u}>{u}</li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}

      {run.warnings.length > 0 && (
        <div className="run__section run__section--warn" role="note" aria-label="Validation warnings">
          <h3 className="run__heading">Warnings</h3>
          <ul className="run__list">
            {run.warnings.map((w) => (
              <li key={w}>{w}</li>
            ))}
          </ul>
        </div>
      )}

      {run.assumptions.length > 0 && (
        <div className="run__section">
          <h3 className="run__heading">Assumptions</h3>
          <ul className="run__list">
            {run.assumptions.map((a) => (
              <li key={a}>{a}</li>
            ))}
          </ul>
        </div>
      )}

      {run.rejectedCandidates.length > 0 && (
        <details className="run__section">
          <summary>{run.rejectedCandidates.length} candidate(s) did not pass validation</summary>
          <ul className="run__list">
            {run.rejectedCandidates.map((r) => (
              <li key={r.productId}>
                <strong>{r.productName}</strong> ({r.supplierName})
                <Checks offer={r} />
              </li>
            ))}
          </ul>
        </details>
      )}

      <p className="run__notice">{run.notice}</p>
    </div>
  );
}
