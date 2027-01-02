import { getGovernance, type GovernanceCentre, type GovernanceGate } from '../../api/governance';
import { hrefOf } from '../../auth/views';
import { useLoad } from '../../hooks/useLoad';
import { Badge } from '../common/Badges';
import { DataTable } from '../common/DataTable';
import { Facts, Page, Panel, Stats } from '../common/Page';
import { Loaded } from '../common/StateMessage';
import { EvidenceBadge, GovernanceBadge, when } from '../orders/parts';

/** The rules that decide which orders may go to a human approver, and how they have decided. Nothing can be changed here. */
export function GovernancePage() {
  const governance = useLoad(getGovernance);
  return (
    <Page
      name="governance"
      title="Governance Centre"
      intro="The rules every order must pass before a person may approve it, and their results. Read only: the rules change with a new version of the program."
    >
      <Loaded from={governance} loading="Loading the governance rules…" failed="The Governance Centre could not be loaded">
        {(g) => <Centre centre={g} />}
      </Loaded>
    </Page>
  );
}

function Gates({ gates, failed }: { gates: GovernanceGate[]; failed: Map<string, number> }) {
  return (
    <ul className="gates">
      {gates.map((g) => {
        const count = failed.get(g.code) ?? 0;
        return (
          <li key={g.id} className="gate">
            <span className="gate__code">{g.code}</span>
            <div>
              <h3>{g.title}</h3>
              <p>{g.rule}</p>
              {g.gamma && (
                <p className="gate__formula">
                  Gamma = {g.gamma.formula}. It must be greater than {g.gamma.mustExceed.toFixed(2)} (threshold {g.gamma.threshold.toFixed(2)}, delta {g.gamma.delta.toFixed(2)}).
                </p>
              )}
            </div>
            <span className="gate__failed">{count === 0 ? 'No failure recorded' : `Failed ${count} time${count === 1 ? '' : 's'}`}</span>
          </li>
        );
      })}
    </ul>
  );
}

function Centre({ centre: { specification: s, gates, terminalStates, outcomes, assurance, recentChecks } }: { centre: GovernanceCentre }) {
  const failed = new Map(outcomes.failedConditions.map((c) => [c.name, c.count]));
  return (
    <>
      <Panel title="Active specification">
        <Facts
          rows={[
            ['Name', s.name],
            ['Version', s.version],
            ['Authority', s.authority],
            ['Escalation role', s.escalationRole],
            ['Active since', when(s.activatedAtUtc)],
            ['Checked before it became active', s.verifiedBeforeActivation ? <Badge tone="green">Yes</Badge> : <Badge tone="red">No</Badge>],
          ]}
        />
        <p className="muted">The authority and the escalation role are names in the specification. They are not signed-in people. “Active since” is the last start of the server.</p>
      </Panel>

      <Stats
        label="Governance results"
        stats={[
          { name: 'Checks of orders', value: outcomes.checks, note: `${outcomes.orders} orders${outcomes.truncated ? ', only the newest' : ''}` },
          { name: 'Cleared', value: outcomes.allowed, note: 'Cleared is not approved' },
          { name: 'Not cleared', value: outcomes.denied },
          { name: 'Not completed', value: outcomes.notCompleted, tone: outcomes.notCompleted > 0 ? 'amber' : undefined },
        ]}
      />

      <Panel title="Invariants">
        <p className="muted">Each one is true or false. If one is false, the order is not cleared.</p>
        <Gates gates={gates.filter((g) => g.kind === 'Invariant')} failed={failed} />
      </Panel>

      <Panel title="Preconditions with Gamma">
        <p className="muted">Gamma measures the room there is: what is available, divided by what the order needs. A value that cannot be computed counts as 0 and fails.</p>
        <Gates gates={gates.filter((g) => g.kind === 'Precondition')} failed={failed} />
      </Panel>

      <div className="halves">
        <Panel title="Terminal state">
          {terminalStates.map((t) => (
            <div key={t.name} className="stack">
              <h3>{t.name}</h3>
              <p>{t.description}</p>
              <p className="muted">
                {t.anyGateEntersIt ? 'At least one rule can enter it.' : 'No rule enters it now.'} {t.needsHumanToLeave && 'Only an authorised person could end it.'}
              </p>
            </div>
          ))}
        </Panel>
        <Panel title="Assurance">
          <Facts
            rows={[
              ['Order evidence ledger', <EvidenceBadge state={assurance.orderLedger} />],
              assurance.orderLedgerProblem !== null && ['Problem', assurance.orderLedgerProblem],
              ['Governance decision ledger', assurance.governanceLedgerOn ? <Badge tone="green">On</Badge> : <><Badge tone="neutral">Off</Badge> The decision register is used.</>],
              ['Signatures', assurance.signature],
              ['What this cannot show', assurance.limits, true],
            ]}
          />
        </Panel>
      </div>

      {recentChecks && (
        <Panel title="Latest checks of orders in your scope">
          {recentChecks.length === 0 ? (
            <p className="muted">No order in your scope was checked yet.</p>
          ) : (
            <DataTable
              label="Latest checks of orders in your scope"
              rows={recentChecks}
              rowKey={(c) => `${c.orderId}-${c.decisionId}-${c.occurredAtUtc}`}
              columns={[
                { name: 'Time', kind: 'fixed', cell: (c) => when(c.occurredAtUtc) },
                { name: 'Order', kind: 'fixed', cell: (c) => <a href={hrefOf('orders', c.orderId)}>{c.orderNumber}</a> },
                { name: 'Checked at', cell: (c) => c.stage },
                { name: 'Result', cell: (c) => <GovernanceBadge outcome={c.outcome} /> },
                { name: 'Failed conditions', cell: (c) => (c.failedConditions.length === 0 ? 'None' : c.failedConditions.join(', ')) },
                { name: 'Evaluation id', cell: (c) => c.decisionId && <code>{c.decisionId}</code> },
              ]}
            />
          )}
        </Panel>
      )}
      {!recentChecks && <p className="muted">Records of single checks and ledger entries are only for the Auditor.</p>}
    </>
  );
}
