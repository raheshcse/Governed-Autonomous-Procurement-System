import { RefreshCw } from 'lucide-react';
import { useMemo, useState, type ReactNode } from 'react';
import type { SupplierComplianceStatus } from '../../api/types';
import type { CatalogueState } from '../../hooks/useCatalogue';
import { isConfigured, type Industry } from '../../config/industries';
import { applyFilters, categoriesForIndustry, EMPTY_FILTERS, productsForIndustry, type ProductFilters } from '../../utils/catalogue';
import { STATUS_LABEL } from '../../utils/format';
import { Page } from '../common/Page';
import { StateMessage } from '../common/StateMessage';
import { ProductList } from './ProductList';
import { SupplierList } from './SupplierList';

type Tab = 'products' | 'suppliers';

interface Props {
  industry: Industry;
  industrySelector?: ReactNode;
  catalogue: CatalogueState;
  onReload: () => void;
  onSelectProduct: (id: number) => void;
}

export function CataloguePanel({ industry, industrySelector, catalogue, onReload, onSelectProduct }: Props) {
  const [tab, setTab] = useState<Tab>('products');
  const [filters, setFilters] = useState<ProductFilters>(EMPTY_FILTERS);
  const [supplierSearch, setSupplierSearch] = useState('');
  const [supplierStatus, setSupplierStatus] = useState<SupplierComplianceStatus | ''>('');

  const ready = catalogue.status === 'ready' ? catalogue.data : null;
  const configured = isConfigured(industry);

  const industryCategories = useMemo(() => (ready ? categoriesForIndustry(ready.categories, industry) : []), [ready, industry]);
  const industryProducts = useMemo(() => (ready ? productsForIndustry(ready, industry) : []), [ready, industry]);
  const industrySuppliers = useMemo(() => {
    if (!ready) return [];
    const ids = new Set(industryProducts.map((p) => p.supplier.id));
    return ready.suppliers.filter((s) => ids.has(s.id));
  }, [ready, industryProducts]);

  // Filters that point at another industry's category or supplier are ignored so they cannot hide everything.
  const activeFilters: ProductFilters = {
    ...filters,
    categoryId: industryCategories.some((c) => c.id === filters.categoryId) ? filters.categoryId : null,
    supplierId: industrySuppliers.some((s) => s.id === filters.supplierId) ? filters.supplierId : null,
  };
  const shown = applyFilters(industryProducts, activeFilters);
  const filtering = activeFilters.search !== '' || activeFilters.categoryId !== null || activeFilters.supplierId !== null || activeFilters.includeInactive;

  const shownSuppliers = industrySuppliers.filter((s) => (supplierStatus === '' || s.complianceStatus === supplierStatus) && s.name.toLowerCase().includes(supplierSearch.trim().toLowerCase()));

  return (
    <Page
      name="catalogue"
      title="Catalogue"
      intro={configured ? industry.summary : undefined}
      actions={
        <>
          {industrySelector}
          <button type="button" className="icon-btn" onClick={onReload} aria-label="Reload catalogue" disabled={catalogue.status === 'loading'}>
            <RefreshCw size={16} aria-hidden="true" />
          </button>
        </>
      }
    >
      {catalogue.status === 'loading' && <StateMessage kind="loading" title="Loading catalogue…" />}
      {catalogue.status === 'error' && (
        <StateMessage kind="error" title="The catalogue could not be loaded" onRetry={onReload}>
          {catalogue.message}
        </StateMessage>
      )}

      {ready && !configured && (
        <StateMessage kind="info" title={`${industry.displayName} is not yet configured`}>
          No catalogue data has been set up for this industry. Choose General Procurement, Automotive &amp; Logistics or Healthcare to browse sample data.
        </StateMessage>
      )}

      {ready && configured && (
        <>
          <div className="seg" role="group" aria-label="Catalogue section">
            <button type="button" className="seg__btn" aria-pressed={tab === 'products'} onClick={() => setTab('products')}>
              Products ({industryProducts.length})
            </button>
            <button type="button" className="seg__btn" aria-pressed={tab === 'suppliers'} onClick={() => setTab('suppliers')}>
              Suppliers ({industrySuppliers.length})
            </button>
          </div>

          {tab === 'products' ? (
            <>
              <div className="filters">
                <label className="field filters__search">
                  Search products
                  <input className="input" type="search" value={filters.search} placeholder="Name, SKU or supplier" onChange={(e) => setFilters({ ...filters, search: e.target.value })} />
                </label>
                <label className="field">
                  Category
                  <select className="input" value={activeFilters.categoryId ?? ''} onChange={(e) => setFilters({ ...filters, categoryId: e.target.value ? Number(e.target.value) : null })}>
                    <option value="">All categories</option>
                    {industryCategories.map((c) => (
                      <option key={c.id} value={c.id}>
                        {c.name} ({c.productCount})
                      </option>
                    ))}
                  </select>
                </label>
                <label className="field">
                  Supplier
                  <select className="input" value={activeFilters.supplierId ?? ''} onChange={(e) => setFilters({ ...filters, supplierId: e.target.value ? Number(e.target.value) : null })}>
                    <option value="">All suppliers</option>
                    {industrySuppliers.map((s) => (
                      <option key={s.id} value={s.id}>
                        {s.name}
                      </option>
                    ))}
                  </select>
                </label>
                <label className="check">
                  <input type="checkbox" checked={filters.includeInactive} onChange={(e) => setFilters({ ...filters, includeInactive: e.target.checked })} />
                  Include inactive products
                </label>
              </div>

              <p className="muted actions" aria-live="polite">
                {shown.length} of {industryProducts.length} products
                {filtering && (
                  <button type="button" className="link" onClick={() => setFilters(EMPTY_FILTERS)}>
                    Clear filters
                  </button>
                )}
              </p>
              {shown.length === 0 ? (
                <StateMessage kind="empty" title="No matching products">
                  {industryProducts.length === 0 ? 'This industry has no products in the catalogue yet.' : 'Try different words or clear the filters.'}
                </StateMessage>
              ) : (
                <ProductList products={shown} onSelect={onSelectProduct} />
              )}
            </>
          ) : (
            <>
              <div className="filters">
                <label className="field filters__search">
                  Search suppliers
                  <input className="input" type="search" value={supplierSearch} placeholder="Name" onChange={(e) => setSupplierSearch(e.target.value)} />
                </label>
                <label className="field">
                  Approval status
                  <select className="input" value={supplierStatus} onChange={(e) => setSupplierStatus(e.target.value as SupplierComplianceStatus | '')}>
                    <option value="">All</option>
                    {Object.entries(STATUS_LABEL).map(([value, text]) => (
                      <option key={value} value={value}>
                        {text}
                      </option>
                    ))}
                  </select>
                </label>
              </div>
              {shownSuppliers.length === 0 ? (
                <StateMessage kind="empty" title="No matching suppliers">
                  {industrySuppliers.length === 0 ? "No suppliers supply this industry's catalogue yet." : 'Try another name or status.'}
                </StateMessage>
              ) : (
                <SupplierList
                  suppliers={shownSuppliers}
                  onShowProducts={(id) => {
                    setFilters({ ...EMPTY_FILTERS, supplierId: id });
                    setTab('products');
                  }}
                />
              )}
            </>
          )}
        </>
      )}
    </Page>
  );
}
