import type { Session } from '../auth/types';
import type { CategoryDto, ProcurementRunResponse, ProductDto, ProposalOffer, SupplierDto } from '../api/types';

export const suppliers: SupplierDto[] = [
  { id: 1, name: 'Pacific Office Supplies Ltd', complianceStatus: 'Approved', createdAtUtc: '2026-12-01T00:00:00Z', productCount: 1 },
  { id: 2, name: 'Aurelia Clinical Supplies Ltd', complianceStatus: 'Approved', createdAtUtc: '2026-12-01T00:00:00Z', productCount: 1 },
  { id: 3, name: 'Rimu Brake & Drivetrain Ltd', complianceStatus: 'Pending', createdAtUtc: '2026-12-01T00:00:00Z', productCount: 1 },
];

export const categories: CategoryDto[] = [
  {
    id: 10,
    name: 'Office Supplies',
    parentCategoryId: null,
    productCount: 1,
    attributeDefinitions: [{ id: 100, key: 'colour', label: 'Colour', dataType: 'Text', isRequired: false, allowedValues: null }],
  },
  {
    id: 20,
    name: 'Personal Protective Equipment',
    parentCategoryId: null,
    productCount: 1,
    attributeDefinitions: [
      { id: 200, key: 'ppe_type', label: 'PPE type', dataType: 'Choice', isRequired: true, allowedValues: ['Mask', 'Gloves'] },
      { id: 201, key: 'single_use', label: 'Single use', dataType: 'YesNo', isRequired: true, allowedValues: null },
    ],
  },
  { id: 30, name: 'Vehicle Parts', parentCategoryId: null, productCount: 1, attributeDefinitions: [] },
];

export const products: ProductDto[] = [
  {
    id: 1, sku: 'OFF-PAPER-A4-500', name: 'A4 copy paper, 500 sheets', description: 'White copy paper.',
    category: { id: 10, name: 'Office Supplies' }, supplier: { id: 1, name: 'Pacific Office Supplies Ltd', complianceStatus: 'Approved' },
    unitOfMeasure: 'ream', unitPriceCents: 899, currency: 'NZD', tracksStock: true, stockQuantity: 120, isActive: true,
    attributes: { colour: 'White' }, updatedAtUtc: '2026-12-01T00:00:00Z',
  },
  {
    id: 2, sku: 'PPE-MASK-50', name: 'Surgical face masks, 3-ply, box of 50', description: 'Fluid-resistant surgical masks.',
    category: { id: 20, name: 'Personal Protective Equipment' }, supplier: { id: 2, name: 'Aurelia Clinical Supplies Ltd', complianceStatus: 'Approved' },
    unitOfMeasure: 'box', unitPriceCents: 1290, currency: 'NZD', tracksStock: true, stockQuantity: 300, isActive: true,
    attributes: { ppe_type: 'Mask', single_use: true, reorder_level: 150 }, updatedAtUtc: '2026-12-01T00:00:00Z',
  },
  {
    id: 3, sku: 'VEH-BATT-12V60', name: 'Car battery, 12 V 60 Ah', description: 'Starter battery.',
    category: { id: 30, name: 'Vehicle Parts' }, supplier: { id: 3, name: 'Rimu Brake & Drivetrain Ltd', complianceStatus: 'Pending' },
    unitOfMeasure: 'each', unitPriceCents: 18900, currency: 'NZD', tracksStock: true, stockQuantity: 8, isActive: true,
    attributes: { reorder_level: 10 }, updatedAtUtc: '2026-12-01T00:00:00Z',
  },
];

const offer: ProposalOffer = {
  productId: 2, sku: 'PPE-MASK-50', productName: 'Surgical face masks, 3-ply, box of 50', categoryName: 'Personal Protective Equipment',
  supplierId: 2, supplierName: 'Aurelia Clinical Supplies Ltd', supplierStatus: 'Approved', unitOfMeasure: 'box', unitPriceCents: 1290,
  currency: 'NZD', tracksStock: true, stockQuantity: 300, requestedQuantity: 10, subtotalCents: 12900, totalCents: 12900, passedValidation: true,
  checks: [
    { code: 'supplier_eligible', status: 'Passed', message: 'Aurelia Clinical Supplies Ltd is an approved supplier.' },
    { code: 'delivery_time', status: 'Unknown', message: 'The catalogue has no delivery times, so the deadline cannot be checked.' },
  ],
};

const baseRun: ProcurementRunResponse = {
  runId: 'run-1', conversationId: 'conv-1', status: 'ProposalReady', message: 'I recommend the masks. This is a recommendation only; no order has been created.',
  originalRequest: 'I need 10 boxes of masks', industryCode: 'healthcare', industryName: 'Healthcare', normalizedRequest: null, missingInformation: [], plan: null,
  proposal: { recommended: offer, alternatives: [], explanation: 'Best match that passed validation.', unknowns: ['Delivery times, shipping costs, taxes and supplier quality scores are not in the catalogue and are unknown.'] },
  rejectedCandidates: [], assumptions: [], warnings: ['No budget was given, so the budget check was not applied.'], purchaseOrderCreated: false,
  notice: 'No purchase order has been created or submitted. This is a recommendation only.',
};

export const proposalRun: ProcurementRunResponse = baseRun;

export const clarificationRun: ProcurementRunResponse = {
  ...baseRun, status: 'ClarificationNeeded', message: 'I need a little more information before I search: How many units do you need?',
  missingInformation: [{ field: 'quantity', question: 'How many units do you need?' }], proposal: null, warnings: [],
};

export const requesterSession: Session = {
  stage: 'Full',
  csrfToken: 'csrf-1',
  user: { id: 'u-1', email: 'requester@example.test', role: 'Requester', scopes: [{ department: 'Manufacturing', costCentreCode: 'MFG-001', maxTransactionCents: null }] },
};

/**
 * Replaces fetch with a fake API that serves the fixtures. Pass failing=true to simulate an outage.
 * runs: what POST /api/procurement/runs answers (a run body, or { status, detail } for an error); posts records the request bodies.
 */
export function mockApi(options: { failing?: boolean; status?: number; runs?: ProcurementRunResponse | { status: number; detail?: string } | 'network'; delayMs?: number } = {}) {
  const calls: string[] = [];
  const posts: unknown[] = [];
  const fake = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    calls.push(url);
    if (url.endsWith('/api/auth/session')) return new Response(JSON.stringify(requesterSession), { status: 200 });
    if (url.endsWith('/api/procurement/runs')) {
      posts.push(JSON.parse(String(init?.body ?? '{}')));
      if (options.delayMs) await new Promise((resolve) => setTimeout(resolve, options.delayMs));
      const runs = options.runs ?? proposalRun;
      if (runs === 'network') throw new TypeError('network down');
      if ('status' in runs && typeof runs.status === 'number') {
        return new Response(JSON.stringify({ title: 'x', detail: runs.detail }), { status: runs.status, headers: { 'Content-Type': 'application/problem+json' } });
      }
      return new Response(JSON.stringify(runs), { status: 200 });
    }
    if (options.failing) throw new TypeError('network down');
    if (options.status) return new Response('{}', { status: options.status });
    const body = url.endsWith('/api/suppliers') ? suppliers : url.endsWith('/api/categories') ? categories : url.endsWith('/api/products') ? products : null;
    return body ? new Response(JSON.stringify(body), { status: 200 }) : new Response('{}', { status: 404 });
  });
  vi.stubGlobal('fetch', fake);
  return { calls, posts, fake };
}
