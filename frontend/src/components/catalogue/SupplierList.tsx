import type { SupplierDto } from '../../api/types';
import { formatDate } from '../../utils/format';
import { SupplierStatusBadge } from '../common/Badges';
import { DataTable } from '../common/DataTable';

export function SupplierList({ suppliers, onShowProducts }: { suppliers: SupplierDto[]; onShowProducts: (supplierId: number) => void }) {
  return (
    <DataTable
      label="Suppliers"
      rows={suppliers}
      rowKey={(s) => s.id}
      columns={[
        { name: 'Supplier', cell: (s) => <strong>{s.name}</strong> },
        { name: 'Approval status', cell: (s) => <SupplierStatusBadge status={s.complianceStatus} /> },
        { name: 'In the catalogue since', kind: 'fixed', cell: (s) => formatDate(s.createdAtUtc) },
        {
          name: 'Products',
          kind: 'fixed',
          cell: (s) => (
            <button type="button" className="link" onClick={() => onShowProducts(s.id)} aria-label={`Show the products of ${s.name}`}>
              {s.productCount} {s.productCount === 1 ? 'product' : 'products'}
            </button>
          ),
        },
      ]}
    />
  );
}
