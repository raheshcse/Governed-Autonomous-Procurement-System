import { API_BASE_URL } from '../config/app';

/** An API failure with a message that is safe to show to the user. */
export class ApiError extends Error {
  readonly status: number | null;

  constructor(message: string, status: number | null = null) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
  }
}

/** GET a JSON resource from the catalogue API. This is the only place fetch is called. */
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
    throw new ApiError(describeStatus(response.status), response.status);
  }

  try {
    return (await response.json()) as T;
  } catch {
    throw new ApiError('The catalogue API returned a response that could not be read.', response.status);
  }
}

function describeStatus(status: number): string {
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
      headers: { Accept: 'application/json', 'Content-Type': 'application/json' },
      body: JSON.stringify(body),
      signal,
    });
  } catch (error) {
    if (error instanceof DOMException && error.name === 'AbortError') throw error;
    throw new ApiError('Could not reach the API. Check that the backend is running and the API address is correct.');
  }

  if (!response.ok) {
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
