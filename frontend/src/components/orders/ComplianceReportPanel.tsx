import { Download } from 'lucide-react';
import { useState, type FormEvent } from 'react';
import { complianceCsvUrl, getComplianceReport, ORDER_STATUSES, type ComplianceReport, type Count, type ReportFilter } from '../../api/orders';
import { hrefOf } from '../../auth/views';
import { formatMoney } from '../../utils/format';
import { messageOf } from '../account/form';
import { DataTable } from '../common/DataTable';
import { Bars, Facts, Page, Panel } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { EvidenceBadge, OrderStatusBadge, STATUS_TEXT, when, words } from './parts';

function Counts({ title, counts, text = words }: { title: string; counts: Count[]; text?: (name: string) => string }) {
  return (
    <Panel title={title}>
      <Bars empty="None." rows={counts.map((c) => ({ key: c.name, name: text(c.name), count: c.count }))} />
    </Panel>
  );
}

const statusText = (name: string) => STATUS_TEXT[name as keyof typeof STATUS_TEXT] ?? name;

/** For the Auditor: a report built from the recorded evidence at the time of asking. */
export function ComplianceReportPanel() {
  const [filter, setFilter] = useState<ReportFilter>({ from: '', to: '', costCentre: '', status: '' });
  const [report, setReport] = useState<ComplianceReport | null>(null);
  const [asked, setAsked] = useState<ReportFilter>(filter);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const change = (part: Partial<ReportFilter>) => setFilter((f) => ({ ...f, ...part }));

  const build = async (event: FormEvent) => {
    event.preventDefault();
    setLoading(true);
    setError(null);
    setReport(null);
    try {
      setReport(await getComplianceReport(filter));
      setAsked(filter);
    } catch (e) {
      setError(messageOf(e));
    } finally {
      setLoading(false);
    }
  };

  return (
    <Page name="report" title="Compliance report" intro="Built from the recorded evidence at the moment you ask. It describes the records of this system and certifies nothing.">
      <form className="filters" onSubmit={build} aria-label="What the report covers">
        <label className="field">
          Submitted from
          <input className="input" type="date" value={filter.from} max={filter.to || undefined} onChange={(e) => change({ from: e.target.value })} />
        </label>
        <label className="field">
          Submitted to
          <input className="input" type="date" value={filter.to} min={filter.from || undefined} onChange={(e) => change({ to: e.target.value })} />
        </label>
        <label className="field">
          Cost centre
          <input className="input" value={filter.costCentre} maxLength={40} onChange={(e) => change({ costCentre: e.target.value })} />
        </label>
        <label className="field">
          Order status
          <select className="input" value={filter.status} onChange={(e) => change({ status: e.target.value as ReportFilter['status'] })}>
            <option value="">All</option>
            {ORDER_STATUSES.map((s) => (
              <option key={s} value={s}>
                {STATUS_TEXT[s]}
              </option>
            ))}
          </select>
        </label>
        <div className="actions">
          <button type="submit" className="btn btn--primary" disabled={loading}>
            Build report
          </button>
        </div>
      </form>
      {loading && <StateMessage kind="loading" title="Building the report…" />}
      {error && (
        <StateMessage kind="error" title="The report could not be built">
          {error}
        </StateMessage>
      )}
      {report && (
        <>
          <Panel
            title={`${report.orderCount} ${report.orderCount === 1 ? 'order' : 'orders'}`}
            actions={
              <a className="btn btn--secondary btn--small" href={complianceCsvUrl(asked)} download>
                <Download size={14} aria-hidden="true" /> Download as CSV
              </a>
            }
          >
            <p className="muted">
              Built {when(report.generatedAtUtc)}. {report.truncated && 'Only the newest are included: narrow the filter. '}
              {report.notice}
            </p>
            <Facts
              rows={[
                ['Evidence ledger', <><EvidenceBadge state={report.ledger.sound ? 'Verified' : 'NotVerified'} /> {report.ledger.sound ? `${report.ledger.entries} entries` : report.ledger.problem}</>],
                ['Execution failures', report.executionFailures],
                ['Security incidents', report.securityIncidents.length],
                ['Policy exceptions', report.policyExceptions.length === 0 ? 'None found' : report.policyExceptions.join(' '), true],
              ]}
            />
          </Panel>
          <div className="halves">
            <Counts title="Orders by status" counts={report.byStatus} text={statusText} />
            <Counts title="Human decisions" counts={report.decisions} />
            <Counts title="Failed governance conditions" counts={report.failedConditions} text={(name) => name} />
            <Counts title="Signature checks" counts={report.cryptographicResults} />
            <Counts title="Evidence checks" counts={report.evidenceResults} />
          </div>
          {report.securityIncidents.length > 0 && (
            <Panel title="Security incidents of these orders">
              <DataTable
                label="Security incidents of these orders"
                rows={report.securityIncidents}
                rowKey={(i) => `${i.occurredAtUtc}-${i.orderNumber}-${i.reasonCode}`}
                columns={[
                  { name: 'Time', kind: 'fixed', cell: (i) => when(i.occurredAtUtc) },
                  { name: 'Order', kind: 'fixed', cell: (i) => i.orderNumber },
                  { name: 'What happened', cell: (i) => i.summary },
                  { name: 'By', cell: (i) => i.actor },
                  { name: 'Reason', cell: (i) => i.reasonCode },
                ]}
              />
            </Panel>
          )}
          {report.orders.length > 0 && (
            <DataTable
              label="Orders in the report"
              rows={report.orders}
              rowKey={(o) => o.orderId}
              columns={[
                { name: 'Order', kind: 'fixed', cell: (o) => <a href={hrefOf('orders', o.orderId)}>{o.orderNumber}</a> },
                { name: 'Status', cell: (o) => <OrderStatusBadge status={o.status} /> },
                { name: 'Requester', cell: (o) => o.requester },
                { name: 'Total', kind: 'number', cell: (o) => formatMoney(o.totalCents, o.currency) },
                { name: 'Decision', cell: (o) => (o.decision ? `${o.decision} by ${o.approver}` : 'None') },
                { name: 'Evidence', cell: (o) => <div><EvidenceBadge state={o.evidence} />{o.problems.length > 0 && <span className="table__sub">{o.problems.join(' ')}</span>}</div> },
              ]}
            />
          )}
        </>
      )}
    </Page>
  );
}
