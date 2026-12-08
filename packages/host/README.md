# @dotwire/host

For coding agents adding dotwire to an application, see the [SDK integration guide](https://github.com/pasztor-mark/dotwire/blob/main/docs/SDK_AGENT_GUIDE.md).

Full documentation: [https://dotwire.dev/docs](https://dotwire.dev/docs)

Official Node.js & TypeScript Host SDK for **dotwire**, the compliance-first, self-hosted chat backend. It mints
post-quantum SLH-DSA (FIPS 205) access tokens and drives room provisioning, roles, system messages and the
compliance surface (audit trail, legal holds, retention, redaction, account erasure, DSAR export and the
access log) without direct database access. Every admin and compliance action lands in a hash-chained,
tamper-evident audit log you can verify from this SDK. dotwire is compliance-ready, not certified: it gives you the technical controls, and certification attaches to your deployment ([COMPLIANCE.md](https://github.com/pasztor-mark/dotwire/blob/main/COMPLIANCE.md)).

[![npm version](https://img.shields.io/npm/v/@dotwire/host.svg)](https://www.npmjs.com/package/@dotwire/host)
[![License](https://img.shields.io/badge/License-Apache%202.0-green.svg)](https://github.com/pasztor-mark/dotwire)

## Features

- **SLH-DSA Token Minting:** Generates dotwire access tokens signed with your application's SLH-DSA (FIPS 205) private key, using `node:crypto` only (no runtime dependencies).
- **Zero Raw SQL:** Manage user roles and room memberships via dotwire's built-in Admin API without requiring direct PostgreSQL connections (`pg`).
- **Scoped Room Handles:** High-level `host.room(roomId)` abstraction for provisioning and administration.
- **Automated System & Bot Messages:** Send verified announcements and notifications into any room.
- **Compliance APIs:** Audit read and chain verification, legal holds, retention, redaction, account erasure, DSAR export and the access log, all in the free Apache-2.0 build.
- **Server-Side Message Ingestion:** Fetch paginated message history directly in backend services.

---

## Requirements

**Node 24.8.0 or later** (the first release with SLH-DSA in `node:crypto`); the signer throws on older
versions. The package has no runtime dependencies. Upgrading from 0.6.0? See
[UPGRADING.md](https://github.com/pasztor-mark/dotwire/blob/main/UPGRADING.md), v0.7.0.

## Installation

```bash
npm install @dotwire/host
# or
pnpm add @dotwire/host
# or
yarn add @dotwire/host
```

---

## Quickstart

```typescript
import { DotwireHostClient } from '@dotwire/host';

// 1. Initialize host client with your SLH-DSA private key (PKCS#8 PEM)
const host = new DotwireHostClient({
  baseUrl: 'http://localhost:8080',
  privateKeyPem: process.env.DOTWIRE_PRIVATE_KEY_PEM!,
  keyId: 'prod-key-1',
  issuer: 'my-app-auth',
  audience: 'dotwire'
});

// 2. Mint an access token for a frontend user
const userToken = await host.mintToken('user_123', {
  role: 'member',
  displayName: 'Alice',
  ttl: '1h'
});

// 3. Manage roles and permissions
await host.setUserRole('user_123', 'member');

// 4. Provision a room and add members
const room = host.room('a0000000-0000-0000-0000-000000000001');
await room.addMembers(['user_123', 'user_456']);

// 5. Send an automated system announcement
await room.sendSystemMessage('Welcome to the room!');
```

---

## Guide & Usage Examples

### 1. Token Minting

dotwire uses host-signed SLH-DSA JWTs. The token contract specifies claims: `sub` (userId), `dw:role` (`member` | `auditor` | `admin`), and optional `dw:name`.

**Key.** `privateKeyPem` is a PKCS#8 SLH-DSA private key of variant `SLH-DSA-SHA2-256s` (recommended) or `SLH-DSA-SHA2-128s` (for deployments behind an L7 edge such as Cloudflare). The key decides the token's `alg`; any other key, including RSA, throws in the constructor. Its public half goes into dotwire's `Auth:Keys:{keyId}`. Generate a development pair with Node 24.8+:

```sh
node -e "const {generateKeyPairSync}=require('node:crypto');const k=generateKeyPairSync('slh-dsa-sha2-256s',{publicKeyEncoding:{type:'spki',format:'pem'},privateKeyEncoding:{type:'pkcs8',format:'pem'}});require('fs').writeFileSync('dev-jwt.key',k.privateKey);require('fs').writeFileSync('dev-jwt.pub',k.publicKey)"
```

**`ttl`** (and `defaultTokenTtl`, default `"15m"`) is a whole number followed by `s`, `m`, `h` or `d`, such as `"15m"` or `"1h"`; anything else throws.

**Cache tokens.** Signing a 256s token takes 0.23–0.40 s of CPU (on the libuv thread pool, so it doesn't block the event loop) and the token is about 40 KB. The client caches its own admin, auditor and per-user tokens for member-scoped calls (at most 1024, refreshed a minute before expiry), but `mintToken` signs a new token on every call. Cache the tokens you hand to browsers per user and reuse each until shortly before it expires (see the Next.js example below).

```typescript
// Standard member token
const token = await host.mintToken('alice', {
  role: 'member',
  displayName: 'Alice Smith',
  ttl: '1h'
});

// Auditor token (audit access; room history still requires room membership)
const auditorToken = await host.mintToken('auditor-dave', {
  role: 'auditor',
  ttl: '30m'
});

// Admin token (grants access to admin management API)
const adminToken = await host.mintToken('host-admin', {
  role: 'admin'
});
```

---

### 2. User Role Management

Authorize or revoke roles in Dotwire's authoritative role table:

```typescript
// Assign or update a user's role
await host.setUserRole('alice', 'member');
await host.setUserRole('dave', 'auditor');

// Retrieve a user's role
const userRole = await host.getUserRole('alice');
console.log(userRole?.role); // 'member'

// Revoke a user's role (also removes user from room memberships)
await host.deleteUserRole('alice');
```

---

### 3. Room Membership Management

Manage which users are allowed to access and subscribe to specific rooms:

```typescript
const roomId = 'a0000000-0000-0000-0000-000000000001';

// Add users to a room
await host.addRoomMembers(roomId, ['alice', 'bob', 'charlie']);

// Query authorized members for a room
const members = await host.getRoomMembers(roomId);
console.log('Room members:', members);

// Member-facing read, authorized as Alice rather than as the host admin.
const participantIds = await host.getRoomParticipants(roomId, 'alice');

// Query all rooms a user has access to
const userRooms = await host.getUserRooms('alice');
console.log('Alice rooms:', userRooms);

// Remove a user from a room
await host.removeRoomMember(roomId, 'bob');
```

---

### 4. Scoped Host Room Handle (`DotwireHostRoomHandle`)

```typescript
const room = host.room('a0000000-0000-0000-0000-000000000001');

// Membership operations
await room.addMembers(['alice', 'bob']);
const members = await room.getMembers();
await room.removeMember('bob');

// Sending system messages
await room.sendSystemMessage('Server restart scheduled in 5 minutes.');

// Sending on behalf of a room member
await room.sendAsUser('alice', 'Hello');

// Querying message history
const history = await room.getMessages({ asUserId: 'alice', limit: 50 });
```

---

### 5. Next.js API Route Integration Examples

#### Token Minting Endpoint (`app/api/auth/token/route.ts`)

```typescript
import { NextResponse } from 'next/server';
import { DotwireHostClient } from '@dotwire/host';

const host = new DotwireHostClient({
  baseUrl: process.env.DOTWIRE_BASE_URL!,
  privateKeyPem: process.env.DOTWIRE_PRIVATE_KEY_PEM!,
  keyId: 'prod-key',
  issuer: 'my-app'
});

// Signing costs a few hundred ms of CPU: reuse each user's token until a minute before expiry.
const tokens = new Map<string, { token: string; expiresAt: number }>();

export async function GET(req: Request) {
  // Verify session in your existing auth system (NextAuth, Supabase, Clerk, etc.)
  const sessionUser = await getSessionUser(req);
  if (!sessionUser) {
    return NextResponse.json({ error: 'Unauthorized' }, { status: 401 });
  }

  const cached = tokens.get(sessionUser.id);
  if (cached && cached.expiresAt - Date.now() > 60_000) {
    return NextResponse.json({ token: cached.token });
  }

  const token = await host.mintToken(sessionUser.id, {
    role: 'member',
    displayName: sessionUser.name,
    ttl: '15m'
  });
  tokens.set(sessionUser.id, { token, expiresAt: Date.now() + 15 * 60_000 });

  return NextResponse.json({ token });
}
```

#### Room Provisioning Endpoint (`app/api/rooms/route.ts`)

```typescript
import { NextResponse } from 'next/server';
import { DotwireHostClient } from '@dotwire/host';
import { v4 as uuidv4 } from 'uuid';

const host = new DotwireHostClient({ ... });

export async function POST(req: Request) {
  const { name, memberIds } = await req.json();
  const roomId = uuidv4();

  // Authorize members
  await host.addRoomMembers(roomId, memberIds);

  // Send initial welcome message
  const room = host.room(roomId);
  await room.sendSystemMessage(`Room "${name}" created.`);

  return NextResponse.json({ roomId, name, members: memberIds });
}
```

---

## Compliance and erasure

These calls use the admin token and need the `admin` role. Holds and erasure change what dotwire
keeps; they never return message content.

```ts
const settings = await host.getComplianceSettings();

const hold = await host.placeRoomLegalHold(roomId, 'matter-2026-114'); // opaque reference only
await host.releaseLegalHold(hold.id);
const active = await host.listLegalHolds();

const started = await host.eraseUser('user-42', { mode: 'anonymize' }); // 202
const current = await host.getErasure(started.id);
// current.status: 'in_progress' | 'waiting' (current.blockedBy lists the reasons) | 'completed'

await host.emergencyDeleteMessage(roomId, seq, 'court_order');
```

## Access log

Member-scoped calls the SDK makes on a user's behalf (history, send, participants, SSE) mint their token
with `dw:actor` = `adminUserId` (default `host-admin`), so the access log attributes the read to the
host rather than to the member. `mintToken` sets `dw:actor` only when you pass `actor`; `tokenResponse` never does: tokens you hand to end-user clients stay unattributed.

`getAccessLog` reads with the auditor token. It throws `DotwireApiError` with `kind: 'Unavailable'`
(HTTP 503) only when the read cannot be recorded in the audit log, so retrying is safe. The query works
whether or not logging is enabled; a disabled log returns whatever earlier enabled periods recorded.

```ts
const page = await host.getAccessLog({ from: '2026-11-01T00:00:00Z', roomId, limit: 50 });
// page.entries: AccessLogEntry[]; page.next is an opaque cursor for the next page, or null
```

While any hold is active, retention is paused (`retentionPaused`). Erasure revokes the user's room
memberships and role at once, as `deleteUserRole` does. `anonymize` re-attributes the user's messages
to `dotwire:erased`, and `delete` removes them. Holds, minimum keep and write-once settings still apply,
so a held message keeps the erasure `waiting`. The caller cannot erase its own id, or the last admin.
While an erasure is open, role changes and member adds for that user answer `409`. Erasure does not
delete the identity from your own user table.

Erasure notices are delivered at least once, so the handler must be idempotent. Set `onErasure` and
point dotwire's `Dotwire:Webhooks:Erasure:Url` at a route that calls `handleErasureWebhook(request)`
(see "Webhooks" below for the envelope and the Express variant).
Notices list `{ roomId, seq }` pairs. A `partial` notice applies `mode` to exactly those messages. A
`completed` notice means dotwire holds no more messages from that user. Do not re-derive hold or keep
rules in the receiver.

```ts
const host = new DotwireHostClient({
  // ...config, including webhookSecret
  onErasure: async (notice) => {
    await myStore.applyErasure(notice);
  },
});
```

Exports write NDJSON through a sink. The sink receives each line without a trailing newline, so add one
yourself:

```ts
await host.archiveAuditLog((line) => out.write(line + '\n'), { afterId: 0 });
await host.exportRoomHistory(roomId, 'host-export', (line) => out.write(line + '\n'));
```

`archiveAuditLog` recomputes each hash from its predecessor and throws at the first break. It also
writes the checkpoints, and returns `{ count, lastId, lastHash }`, which lets the next run resume. Every
page emits an `audit.read` event. `exportRoomHistory` reads as `asUserId`, so that user must be a room
member. Add a dedicated export member first (audited as `member.added`, and visible to participants),
and remove it afterwards. A message whose encryption key id is no longer configured on the server is written as a placeholder with `content: null` and `undecryptable: true`, so the export never skips a row silently.

A `409` surfaces as `DotwireApiError { kind: 'Conflict' }`, with codes such as `legal_hold`,
`minimum_keep`, `changes_not_allowed`, `erasure_open` and `self_erasure`.

For room streams, `streamRoomEvents` yields `{ type: 'erased', roomId, mode, seqs }` after each erasure
page. It carries no user id. `anonymize` means the listed senders are now `dotwire:erased`, and `delete`
means the listed messages are gone.

## Connect tickets

`streamRoomEvents` authenticates with a connect ticket automatically: before every connect attempt
it posts the user's token to `POST /realtime/ticket` and opens the stream with the returned
single-use ticket (valid 30 s), so the long-lived stream never carries the token. A server older
than 0.7.2 answers `404`, and only then does the stream fall back to sending the token. Any other
ticket failure (`401`, `429`, `5xx`) fails the attempt without sending the token. With `autoResume`
(the default), a `429` or `5xx` on the ticket request or the stream is retried with backoff (1 s,
capped at 30 s), and a `401`, `403` or `404` rejects the stream with that `DotwireApiError`. A `401`
on the stream itself, after a ticket was sent (for example during an `Auth__TicketSecret` rotation),
is retried once with a fresh ticket; a second `401` rejects the stream.

To hand a ticket to a client yourself (for example a browser opening the hub or an `EventSource`),
call `createConnectTicket`:

```ts
const ticket = await host.createConnectTicket('user-42');
```

`role` defaults to the cached role for that user, else `member`. The request goes to
`realtimeUrl` when set, otherwise to `baseUrl`. Any non-success status, `404` included, throws
`DotwireApiError`. Request a fresh ticket for every connect: each one opens one connection.

## Multinode (`realtimeUrl`)

When gateways and API nodes have separate hostnames (the TLS reference routes `rt.<domain>` to
gateways and `api.<domain>` to API nodes by SNI), set `realtimeUrl` to the gateway hostname.
Only the SSE stream (`streamRoomEvents`) and `createConnectTicket` use it; every other REST call
stays on `baseUrl`. Unset, it falls back to `baseUrl`.

```ts
const host = new DotwireHostClient({
  baseUrl: 'https://api.chat.example.com',
  realtimeUrl: 'https://rt.chat.example.com',
  // ...issuer, keyId, privateKeyPem
});
```

## Webhooks

dotwire sends every presend, postsend and erasure body as an AES-256-GCM envelope
(`application/octet-stream`, with `X-Dotwire-Event` and `X-Dotwire-Timestamp` headers). The handlers
open it with `webhookSecret`: base64 of at least 32 random bytes (`openssl rand -base64 32`), the
same value as dotwire's `Dotwire:Webhooks:Secret`. An invalid or short secret throws in the
constructor, and the handlers throw when none is set. They reject a timestamp more than
`webhookToleranceSeconds` (default 300) off and bodies over `maxWebhookBodyBytes` (default 1 MiB,
`413`); a stale timestamp or an envelope that doesn't open gets a bare `401` with body `{}`. The
presend handler runs your `presend` hook and seals the verdict for that request, so its reply is
binary. Webhook URLs must be `https` outside Development, and with hub sends on, presend runs on
gateway nodes, so they need outbound access to your webhook URL. A postsend or erasure request can
be replayed within the timestamp window, so dedupe on `(roomId, seq)`.

With a framework that gives you a Fetch `Request` (Next.js route handlers, Hono, Bun, Deno), return
the handler's `Response` as is:

```ts
export async function POST(req: Request) {
  return host.handlePresendWebhook(req);
}
```

With Express, read the raw body and write all three parts of the result:

```ts
app.post('/webhooks/presend', express.raw({ type: '*/*' }), async (req, res) => {
  const r = await host.handlePresendWebhookBody(req.body, { timestamp: req.get('x-dotwire-timestamp') });
  res.status(r.status).type(r.contentType).send(Buffer.from(r.body));
});
```

`handlePostSendWebhookBody` and `handleErasureWebhookBody` work the same way.
`allowUnsignedWebhooks`, `allowLegacyWebhookSignatures` and the HMAC signature headers were removed
in 0.7.0. To receive webhooks without this SDK, implement the envelope from ARCHITECTURE.md,
"Webhooks"; `src/envelope.ts` is a short reference implementation.

## API Reference

### `DotwireHostClient`

| Method | Return Type | Description |
| :--- | :--- | :--- |
| `new DotwireHostClient(config)` | `DotwireHostClient` | Creates a new host client instance with an SLH-DSA signing key, `baseUrl` and optional `realtimeUrl`. |
| `mintToken(userId, options?)` | `Promise<string>` | Mints an SLH-DSA-signed JWT. Signs on every call: cache the result. |
| `room(roomId)` | `DotwireHostRoom` | Returns a scoped room handle. |
| `setUserRole(userId, role)` | `Promise<UserRoleResponse>` | Sets or updates a user's role (`member`, `auditor`, `admin`). |
| `getUserRole(userId)` | `Promise<UserRoleResponse \| null>` | Gets a user's current role. |
| `deleteUserRole(userId)` | `Promise<void>` | Revokes a user's role. |
| `addRoomMembers(roomId, userIds)` | `Promise<string[]>` | Authorizes one or more users for a room. |
| `removeRoomMember(roomId, userId)` | `Promise<void>` | Removes a user from a room. |
| `getRoomMembers(roomId)` | `Promise<string[]>` | Retrieves all user IDs authorized in a room. |
| `getRoomParticipants(roomId, asUserId)` | `Promise<string[]>` | Lists participant IDs using the named user's room access. |
| `getUserRooms(userId)` | `Promise<string[]>` | Retrieves all room IDs accessible to a user. |
| `sendAsUser(roomId, userId, content, options?)` | `Promise<SendMessageResult>` | Sends as a room member; `options.idempotencyKey` becomes the `Idempotency-Key` header. |
| `sendSystemMessage(roomId, content, options?)` | `Promise<SendMessageResult>` | Sends a host announcement to a room. |
| `getMessages(roomId, options)` | `Promise<RoomHistoryResponse>` | Queries history as `options.asUserId`. |
| `createConnectTicket(userId, { role? })` | `Promise<string>` | Exchanges the user's token at `POST /realtime/ticket` for a single-use 30 s connect ticket. Throws `DotwireApiError` on any non-2xx, `404` included. |
| `handlePresendWebhook(request)` / `handlePostSendWebhook(request)` | `Promise<Response>` | Opens and handles dotwire's sealed webhook call-outs; the presend reply is sealed. Requires `webhookSecret`. |
| `handlePresendWebhookBody(body, { timestamp })` / `handlePostSendWebhookBody(body, { timestamp })` | `Promise<WebhookResult>` | Express-style variant: `body` is the raw `Uint8Array`, `timestamp` the `X-Dotwire-Timestamp` header. Returns `{ status, contentType, body }`; write all three. |
| `getComplianceSettings()` | `Promise<ComplianceSettings>` | Reads `allowChanges`, `minimumKeepDays`, `erasureMode`, `activeHolds`, `retentionPaused`, `accessLogEnabled` and `accessLogRetentionDays`. |
| `getAccessLog({ from, to?, roomId?, userId?, limit?, cursor? })` | `Promise<AccessLogPage>` | Pages the access log as the auditor. `from`/`to` accept a `Date` or ISO string; `roomId` must be a UUID. Throws `Unavailable` (503) when the read cannot be recorded in the audit log. |
| `placeRoomLegalHold(roomId, matterRef)` / `placeUserLegalHold(userId, matterRef)` | `Promise<LegalHold>` | Places a hold. `matterRef` is stored in plaintext: pass an opaque reference. |
| `releaseLegalHold(holdId)` | `Promise<void>` | Releases a hold. Releasing it twice answers `409` (`Conflict`). |
| `listLegalHolds({ activeOnly? })` | `Promise<LegalHold[]>` | Lists holds. `activeOnly` defaults to `true`. |
| `emergencyDeleteMessage(roomId, seq, reason)` | `Promise<RedactMessageResponse>` | Deletes a message, bypassing holds, minimum keep and write-once. `reason` is `'illegal_content'` or `'court_order'`. |
| `eraseUser(userId, { mode? })` | `Promise<ErasureStatus>` | Starts an account erasure: `'anonymize'` (default) or `'delete'`. Answers `202`. |
| `getErasure(erasureId)` / `listUserErasures(userId)` | `Promise<ErasureStatus>` / `Promise<ErasureStatus[]>` | Live status: `in_progress`, `waiting` (with `blockedBy`) or `completed`. |
| `handleErasureWebhook(request)` / `handleErasureWebhookBody(body, { timestamp })` | `Promise<Response>` / `Promise<WebhookResult>` | Opens and handles dotwire's sealed erasure notices, then calls `onErasure`. Requires `webhookSecret`. |
| `exportRoomHistory(roomId, asUserId, sink)` | `Promise<number>` | Writes the room's history as NDJSON, one message per call to `sink`, and returns the count. |
| `archiveAuditLog(sink, { afterId?, previousHash? })` | `Promise<{ count, lastId, lastHash }>` | Writes the audit log as NDJSON, recomputes each hash and throws on a break. Also writes checkpoints. Pass `previousHash` when `afterId` is above zero. |

When the server runs with `Dotwire:HubSend:Enabled=true` (the default), `POST /rooms/{roomId}/messages`
shares one per-user send bucket with the hub `Send` method. The bucket is checked before the
role and membership checks (a malformed body still gets `400` first), and an exhausted bucket
returns `429` with `Retry-After`, surfaced as `DotwireApiError { kind: 'RateLimited', retryAfterMs }`.
Other errors keep their mapping: `403` `Forbidden`, `422` `PresendRejected`, `503` `Unavailable`.
`sendAsUser` never retries a `429` itself, and `Idempotency-Key` semantics are unchanged. This
SDK has no hub transport: hub sending is member-facing and lives in `@dotwire/client`
(`hubSend`, on by default), as with `Typing`.

Room ids must be UUIDs; anything else throws a `TypeError` before a request is built, and
`handleClientSend*` answers `400`. Webhook handlers are described under "Webhooks" above.

### `DotwireHostRoom`

| Method | Return Type | Description |
| :--- | :--- | :--- |
| `addMembers(userIds)` | `Promise<string[]>` | Authorizes users for this room. |
| `removeMember(userId)` | `Promise<void>` | Removes a user from this room. |
| `getMembers()` | `Promise<string[]>` | Lists all member user IDs in this room. |
| `getParticipants(asUserId)` | `Promise<string[]>` | Lists participant IDs using the named user's room access. |
| `sendSystemMessage(content, options?)` | `Promise<SendMessageResult>` | Publishes a host announcement into this room. |
| `sendAsUser(userId, content)` | `Promise<SendMessageResult>` | Sends as a room member. |
| `getMessages(options)` | `Promise<RoomHistoryResponse>` | Retrieves history as `options.asUserId`. |
| `emergencyDelete(seq, reason)` | `Promise<RedactMessageResponse>` | Emergency deletion of one message in this room. See "Compliance and erasure". |

---

## License

Apache-2.0
