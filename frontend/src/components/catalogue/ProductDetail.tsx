import { X } from 'lucide-react';
import { useEffect, useRef } from 'react';
import type { AttributeDefinitionDto, AttributeValue, ProductDto } from '../../api/types';
import { reorderLevel, stockLevel } from '../../utils/catalogue';
import { formatDate, formatMoney } from '../../utils/format';
import { StockBadge, SupplierStatusBadge } from '../common/Badges';

interface Props {
  product: ProductDto;
  definitions: AttributeDefinitionDto[];
  onClose: () => void;
}

function displayValue(value: AttributeValue | undefined): string {
  if (value === null || value === undefined) return '—';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  return String(value);
}

/** Read-only product details as modal dialog. Esc or the close button dismisses it. */
export function ProductDetail({ product, definitions, onClose }: Props) {
  const closeRef = useRef<HTMLButtonElement>(null);

  useEffect(() => {
    closeRef.current?.focus();
    const onKey = (e: KeyboardEvent) => e.key === 'Escape' && onClose();
    document.addEventListener('keydown', onKey);
    return () => document.removeEventListener('keydown', onKey);
  }, [onClose]);

  // Show attributes in the order of the category's definitions, then any extra keys.
  const known = new Set(definitions.map((d) => d.key));
  const rows = [
    ...definitions.map((d) => ({ key: d.key, label: d.label, value: product.attributes?.[d.key] })),
    ...Object.entries(product.attributes ?? {})
      .filter(([k]) => !known.has(k))
      .map(([k, v]) => ({ key: k, label: k, value: v })),
  ];
  const level = reorderLevel(product);

  return (
    <div className="overlay" onClick={onClose}>
      <div className="dialog" role="dialog" aria-modal="true" aria-labelledby="product-title" onClick={(e) => e.stopPropagation()}>
        <header className="dialog__header">
          <div>
            <h2 id="product-title" className="dialog__title">
              {product.name}
            </h2>
            <p className="dialog__sub">
              {product.sku} · {product.category.name}
            </p>
          </div>
          <button ref={closeRef} type="button" className="icon-btn" onClick={onClose} aria-label="Close product details">
            <X size={18} aria-hidden="true" />
          </button>
        </header>

        <p className="dialog__desc">{product.description}</p>

        <dl className="facts">
          <div>
            <dt>Unit price</dt>
            <dd>
              {formatMoney(product.unitPriceCents, product.currency)} / {product.unitOfMeasure}
            </dd>
          </div>
          <div>
            <dt>Supplier</dt>
            <dd>
              {product.supplier.name} <SupplierStatusBadge status={product.supplier.complianceStatus} />
            </dd>
          </div>
          <div>
            <dt>Stock</dt>
            <dd>
              {product.tracksStock ? `${product.stockQuantity ?? 0} on hand` : 'Not tracked'} <StockBadge level={stockLevel(product)} />
              {level !== null && <span className="muted"> · reorder level {level}</span>}
            </dd>
          </div>
          <div>
            <dt>Catalogue status</dt>
            <dd>{product.isActive ? 'Active' : 'Inactive'}</dd>
          </div>
          <div>
            <dt>Last updated</dt>
            <dd>{formatDate(product.updatedAtUtc)}</dd>
          </div>
        </dl>

        {rows.length > 0 && (
          <>
            <h3 className="dialog__section">Attributes</h3>
            <dl className="facts facts--attributes">
              {rows.map((r) => (
                <div key={r.key}>
                  <dt>{r.label}</dt>
                  <dd>{displayValue(r.value)}</dd>
                </div>
              ))}
            </dl>
          </>
        )}
        <p className="dialog__note">Catalogue information only. Ordering is not available in this phase.</p>
      </div>
    </div>
  );
}
