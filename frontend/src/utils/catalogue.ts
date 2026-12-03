import type { CatalogueData, CategoryDto, ProductDto } from '../api/types';
import type { Industry } from '../config/industries';

/** Categories that belong to the industry (matched by name, as in the backend's industry list). */
export function categoriesForIndustry(categories: CategoryDto[], industry: Industry): CategoryDto[] {
  const names = new Set(industry.categoryNames.map((n) => n.toLowerCase()));
  return categories.filter((c) => names.has(c.name.toLowerCase()));
}

export function productsForIndustry(data: CatalogueData, industry: Industry): ProductDto[] {
  const ids = new Set(categoriesForIndustry(data.categories, industry).map((c) => c.id));
  return data.products.filter((p) => ids.has(p.category.id));
}

export type StockLevel = 'not-tracked' | 'out-of-stock' | 'below-reorder' | 'in-stock';

/** Reads the optional "reorder_level" attribute (configured in the catalogue, not a business rule). */
export function reorderLevel(product: ProductDto): number | null {
  const value = product.attributes?.reorder_level;
  return typeof value === 'number' ? value : null;
}

/** Describes stock against the catalogue's reorder level. Information only; nothing is decided from it. */
export function stockLevel(product: ProductDto): StockLevel {
  if (!product.tracksStock || product.stockQuantity === null) return 'not-tracked';
  if (product.stockQuantity === 0) return 'out-of-stock';
  const level = reorderLevel(product);
  if (level !== null && product.stockQuantity < level) return 'below-reorder';
  return 'in-stock';
}

export const STOCK_LABEL: Record<StockLevel, string> = {
  'not-tracked': 'Stock not tracked',
  'out-of-stock': 'Out of stock',
  'below-reorder': 'Below reorder level',
  'in-stock': 'In stock',
};

export interface ProductFilters {
  search: string;
  categoryId: number | null;
  supplierId: number | null;
  includeInactive: boolean;
}

export const EMPTY_FILTERS: ProductFilters = { search: '', categoryId: null, supplierId: null, includeInactive: false };

export function tokenise(text: string): string[] {
  return text
    .toLowerCase()
    .split(/[^a-z0-9]+/)
    .filter((t) => t.length > 1);
}

export function matchesSearch(product: ProductDto, search: string): boolean {
  const terms = tokenise(search);
  if (terms.length === 0) return true;
  const haystack = `${product.name} ${product.sku} ${product.description} ${product.category.name} ${product.supplier.name}`.toLowerCase();
  return terms.every((t) => haystack.includes(t));
}

export function applyFilters(products: ProductDto[], filters: ProductFilters): ProductDto[] {
  return products.filter(
    (p) =>
      (filters.includeInactive || p.isActive) &&
      (filters.categoryId === null || p.category.id === filters.categoryId) &&
      (filters.supplierId === null || p.supplier.id === filters.supplierId) &&
      matchesSearch(p, filters.search),
  );
}
