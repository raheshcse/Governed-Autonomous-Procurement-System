import { resolveApiBaseUrl } from '../config/app';
import { INDUSTRIES, findIndustry, isConfigured } from '../config/industries';
import { buildDemoReply } from '../chat/demoResponder';
import { applyFilters, categoriesForIndustry, EMPTY_FILTERS, productsForIndustry, stockLevel } from '../utils/catalogue';
import { formatMoney } from '../utils/format';
import { categories, products, suppliers } from './fixtures';

describe('API base URL', () => {
  it('defaults to same origin and trims trailing slashes', () => {
    expect(resolveApiBaseUrl(undefined)).toBe('');
    expect(resolveApiBaseUrl('  ')).toBe('');
    expect(resolveApiBaseUrl('http://localhost:5187/')).toBe('http://localhost:5187');
  });
});

describe('industries', () => {
  it('lists the seven industries in order, with only three configured', () => {
    expect(INDUSTRIES.map((i) => i.displayName)).toEqual([
      'General Procurement', 'Automotive & Logistics', 'Healthcare', 'Manufacturing', 'Construction', 'Hospitality', 'IT & Corporate',
    ]);
    expect(INDUSTRIES.filter(isConfigured).map((i) => i.code)).toEqual(['general', 'automotive-logistics', 'healthcare']);
  });

  it('keeps every category in exactly one industry', () => {
    const all = INDUSTRIES.flatMap((i) => i.categoryNames);
    expect(new Set(all).size).toBe(all.length);
  });

  it('falls back to the first industry for an unknown code', () => {
    expect(findIndustry('nope').code).toBe('general');
  });
});

describe('catalogue helpers', () => {
  it('keeps healthcare and general products apart', () => {
    const data = { suppliers, categories, products };
    expect(categoriesForIndustry(categories, findIndustry('healthcare')).map((c) => c.name)).toEqual(['Personal Protective Equipment']);
    expect(productsForIndustry(data, findIndustry('healthcare')).map((p) => p.sku)).toEqual(['PPE-MASK-50']);
    expect(productsForIndustry(data, findIndustry('manufacturing'))).toEqual([]);
  });

  it('describes stock against the reorder level', () => {
    expect(stockLevel(products[0])).toBe('in-stock');
    expect(stockLevel(products[2])).toBe('below-reorder');
    expect(stockLevel({ ...products[0], stockQuantity: 0 })).toBe('out-of-stock');
    expect(stockLevel({ ...products[0], tracksStock: false, stockQuantity: null })).toBe('not-tracked');
  });

  it('filters by search words and hides inactive products by default', () => {
    expect(applyFilters(products, { ...EMPTY_FILTERS, search: 'mask box' }).map((p) => p.id)).toEqual([2]);
    const inactive = { ...products[0], isActive: false };
    expect(applyFilters([inactive], EMPTY_FILTERS)).toEqual([]);
    expect(applyFilters([inactive], { ...EMPTY_FILTERS, includeInactive: true })).toHaveLength(1);
  });
});

describe('money', () => {
  it('formats integer cents as NZ dollars', () => {
    expect(formatMoney(899, 'NZD')).toContain('8.99');
  });
});

describe('catalogue-only demo reply', () => {
  const healthcare = findIndustry('healthcare');

  it('lists matching catalogue items without recommending or claiming any action', () => {
    const reply = buildDemoReply('I need face masks please', healthcare, products.filter((p) => p.category.id === 20));
    expect(reply.matchedProductIds).toEqual([2]);
    expect(reply.content).not.toMatch(/order(ed)? (has been )?placed|approved|recommend/i);
  });

  it('says so when nothing matches', () => {
    expect(buildDemoReply('zebra saddle', healthcare, []).matchedProductIds).toEqual([]);
  });

  it('says the industry is not configured and does not search', () => {
    const reply = buildDemoReply('laptop', findIndustry('construction'), products);
    expect(reply.content).toMatch(/not yet configured/i);
    expect(reply.matchedProductIds).toEqual([]);
  });
});
