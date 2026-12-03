import { postJson } from './client';
import type { ProcurementRunRequest, ProcurementRunResponse } from './types';

/** Starts a procurement agent run on the backend. The browser never sees any AI provider key. */
export function createRun(request: ProcurementRunRequest, signal?: AbortSignal): Promise<ProcurementRunResponse> {
  return postJson<ProcurementRunResponse>('/api/procurement/runs', request, signal);
}
