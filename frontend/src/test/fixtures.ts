import type { Session } from '../auth/types';
import type { CategoryDto, OutcomeReason, OutcomeState, ProcurementRunResponse, ProductDto, ProposalOffer, SupplierDto } from '../api/types';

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
  rejectedCandidates: [], assumptions: [], warnings: ['No delivery location was given.'], purchaseOrderCreated: false,
  notice: 'No purchase order has been created or submitted. This is a recommendation only.',
  recommendationId: 'run-1',
  costCentre: { code: 'MFG-001', department: 'Manufacturing', chosenAutomatically: false },
  outcome: {
    state: 'Ready', title: 'Your recommendation is ready!', message: 'We found a suitable product and everything is ready. You can submit this request for approval.',
    reasons: [], nextSteps: [], canSubmit: true,
  },
};

export const proposalRun: ProcurementRunResponse = baseRun;

/** Words of the internal checks and their evidence. A requester's page must hold none of them, also not in what is hidden. */
export const INTERNAL = /\b(INV|PRE)-\d|gamma|\bVSL\b|pre-?node|invariant|headroom|ledger|signature|governance (check|preview|result|clear)/i;

/** The same recommendation with a result that stops it, as the server words it. */
export const stoppedRun = (state: OutcomeState, reasons: OutcomeReason[], nextSteps: string[] = [], title = "We couldn't proceed with this recommendation."): ProcurementRunResponse => ({
  ...baseRun, outcome: { state, title, message: 'It cannot be submitted for approval as it is.', reasons, nextSteps, canSubmit: false },
});

export const clarificationRun: ProcurementRunResponse = {
  ...baseRun, status: 'ClarificationNeeded', message: 'I need a little more information before I search: How many units do you need?', outcome: null, recommendationId: null, costCentre: null,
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
export function mockApi(options: { failing?: boolean; status?: number; historyStatus?: number; deleteStatus?: number; historyDelayMs?: number; runs?: ProcurementRunResponse | { status: number; detail?: string } | 'network'; delayMs?: number } = {}) {
  const calls: string[] = [];
  const posts: unknown[] = [];
  const deletes: string[] = [];
  const conversations: Array<{ id: string; title: string; industryCode: string | null; createdAtUtc: string; lastUpdatedAtUtc: string; messageCount: number }> = [];
  const messages = new Map<string, Array<{
    id: number;
    role: 'User' | 'Assistant';
    content: string;
    createdAtUtc: string;
    source: 'agent' | 'offline-demo' | null;
    run: ProcurementRunResponse | null;
    costCentreCode: string | null;
    matchedProductIds: number[] | null;
  }>>();
  let conversationSequence = 0;
  let messageSequence = 0;
  const now = () => new Date(Date.now() + conversationSequence * 1000).toISOString();
  const addMessage = (conversationId: string, role: 'user' | 'assistant', content: string, source: 'agent' | 'offline-demo' | null, run: ProcurementRunResponse | null, costCentreCode: string | null = null, matchedProductIds: number[] | null = null) => {
    const items = messages.get(conversationId) ?? [];
    items.push({ id: ++messageSequence, role: role === 'user' ? 'User' : 'Assistant', content, createdAtUtc: now(), source, run, costCentreCode, matchedProductIds });
    messages.set(conversationId, items);
    const conversation = conversations.find((item) => item.id === conversationId);
    if (conversation) {
      if (conversation.title === 'New Chat' && role === 'user') conversation.title = content.length > 120 ? `${content.slice(0, 119)}…` : content;
      conversation.lastUpdatedAtUtc = now();
      conversation.messageCount = items.length;
    }
  };
  const fake = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const method = init?.method ?? 'GET';
    calls.push(url);
    if (method === 'DELETE') deletes.push(url);
    if (url.endsWith('/api/auth/session')) return new Response(JSON.stringify(requesterSession), { status: 200 });
    if (url.includes('/api/assistant/conversations')) {
      if (url.includes('/offline-turns') && method === 'POST') {
        const id = decodeURIComponent(url.split('/api/assistant/conversations/')[1].split('/')[0]);
        const body = JSON.parse(String(init?.body ?? '{}')) as { userMessage: string; assistantMessage: string; matchedProductIds: number[] };
        addMessage(id, 'user', body.userMessage, null, null);
        addMessage(id, 'assistant', body.assistantMessage, 'offline-demo', null, null, body.matchedProductIds);
        return new Response(null, { status: 204 });
      }
      if (url.endsWith('/api/assistant/conversations') && method === 'POST') {
        const body = JSON.parse(String(init?.body ?? '{}')) as { industryCode?: string };
        const id = `conv-${++conversationSequence}`;
        const timestamp = now();
        const conversation = { id, title: 'New Chat', industryCode: body.industryCode ?? null, createdAtUtc: timestamp, lastUpdatedAtUtc: timestamp, messageCount: 0 };
        conversations.unshift(conversation);
        messages.set(id, []);
        return new Response(JSON.stringify(conversation), { status: 201, headers: { 'Content-Type': 'application/json' } });
      }
      if (url.endsWith('/api/assistant/conversations') && method === 'DELETE') {
        conversations.length = 0;
        messages.clear();
        return new Response(null, { status: 204 });
      }
      const match = url.match(/\/api\/assistant\/conversations\/([^/?]+)(?:\?.*)?$/);
      if (match && method === 'DELETE') {
        if (options.deleteStatus) return new Response('{}', { status: options.deleteStatus });
        const id = decodeURIComponent(match[1]);
        const index = conversations.findIndex((item) => item.id === id);
        if (index < 0) return new Response('{}', { status: 404 });
        conversations.splice(index, 1);
        messages.delete(id);
        return new Response(null, { status: 204 });
      }
      if (url.includes('/api/assistant/conversations?')) {
        if (options.historyDelayMs) await new Promise((resolve) => setTimeout(resolve, options.historyDelayMs));
        if (options.historyStatus) return new Response('{}', { status: options.historyStatus });
        const query = new URL(url, 'http://localhost').searchParams;
        const skip = Number(query.get('skip') ?? 0);
        const take = Number(query.get('take') ?? 50);
        const page = conversations.slice(skip, skip + take);
        return new Response(JSON.stringify({ conversations: page, hasMore: skip + take < conversations.length, nextSkip: skip + page.length }), { status: 200 });
      }
      if (match && method === 'GET') {
        const id = decodeURIComponent(match[1]);
        const conversation = conversations.find((item) => item.id === id);
        if (!conversation) return new Response('{}', { status: 404 });
        const all = messages.get(id) ?? [];
        const query = new URL(url, 'http://localhost').searchParams;
        const before = Number(query.get('beforeMessageId') ?? Number.MAX_SAFE_INTEGER);
        const take = Number(query.get('take') ?? 100);
        const older = all.filter((item) => item.id < before);
        const page = older.slice(-take);
        const hasMore = older.length > page.length;
        return new Response(JSON.stringify({
          conversation,
          messages: page,
          hasMore,
          nextBeforeMessageId: hasMore ? page[0]?.id ?? null : null,
        }), { status: 200 });
      }
    }
    if (url.endsWith('/api/procurement/runs')) {
      const request = JSON.parse(String(init?.body ?? '{}')) as { message: string; conversationId?: string; costCentreCode?: string };
      posts.push(request);
      if (request.conversationId) addMessage(request.conversationId, 'user', request.message, null, null);
      if (options.delayMs) await new Promise((resolve) => setTimeout(resolve, options.delayMs));
      const runs = options.runs ?? proposalRun;
      if (runs === 'network') throw new TypeError('network down');
      if ('status' in runs && typeof runs.status === 'number') {
        return new Response(JSON.stringify({ title: 'x', detail: runs.detail }), { status: runs.status, headers: { 'Content-Type': 'application/problem+json' } });
      }
      const result = { ...runs, conversationId: request.conversationId ?? runs.conversationId };
      if (request.conversationId) addMessage(request.conversationId, 'assistant', result.message, 'agent', result, request.costCentreCode ?? null);
      return new Response(JSON.stringify(result), { status: 200 });
    }
    if (options.failing) throw new TypeError('network down');
    if (options.status) return new Response('{}', { status: options.status });
    const body = url.endsWith('/api/suppliers') ? suppliers : url.endsWith('/api/categories') ? categories : url.endsWith('/api/products') ? products : null;
    return body ? new Response(JSON.stringify(body), { status: 200 }) : new Response('{}', { status: 404 });
  });
  vi.stubGlobal('fetch', fake);
  return { calls, posts, deletes, fake };
}
