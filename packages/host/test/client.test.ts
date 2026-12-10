import test from 'node:test';
import assert from 'node:assert/strict';
import { createPublicKey, generateKeyPairSync, verify } from 'node:crypto';
import { DotwireHostClient } from '../src/client.js';
import { DotwireApiError, PostSendError, PresendRejectedError } from '../src/errors.js';
import { baseConfig, createFakeFetch, createRoutedFetch, jsonRes, type RecordedCall } from './helpers.js';
import { DotwireTokenSigner, parseTtl } from '../src/signer.js';
import { generateTestKeys, TEST_PUBLIC_KEY_PEM } from './keys.js';

const decodeJwt = (token: string): Record<string, any> => JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString('utf8'));

function bearerToken(call: RecordedCall): string {
  const auth = call.headers.authorization ?? call.headers.Authorization;
  assert.ok(auth, 'expected an Authorization header');
  return auth!.replace(/^Bearer /, '');
}

// ---------------------------------------------------------------------
// mintToken / tokenResponse
// ---------------------------------------------------------------------



test('mintToken signs an SLH-DSA JWS that verifies against the public key, with the right claims', async () => {
  const client = new DotwireHostClient(baseConfig());
  const token = await client.mintToken('alice', { role: 'auditor', displayName: 'Alice' });
  const [header, payload, signature] = token.split('.');

  const valid = verify(null, Buffer.from(`${header}.${payload}`, 'ascii'), createPublicKey(TEST_PUBLIC_KEY_PEM), Buffer.from(signature, 'base64url'));

  assert.equal(valid, true);
  assert.deepEqual(JSON.parse(Buffer.from(header, 'base64url').toString()), { alg: 'SLH-DSA-SHA2-128s', kid: 'test-key', typ: 'JWT' });
  const claims = decodeJwt(token);
  assert.equal(claims.iss, 'https://issuer.test');
  assert.equal(claims.aud, 'dotwire');
  assert.equal(claims.sub, 'alice');
  assert.equal(claims['dw:role'], 'auditor');
  assert.equal(claims['dw:name'], 'Alice');
  assert.equal(claims.nbf, claims.iat);
  assert.equal(claims.exp! - claims.iat!, 900);
});

test('the signer emits the key variant as alg and refuses other keys', async () => {
  const signer = new DotwireTokenSigner(baseConfig({ privateKeyPem: generateTestKeys('slh-dsa-sha2-256s').privateKey }));
  const token = await signer.mintToken('u1');

  assert.equal(signer.algorithm, 'SLH-DSA-SHA2-256s');
  assert.equal(JSON.parse(Buffer.from(token.split('.')[0], 'base64url').toString()).alg, 'SLH-DSA-SHA2-256s');
  assert.throws(() => new DotwireTokenSigner(baseConfig({ privateKeyPem: generateTestKeys('slh-dsa-sha2-192s').privateKey })), /slh-dsa-sha2-192s/);
  const rsa = generateKeyPairSync('rsa', { modulusLength: 2048, privateKeyEncoding: { type: 'pkcs8', format: 'pem' }, publicKeyEncoding: { type: 'spki', format: 'pem' } });
  assert.throws(() => new DotwireTokenSigner(baseConfig({ privateKeyPem: rsa.privateKey })), /is rsa/);
});

test('ttl strings are a whole number followed by s, m, h or d', () => {
  assert.deepEqual(['90s', '15m', '2h', '1d'].map(parseTtl), [90, 900, 7200, 86400]);
  assert.throws(() => parseTtl('1.5h'), /invalid ttl/);
  assert.throws(() => parseTtl('15 minutes'), /invalid ttl/);
});

test('tokenResponse returns a Response with { token } and default role member when unspecified role lookup 404s', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /admin/users/newbie/role': () => jsonRes(404, {})
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  const res = await client.tokenResponse({ userId: 'newbie' });
  assert.equal(res.status, 200);
  assert.equal(res.headers.get('content-type'), 'application/json');
  const body = (await res.json()) as { token: string };
  const payload = decodeJwt(body.token);
  assert.equal(payload.sub, 'newbie');
  assert.equal((payload as Record<string, unknown>)['dw:role'], 'member');
  assert.equal(calls.length, 1);

  // Second call should hit the role cache, not the admin API again.
  const res2 = await client.tokenResponse({ userId: 'newbie' });
  const body2 = (await res2.json()) as { token: string };
  assert.equal((decodeJwt(body2.token) as Record<string, unknown>)['dw:role'], 'member');
  assert.equal(calls.length, 1, 'role lookup should be cached');
});

test('tokenResponse with an explicit role bypasses lookup entirely', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => {
    throw new Error('should not call the network');
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const res = await client.tokenResponse({ userId: 'bob', role: 'admin' });
  const body = (await res.json()) as { token: string };
  assert.equal((decodeJwt(body.token) as Record<string, unknown>)['dw:role'], 'admin');
  assert.equal(calls.length, 0);
});

// ---------------------------------------------------------------------
// Roles
// ---------------------------------------------------------------------

test('setUserRole PUTs as admin and returns the response body', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'PUT /admin/users/carol/role': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { role: 'auditor' });
      return jsonRes(200, { userId: 'carol', role: 'auditor' });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const result = await client.setUserRole('carol', 'auditor');
  assert.deepEqual(result, { userId: 'carol', role: 'auditor' });

  const payload = decodeJwt(bearerToken(calls[0]));
  assert.equal(payload.sub, 'host-admin');
  assert.equal((payload as Record<string, unknown>)['dw:role'], 'admin');
});

test('getUserRole returns null on 404', async () => {
  const { fetchImpl } = createRoutedFetch({ 'GET /admin/users/x/role': () => jsonRes(404, {}) });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.equal(await client.getUserRole('x'), null);
});

test('deleteUserRole swallows 404', async () => {
  const { fetchImpl } = createRoutedFetch({ 'DELETE /admin/users/x/role': () => new Response(null, { status: 404 }) });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.doesNotReject(() => client.deleteUserRole('x'));
});

test('getUserRooms returns roomIds', async () => {
  const { fetchImpl } = createRoutedFetch({
    'GET /admin/users/x/rooms': () => jsonRes(200, { userId: 'x', roomIds: ['22222222-2222-4222-8222-222222222222', '33333333-3333-4333-8333-333333333333'] })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.deepEqual(await client.getUserRooms('x'), ['22222222-2222-4222-8222-222222222222', '33333333-3333-4333-8333-333333333333']);
});

// ---------------------------------------------------------------------
// Rooms / membership
// ---------------------------------------------------------------------

test('addRoomMembers defaults ensureMemberRole to true and posts the ids', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /admin/rooms/11111111-1111-4111-8111-111111111111/members': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { userIds: ['a', 'b'], ensureMemberRole: true });
      return jsonRes(200, { roomId: '11111111-1111-4111-8111-111111111111', members: ['a', 'b'] });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.deepEqual(await client.addRoomMembers('11111111-1111-4111-8111-111111111111', ['a', 'b']), ['a', 'b']);
});

test('addRoomMembers honours ensureMemberRole: false', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /admin/rooms/11111111-1111-4111-8111-111111111111/members': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { userIds: ['a'], ensureMemberRole: false });
      return jsonRes(200, { roomId: '11111111-1111-4111-8111-111111111111', members: ['a'] });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await client.addRoomMembers('11111111-1111-4111-8111-111111111111', ['a'], { ensureMemberRole: false });
});

test('removeRoomMember swallows 404, getRoomMembers returns members', async () => {
  const { fetchImpl } = createRoutedFetch({
    'DELETE /admin/rooms/11111111-1111-4111-8111-111111111111/members/a': () => new Response(null, { status: 404 }),
    'GET /admin/rooms/11111111-1111-4111-8111-111111111111/members': () => jsonRes(200, { roomId: '11111111-1111-4111-8111-111111111111', members: ['a', 'b'] })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.doesNotReject(() => client.removeRoomMember('11111111-1111-4111-8111-111111111111', 'a'));
  assert.deepEqual(await client.getRoomMembers('11111111-1111-4111-8111-111111111111'), ['a', 'b']);
});

test('getRoomParticipants reads as the requested room member', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /rooms/11111111-1111-4111-8111-111111111111/participants': () => jsonRes(200, ['alice', 'bob'])
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.deepEqual(await client.getRoomParticipants('11111111-1111-4111-8111-111111111111', 'alice'), ['alice', 'bob']);
  const payload = decodeJwt(bearerToken(calls[0]));
  assert.equal(payload.sub, 'alice');
  assert.equal((payload as Record<string, unknown>)['dw:role'], 'member');
});

// ---------------------------------------------------------------------
// Sending, role resolution
// ---------------------------------------------------------------------

test('sendAsUser tries member, resolves role on 403, retries once, and succeeds', async () => {
  let sendCount = 0;
  const { fetchImpl, calls } = createFakeFetch((call) => {
    const url = new URL(call.url);
    if (call.method === 'POST' && url.pathname === '/rooms/11111111-1111-4111-8111-111111111111/messages') {
      sendCount++;
      const role = (decodeJwt(bearerToken(call)) as Record<string, unknown>)['dw:role'];
      if (role === 'member') return jsonRes(403, {});
      return jsonRes(202, { seq: 5, time: '2026-09-07T00:00:00Z' });
    }
    if (call.method === 'GET' && url.pathname === '/admin/users/dave/role') {
      return jsonRes(200, { userId: 'dave', role: 'admin' });
    }
    throw new Error(`unexpected call: ${call.method} ${url.pathname}`);
  });

  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const ack = await client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'hi');
  assert.deepEqual(ack, { seq: 5, time: '2026-09-07T00:00:00Z' });
  assert.equal(sendCount, 2);

  const roleCalls = calls.filter((c) => new URL(c.url).pathname === '/admin/users/dave/role');
  assert.equal(roleCalls.length, 1);
});

test('a second 403 after role resolution surfaces as a Forbidden DotwireApiError', async () => {
  const { fetchImpl } = createFakeFetch((call) => {
    const url = new URL(call.url);
    if (call.method === 'POST' && url.pathname === '/rooms/11111111-1111-4111-8111-111111111111/messages') return jsonRes(403, {});
    if (call.method === 'GET' && url.pathname === '/admin/users/eve/role') return jsonRes(200, { userId: 'eve', role: 'member' });
    throw new Error('unexpected');
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(
    () => client.sendAsUser('11111111-1111-4111-8111-111111111111', 'eve', 'hi'),
    (err: unknown) => err instanceof DotwireApiError && err.kind === 'Forbidden' && err.status === 403
  );
});

test('sendAsUser surfaces a 429 as RateLimited with retryAfterMs and does not retry', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(429, { error: 'rate_limited' }, { 'retry-after': '3' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(
    () => client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'hi', { idempotencyKey: 'k1' }),
    (err: unknown) => err instanceof DotwireApiError && err.kind === 'RateLimited' && err.status === 429 && err.retryAfterMs === 3000
  );
  assert.equal(calls.length, 1);
  assert.equal(calls[0].headers['idempotency-key'] ?? calls[0].headers['Idempotency-Key'], 'k1');
});

test('sendAsUser surfaces a 503 stream_unavailable as Unavailable with retryAfterMs and does not retry', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(503, { error: 'stream_unavailable' }, { 'retry-after': '1' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(
    () => client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'hi'),
    (err: unknown) => err instanceof DotwireApiError && err.kind === 'Unavailable' && err.status === 503 && err.retryAfterMs === 1000
  );
  assert.equal(calls.length, 1);
});

test('local presend hook can reject before any network call', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => {
    throw new Error('should not reach the network');
  });
  const client = new DotwireHostClient(
    baseConfig({ fetch: fetchImpl, presend: () => ({ allow: false, rejectionReason: 'blocked word' }) })
  );
  await assert.rejects(
    () => client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'bad word'),
    (err: unknown) => err instanceof PresendRejectedError && err.reason === 'blocked word'
  );
  assert.equal(calls.length, 0);
});

test('local presend hook can rewrite content', async () => {
  let sentContent: string | undefined;
  const { fetchImpl } = createFakeFetch((call) => {
    sentContent = (JSON.parse(call.body!) as { content: string }).content;
    return jsonRes(202, { seq: 1, time: 't' });
  });
  const client = new DotwireHostClient(
    baseConfig({ fetch: fetchImpl, presend: (ctx) => ({ allow: true, content: `${ctx.content} [redacted]` }) })
  );
  await client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'raw content');
  assert.equal(sentContent, 'raw content [redacted]');
});

test('postSend hook failure throws PostSendError carrying the ack; the send already happened', async () => {
  const { fetchImpl } = createFakeFetch(() => jsonRes(202, { seq: 9, time: 't' }));
  const client = new DotwireHostClient(
    baseConfig({
      fetch: fetchImpl,
      postSend: () => {
        throw new Error('moderation queue full');
      }
    })
  );
  await assert.rejects(
    () => client.sendAsUser('11111111-1111-4111-8111-111111111111', 'dave', 'hi'),
    (err: unknown) => err instanceof PostSendError && err.sent.seq === 9
  );
});

test('sendSystemMessage uses admin injection and does not run presend/postSend hooks', async () => {
  let presendCalls = 0;
  let postSendCalls = 0;
  const { fetchImpl, calls } = createRoutedFetch({
    'POST /admin/rooms/11111111-1111-4111-8111-111111111111/messages': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { content: 'hello', senderId: 'system' });
      return jsonRes(202, { seq: 1, time: 't' });
    }
  });
  const client = new DotwireHostClient(
    baseConfig({
      fetch: fetchImpl,
      presend: () => {
        presendCalls++;
        return { allow: true };
      },
      postSend: () => {
        postSendCalls++;
      }
    })
  );
  const ack = await client.sendSystemMessage('11111111-1111-4111-8111-111111111111', 'hello');
  assert.deepEqual(ack, { seq: 1, time: 't' });
  assert.equal(presendCalls, 0);
  assert.equal(postSendCalls, 0);

  const payload = decodeJwt(bearerToken(calls[0]));
  assert.equal(payload.sub, 'host-admin');
});

test('sendSystemMessage honours a custom senderId', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /admin/rooms/11111111-1111-4111-8111-111111111111/messages': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { content: 'hi', senderId: 'bot:1' });
      return jsonRes(202, { seq: 1, time: 't' });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await client.sendSystemMessage('11111111-1111-4111-8111-111111111111', 'hi', { senderId: 'bot:1' });
});

// ---------------------------------------------------------------------
// Messages, retention, audit, redaction: verb/path/query wiring
// ---------------------------------------------------------------------

test('getMessages sends afterSeq/beforeSeq/limit as query params, resolving role for the given user', async () => {
  const { fetchImpl } = createRoutedFetch({
    'GET /rooms/11111111-1111-4111-8111-111111111111/messages': (call) => {
      const url = new URL(call.url);
      assert.equal(url.searchParams.get('afterSeq'), '10');
      assert.equal(url.searchParams.get('limit'), '20');
      return jsonRes(200, { roomId: '11111111-1111-4111-8111-111111111111', messages: [], hasMore: false });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const page = await client.getMessages('11111111-1111-4111-8111-111111111111', { asUserId: 'dave', afterSeq: 10, limit: 20 });
  assert.equal(page.hasMore, false);
});

test('redactMessage DELETEs as admin', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'DELETE /admin/rooms/11111111-1111-4111-8111-111111111111/messages/7': () =>
      jsonRes(200, { roomId: '11111111-1111-4111-8111-111111111111', seq: 7, removedFromHistory: true, removedFromStream: true })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const result = await client.redactMessage('11111111-1111-4111-8111-111111111111', 7);
  assert.equal(result.removedFromHistory, true);
  assert.equal((decodeJwt(bearerToken(calls[0])) as Record<string, unknown>)['dw:role'], 'admin');
});

test('retention get/set', async () => {
  const { fetchImpl } = createRoutedFetch({
    'GET /admin/retention': () => jsonRes(200, { messagesDays: 30 }),
    'PUT /admin/retention': (call) => {
      assert.deepEqual(JSON.parse(call.body!), { messagesDays: 90 });
      return jsonRes(200, { messagesDays: 90 });
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.equal(await client.getMessageRetentionDays(), 30);
  assert.equal(await client.setMessageRetentionDays(90), 90);
});

test('audit endpoints mint as the auditor and pass through query params', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /audit': (call) => {
      const url = new URL(call.url);
      assert.equal(url.searchParams.get('afterId'), '5');
      assert.equal(url.searchParams.get('limit'), '50');
      return jsonRes(200, { events: [], hasMore: false });
    },
    'GET /audit/verify': (call) => {
      assert.equal(new URL(call.url).searchParams.get('full'), 'true');
      return jsonRes(200, { ok: true, fromId: 0, toId: 10, checked: 10, firstInvalidId: null, anchor: null });
    },
    'GET /audit/checkpoints': () => jsonRes(200, { checkpoints: [{ day: '2026-09-01', lastId: 1, hash: 'ab', createdAt: 't' }] })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await client.readAuditLog(5, 50);
  const verification = await client.verifyAuditLog(true);
  assert.equal(verification.ok, true);
  const checkpoints = await client.getAuditCheckpoints();
  assert.equal(checkpoints.length, 1);

  for (const call of calls) {
    const payload = decodeJwt(bearerToken(call));
    assert.equal(payload.sub, 'host-auditor');
    assert.equal((payload as Record<string, unknown>)['dw:role'], 'auditor');
  }
});

test('exportUser and exportUserStream', async () => {
  const exportBody = { userId: 'dave', exportedAt: 't', role: 'member', roomIds: [], messages: [], auditEvents: [], accessLog: [] };
  const { fetchImpl } = createRoutedFetch({
    'GET /admin/users/dave/export': () => jsonRes(200, exportBody)
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.deepEqual(await client.exportUser('dave'), exportBody);

  const { fetchImpl: streamFetch } = createRoutedFetch({
    'GET /admin/users/dave/export': () => jsonRes(200, exportBody)
  });
  const client2 = new DotwireHostClient(baseConfig({ fetch: streamFetch }));
  const stream = await client2.exportUserStream('dave');
  const text = await new Response(stream).text();
  assert.deepEqual(JSON.parse(text), exportBody);
});

// ---------------------------------------------------------------------
// Error mapping
// ---------------------------------------------------------------------

test('error mapping: status/code -> DotwireApiError.kind', async () => {
  const cases: Array<{ status: number; body: unknown; headers?: Record<string, string>; kind: string }> = [
    { status: 400, body: { error: 'invalid_content' }, kind: 'BadRequest' },
    { status: 401, body: {}, kind: 'Unauthorized' },
    { status: 403, body: {}, kind: 'Forbidden' },
    { status: 404, body: {}, kind: 'NotFound' },
    { status: 422, body: { error: 'presend_rejected', reason: 'nope' }, kind: 'PresendRejected' },
    { status: 429, body: { error: 'rate_limited' }, headers: { 'retry-after': '2' }, kind: 'RateLimited' },
    { status: 503, body: { error: 'audit_unavailable' }, kind: 'Unavailable' },
    { status: 418, body: {}, kind: 'Unknown' }
  ];

  for (const c of cases) {
    const { fetchImpl } = createRoutedFetch({
      'GET /admin/rooms/11111111-1111-4111-8111-111111111111/members': () => jsonRes(c.status, c.body, c.headers)
    });
    const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
    await assert.rejects(
      () => client.getRoomMembers('11111111-1111-4111-8111-111111111111'),
      (err: unknown) => {
        if (!(err instanceof DotwireApiError)) throw new Error(`expected DotwireApiError for status ${c.status}`);
        assert.equal(err.status, c.status);
        assert.equal(err.kind, c.kind);
        if (c.status === 429) assert.equal(err.retryAfterMs, 2000);
        return true;
      }
    );
  }
});

// ---------------------------------------------------------------------
// Request handlers
// ---------------------------------------------------------------------

test('handleClientSend parses the request, sends as the given user, and mirrors the ack', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /rooms/11111111-1111-4111-8111-111111111111/messages': () => jsonRes(202, { seq: 3, time: 't' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const request = new Request('https://host.test/api/chat/send', {
    method: 'POST',
    body: JSON.stringify({ roomId: '11111111-1111-4111-8111-111111111111', content: 'hi' })
  });
  const res = await client.handleClientSend(request, 'dave');
  assert.equal(res.status, 202);
  assert.deepEqual(await res.json(), { seq: 3, time: 't' });
});

test('handleClientSend maps a presend rejection to 422', async () => {
  const client = new DotwireHostClient(
    baseConfig({ presend: () => ({ allow: false, rejectionReason: 'nope' }) })
  );
  const request = new Request('https://host.test/api/chat/send', {
    method: 'POST',
    body: JSON.stringify({ roomId: '11111111-1111-4111-8111-111111111111', content: 'hi' })
  });
  const res = await client.handleClientSend(request, 'dave');
  assert.equal(res.status, 422);
  assert.deepEqual(await res.json(), { error: 'presend_rejected', reason: 'nope' });
});

test('handleClientSend maps a server DotwireApiError to its status/code', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /rooms/11111111-1111-4111-8111-111111111111/messages': () => jsonRes(429, { error: 'rate_limited' }, { 'retry-after': '1' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const request = new Request('https://host.test/api/chat/send', {
    method: 'POST',
    body: JSON.stringify({ roomId: '11111111-1111-4111-8111-111111111111', content: 'hi' })
  });
  const res = await client.handleClientSend(request, 'dave');
  assert.equal(res.status, 429);
  const body = (await res.json()) as { error: string };
  assert.equal(body.error, 'rate_limited');
});

test('handleClientSendBody is the Express-friendly equivalent', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /rooms/11111111-1111-4111-8111-111111111111/messages': () => jsonRes(202, { seq: 1, time: 't' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const result = await client.handleClientSendBody({ roomId: '11111111-1111-4111-8111-111111111111', content: 'hi' }, 'dave');
  assert.equal(result.status, 202);
  assert.deepEqual(result.body, { seq: 1, time: 't' });
});

test('handleClientSend returns the ack (202) when only the local postSend hook fails', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /rooms/11111111-1111-4111-8111-111111111111/messages': () => jsonRes(202, { seq: 9, time: 't' })
  });
  const client = new DotwireHostClient(
    baseConfig({
      fetch: fetchImpl,
      postSend: () => {
        throw new Error('moderation queue full');
      }
    })
  );
  const result = await client.handleClientSendBody({ roomId: '11111111-1111-4111-8111-111111111111', content: 'hi' }, 'dave');
  assert.equal(result.status, 202);
  assert.deepEqual(result.body, { seq: 9, time: 't' });
});

const COMPLIANCE_ROOM = '11111111-1111-4111-8111-111111111111';

const LEGAL_HOLD_BODY = {
  id: 7,
  scope: 'room',
  roomId: COMPLIANCE_ROOM,
  userId: null,
  matterRef: 'CASE-1',
  placedBy: 'admin',
  placedAt: '2026-01-01T00:00:00Z',
  releasedAt: null,
  releasedBy: null
};

const ERASURE_BODY = {
  id: 9,
  userId: 'user-1',
  mode: 'anonymize',
  requestedAt: '2026-01-01T00:00:00Z',
  status: 'completed',
  remaining: 0,
  blockedBy: ['hold'],
  completedAt: '2026-01-01T00:01:00Z'
};

test('getComplianceSettings GETs /admin/compliance as admin and parses the settings', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /admin/compliance': () =>
      jsonRes(200, {
        allowChanges: true,
        minimumKeepDays: 30,
        erasureMode: 'anonymize',
        activeHolds: 2,
        retentionPaused: true,
        accessLogEnabled: true,
        accessLogRetentionDays: 90
      })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const settings = await client.getComplianceSettings();
  assert.deepEqual(settings, {
    allowChanges: true,
    minimumKeepDays: 30,
    erasureMode: 'anonymize',
    activeHolds: 2,
    retentionPaused: true,
    accessLogEnabled: true,
    accessLogRetentionDays: 90
  });
  assert.equal((decodeJwt(bearerToken(calls[0])) as Record<string, unknown>)['dw:role'], 'admin');
});

test('placeRoomLegalHold POSTs a room-scoped hold', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'POST /admin/holds': () => jsonRes(201, LEGAL_HOLD_BODY)
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const hold = await client.placeRoomLegalHold(COMPLIANCE_ROOM, 'CASE-1');
  assert.deepEqual(JSON.parse(calls[0].body!), { roomId: COMPLIANCE_ROOM, matterRef: 'CASE-1' });
  assert.equal(hold.scope, 'room');
  assert.equal(hold.releasedAt, null);
});

test('placeUserLegalHold POSTs a user-scoped hold', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'POST /admin/holds': () => jsonRes(201, { ...LEGAL_HOLD_BODY, id: 8, scope: 'user', roomId: null, userId: 'user-1', matterRef: 'CASE-2' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const hold = await client.placeUserLegalHold('user-1', 'CASE-2');
  assert.deepEqual(JSON.parse(calls[0].body!), { userId: 'user-1', matterRef: 'CASE-2' });
  assert.equal(hold.scope, 'user');
  assert.equal(hold.userId, 'user-1');
});

test('releaseLegalHold DELETEs the hold by id', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'DELETE /admin/holds/7': () => new Response(null, { status: 204 })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await client.releaseLegalHold(7);
  assert.equal(calls[0].method, 'DELETE');
});

test('listLegalHolds passes the active filter and defaults to active only', async () => {
  const seen: string[] = [];
  const { fetchImpl } = createRoutedFetch({
    'GET /admin/holds': (call) => {
      seen.push(new URL(call.url).searchParams.get('active') ?? 'missing');
      return jsonRes(200, [LEGAL_HOLD_BODY]);
    }
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  assert.equal((await client.listLegalHolds()).length, 1);
  await client.listLegalHolds({ activeOnly: false });
  assert.deepEqual(seen, ['true', 'false']);
});

test('emergencyDeleteMessage POSTs the reason wire value to the emergency-delete route', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    [`POST /admin/rooms/${COMPLIANCE_ROOM}/messages/5/emergency-delete`]: () =>
      jsonRes(200, { roomId: COMPLIANCE_ROOM, seq: 5, removedFromHistory: true, removedFromStream: true })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const result = await client.emergencyDeleteMessage(COMPLIANCE_ROOM, 5, 'court_order');
  assert.deepEqual(JSON.parse(calls[0].body!), { reason: 'court_order' });
  assert.equal(result.removedFromHistory, true);
});

test('room.emergencyDelete delegates to emergencyDeleteMessage', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    [`POST /admin/rooms/${COMPLIANCE_ROOM}/messages/11/emergency-delete`]: () =>
      jsonRes(200, { roomId: COMPLIANCE_ROOM, seq: 11, removedFromHistory: true, removedFromStream: false })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const result = await client.room(COMPLIANCE_ROOM).emergencyDelete(11, 'illegal_content');
  assert.deepEqual(JSON.parse(calls[0].body!), { reason: 'illegal_content' });
  assert.equal(result.seq, 11);
});

test('eraseUser sends the requested mode, or null so the server default applies', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'POST /admin/users/user-1/erase': () => jsonRes(202, { ...ERASURE_BODY, status: 'in_progress', completedAt: null })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const status = await client.eraseUser('user-1', { mode: 'delete' });
  assert.deepEqual(JSON.parse(calls[0].body!), { mode: 'delete' });
  assert.equal(status.status, 'in_progress');
  await client.eraseUser('user-1');
  assert.deepEqual(JSON.parse(calls[1].body!), { mode: null });
});

test('getErasure and listUserErasures read erasure status as admin', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /admin/erasures/9': () => jsonRes(200, ERASURE_BODY),
    'GET /admin/users/user-1/erasures': () => jsonRes(200, [ERASURE_BODY])
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const status = await client.getErasure(9);
  assert.deepEqual(status.blockedBy, ['hold']);
  assert.equal(status.completedAt, '2026-01-01T00:01:00Z');
  assert.equal((await client.listUserErasures('user-1')).length, 1);
  for (const call of calls) {
    assert.equal((decodeJwt(bearerToken(call)) as Record<string, unknown>)['dw:role'], 'admin');
  }
});

test('a 409 surfaces as a Conflict DotwireApiError carrying the server code', async () => {
  const { fetchImpl } = createRoutedFetch({
    'POST /admin/holds': () => jsonRes(409, { error: 'legal_hold' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(
    () => client.placeRoomLegalHold(COMPLIANCE_ROOM, 'CASE-1'),
    (err: unknown) => {
      if (!(err instanceof DotwireApiError)) throw new Error('expected DotwireApiError');
      assert.equal(err.status, 409);
      assert.equal(err.kind, 'Conflict');
      assert.equal(err.code, 'legal_hold');
      return true;
    }
  );
});

test('fetchAsUser signs once per user and role, even for concurrent calls', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, []));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const room = '11111111-1111-4111-8111-111111111111';

  await Promise.all([client.getRoomParticipants(room, 'alice'), client.getRoomParticipants(room, 'alice')]);
  await client.getRoomParticipants(room, 'bob');

  const tokens = calls.map(bearerToken);
  assert.equal(tokens[0], tokens[1]);
  assert.notEqual(tokens[0], tokens[2]);
});

test('streamRoomEvents connects to realtimeUrl while REST stays on baseUrl', async () => {
  const { fetchImpl, calls } = createFakeFetch((call) => {
    if (call.url.endsWith('/realtime/ticket')) return jsonRes(200, { ticket: 'dwt1.test' });
    return call.url.includes('/events') ? jsonRes(404, {}) : jsonRes(200, []);
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl, realtimeUrl: 'https://rt.dotwire.test/' }));
  const room = '11111111-1111-4111-8111-111111111111';

  await assert.rejects(async () => {
    for await (const _ of client.streamRoomEvents(room, { asUserId: 'alice', autoResume: false })) {
      void _;
    }
  });
  await client.getRoomParticipants(room, 'alice');

  assert.deepEqual(
    calls.map((c) => new URL(c.url).host),
    ['rt.dotwire.test', 'rt.dotwire.test', 'dotwire.test']
  );
});

test('createConnectTicket returns the ticket', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, { ticket: 'dwt1.abc' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  assert.equal(await client.createConnectTicket('alice'), 'dwt1.abc');
  assert.equal(calls.length, 1);
  assert.equal(calls[0].method, 'POST');
  assert.ok(calls[0].url.endsWith('/realtime/ticket'));
  assert.ok(calls[0].headers.authorization.startsWith('Bearer eyJ'));
  assert.equal(decodeJwt(bearerToken(calls[0]))['dw:role'], 'member');
});

test('createConnectTicket mints the requested role', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, { ticket: 'dwt1.abc' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await client.createConnectTicket('alice', { role: 'admin' });
  assert.equal(decodeJwt(bearerToken(calls[0]))['dw:role'], 'admin');
});

test('createConnectTicket goes to realtimeUrl', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, { ticket: 'dwt1.abc' }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl, realtimeUrl: 'https://rt.dotwire.test/' }));

  await client.createConnectTicket('alice');
  assert.equal(new URL(calls[0].url).host, 'rt.dotwire.test');
});

test('createConnectTicket rejects on 404', async () => {
  const { fetchImpl } = createFakeFetch(() => jsonRes(404, {}));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));

  await assert.rejects(
    () => client.createConnectTicket('alice'),
    (err: unknown) => err instanceof DotwireApiError && err.status === 404
  );
});

test('createConnectTicket rejects a 200 without a ticket', async () => {
  for (const body of [{}, { ticket: '' }, { ticket: null }, { ticket: 5 }]) {
    const { fetchImpl } = createFakeFetch(() => jsonRes(200, body));
    const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
    await assert.rejects(() => client.createConnectTicket('alice'), DotwireApiError);
  }
});

test('fetchAsUser token carries dw:actor = adminUserId', async () => {
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /rooms/11111111-1111-4111-8111-111111111111/participants': () => jsonRes(200, ['alice'])
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl, adminUserId: 'ops-host' }));
  await client.getRoomParticipants('11111111-1111-4111-8111-111111111111', 'alice');
  assert.equal((decodeJwt(bearerToken(calls[0])) as Record<string, unknown>)['dw:actor'], 'ops-host');
});

test('public mintToken has no dw:actor', async () => {
  const client = new DotwireHostClient(baseConfig({ adminUserId: 'ops-host' }));
  const token = await client.mintToken('alice', { role: 'member' });
  assert.equal('dw:actor' in decodeJwt(token), false);
  const response = await client.tokenResponse({ userId: 'alice', role: 'member' });
  const body = (await response.json()) as { token: string };
  assert.equal('dw:actor' in decodeJwt(body.token), false);
});

test('mintToken passes actor through', async () => {
  const client = new DotwireHostClient(baseConfig());
  const token = await client.mintToken('alice', { actor: 'svc' });
  assert.equal((decodeJwt(token) as Record<string, unknown>)['dw:actor'], 'svc');
});

test('getAccessLog sends auditor token and query string', async () => {
  const from = '2026-11-01T00:00:00.000Z';
  const { fetchImpl, calls } = createRoutedFetch({
    'GET /audit/access': () => jsonRes(200, { entries: [], next: null })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const page = await client.getAccessLog({ from: new Date(from), roomId: '11111111-1111-4111-8111-111111111111', limit: 50 });
  assert.deepEqual(page, { entries: [], next: null });
  assert.equal(
    new URL(calls[0].url).search,
    `?from=${encodeURIComponent(from)}&roomId=11111111-1111-4111-8111-111111111111&limit=50`
  );
  assert.equal((decodeJwt(bearerToken(calls[0])) as Record<string, unknown>)['dw:role'], 'auditor');
});

test('getAccessLog maps 503 to Unavailable', async () => {
  const { fetchImpl } = createRoutedFetch({
    'GET /audit/access': () => jsonRes(503, { error: 'audit_unavailable' })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(
    () => client.getAccessLog({ from: '2026-11-01T00:00:00.000Z' }),
    (err: unknown) => err instanceof DotwireApiError && err.kind === 'Unavailable' && err.status === 503
  );
});

test('getAccessLog rejects non-uuid roomId', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(200, { entries: [], next: null }));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  await assert.rejects(() => client.getAccessLog({ from: '2026-11-01T00:00:00.000Z', roomId: 'room1' }), TypeError);
  assert.equal(calls.length, 0);
});

test('exportUser maps accessLog entries, nulls, and a missing property to []', async () => {
  const base = { userId: 'dave', exportedAt: 't', role: 'member', roomIds: [], messages: [], auditEvents: [] };
  const access = {
    time: 't1',
    event: 'history_read',
    roomId: '11111111-1111-4111-8111-111111111111',
    userId: 'dave',
    actorId: 'host-admin',
    role: 'member',
    via: 'rest',
    windowId: '22222222-2222-4222-8222-222222222222',
    expiresAt: 't2',
    reason: 'support',
    fromSeq: 1,
    toSeq: 9,
    count: 9
  };
  const nulls = {
    time: 't3',
    event: 'access_window',
    roomId: '11111111-1111-4111-8111-111111111111',
    userId: 'dave',
    actorId: null,
    role: 'auditor',
    via: 'sse',
    windowId: null,
    expiresAt: null,
    reason: null,
    fromSeq: null,
    toSeq: null,
    count: null
  };
  const { fetchImpl } = createRoutedFetch({
    'GET /admin/users/dave/export': () => jsonRes(200, { ...base, accessLog: [access, nulls] })
  });
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl }));
  const exported = await client.exportUser('dave');
  assert.deepEqual(exported.accessLog, [access, nulls]);

  const { fetchImpl: legacyFetch } = createRoutedFetch({
    'GET /admin/users/dave/export': () => jsonRes(200, base)
  });
  const legacy = await new DotwireHostClient(baseConfig({ fetch: legacyFetch })).exportUser('dave');
  assert.deepEqual(legacy.accessLog, []);
});

test('a short defaultTokenTtl still reuses the cached admin token', async () => {
  const { fetchImpl, calls } = createFakeFetch(() => jsonRes(404, {}));
  const client = new DotwireHostClient(baseConfig({ fetch: fetchImpl, defaultTokenTtl: '1m' }));
  await client.getUserRole('alice');
  await client.getUserRole('bob');
  assert.equal(bearerToken(calls[0]), bearerToken(calls[1]));
});
