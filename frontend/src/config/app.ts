/**
 * The one place the API base URL is read.
 * Empty (the default) means "same origin": requests go to /api/..., and the Vite dev and preview
 * servers forward them to the backend (see vite.config.ts). Set VITE_API_BASE_URL to an absolute URL
 * to call the API directly; the API must then allow CORS for this site.
 */
export function resolveApiBaseUrl(raw: string | undefined): string {
  return (raw ?? '').trim().replace(/\/+$/, '');
}

export const API_BASE_URL = resolveApiBaseUrl(import.meta.env.VITE_API_BASE_URL);
export const PRODUCT_NAME = 'Governed Autonomous Procurement System';
