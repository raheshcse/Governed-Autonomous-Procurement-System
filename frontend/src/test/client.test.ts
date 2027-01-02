import { afterEach, describe, expect, it, vi } from 'vitest';
import { command } from '../api/client';

afterEach(() => vi.unstubAllGlobals());

describe('command API errors', () => {
  it('reports a missing endpoint or resource with its HTTP status', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 404 })));

    await expect(command('/api/assistant/conversations', { industryCode: 'general' }))
      .rejects.toMatchObject({ message: 'The requested API endpoint or resource was not found (HTTP 404).', status: 404 });
  });

  it('reports a server failure status without exposing internal details', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({
      title: 'Internal Server Error',
      status: 500,
      detail: 'SQLite Error 1: private database path',
    }), { status: 500, headers: { 'Content-Type': 'application/problem+json' } })));

    await expect(command('/api/assistant/conversations', { industryCode: 'general' }))
      .rejects.toMatchObject({ message: 'The request could not be completed (HTTP 500). Please try again.', status: 500 });
  });
});
