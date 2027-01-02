import { X } from 'lucide-react';
import { useEffect, useRef, useState, type ReactNode } from 'react';
import { getLedgerEvent, type LedgerEventDetail, type SignatureCheck } from '../../api/ledgerEvents';
import { messageOf } from '../account/form';
import { StateMessage } from '../common/StateMessage';
import { Conditions, EvidenceBadge, OutcomeBadge, whenExactly, words } from '../orders/parts';

const STATE_MEANING: Record<string, string> = {
  Verified: 'The stored event matches the hash in its ledger entry.',
  Altered: 'The stored event does not match its ledger entry. Do not rely on the stored text below.',
  Unconfirmed: 'The ledger has this entry, but the database has no matching event. The change may have been undone, or the row was removed.',
  Unavailable: 'The evidence could not be read.',
};

const Fact = ({ name, children }: { name: string; children: ReactNode }) => (
  <div>
    <dt>{name}</dt>
    <dd>{children ?? '–'}</dd>
  </div>
);

const Hash = ({ value }: { value: string | null }) => (value ? <code>{value}</code> : <>–</>);

function Signature({ check }: { check: SignatureCheck }) {
  return (
    <>
      <EvidenceBadge state={check.state} /> {check.algorithm}. It signs {check.signs}.{check.keyId && <> Key <Hash value={check.keyId} /></>}
    </>
  );
}

interface Props {
  sequence: number;
  onClose: () => void;
  onOpenOrder?: (orderId: number) => void;
}

/** One ledger event, read only: what happened, whether the evidence holds, and which governance evaluation it belongs to. */
export function LedgerEventPanel({ sequence, onClose, onOpenOrder }: Props) {
  const [detail, setDetail] = useState<LedgerEventDetail | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    const abort = new AbortController();
    setDetail(null);
    setError(null);
    getLedgerEvent(sequence, abort.signal)
      .then(setDetail)
      .catch((failure: unknown) => {
        if (!abort.signal.aborted) setError(messageOf(failure));
      });
    heading.current?.focus();
    return () => abort.abort();
  }, [sequence, attempt]);

  const event = detail?.event;
  const { information, integrity, governance, recorded } = detail ?? {};
  const subject = information?.subject;
  return (
    <section className="panel" aria-label={`Ledger event ${sequence}`}>
      <div className="panel__head">
        <h2 ref={heading} tabIndex={-1} className="panel__title">
          Event {sequence}
          {event && `: ${words(event.eventType)}`}
        </h2>
        <button type="button" className="btn btn--secondary btn--small" onClick={onClose}>
          <X size={14} aria-hidden="true" /> Close
        </button>
      </div>

      {error && <StateMessage kind="error" title="This event could not be loaded" onRetry={() => setAttempt((n) => n + 1)}>{error}</StateMessage>}
      {!detail && !error && <StateMessage kind="loading" title="Verifying the ledger and loading the event…" />}
      {detail && !event && (
        <StateMessage kind="error" title="The ledger could not be verified, so nothing is shown about this event">
          {detail.verificationProblem}
        </StateMessage>
      )}

      {event && recorded && integrity && (
        <>
          <p>
            <EvidenceBadge state={event.evidenceState} /> {STATE_MEANING[event.evidenceState]}
          </p>

          <h3>What happened</h3>
          <dl className="facts">
            <Fact name="Time">{whenExactly(event.occurredAtUtc)}</Fact>
            {event.requestId && <Fact name="Request for a recommendation">{event.requestId}</Fact>}
            <Fact name="Order">
              {event.orderNumber ?? 'None. No order was made from this request.'}
              {onOpenOrder && event.orderId !== null && (
                <button type="button" className="link" onClick={() => event.orderId !== null && onOpenOrder(event.orderId)}>
                  Open order {event.orderNumber}
                </button>
              )}
            </Fact>
            <Fact name="Outcome in the ledger"><OutcomeBadge outcome={recorded.outcome} /></Fact>
            <Fact name="Reason code in the ledger">{recorded.reasonCode}</Fact>
            <Fact name="Actor role in the ledger">{recorded.actorRole ?? 'System or not given'}</Fact>
            {information && (
              <>
                <Fact name="Actor">
                  {information.actor}
                  {information.actorRole && ` (${information.actorRole})`}
                </Fact>
                <Fact name="Kind of event">{words(information.category)}</Fact>
                <Fact name="Stored description">{information.summary}</Fact>
                <Fact name="Correlation id">{information.correlationId}</Fact>
              </>
            )}
            {subject?.productName && (
              <>
                <Fact name="Product">
                  {subject.productName} ({subject.sku}){subject.quantity !== null && `, quantity ${subject.quantity}`}
                </Fact>
                <Fact name="Supplier">
                  {subject.supplierName}
                  {subject.supplierStatus && ` (${subject.supplierStatus} at the time)`}
                </Fact>
              </>
            )}
            {subject && <Fact name="Cost centre">{subject.costCentreCode ?? 'Not given'}{subject.department && ` (${subject.department})`}</Fact>}
            <Fact name="Event id">{event.eventId}</Fact>
          </dl>

          <h3>Integrity</h3>
          {integrity.differences.length > 0 && (
            <p className="form__error" role="alert">
              Different from the ledger entry: {integrity.differences.join(', ')}.
            </p>
          )}
          <dl className="facts">
            <Fact name="Hash chain of the whole ledger"><EvidenceBadge state={integrity.hashChain} /></Fact>
            <Fact name="Record hash in the ledger"><Hash value={integrity.recordHash} /></Fact>
            <Fact name="Hash of the stored event now">{integrity.currentRecordHash ? <Hash value={integrity.currentRecordHash} /> : 'There is no stored event'}</Fact>
            <Fact name="Hash of this entry"><Hash value={integrity.entryHash} /></Fact>
            <Fact name="Hash of the entry before it"><Hash value={integrity.previousEntryHash} /></Fact>
            <Fact name={event.requestId ? 'Proposal hash' : 'Order content hash'}><Hash value={integrity.snapshotHash} /></Fact>
            <Fact name="Signature of this entry">{integrity.entrySignature === 'NotSigned' ? 'None. Single entries are not signed.' : integrity.entrySignature}</Fact>
            <Fact name="Signed checkpoint"><Signature check={integrity.checkpoint} /></Fact>
            <Fact name="Covered by the checkpoint">
              {integrity.coveredByCheckpoint ? `Yes, it reaches to sequence ${integrity.checkpointSequence}` : 'Not yet'}
            </Fact>
            {integrity.decision && <Fact name="Signature of the human decision"><Signature check={integrity.decision} /></Fact>}
          </dl>
          <p className="muted">{integrity.limits}</p>

          <h3>Governance</h3>
          {!governance && <p className="muted">No governance evaluation belongs to this event.</p>}
          {governance && (
            <>
              <dl className="facts">
                <Fact name="Specification">{governance.specificationName ? `${governance.specificationName}, version ${governance.specificationVersion}` : 'Not known'}</Fact>
                <Fact name="Evaluation id">{governance.decisionId}</Fact>
                <Fact name="Evaluated">{whenExactly(governance.evaluatedAtUtc)}{governance.stage && `, at ${governance.stage}`}</Fact>
                <Fact name="Outcome">
                  {governance.outcome}
                  {governance.outcomeMatchesRegister === false && ' (the ledger event says something else)'}
                </Fact>
                <Fact name="Decision register"><EvidenceBadge state={governance.register} /></Fact>
                <Fact name="Governance ledger">{governance.ledgerPersistence && words(governance.ledgerPersistence)}</Fact>
                <Fact name="Policy configuration hash"><Hash value={governance.policyConfigurationHash} /></Fact>
              </dl>
              {governance.conditions.length > 0 ? (
                <Conditions label="Invariants and preconditions" conditions={governance.conditions} />
              ) : (
                <p className="muted">The single conditions are not shown, because the evaluation event is: {words(governance.conditionsEvidence).toLowerCase()}.</p>
              )}
            </>
          )}
        </>
      )}
    </section>
  );
}
