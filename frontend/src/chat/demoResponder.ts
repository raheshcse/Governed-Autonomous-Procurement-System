import type { ProductDto } from '../api/types';
import type { Industry } from '../config/industries';
import { isConfigured } from '../config/industries';
import { matchesSearch, tokenise } from '../utils/catalogue';

/** Shown on every assistant message so nobody mistakes this for the future agent. */
export const DEMO_LABEL = 'Catalogue-only demonstration';
export const DEMO_NOTE =
  'No autonomous agent is running. Nothing was planned, checked for governance, approved or ordered. Turn the offline demo mode off to ask the procurement agent.';

export interface DemoReply {
  content: string;
  matchedProductIds: number[];
}

const MAX_MATCHES = 5;
const STOP_WORDS = new Set([
  'i', 'we', 'need', 'want', 'to', 'the', 'a', 'an', 'for', 'of', 'and', 'or', 'some', 'please', 'buy', 'order',
  'get', 'find', 'show', 'me', 'my', 'our', 'with', 'in', 'on', 'new', 'can', 'you', 'is', 'are', 'do', 'have',
]);

/**
 * Builds the Phase 4 reply. It is a plain text search over the catalogue already loaded in the browser.
 * It never recommends a supplier, never claims an action happened, and never shows reasoning.
 */
export function buildDemoReply(message: string, industry: Industry, industryProducts: ProductDto[] | null): DemoReply {
  if (!isConfigured(industry)) {
    return {
      content: `Catalogue data for ${industry.displayName} is not yet configured, so there is nothing to search here. Pick General Procurement, Automotive & Logistics or Healthcare to browse sample catalogue data.`,
      matchedProductIds: [],
    };
  }
  if (industryProducts === null) {
    return {
      content: 'The catalogue is not available right now, so I cannot search it. Use the reload button on the Catalogue page once the API is reachable.',
      matchedProductIds: [],
    };
  }

  const terms = tokenise(message).filter((t) => !STOP_WORDS.has(t));
  const matches = terms.length === 0 ? [] : industryProducts.filter((p) => p.isActive && matchesSearch(p, terms.join(' ')));

  if (matches.length === 0) {
    return {
      content: `I could not find ${industry.displayName} catalogue items matching those words. Try a product name or SKU, or browse the Catalogue page.`,
      matchedProductIds: [],
    };
  }

  const shown = matches.slice(0, MAX_MATCHES);
  const more = matches.length > shown.length ? ` Showing the first ${shown.length}; refine the words or use the Catalogue page to see the rest.` : '';
  return {
    content: `Found ${matches.length} matching ${matches.length === 1 ? 'item' : 'items'} in the ${industry.displayName} catalogue.${more} Select an item to see its catalogue details.`,
    matchedProductIds: shown.map((p) => p.id),
  };
}
