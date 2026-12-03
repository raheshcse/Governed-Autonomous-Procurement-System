import type { SupplierDto } from '../../api/types';
import { SupplierStatusBadge } from '../common/Badges';

export function SupplierList({ suppliers }: { suppliers: SupplierDto[] }) {
  return (
    <ul className="cards" aria-label="Suppliers">
      {suppliers.map((s) => (
        <li key={s.id} className="card card--static">
          <span className="card__top">
            <span className="card__name">{s.name}</span>
            <SupplierStatusBadge status={s.complianceStatus} />
          </span>
          <span className="card__meta">
            {s.productCount} {s.productCount === 1 ? 'product' : 'products'} in the catalogue
          </span>
        </li>
      ))}
    </ul>
  );
}
