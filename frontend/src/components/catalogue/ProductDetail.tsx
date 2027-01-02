import type { AttributeDefinitionDto, AttributeValue, ProductDto } from '../../api/types';
import { reorderLevel, stockLevel } from '../../utils/catalogue';
import { formatDate, formatMoney } from '../../utils/format';
import { Badge, StockBadge, SupplierStatusBadge } from '../common/Badges';
import { Modal } from '../common/Modal';
import { Facts } from '../common/Page';

interface Props {
  product: ProductDto;
  definitions: AttributeDefinitionDto[];
  onClose: () => void;
}

function displayValue(value: AttributeValue | undefined): string {
  if (value === null || value === undefined) return '–';
  if (typeof value === 'boolean') return value ? 'Yes' : 'No';
  return String(value);
}

/** Read-only product details. */
export function ProductDetail({ product, definitions, onClose }: Props) {
  // Show attributes in the order of the category's definitions, then any extra keys.
  const known = new Set(definitions.map((d) => d.key));
  const attributes: [string, string][] = [
    ...definitions.map((d): [string, string] => [d.label, displayValue(product.attributes?.[d.key])]),
    ...Object.entries(product.attributes ?? {})
      .filter(([key]) => !known.has(key))
      .map(([key, value]): [string, string] => [key, displayValue(value)]),
  ];
  const level = reorderLevel(product);

  return (
    <Modal title={product.name} subtitle={`${product.sku}, ${product.category.name}`} onClose={onClose}>
      <p>{product.description}</p>
      <Facts
        rows={[
          ['Unit price', `${formatMoney(product.unitPriceCents, product.currency)} / ${product.unitOfMeasure}`],
          ['Supplier', <>{product.supplier.name} <SupplierStatusBadge status={product.supplier.complianceStatus} /></>],
          ['Stock', <>{product.tracksStock ? `${product.stockQuantity ?? 0} on hand` : 'Not tracked'} <StockBadge level={stockLevel(product)} />{level !== null && <span className="table__sub">reorder level {level}</span>}</>],
          ['Catalogue status', product.isActive ? <Badge tone="green">Active</Badge> : <Badge tone="grey">Inactive</Badge>],
          ['Last updated', formatDate(product.updatedAtUtc)],
        ]}
      />
      {attributes.length > 0 && (
        <>
          <h3>Attributes</h3>
          <Facts rows={attributes} />
        </>
      )}
      <p className="muted">Stock on hand can already be reserved for other orders. Governance checks the available stock when an order is submitted.</p>
    </Modal>
  );
}
