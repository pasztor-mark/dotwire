import test from 'node:test';
import assert from 'node:assert/strict';
import { DotwireHostClient } from '../src/client.js';
import { parseSseStream, toRoomEvent } from '../src/sse.js';
import { baseConfig, createFakeFetch, jsonRes, type FetchHandler, type RecordedCall } from './helpers.js';
import { DotwireApiError } from '../src/errors.js';
import type { RoomEvent } from '../src/types.js';

const isTicket = (call: RecordedCall): boolean => call.method === 'POST' && new URL(call.url).pathname === '/realtime/ticket';

const withTicket = (handler: FetchHandler): FetchHandler => (call) => (isTicket(call) ? jsonRes(200, { ticket: 'dwt1.test' }) : handler(call));

const roleOf = (call: RecordedCall): unknown =>
  JSON.parse(Buffer.from(call.headers.authorization.replace(/^Bearer /, '').split('.')[1], 'base64url').toString('utf8'))['dw:role'];

const REVOKED = 'event: revoked\ndata: {"roomId":"22222222-2222-4222-8222-222222222222"}\n\n';

async function drain(iterable: AsyncIterable<RoomEvent>): Promise<RoomEvent[]> {
  const events: RoomEvent[] = [];
  for await (const evt of iterable) events.push(evt);
  return events;
}

function streamOf(text: string): ReadableStream<Uint8Array> {
  const bytes = new TextEncoder().encode(text);
  return new ReadableStream({
    start(controller) {
      controller.enqueue(bytes);
      controller.close();
    }
  });
}

test('parseSseStream + toRoomEvent handle every event type and ignore ping comments', async () => {
  const text =
    'id: 1\nevent: message\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":1,"senderId":"a","time":"t","content":"hi","replayed":true}\n\n' +
    ': ping\n\n' +
    'event: retracted\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":1}\n\n' +
    'event: typing\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","userId":"a","isTyping":true}\n\n' +
    'event: presence\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","joined":["a"],"left":[]}\n\n' +
    'event: revoked\ndata: {"roomId":"22222222-2222-4222-8222-222222222222"}\n\n';

  const events: RoomEvent[] = [];
  for await (const raw of parseSseStream(streamOf(text))) {
    const evt = toRoomEvent(raw);
    if (evt) events.push(evt);
  }

  assert.deepEqual(events, [
    { type: 'message', roomId: '22222222-2222-4222-8222-222222222222', seq: 1, senderId: 'a', time: 't', content: 'hi', replayed: true },
    { type: 'retracted', roomId: '22222222-2222-4222-8222-222222222222', seq: 1 },
    { type: 'typing', roomId: '22222222-2222-4222-8222-222222222222', userId: 'a', isTyping: true },
    { type: 'presence', roomId: '22222222-2222-4222-8222-222222222222', joined: ['a'], left: [] },
    { type: 'revoked', roomId: '22222222-2222-4222-8222-222222222222' }
  ]);
});

test('toRoomEvent keeps an undecryptable message and still rejects a missing content', () => {
  const message = (data: object) => toRoomEvent({ event: 'message', data: JSON.stringify(data) });
  const base = { roomId: '22222222-2222-4222-8222-222222222222', seq: 4, senderId: 'a', time: 't', replayed: true };

  assert.deepEqual(message({ ...base, content: null, undecryptable: true }), {
    type: 'message', roomId: base.roomId, seq: 4, senderId: 'a', time: 't', content: null, replayed: true, undecryptable: true
  });
  assert.equal(message({ ...base, content: null }), null);
});

test('toRoomEvent parses erased and rejects a missing or non-array seqs', () => {
  const erased = (data: object) => toRoomEvent({ event: 'erased', data: JSON.stringify(data) });

  assert.deepEqual(erased({ roomId: '22222222-2222-4222-8222-222222222222', mode: 'delete', seqs: [1, 2] }), { type: 'erased', roomId: '22222222-2222-4222-8222-222222222222', mode: 'delete', seqs: [1, 2] });
  assert.equal(erased({ roomId: '22222222-2222-4222-8222-222222222222', mode: 'delete' }), null);
  assert.equal(erased({ roomId: '22222222-2222-4222-8222-222222222222', mode: 'delete', seqs: 'x' }), null);
  assert.equal(erased({ roomId: '22222222-2222-4222-8222-222222222222', mode: 'shred', seqs: [1] }), null);
});

test('streamRoomEvents yields typed events and stops after revoked', async () => {
  const text = 'id: 1\nevent: message\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":1,"senderId":"a","time":"t","content":"hi"}\n\n' + 'event: revoked\ndata: {"roomId":"22222222-2222-4222-8222-222222222222"}\n\n';
  const { fetchImpl } = createFakeFetch(
    withTicket(() => new Response(streamOf(text), { status: 200, headers: { 'content-type': 'text/event-stream' } }))
  );
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  const events: RoomEvent[] = [];
  for await (const evt of client.streamRoomEvents('22222222-2222-4222-8222-222222222222', { asUserId: 'dave' })) {
    events.push(evt);
  }
  assert.equal(events.length, 2);
  assert.equal(events[0].type, 'message');
  assert.equal(events[1].type, 'revoked');
});

test('streamRoomEvents reconnects with Last-Event-ID set to the last seen seq after a mid-stream drop', async () => {
  const calls: RecordedCall[] = [];
  let attempt = 0;
  const { fetchImpl } = createFakeFetch(withTicket((call) => {
    calls.push(call);
    attempt++;
    if (attempt === 1) {
      // First connection: yield one message then the stream ends abruptly (simulated drop).
      return new Response(streamOf('id: 5\nevent: message\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":5,"senderId":"a","time":"t","content":"hi"}\n\n'), {
        status: 200
      });
    }
    // Second connection (the resume): assert Last-Event-ID was sent, then close with revoked to end the test.
    assert.equal(call.headers['last-event-id'], '5');
    return new Response(streamOf('event: revoked\ndata: {"roomId":"22222222-2222-4222-8222-222222222222"}\n\n'), { status: 200 });
  }));

  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const events: RoomEvent[] = [];
  for await (const evt of client.streamRoomEvents('22222222-2222-4222-8222-222222222222', { asUserId: 'dave', autoResume: true })) {
    events.push(evt);
  }

  assert.equal(attempt, 2);
  assert.equal(events.length, 2);
  assert.equal(events[0].type, 'message');
  assert.equal(events[1].type, 'revoked');
});

test('streamRoomEvents does not reconnect when autoResume is false', async () => {
  let attempt = 0;
  const { fetchImpl } = createFakeFetch(withTicket(() => {
    attempt++;
    return new Response(streamOf('id: 1\nevent: message\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":1,"senderId":"a","time":"t","content":"hi"}\n\n'), {
      status: 200
    });
  }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const events: RoomEvent[] = [];
  for await (const evt of client.streamRoomEvents('22222222-2222-4222-8222-222222222222', { asUserId: 'dave', autoResume: false })) {
    events.push(evt);
  }
  assert.equal(attempt, 1);
  assert.equal(events.length, 1);
});

const ROOM = '22222222-2222-4222-8222-222222222222';

test('streamRoomEvents sends a ticket', async () => {
  const { fetchImpl, calls } = createFakeFetch(withTicket(() => new Response(streamOf(REVOKED), { status: 200 })));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

  assert.deepEqual(
    calls.map((c) => `${c.method} ${new URL(c.url).pathname}`),
    ['POST /realtime/ticket', `GET /rooms/${ROOM}/events`]
  );
  assert.ok(calls[0].headers.authorization.startsWith('Bearer eyJ'));
  assert.equal(calls[1].headers.authorization, 'Bearer dwt1.test');
});

test('streamRoomEvents requests a fresh ticket for every resume', async () => {
  let gets = 0;
  const { fetchImpl, calls } = createFakeFetch(
    withTicket(() => {
      gets++;
      return new Response(streamOf(gets === 1 ? 'id: 5\nevent: message\ndata: {"roomId":"22222222-2222-4222-8222-222222222222","seq":5,"senderId":"a","time":"t","content":"hi"}\n\n' : REVOKED), { status: 200 });
    })
  );
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

  assert.deepEqual(
    calls.map((c) => c.method),
    ['POST', 'GET', 'POST', 'GET']
  );
});

test('streamRoomEvents falls back to the token on 404', async () => {
  const { fetchImpl, calls } = createFakeFetch((call) =>
    isTicket(call) ? jsonRes(404, {}) : new Response(streamOf(REVOKED), { status: 200 })
  );
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

  assert.equal(calls.length, 2);
  assert.equal(calls[1].method, 'GET');
  assert.ok(calls[1].headers.authorization.startsWith('Bearer eyJ'));
  assert.equal(calls[1].headers.authorization, calls[0].headers.authorization);
});

test('streamRoomEvents does not fall back on 401, 429 or 503', async () => {
  for (const status of [401, 429, 503]) {
    for (const autoResume of status === 401 ? [false, true] : [false]) {
      const { fetchImpl, calls } = createFakeFetch((call) =>
        isTicket(call) ? jsonRes(status, {}) : new Response(streamOf(REVOKED), { status: 200 })
      );
      const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

      await assert.rejects(
        () => drain(client.streamRoomEvents(ROOM, { asUserId: 'dave', autoResume })),
        (err: unknown) => err instanceof DotwireApiError && err.status === status
      );
      assert.equal(calls.filter((c) => c.url.includes('/events')).length, 0);
    }
  }
});

test('streamRoomEvents does not connect when the ticket response has no ticket', async () => {
  const { fetchImpl, calls } = createFakeFetch((call) =>
    isTicket(call) ? jsonRes(200, { ticket: '' }) : new Response(streamOf(REVOKED), { status: 200 })
  );
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await assert.rejects(() => drain(client.streamRoomEvents(ROOM, { asUserId: 'dave', autoResume: false })), DotwireApiError);
  assert.equal(calls.filter((c) => c.url.includes('/events')).length, 0);
});

test('streamRoomEvents under autoResume retries a ticket 429 or 503 with backoff, never with the token', async () => {
  for (const status of [429, 503]) {
    let tickets = 0;
    const { fetchImpl, calls } = createFakeFetch((call) => {
      if (isTicket(call)) return ++tickets === 1 ? jsonRes(status, {}) : jsonRes(200, { ticket: 'dwt1.test' });
      return new Response(streamOf(REVOKED), { status: 200 });
    });
    const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

    await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

    assert.deepEqual(calls.map((c) => c.method), ['POST', 'POST', 'GET']);
    assert.equal(calls[2].headers.authorization, 'Bearer dwt1.test');
  }
});

test('streamRoomEvents under autoResume retries a connect 503 with backoff', async () => {
  let gets = 0;
  const { fetchImpl, calls } = createFakeFetch(
    withTicket(() => (++gets === 1 ? jsonRes(503, {}) : new Response(streamOf(REVOKED), { status: 200 })))
  );
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  const events = await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

  assert.equal(events.length, 1);
  assert.deepEqual(calls.map((c) => c.method), ['POST', 'GET', 'POST', 'GET']);
});

test('streamRoomEvents retries a connect 401 once with a fresh ticket', async () => {
  let tickets = 0;
  const { fetchImpl, calls } = createFakeFetch((call) => {
    if (isTicket(call)) return jsonRes(200, { ticket: `dwt1.${++tickets}` });
    return call.headers.authorization === 'Bearer dwt1.1' ? jsonRes(401, {}) : new Response(streamOf(REVOKED), { status: 200 });
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave', autoResume: false }));

  assert.deepEqual(
    calls.filter((c) => c.url.includes('/events')).map((c) => c.headers.authorization),
    ['Bearer dwt1.1', 'Bearer dwt1.2']
  );
});

test('streamRoomEvents ends on a second connect 401, also under autoResume', async () => {
  const { fetchImpl, calls } = createFakeFetch(withTicket(() => jsonRes(401, {})));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await assert.rejects(
    () => drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' })),
    (err: unknown) => err instanceof DotwireApiError && err.status === 401
  );
  assert.deepEqual(calls.map((c) => c.method), ['POST', 'GET', 'POST', 'GET']);
});

test('streamRoomEvents does not retry a 401 on the token fallback', async () => {
  const { fetchImpl, calls } = createFakeFetch((call) => (isTicket(call) ? jsonRes(404, {}) : jsonRes(401, {})));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await assert.rejects(() => drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' })), DotwireApiError);
  assert.equal(calls.filter((c) => c.url.includes('/events')).length, 1);
});

test('streamRoomEvents role retry requests a new ticket', async () => {
  let tickets = 0;
  const { fetchImpl, calls } = createFakeFetch((call) => {
    const pathname = new URL(call.url).pathname;
    if (isTicket(call)) return jsonRes(200, { ticket: `dwt1.${++tickets}` });
    if (pathname === '/admin/users/dave/role') return jsonRes(200, { userId: 'dave', role: 'admin' });
    return call.headers.authorization === 'Bearer dwt1.1' ? jsonRes(403, {}) : new Response(streamOf(REVOKED), { status: 200 });
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await drain(client.streamRoomEvents(ROOM, { asUserId: 'dave' }));

  const ticketCalls = calls.filter(isTicket);
  const gets = calls.filter((c) => c.url.includes('/events'));
  assert.equal(ticketCalls.length, 2);
  assert.equal(gets.length, 2);
  assert.deepEqual(ticketCalls.map(roleOf), ['member', 'admin']);
  assert.deepEqual(gets.map((c) => c.headers.authorization), ['Bearer dwt1.1', 'Bearer dwt1.2']);
});
