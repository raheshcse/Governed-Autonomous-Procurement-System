import type { ProductDto } from '../../api/types';
import { stockLevel } from '../../utils/catalogue';
import { formatMoney } from '../../utils/format';
import { StockBadge, SupplierStatusBadge } from '../common/Badges';

interface Props {
  products: ProductDto[];
  onSelect: (id: number) => void;
}

export function ProductList({ products, onSelect }: Props) {
  return (
    <ul className="cards" aria-label="Products">
      {products.map((p) => (
        <li key={p.id}>
          <button type="button" className="card" onClick={() => onSelect(p.id)}>
            <span className="card__top">
              <span className="card__name">{p.name}</span>
              <span className="card__price">
                {formatMoney(p.unitPriceCents, p.currency)}
                <small> / {p.unitOfMeasure}</small>
              </span>
            </span>
            <span className="card__meta">
              {p.sku} · {p.category.name}
            </span>
            <span className="card__meta">{p.supplier.name}</span>
            <span className="card__badges">
              <StockBadge level={stockLevel(p)} />
              <SupplierStatusBadge status={p.supplier.complianceStatus} />
              {!p.isActive && <span className="badge badge--inactive">Inactive</span>}
            </span>
          </button>
        </li>
      ))}
    </ul>
  );
}
