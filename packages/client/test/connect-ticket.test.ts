import test from 'node:test';
import assert from 'node:assert/strict';
import { DotwireClientError } from '../src/errors.js';
import { createTestClient, jsonResponse } from './test-helpers.js';

const WARNING =
  'dotwire: this server does not support connect tickets, so the access token was sent with the connection request. Upgrade the server to 0.7.2 or later.';

interface Call {
  url: string;
  init: RequestInit;
}

function mockFetch(t: test.TestContext, respond: (index: number) => Response): Call[] {
  const calls: Call[] = [];
  t.mock.method(globalThis, 'fetch', async (url: string, init: RequestInit) => {
    calls.push({ url, init });
    return respond(calls.length - 1);
  });
  return calls;
}

test('connect requests a ticket and hands it to SignalR', async (t) => {
  const calls = mockFetch(t, () => jsonResponse({ ticket: 'dwt1.abc' }));
  const { lastFactoryOptions } = createTestClient();

  assert.equal(await lastFactoryOptions!.accessTokenFactory!(), 'dwt1.abc');
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, 'https://dotwire.test/realtime/ticket');
  assert.equal(calls[0].init.method, 'POST');
  assert.equal((calls[0].init.headers as Record<string, string>).Authorization, 'Bearer test-token');
  assert.equal(calls[0].init.body, undefined);
});

test('the ticket request goes to realtimeUrl', async (t) => {
  const calls = mockFetch(t, () => jsonResponse({ ticket: 'dwt1.abc' }));
  const { lastFactoryOptions } = createTestClient({ realtimeUrl: 'https://rt.test', hubPath: '/custom/hub' });

  await lastFactoryOptions!.accessTokenFactory!();
  assert.equal(calls[0].url, 'https://rt.test/realtime/ticket');
});

test('every connect asks for a new ticket', async (t) => {
  const calls = mockFetch(t, (i) => jsonResponse({ ticket: `dwt1.${i + 1}` }));
  const { lastFactoryOptions } = createTestClient();

  assert.equal(await lastFactoryOptions!.accessTokenFactory!(), 'dwt1.1');
  assert.equal(await lastFactoryOptions!.accessTokenFactory!(), 'dwt1.2');
  assert.equal(calls.length, 2);
});

test('a 404 falls back to the token and warns once', async (t) => {
  const calls = mockFetch(t, () => new Response(null, { status: 404 }));
  const warn = t.mock.method(console, 'warn', () => {});
  const { lastFactoryOptions } = createTestClient();

  assert.equal(await lastFactoryOptions!.accessTokenFactory!(), 'test-token');
  assert.equal(await lastFactoryOptions!.accessTokenFactory!(), 'test-token');
  assert.equal(calls.length, 2);
  assert.equal(warn.mock.callCount(), 1);
  assert.deepEqual(warn.mock.calls[0].arguments, [WARNING]);
});

test('a 401 rejects and does not fall back', async (t) => {
  const calls = mockFetch(t, () => new Response(null, { status: 401 }));
  const { lastFactoryOptions } = createTestClient();

  await assert.rejects(
    async () => lastFactoryOptions!.accessTokenFactory!(),
    (err: unknown) => err instanceof DotwireClientError && err.kind === 'Unauthorized'
  );
  assert.equal(calls.length, 1);
});

test('a 429 or 503 rejects', async (t) => {
  for (const [status, kind] of [[429, 'RateLimited'], [503, 'Unavailable']] as const) {
    const calls = mockFetch(t, () => new Response(null, { status }));
    const { lastFactoryOptions } = createTestClient();

    await assert.rejects(
      async () => lastFactoryOptions!.accessTokenFactory!(),
      (err: unknown) => err instanceof DotwireClientError && err.kind === kind
    );
    assert.equal(calls.length, 1);
    t.mock.restoreAll();
  }
});

test('a 200 without a ticket rejects', async (t) => {
  for (const body of [{}, { ticket: '' }, { ticket: 42 }]) {
    mockFetch(t, () => jsonResponse(body));
    const { lastFactoryOptions } = createTestClient();

    await assert.rejects(
      async () => lastFactoryOptions!.accessTokenFactory!(),
      (err: unknown) => err instanceof DotwireClientError && err.code === 'invalid_ticket_response'
    );
    t.mock.restoreAll();
  }
});

test('a hung ticket request rejects after requestTimeoutMs', async (t) => {
  t.mock.method(globalThis, 'fetch', (_url: string, init: RequestInit) =>
    new Promise<Response>((_resolve, reject) => {
      init.signal!.addEventListener('abort', () => reject(new DOMException('The operation was aborted.', 'AbortError')), { once: true });
    })
  );
  const { lastFactoryOptions } = createTestClient({ requestTimeoutMs: 20 });

  await assert.rejects(
    async () => lastFactoryOptions!.accessTokenFactory!(),
    (err: unknown) => err instanceof DOMException && err.name === 'AbortError'
  );
});
