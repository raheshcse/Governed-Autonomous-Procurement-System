import { useState } from 'react';
import { getEvidence, type OrderEvidence } from '../../api/orders';
import { messageOf } from '../account/form';
import { Badge } from '../common/Badges';
import { DataTable } from '../common/DataTable';
import { Facts, Panel } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { EvidenceBadge, when, whenExactly, words } from './parts';

/** The recorded evidence of one order and what checking it showed. Loaded only when asked for. */
export function EvidenceView({ orderId, ledgerHref }: { orderId: number; ledgerHref?: string }) {
  const [evidence, setEvidence] = useState<OrderEvidence | null>(null);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      setEvidence(await getEvidence(orderId));
    } catch (e) {
      setEvidence(null);
      setError(messageOf(e));
    } finally {
      setLoading(false);
    }
  };

  return (
    <Panel title="Audit evidence" actions={ledgerHref && <a href={ledgerHref}>Ledger events of this order</a>}>
      {!evidence && <p className="muted">Checks the stored order, its decisions and its events against their hashes, signatures and the ledger.</p>}
      <div className="actions">
        <button type="button" className="btn btn--secondary" onClick={() => void load()} disabled={loading}>
          {evidence ? 'Check again' : 'Show and check the evidence'}
        </button>
      </div>
      {loading && <StateMessage kind="loading" title="Checking the evidence…" />}
      {error && (
        <StateMessage kind="error" title="The evidence could not be checked">
          {error}
        </StateMessage>
      )}
      {evidence && !loading && <Evidence evidence={evidence} />}
    </Panel>
  );
}

function Evidence({ evidence }: { evidence: OrderEvidence }) {
  return (
    <>
      <p>
        Result: <EvidenceBadge state={evidence.overall} /> <span className="muted">checked {when(evidence.checkedAtUtc)}</span>
      </p>
      {evidence.problems.length > 0 && (
        <div className="form__error">
          <ul aria-label="Evidence problems">
            {evidence.problems.map((p) => (
              <li key={p}>{p}</li>
            ))}
          </ul>
        </div>
      )}
      <Facts
        rows={[
          ['Stored order matches its hash', <EvidenceBadge state={evidence.snapshotIntegrity} />],
          ['Same content as governance cleared', <EvidenceBadge state={evidence.queueBinding} />],
          ['Evidence ledger', <><EvidenceBadge state={evidence.ledger.sound ? 'Verified' : 'NotVerified'} /> {evidence.ledger.sound ? `${evidence.ledger.entries} entries` : evidence.ledger.problem}</>],
          ['Snapshot hash', <code>{evidence.snapshotHash}</code>, true],
        ]}
      />

      {evidence.approvals.length > 0 && (
        <>
          <h3>Signatures of the human decisions</h3>
          <DataTable
            label="Decision signatures"
            rows={evidence.approvals}
            rowKey={(a) => a.decidedAtUtc}
            columns={[
              { name: 'Decision', cell: (a) => `${a.decision}${a.superseded ? ' (no longer counts)' : ''}` },
              { name: 'By', cell: (a) => a.approver },
              { name: 'Time', kind: 'fixed', cell: (a) => when(a.decidedAtUtc) },
              { name: 'Signature', cell: (a) => <EvidenceBadge state={a.signature} /> },
            ]}
          />
        </>
      )}

      {evidence.governanceDecisions.length > 0 && (
        <>
          <h3>Governance evaluations</h3>
          <DataTable
            label="Governance decisions"
            rows={evidence.governanceDecisions}
            rowKey={(d) => d.decisionId}
            columns={[
              { name: 'Checked at', cell: (d) => d.stage },
              { name: 'Outcome', cell: (d) => words(d.outcome) },
              { name: 'Specification', cell: (d) => `${d.specificationName ?? 'Unknown'} ${d.specificationVersion ?? ''}` },
              {
                name: 'Conditions',
                cell: (d) => (
                  <span className="actions">
                    {[...d.conditions].sort((a, b) => a.code.localeCompare(b.code)).map((c) => (
                      <Badge key={c.code} tone={c.passed ? 'green' : 'red'}>
                        {c.code} {c.passed ? 'passed' : 'failed'}
                        {c.gamma !== null && c.gamma !== undefined && `, Gamma ${c.gamma.toFixed(2)}`}
                      </Badge>
                    ))}
                  </span>
                ),
              },
              { name: 'Register', cell: (d) => <EvidenceBadge state={d.register} /> },
            ]}
          />
        </>
      )}

      <h3>Events</h3>
      <DataTable
        label="Events of this order"
        rows={evidence.events.map((e, i) => ({ ...e, key: e.eventId ?? i }))}
        rowKey={(e) => e.key}
        columns={[
          { name: 'Time', kind: 'fixed', cell: (e) => whenExactly(e.occurredAtUtc) },
          { name: 'Event', cell: (e) => words(e.eventType) },
          { name: 'By', cell: (e) => e.actor },
          { name: 'Outcome', cell: (e) => e.outcome },
          { name: 'Ledger entry', kind: 'number', cell: (e) => e.ledgerSequence },
          { name: 'Integrity', cell: (e) => <EvidenceBadge state={e.integrity} /> },
        ]}
      />
      <details>
        <summary>Signed order content</summary>
        <pre className="snapshot">{evidence.snapshot}</pre>
      </details>
    </>
  );
}
