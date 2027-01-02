import type { ProductDto } from '../../api/types';
import { stockLevel } from '../../utils/catalogue';
import { formatMoney } from '../../utils/format';
import { Badge, StockBadge, SupplierStatusBadge } from '../common/Badges';
import { DataTable } from '../common/DataTable';

interface Props {
  products: ProductDto[];
  onSelect: (id: number) => void;
}

export function ProductList({ products, onSelect }: Props) {
  return (
    <DataTable
      label="Products"
      rows={products}
      rowKey={(p) => p.id}
      columns={[
        {
          name: 'Product',
          cell: (p) => (
            <div>
              <button type="button" className="link" onClick={() => onSelect(p.id)}>
                {p.name}
              </button>{' '}
              {!p.isActive && <Badge tone="grey">Inactive</Badge>}
              <span className="table__sub">{p.category.name}</span>
            </div>
          ),
        },
        { name: 'SKU', kind: 'fixed', cell: (p) => p.sku },
        { name: 'Supplier', cell: (p) => <div>{p.supplier.name} <SupplierStatusBadge status={p.supplier.complianceStatus} /></div> },
        {
          name: 'Stock',
          cell: (p) => (
            <div>
              <StockBadge level={stockLevel(p)} />
              {p.tracksStock && p.stockQuantity !== null && <span className="table__sub">{p.stockQuantity} on hand</span>}
            </div>
          ),
        },
        { name: 'Unit price', kind: 'number', cell: (p) => <div>{formatMoney(p.unitPriceCents, p.currency)}<span className="table__sub">per {p.unitOfMeasure}</span></div> },
      ]}
    />
  );
}
