import { RefreshCw, Search } from 'lucide-react';
import { useId, useMemo, useState } from 'react';
import type { CatalogueState } from '../../hooks/useCatalogue';
import { isConfigured, type Industry } from '../../config/industries';
import { applyFilters, categoriesForIndustry, EMPTY_FILTERS, productsForIndustry, type ProductFilters } from '../../utils/catalogue';
import { StateMessage } from '../common/StateMessage';
import { ProductList } from './ProductList';
import { SupplierList } from './SupplierList';

type Tab = 'products' | 'suppliers';

interface Props {
  industry: Industry;
  catalogue: CatalogueState;
  onReload: () => void;
  onSelectProduct: (id: number) => void;
}

export function CataloguePanel({ industry, catalogue, onReload, onSelectProduct }: Props) {
  const [tab, setTab] = useState<Tab>('products');
  const [filters, setFilters] = useState<ProductFilters>(EMPTY_FILTERS);
  const searchId = useId();
  const categoryId = useId();
  const supplierId = useId();

  const ready = catalogue.status === 'ready' ? catalogue.data : null;
  const configured = isConfigured(industry);

  const industryCategories = useMemo(() => (ready ? categoriesForIndustry(ready.categories, industry) : []), [ready, industry]);
  const industryProducts = useMemo(() => (ready ? productsForIndustry(ready, industry) : []), [ready, industry]);
  const industrySuppliers = useMemo(() => {
    if (!ready) return [];
    const ids = new Set(industryProducts.map((p) => p.supplier.id));
    return ready.suppliers.filter((s) => ids.has(s.id));
  }, [ready, industryProducts]);
  const visible = useMemo(() => applyFilters(industryProducts, filters), [industryProducts, filters]);

  // Filters that point at another industry's category or supplier are ignored so they cannot hide everything.
  const activeFilters: ProductFilters = {
    ...filters,
    categoryId: industryCategories.some((c) => c.id === filters.categoryId) ? filters.categoryId : null,
    supplierId: industrySuppliers.some((s) => s.id === filters.supplierId) ? filters.supplierId : null,
  };
  const shown = filters === activeFilters ? visible : applyFilters(industryProducts, activeFilters);
  const filtering = activeFilters.search !== '' || activeFilters.categoryId !== null || activeFilters.supplierId !== null || activeFilters.includeInactive;

  return (
    <section className="catalogue" aria-label="Catalogue">
      <header className="catalogue__header">
        <div>
          <h2 className="catalogue__title">Catalogue</h2>
          <p className="catalogue__sub">{industry.displayName}</p>
        </div>
        <button type="button" className="icon-btn" onClick={onReload} aria-label="Reload catalogue" disabled={catalogue.status === 'loading'}>
          <RefreshCw size={16} aria-hidden="true" />
        </button>
      </header>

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
          <p className="catalogue__summary">{industry.summary}</p>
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
                <div className="field field--search">
                  <label htmlFor={searchId}>Search products</label>
                  <div className="search">
                    <Search size={16} aria-hidden="true" />
                    <input
                      id={searchId}
                      type="search"
                      value={filters.search}
                      placeholder="Name, SKU or supplier"
                      onChange={(e) => setFilters({ ...filters, search: e.target.value })}
                    />
                  </div>
                </div>
                <div className="field">
                  <label htmlFor={categoryId}>Category</label>
                  <select id={categoryId} value={activeFilters.categoryId ?? ''} onChange={(e) => setFilters({ ...filters, categoryId: e.target.value ? Number(e.target.value) : null })}>
                    <option value="">All categories</option>
                    {industryCategories.map((c) => (
                      <option key={c.id} value={c.id}>
                        {c.name} ({c.productCount})
                      </option>
                    ))}
                  </select>
                </div>
                <div className="field">
                  <label htmlFor={supplierId}>Supplier</label>
                  <select id={supplierId} value={activeFilters.supplierId ?? ''} onChange={(e) => setFilters({ ...filters, supplierId: e.target.value ? Number(e.target.value) : null })}>
                    <option value="">All suppliers</option>
                    {industrySuppliers.map((s) => (
                      <option key={s.id} value={s.id}>
                        {s.name}
                      </option>
                    ))}
                  </select>
                </div>
                <label className="check">
                  <input type="checkbox" checked={filters.includeInactive} onChange={(e) => setFilters({ ...filters, includeInactive: e.target.checked })} />
                  Include inactive products
                </label>
              </div>

              <p className="catalogue__count" aria-live="polite">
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
          ) : industrySuppliers.length === 0 ? (
            <StateMessage kind="empty" title="No suppliers">
              No suppliers supply this industry's catalogue yet.
            </StateMessage>
          ) : (
            <SupplierList suppliers={industrySuppliers} />
          )}
        </>
      )}
    </section>
  );
}
