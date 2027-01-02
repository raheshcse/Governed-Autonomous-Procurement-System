import type { OrderSummary } from '../../api/orders';
import { formatMoney } from '../../utils/format';
import { Badge } from '../common/Badges';
import { DataTable, type Column } from '../common/DataTable';
import { OrderStatusBadge, waitingDays, when } from './parts';

interface Props {
  label: string;
  orders: OrderSummary[];
  onOpen: (id: number) => void;
  /** The overview shows fewer columns. */
  short?: boolean;
  /** A requester sees only the own orders, so the requester is not a column. */
  own?: boolean;
}

/** Orders as the server gave them. An Administrator gets no contents, so those columns are left out instead of being empty. */
export function OrderTable({ label, orders, onOpen, short = false, own = false }: Props) {
  const contents = orders.some((o) => o.productName !== '');
  const columns: (Column<OrderSummary> | false)[] = [
    { name: 'Order', kind: 'fixed', cell: (o) => <strong>{o.orderNumber}</strong> },
    {
      name: 'Status',
      cell: (o) => {
        const days = waitingDays(o.status, o.submittedAtUtc);
        return (
          <span className="actions">
            <OrderStatusBadge status={o.status} own={own} />
            {days !== null && <Badge tone="amber">Waiting {days} days</Badge>}
          </span>
        );
      },
    },
    contents && {
      name: 'Item',
      kind: 'wide',
      cell: (o) => (
        <div>
          {o.quantity} × {o.productName}
          <span className="table__sub">{o.supplierName}</span>
        </div>
      ),
    },
    { name: 'Total', kind: 'number', cell: (o) => formatMoney(o.totalCents, o.currency) },
    short || own
      ? { name: 'Cost centre', cell: (o) => <div>{o.costCentreCode}<span className="table__sub">{o.department}</span></div> }
      : { name: 'Requested by', cell: (o) => <div>{o.requesterName}<span className="table__sub">{o.department}, {o.costCentreCode}</span></div> },
    { name: 'Submitted', cell: (o) => when(o.submittedAtUtc) },
    {
      name: 'Action',
      kind: 'action',
      cell: (o) => (
        <button type="button" className={`btn btn--small ${o.actions.includes('approve') ? 'btn--primary' : 'btn--secondary'}`} onClick={() => onOpen(o.id)}>
          {o.actions.includes('approve') ? 'Review and decide' : 'Open'} <span className="sr-only">order {o.orderNumber}</span>
        </button>
      ),
    },
  ];
  return <DataTable label={label} rows={orders} rowKey={(o) => o.id} columns={columns.filter((c) => c !== false)} />;
}
