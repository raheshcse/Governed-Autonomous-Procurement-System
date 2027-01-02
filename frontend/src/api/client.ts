import { API_BASE_URL } from '../config/app';

/** An API failure with a message that is safe to show to the user. */
export class ApiError extends Error {
  readonly status: number | null;
  readonly code: string | null;

  constructor(message: string, status: number | null = null, code: string | null = null) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
  }
}

let csrfToken = '';

/** The token of the present session. The server refuses every changing request without it. */
export function setCsrfToken(token: string) {
  csrfToken = token;
}

type SessionLost = 'ended' | 'changed';
let sessionLost: ((reason: SessionLost) => void) | null = null;

/** Calls back when an answer shows that the session is over or belongs to somebody else now. */
export function onSessionLost(listener: (reason: SessionLost) => void) {
  sessionLost = listener;
  return () => {
    if (sessionLost === listener) sessionLost = null;
  };
}

async function problemOf(response: Response): Promise<{ code: string | null; detail: string | null }> {
  try {
    const problem = (await response.clone().json()) as { code?: unknown; detail?: unknown };
    return { code: typeof problem.code === 'string' ? problem.code : null, detail: typeof problem.detail === 'string' && problem.detail.trim() ? problem.detail : null };
  } catch {
    return { code: null, detail: null };
  }
}

async function noticeSession(response: Response) {
  if (response.status !== 401 && response.status !== 400) return;
  const { code } = await problemOf(response);
  if (code === 'SIGN_IN_REQUIRED') sessionLost?.('ended');
  if (code === 'CSRF_TOKEN_INVALID') sessionLost?.('changed');
}

/** GET a JSON resource. This file is the only place fetch is called. */
export async function getJson<T>(path: string, signal?: AbortSignal): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`${API_BASE_URL}${path}`, {
      headers: { Accept: 'application/json' },
      signal,
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new ApiError('Could not reach the catalogue API. Check that the backend is running and the API address is correct.');
  }

  if (!response.ok) {
    await noticeSession(response);
    throw new ApiError(describeStatus(response.status), response.status);
  }

  try {
    return (await response.json()) as T;
  } catch {
    throw new ApiError('The catalogue API returned a response that could not be read.', response.status);
  }
}

function describeStatus(status: number): string {
  if (status === 401) return 'Please sign in again.';
  if (status === 403) return 'Your account is not allowed to see this.';
  if (status === 404) return 'The requested catalogue item was not found (404).';
  if (status === 400) return 'The catalogue API rejected the request (400).';
  if (status >= 500) return `The catalogue API reported a server error (${status}).`;
  return `The catalogue API returned an unexpected response (${status}).`;
}

/**
 * POST a JSON body (used for the procurement agent). On failure the backend's problem response `detail`
 * is shown, because it is written to be safe for users (never a stack trace, key or provider message).
 */
export async function postJson<T>(path: string, body: unknown, signal?: AbortSignal): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`${API_BASE_URL}${path}`, {
      method: 'POST',
      headers: { Accept: 'application/json', 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
      body: JSON.stringify(body),
      signal,
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new ApiError('Could not reach the API. Check that the backend is running and the API address is correct.');
  }

  if (!response.ok) {
    await noticeSession(response);
    throw new ApiError(await problemMessage(response), response.status);
  }

  try {
    return (await response.json()) as T;
  } catch {
    throw new ApiError('The API returned a response that could not be read.', response.status);
  }
}

async function problemMessage(response: Response): Promise<string> {
  if (response.status === 400) return 'The request was not accepted. Check that your message is between 1 and 2000 characters.';
  try {
    const problem = (await response.json()) as { detail?: unknown };
    if (typeof problem.detail === 'string' && problem.detail.trim()) return problem.detail;
  } catch {
    // fall through to the generic message
  }
  if (response.status >= 500) return `The server reported an error (${response.status}). Please try again.`;
  return `The API returned an unexpected response (${response.status}).`;
}

/** Accounts and sign-in: a changing request whose refusals carry a code and a text that is written for users. */
export async function command<T = void>(path: string, body: unknown, method: 'POST' | 'PUT' | 'DELETE' = 'POST'): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`${API_BASE_URL}${path}`, {
      method,
      headers: { Accept: 'application/json', 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
      body: JSON.stringify(body),
    });
  } catch {
    throw new ApiError('Could not reach the server. Please try again.');
  }

  if (!response.ok) {
    await noticeSession(response);
    if (response.status === 429) throw new ApiError('Too many attempts. Please wait a minute and try again.', 429);
    const { code, detail } = await problemOf(response);
    // A 503 with a code is one of the server's own "stopped on purpose" answers (for example: the evidence cannot be recorded), and says why.
    const written = response.status < 500 || (response.status === 503 && code !== null);
    const fallback = response.status === 404
      ? 'The requested API endpoint or resource was not found (HTTP 404).'
      : response.status >= 500
        ? `The request could not be completed (HTTP ${response.status}). Please try again.`
        : 'The request could not be completed. Please try again.';
    throw new ApiError(written && detail ? detail : fallback, response.status, code);
  }

  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

/** Reads something whose refusals carry a text that is written for users (orders, evidence, reports). */
export async function query<T>(path: string, signal?: AbortSignal): Promise<T> {
  let response: Response;
  try {
    response = await fetch(`${API_BASE_URL}${path}`, { headers: { Accept: 'application/json' }, signal });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new ApiError('Could not reach the server. Please try again.');
  }

  if (!response.ok) {
    await noticeSession(response);
    const { code, detail } = await problemOf(response);
    if (response.status === 403) throw new ApiError('Your account is not allowed to see this.', 403, code);
    throw new ApiError(detail && (response.status < 500 || code !== null) ? detail : 'This could not be loaded. Please try again.', response.status, code);
  }

  try {
    return (await response.json()) as T;
  } catch {
    throw new ApiError('The server returned a response that could not be read.', response.status);
  }
}
