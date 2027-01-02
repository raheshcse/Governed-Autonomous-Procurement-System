import { CircleCheck, CircleX, Clock, TriangleAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import type { SupplierComplianceStatus } from '../../api/types';
import { STOCK_LABEL, type StockLevel } from '../../utils/catalogue';
import { STATUS_LABEL } from '../../utils/format';

export type Tone = 'green' | 'amber' | 'red' | 'blue' | 'neutral' | 'grey';

const ICON = { green: CircleCheck, amber: Clock, red: CircleX };

/** A state in words. The colour and the shape of the icon repeat the words; they are never the only signal. */
export function Badge({ tone, icon = true, children }: { tone: Tone; icon?: boolean; children: ReactNode }) {
  const Icon = icon && tone in ICON ? ICON[tone as keyof typeof ICON] : null;
  return (
    <span className={`badge badge--tone-${tone}`}>
      {Icon && <Icon size={12} aria-hidden="true" />}
      {children}
    </span>
  );
}

const SUPPLIER_TONE: Record<SupplierComplianceStatus, Tone> = { Approved: 'green', Pending: 'amber', Suspended: 'red', Blocked: 'red' };

/** Supplier compliance status as stored in the catalogue. */
export function SupplierStatusBadge({ status }: { status: SupplierComplianceStatus }) {
  return <Badge tone={SUPPLIER_TONE[status]}>{STATUS_LABEL[status]}</Badge>;
}

const STOCK_TONE: Record<StockLevel, Tone> = { 'in-stock': 'green', 'below-reorder': 'amber', 'out-of-stock': 'red', 'not-tracked': 'neutral' };

export function StockBadge({ level }: { level: StockLevel }) {
  return (
    <Badge tone={STOCK_TONE[level]} icon={level !== 'below-reorder'}>
      {level === 'below-reorder' && <TriangleAlert size={12} aria-hidden="true" />}
      {STOCK_LABEL[level]}
    </Badge>
  );
}
