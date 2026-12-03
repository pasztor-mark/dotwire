import test from 'node:test';
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { openReply, saltOf, sealRequest } from '../src/envelope.js';
import type { WebhookResult } from '../src/types.js';
import { DotwireHostClient, roomPath } from '../src/client.js';
import { DotwireTokenSigner } from '../src/signer.js';
import { ModerationQueue } from '../src/moderation.js';
import { MAX_SSE_BUFFER_CHARS, parseSseStream, toRoomEvent } from '../src/sse.js';
import { baseConfig, createFakeFetch, jsonRes } from './helpers.js';

const ROOM = '44444444-4444-4444-8444-444444444444';

const SECRET_BYTES = randomBytes(32);
const SECRET = SECRET_BYTES.toString('base64');

function presendBody(): string {
  return JSON.stringify({ roomId: ROOM, senderId: 'alice', content: 'hi', time: 't', source: 'member' });
}

function postsendBody(): string {
  return JSON.stringify({ roomId: ROOM, seq: 9, senderId: 'alice', content: 'hi', time: 't', source: 'member' });
}

function sealed(event: string, body: string, timestampSeconds = Math.floor(Date.now() / 1000)) {
  const envelope = sealRequest(SECRET_BYTES, event, timestampSeconds, Buffer.from(body, 'utf8'));
  const headers = { timestamp: String(timestampSeconds) };
  const request = () =>
    new Request('https://host.test/webhooks', {
      method: 'POST',
      headers: { 'X-Dotwire-Event': event, 'X-Dotwire-Timestamp': headers.timestamp },
      body: new Uint8Array(envelope)
    });
  return { envelope, headers, request };
}

function openedReply(result: WebhookResult, call: ReturnType<typeof sealed>): unknown {
  const json = openReply(SECRET_BYTES, Number(call.headers.timestamp), saltOf(call.envelope), result.body);
  assert.ok(json, 'the reply must open for the request it answers');
  return JSON.parse(json.toString('utf8'));
}

function chunked(parts: string[]): ReadableStream<Uint8Array> {
  const encoder = new TextEncoder();
  return new ReadableStream({
    start(controller) {
      for (const part of parts) controller.enqueue(encoder.encode(part));
      controller.close();
    }
  });
}

async function collect(stream: ReadableStream<Uint8Array>) {
  const events = [];
  for await (const evt of parseSseStream(stream)) events.push(evt);
  return events;
}


test('oversized webhook bodies are rejected with 413 before signature checks', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, maxWebhookBodyBytes: 32 }));
  const declared = new Request('https://h.test', { method: 'POST', headers: { 'content-length': '999999' }, body: 'x' });
  const streamed = new Request('https://h.test', { method: 'POST', body: chunked(['x'.repeat(20), 'y'.repeat(20)]), duplex: 'half' } as RequestInit);

  assert.equal((await client.handlePresendWebhook(declared)).status, 413);
  assert.equal((await client.handlePostSendWebhook(streamed)).status, 413);
});

test('oversized client sends are rejected with 413 and never forwarded', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(202, { seq: 1, time: 't' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl, maxWebhookBodyBytes: 16 }));

  const res = await client.handleClientSend(new Request('https://h.test', { method: 'POST', body: JSON.stringify({ roomId: ROOM, content: 'x'.repeat(64) }) }), 'dave');

  assert.equal(res.status, 413);
  assert.equal(calls.length, 0);
});

test('room ids that are not UUIDs never reach a URL', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(202, { seq: 1, time: 't' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const traversal = `${ROOM}/../../admin/rooms/${ROOM}/messages`;

  const result = await client.handleClientSendBody({ roomId: traversal, content: 'hi' }, 'admin-user');
  await assert.rejects(() => client.sendAsUser(traversal, 'dave', 'hi'), TypeError);
  await assert.rejects(() => client.redactMessage(traversal, 1), TypeError);
  await assert.rejects(() => client.getRoomMembers('room1'), TypeError);

  assert.equal(result.status, 400);
  assert.equal(calls.length, 0);
  assert.equal(roomPath(ROOM.toUpperCase()), ROOM.toUpperCase());
});

test('redactMessage rejects non-integer sequence numbers', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, {}));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  for (const seq of [0, -1, 1.5, Number.NaN, 2 ** 60]) {
    await assert.rejects(() => client.redactMessage(ROOM, seq), TypeError);
  }
  assert.equal(calls.length, 0);
});


test('sendAsUser and handleClientSendBody forward an idempotency key', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(202, { seq: 1, time: 't' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await client.sendAsUser(ROOM, 'dave', 'hi', { idempotencyKey: 'k-1' });
  await client.handleClientSendBody({ roomId: ROOM, content: 'hi', idempotencyKey: 'k-2' }, 'dave');

  assert.deepEqual(calls.map((c) => c.headers['idempotency-key']), ['k-1', 'k-2']);
});

test('the signer rejects a bad key at construction and unknown roles at mint time', async () => {
  assert.throws(() => new DotwireTokenSigner(baseConfig({ privateKeyPem: 'not a key' })), /PKCS#8/);

  const signer = new DotwireTokenSigner(baseConfig());
  await assert.rejects(() => signer.mintToken('u1', { role: 'root' as never }), TypeError);
});

test('SSE parsing handles CRLF split across chunks, lone CR and keeps significant spaces', async () => {
  const events = await collect(chunked(['event: message\r', '\ndata:  two spaces\r\n\r', '\nevent: ping\rdata: x\r\r']));

  assert.deepEqual(events, [
    { event: 'message', data: ' two spaces', id: undefined },
    { event: 'ping', data: 'x', id: undefined }
  ]);
});

test('SSE parsing gives up on an event that never terminates', async () => {
  await assert.rejects(() => collect(chunked(['data: ', 'x'.repeat(MAX_SSE_BUFFER_CHARS + 10)])), /maximum buffered size/);
});

test('toRoomEvent drops events with invalid numbers or missing fields', () => {
  const message = (data: object) => toRoomEvent({ event: 'message', data: JSON.stringify(data) });

  assert.equal(message({ roomId: ROOM, seq: 'NaN', senderId: 'a', time: 't', content: 'c' }), null);
  assert.equal(message({ roomId: ROOM, seq: 1.5, senderId: 'a', time: 't', content: 'c' }), null);
  assert.equal(message({ roomId: ROOM, seq: 1, time: 't', content: 'c' }), null);
  assert.equal(toRoomEvent({ event: 'retracted', data: JSON.stringify({ roomId: ROOM }) }), null);
  assert.equal(toRoomEvent({ event: 'revoked', data: '{}' }), null);
  assert.deepEqual(message({ roomId: ROOM, seq: 3, senderId: 'a', time: 't', content: 'c' }), {
    type: 'message',
    roomId: ROOM,
    seq: 3,
    senderId: 'a',
    time: 't',
    content: 'c',
    replayed: false
  });
});

test('a full moderation queue rejects aborted and timed-out enqueues instead of hanging', async () => {
  const queue = new ModerationQueue(1, { enqueueTimeoutMs: 30 });
  const item = { roomId: ROOM, seq: 1, time: 't', senderUserId: 'u', content: 'c' };
  await queue.enqueue(item);

  const controller = new AbortController();
  controller.abort(new Error('caller gave up'));
  await assert.rejects(() => queue.enqueue(item, controller.signal), /caller gave up/);
  await assert.rejects(() => queue.enqueue(item), /stayed full/);
});

test('webhook handlers refuse to run without a secret', async () => {
  const client = new DotwireHostClient(baseConfig());
  const call = sealed('presend', presendBody());

  await assert.rejects(() => client.handlePresendWebhook(call.request()), /webhookSecret/);
  await assert.rejects(() => client.handlePostSendWebhookBody(call.envelope, call.headers), /webhookSecret/);
  await assert.rejects(() => client.handleErasureWebhookBody(call.envelope, call.headers), /webhookSecret/);
});

test('a weak webhook secret fails at construction', () => {
  for (const webhookSecret of ['shh', Buffer.alloc(16).toString('base64')]) {
    assert.throws(() => new DotwireHostClient(baseConfig({ webhookSecret })), /webhookSecret/);
  }
});

test('a sealed presend call runs the hook and seals the verdict for this request only', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, presend: (ctx) => ({ allow: true, content: `${ctx.content}!` }) }));
  const call = sealed('presend', presendBody());
  const other = sealed('presend', presendBody());

  const result = await client.handlePresendWebhookBody(call.envelope, call.headers);

  assert.equal(result.status, 200);
  assert.equal(result.contentType, 'application/octet-stream');
  assert.deepEqual(openedReply(result, call), { allow: true, content: 'hi!' });
  assert.equal(openReply(SECRET_BYTES, Number(other.headers.timestamp), saltOf(other.envelope), result.body), null);
});

test('the Request handler answers with the sealed reply bytes', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET }));
  const call = sealed('presend', presendBody());

  const res = await client.handlePresendWebhook(call.request());

  assert.equal(res.status, 200);
  assert.equal(res.headers.get('content-type'), 'application/octet-stream');
  const body = Buffer.from(await res.arrayBuffer());
  assert.deepEqual(JSON.parse(openReply(SECRET_BYTES, Number(call.headers.timestamp), saltOf(call.envelope), body)!.toString()), { allow: true });
});

test('an envelope sealed for another event is rejected with 401', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET }));
  const call = sealed('postsend', postsendBody());

  const result = await client.handlePresendWebhookBody(call.envelope, call.headers);

  assert.equal(result.status, 401);
  assert.deepEqual(JSON.parse(Buffer.from(result.body).toString()), {});
});

test('a stale or future timestamp is rejected with 401', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET }));
  const now = Math.floor(Date.now() / 1000);

  for (const offset of [-301, 301]) {
    const call = sealed('postsend', postsendBody(), now + offset);
    assert.equal((await client.handlePostSendWebhookBody(call.envelope, call.headers)).status, 401);
  }
});

test('a tampered envelope is rejected with 401 and the hook never runs', async () => {
  let ran = false;
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, postSend: () => void (ran = true) }));
  const call = sealed('postsend', postsendBody());
  call.envelope[40] ^= 1;

  const result = await client.handlePostSendWebhookBody(call.envelope, call.headers);

  assert.equal(result.status, 401);
  assert.equal(ran, false);
});

test('oversized webhook bodies are rejected with 413 before anything is opened', async () => {
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, maxWebhookBodyBytes: 32 }));
  const declared = new Request('https://h.test', { method: 'POST', headers: { 'content-length': '999999' }, body: 'x' });
  const streamed = new Request('https://h.test', { method: 'POST', body: chunked(['x'.repeat(20), 'y'.repeat(20)]), duplex: 'half' } as RequestInit);

  assert.equal((await client.handlePresendWebhook(declared)).status, 413);
  assert.equal((await client.handlePostSendWebhook(streamed)).status, 413);
});

test('a sealed erasure webhook is delivered to onErasure and answers 200', async () => {
  let seen: unknown;
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, onErasure: (notice) => void (seen = notice) }));
  const body = erasureBody();

  const res = await client.handleErasureWebhook(sealed('erasure', body).request());

  assert.equal(res.status, 200);
  assert.deepEqual(await res.json(), {});
  assert.deepEqual(seen, JSON.parse(body));
});

test('a postsend envelope sent to the erasure handler is rejected and onErasure is not called', async () => {
  let called = false;
  const client = new DotwireHostClient(baseConfig({ webhookSecret: SECRET, onErasure: () => void (called = true) }));
  const call = sealed('postsend', erasureBody());

  const result = await client.handleErasureWebhookBody(call.envelope, call.headers);

  assert.equal(result.status, 401);
  assert.equal(called, false);
});

test('a throwing onErasure answers 500 so dotwire retries the notice', async () => {
  const client = new DotwireHostClient(
    baseConfig({
      webhookSecret: SECRET,
      onErasure: () => {
        throw new Error('store down');
      }
    })
  );
  const call = sealed('erasure', erasureBody());

  const result = await client.handleErasureWebhookBody(call.envelope, call.headers);

  assert.equal(result.status, 500);
  assert.deepEqual(JSON.parse(Buffer.from(result.body).toString()), { error: 'erasure_handler_failed' });
});

function erasureBody(): string {
  return JSON.stringify({ event: 'user.erased', time: 't', userId: 'user-1', mode: 'anonymize', erasureId: 3, status: 'completed' });
}


test('getAccessLog rejects room ids that are not UUIDs before any request', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, { entries: [], next: null }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(() => client.getAccessLog({ from: '2026-11-01T00:00:00.000Z', roomId: `${ROOM}/../x` }), TypeError);
  assert.equal(calls.length, 0);
});
