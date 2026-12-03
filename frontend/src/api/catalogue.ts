import { getJson } from './client';
import type { CatalogueData, CategoryDto, ProductDto, SupplierDto } from './types';

export const getSuppliers = (signal?: AbortSignal) => getJson<SupplierDto[]>('/api/suppliers', signal);
export const getCategories = (signal?: AbortSignal) => getJson<CategoryDto[]>('/api/categories', signal);
export const getProducts = (signal?: AbortSignal) => getJson<ProductDto[]>('/api/products', signal);

/** Loads the whole catalogue (it is small) so the UI can filter without extra requests. */
export async function loadCatalogue(signal?: AbortSignal): Promise<CatalogueData> {
  const [suppliers, categories, products] = await Promise.all([
    getSuppliers(signal),
    getCategories(signal),
    getProducts(signal),
  ]);
  return { suppliers, categories, products };
}
