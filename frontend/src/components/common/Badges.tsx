import type { SupplierComplianceStatus } from '../../api/types';
import { STOCK_LABEL, type StockLevel } from '../../utils/catalogue';
import { STATUS_LABEL } from '../../utils/format';

/** Supplier compliance status as stored in the catalogue. Colour is never the only signal: the text is always shown. */
export function SupplierStatusBadge({ status }: { status: SupplierComplianceStatus }) {
  return <span className={`badge badge--supplier-${status.toLowerCase()}`}>{STATUS_LABEL[status]}</span>;
}

export function StockBadge({ level }: { level: StockLevel }) {
  return <span className={`badge badge--stock-${level}`}>{STOCK_LABEL[level]}</span>;
}
