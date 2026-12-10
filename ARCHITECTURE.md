# dotwire — Architecture

## Stack

dotwire is .NET 10 on ASP.NET Core, built with Native AOT (`CreateSlimBuilder` plus
source-generated JSON contexts) — the whole service ships as one binary with fast startup and
a small memory footprint, which matters directly for the connection-density numbers in the
scale contract. Realtime delivery runs on SignalR, chosen over a hand-rolled WebSocket layer
for its reconnect and group-management primitives, but AOT imposes real constraints that
agents must not "fix": only the JSON hub protocol is available (no MessagePack), and there is
no strongly-typed `Hub<T>` — reflection-based dispatch that AOT can't source-generate around.
Persistence is PostgreSQL with the Timescale extension, with messages stored as a hypertable.
Messaging and durability run on NATS with JetStream, which does double duty as both the
fanout bus and the persistence-ack mechanism (see "Write path" below). One binary, one
process model, one config flag selects the node's role — see "Realtime and node roles." Metrics are pushed over OTLP (see "Observability").

## Write path (JetStream-first)

The gateway validates an incoming send, then publishes it to a per-room subject
`room.{room_id}` on a JetStream stream. **The JetStream persistence ack is the client ack** —
the client is told "sent" the moment JetStream confirms durable receipt, not when the message
lands in Postgres. SignalR fanout consumes off NATS immediately and independently; a durable
consumer batch-inserts messages into Postgres behind that ack path, on its own schedule.
The writer inserts each batch with one `unnest`-based statement and `ON CONFLICT DO NOTHING`.

WHY: this decouples send latency from Postgres entirely. Postgres batching never sits in the
critical path of an ack, and Postgres downtime does not stop chat — messages keep flowing
through JetStream and fanout even if the batch-insert consumer is stalled or the database is
down. The costs of that decoupling are accepted deliberately: Postgres can lag live delivery
by roughly one batch interval, so "in Postgres" is not synonymous with "sent," and any
reconnect/replay story has to be built on sequence numbers rather than on Postgres being
current. (The history endpoint hides most of that lag by topping its page up from the
JetStream tail — see "Read path.")

**Group commit (opt-in).** With `Nats__GroupCommit__Enabled=true` (default `false`), concurrent publishes for message sends and access-log events are sent as one atomic JetStream batch, which NATS flushes once; a lone message is published as before, and audit events and erasure notices are never batched. The option is useful only when NATS runs with `jetstream { sync_interval: always }`, which makes NATS flush every write to disk before it acknowledges. Without group commit that caps a stream at the disk's fsync rate. It needs NATS 2.15.3 or later and the same value on every node; a mismatch falls back to single publishes and logs a warning. NATS batch limits must stay at their defaults, which allow at least 256 messages per batch.

**Overload gate.** A node refuses a send with `stream_unavailable` (HTTP 503, `Retry-After: 1`) when its oldest unacknowledged room-message publish is older than `Nats__Publish__LatencyTargetMs` (default `1000`, `0` disables). The check runs in `MessageSend` after content, sender and idempotency-key validation and before the presend webhook, and the committer enforces it again at publish time; access-log publishes are not gated.

**Ordering token:** the JetStream stream sequence, monotonic within a room (each room has its
own subject on the stream, so ordering is per-room, not global). **Gap-fill contract:** a
reconnecting or lagging client is served "room X, seq > N" — give me everything after the
last sequence I have. This sequence-based gap-fill is the entire replay story; it replaces any
notion of connection-level replay buffering (see "Concurrency and fanout disciplines" —
SignalR's own stateful reconnect buffering is explicitly disabled, precisely because this
contract already covers it).

**Ephemeral traffic rule (contract, not a suggestion):** presence, typing indicators, and read
receipts, and the live `retracted`, `revoked` and `erased` notices, ride NATS core, never
JetStream. They are never persisted and never sit in any ack path. Access-log events are different: they are server records of what was served, written to JetStream, and are not read receipts (see "Access log"). Agents must not "helpfully" start persisting the ephemeral ones — that would silently turn a
constant-cost broadcast mechanism into a storage and replay liability for data nobody needs to
recover.

**The live subject, and why the stream filter is `room.*` and not `room.>`.** Alongside the
durable `room.{room_id}` JetStream subject, each room also has a core (non-JetStream) subject
`room.{room_id}.live` used for seq-tagged live fanout, plus `room.{room_id}.ephemeral.*` for
presence/typing/read-receipts, and `room.{room_id}.ephemeral.erased` for the live `MessagesErased`
notice that follows each committed erasure page (see "Account erasure"). The `ROOMS` stream's subject filter (`Nats:RoomsSubjectFilter`,
default `room.*`) matches exactly one token after `room.` — it captures `room.{room_id}`
durable traffic and nothing else. It must not be widened to `room.>` (which would match every
token, including `.live` and `.ephemeral.*`): that would pull ephemeral, by-design-unpersisted
traffic onto the JetStream stream, silently violating the ephemeral traffic rule above. This
is why the filter is a narrow single-token match rather than the more permissive wildcard that
might look equivalent at a glance.

**Rejected alternatives** (one line each, so they aren't relitigated):
- *Postgres-first batched writes* — simpler consistency story, but batch linger sits in every
  send path and Postgres becomes a hard dependency for sending at all, not just for history.
- *Transactional outbox* — strongest consistency guarantee available, but lowest throughput of
  the options considered; not worth the cost at this scale.

## Webhooks (presend / postsend)

PRODUCT.md's "AI moderation" out-of-scope carve-out names the presend hook as the designed
extension point; that extension point now has a companion postsend hook and a server-side
webhook call-out mode, not just an in-process SDK delegate. Two independent call-outs exist,
each active only when its URL is configured (`Dotwire:Webhooks:Presend:Url` /
`Dotwire:Webhooks:PostSend:Url` — unset means off, "defaults need nothing set"):

- **Presend** (`Dotwire:Webhooks:Presend`) is synchronous and blocking, called before a
  message is accepted, with its own timeout (`TimeoutMs`, default 500) and a configurable
  fail policy: `Closed` (default — an unreachable/erroring webhook fails the send with `503
  presend_unavailable`) or `Open` (lets the original content through unchanged). It can reject
  the send or rewrite content.
- **Postsend** (`Dotwire:Webhooks:PostSend`) is fire-and-forget from the send path's
  perspective — the message is already accepted and has a `(roomId, seq)` — queued
  (`QueueCapacity`, default 1,000, plus `MaxQueueBytes`, default 64 MiB of queued content; a
  full queue drops the newest item with a warning rather than blocking a send) and delivered with retries (`MaxAttempts`, default 3) and its own timeout
  (`TimeoutMs`, default 2000). It never blocks or affects the send path itself.

**Sealed envelope (both directions).** Every webhook body dotwire sends (presend, postsend and
erasure notices) is an AES-256-GCM envelope, never plaintext JSON and never a signature over
plaintext:

- Layout: `0x01 ‖ salt[32] ‖ ciphertext ‖ tag[16]` (the same layout as `MessageCipher` v1).
- Key and nonce: `HKDF-SHA256(ikm = secret, salt, info = "dotwire/webhook/v1/request")`, read as a
  32-byte AES key followed by a 12-byte nonce. A fresh random salt per request means a fresh key
  and nonce per request.
- Associated data: ASCII `dotwire-webhook-v1\n{event}\n{timestamp}`.
- Headers: `X-Dotwire-Event` (`presend`, `postsend` or `erasure`), `X-Dotwire-Timestamp` (unix
  seconds), `Content-Type: application/octet-stream`.
- Plaintext: the same JSON bodies as before (`PresendWebhookRequest`, `PostSendWebhookRequest`,
  `ErasureNotice`).

The **presend reply** is sealed the same way, with `info = "dotwire/webhook/v1/reply"` and
associated data `dotwire-webhook-v1-reply\n{request timestamp}\n{base64url(request salt)}`, status
`200` and `application/octet-stream`. That binding ties each verdict to the request it answers, so
a captured "allow" cannot be replayed against a later message. Anything else (a non-200 status,
plain JSON, a reply sealed for another request, an unparseable verdict) counts as unavailable and
goes through `Presend:FailPolicy`. Presend replies are capped at 1 MiB.

`Dotwire:Webhooks:Secret` (and the SDKs' `WebhookSecret` / `webhookSecret`) is base64 of **at least
32 random bytes** (`openssl rand -base64 32`), the same value on dotwire and the host. With any
webhook URL set, a missing, invalid or short secret stops dotwire at startup; the SDK constructors
throw on an invalid or short one, and their webhook handlers throw when none is set. The host
handlers reject a timestamp more than 300 s off (`WebhookTimestampTolerance` /
`webhookToleranceSeconds`) and cap bodies at 1 MiB (`MaxWebhookBodyBytes` /
`maxWebhookBodyBytes`, `413`). A missing or stale timestamp and an envelope that doesn't open
(wrong secret, wrong event, tampered bytes) all get the same bare `401` with body `{}`.
Within those 300 s a whole postsend or erasure request can still be replayed, as before, so
receivers dedupe on `(roomId, seq)` and handle erasure notices idempotently. Nothing on either
side logs decrypted payloads, envelope bytes or the secret.

The earlier HMAC headers (`X-Dotwire-Signature`, `X-Dotwire-Signature-V2`), unsigned webhooks and
the legacy-signature options were removed in v0.7.0 (UPGRADING.md). A hand-written receiver must
implement the envelope above; `packages/host/src/envelope.ts` is a short reference implementation.

Outside Development, webhook URLs must be `https`, and dotwire refuses to start otherwise; in
Development, `Dotwire:Webhooks:AllowInsecureUrls=true` or a loopback host also passes. Presend
runs on the node that accepts the send, which with hub sends is a gateway, so **every node that
accepts sends needs outbound access to the webhook URLs**. `IncludeAdminSends` (both hooks,
default `false`) controls whether admin message injection (see AUTH.md, "Message injection is
audited...") also runs through presend/postsend — off by default, since injected messages are
already host-authored and audited by construction. Both host SDKs (`Dotwire.Host`,
`@dotwire/host`) ship matching webhook-handler methods (`HandlePresendWebhookAsync`/
`handlePresendWebhook`, `HandlePostSendWebhookAsync`/`handlePostSendWebhook`,
`HandleErasureWebhookAsync`/`handleErasureWebhook`) that open the envelope, run the same
`Presend`/`PostSend` delegates used for direct SDK sends, and seal the presend verdict, so one
implementation covers both the "call dotwire directly" and "point dotwire's webhook at my host"
integration shapes.

## Realtime and node roles

SignalR runs behind an L4 load balancer. Connections are **WebSockets-only with
`skipNegotiation`** — no long-polling or SSE fallback negotiation — which means there is **no
sticky-session requirement** at the load balancer at all; a dumb TCP proxy is sufficient (see
"Concurrency and fanout disciplines" below for the full deployment posture).

SignalR hubs are the **primary subscribe path**. The one alternative is the SSE read path
(`GET /rooms/{roomId}/events`, see "Read path"), a plain-HTTP consumer for agents and
harnesses that rides the same NATS fanout. Sending does not require holding a socket at all: a **REST send
endpoint exists regardless of SignalR**, specifically so host backends can inject system
messages (bot replies, notifications, moderation actions) without maintaining a live
connection just to publish. **Members send over the hub by default** (`Dotwire:HubSend:Enabled`
and `@dotwire/client`'s `hubSend` both default to `true`), so a connection carries only a connect
ticket, and the ~40 KB token crosses the wire once per ticket request rather than once per message.
Each hub send needs a live subscription to the
room and then runs the same role and membership check as a REST send (`RoomAccessCheck`, shared
with `RoomAccessFilter`), so a demoted or removed user's next send is refused with `Forbidden`
without waiting for the membership sweep. That costs a gateway one read-pool query per hub send;
subscribe, typing and fanout stay free of per-message queries. Gateway nodes then publish to
JetStream, and they run presend for hub sends, so they need outbound access to the webhook URLs.
REST stays for hosts and as the client's fallback (not connected, not subscribed, or `sendUrl`
set).

**Readiness.** Every role maps `GET /readyz` beside `/healthz`. A hosted service runs this role's
checks every 2 s with a 1 s timeout each: `SELECT 1` on a dedicated one-connection read pool
(`readiness-read`) on every role, the same on a write pool (`readiness-write`) on `All`/`Api`, and
`INatsConnection.ConnectionState == Open` when NATS is enabled. The probe pools are separate from
the request pools, so read-pool exhaustion does not flip readiness, and the read check never
touches the write source. The endpoint reads the stored result: `200` when every check passed
in a round at most 6 s old and the node is not draining, otherwise `503`, with an empty body.
Transitions are logged once, with check names and exception types only. Background lag does
not count, because it would take every node out together and no reroute fixes it.

**Connect tickets.** A hub or SSE connect presents a ticket from `POST /realtime/ticket`, never the
access token (AUTH.md, "Transport"). The ticket is sealed with a key derived from `Auth:TicketSecret`,
lasts 30 seconds and opens one connection. Single use is enforced per node, so a replay that reaches
another gateway within the lifetime is accepted. A ticket is refused on every route except the hub
and SSE connects. The secret is base64 of at least 32 bytes, and it
follows the node role:
- `Gateway`: required. dotwire refuses to start without it.
- `All`: optional. When unset, the node generates a random key per process and logs at Information
  that tickets are valid on that node only.
- Several `All` nodes behind a balancer must set the same value, or a ticket issued by one fails on
  another. dotwire cannot detect that case, so the docs require it.
- Rotation is a config change and a restart on every gateway; set the same new secret on all of them
  in one step. A connect whose ticket was sealed under the other secret fails with `401`.
  `@dotwire/client` recovers on its next automatic reconnect. The host SDK SSE streams
  (`Dotwire.Host`, `@dotwire/host`) retry such a `401` once with a fresh ticket, and end on a
  second one.

**Multinode routing.** dotwire terminates TLS itself and proxies are TCP passthrough (see
"Deployment posture"), so a proxy can no longer see request paths. Gateways and API nodes
therefore get separate hostnames, and the proxy routes on the TLS SNI hostname: the reference
`haproxy.tls.cfg` sends `rt.<domain>` to the gateways and `api.<domain>` to the API nodes, rejects
an unknown SNI, and health-checks each node over TLS (`check-ssl`, `verify required` against the
internal CA). Every node's certificate covers its own hostname. Clients point `realtimeUrl` at the
gateway hostname in all three SDKs (`@dotwire/client` for the SignalR hub, `RealtimeUrl` /
`realtimeUrl` in the host SDKs for the SSE stream); it falls back to `baseUrl`, so single-node
deployments set nothing. The plain dev cluster (`compose.multinode.yaml` with `haproxy.cfg`)
routes by port instead: `:8080` to the API node and `:8081` to the gateways
(`realtimeUrl: http://localhost:8081`).

Horizontal scaling of SignalR requires a backplane, and no official NATS backplane exists, so
dotwire ships a custom backplane: a `HubLifetimeManager<T>` implemented over NATS core. It is
**interest-based** — each node subscribes only to the `room.*` subjects for rooms that have at
least one locally connected member, not to the full subject space. That means backplane
traffic scales with local interest (how many rooms this node's own connections care about),
not with the size of the cluster or the total number of rooms in existence — the property that
makes horizontal scale-out genuinely linear rather than degrading as nodes are added.

**Node roles:** one binary, selected at startup by a config flag: `all` (the default — a
single process serves everything, so single-node self-hosting stays a one-compose-file
afternoon project), `api` (REST + admin surface only), or `gateway` (holds sockets, consumes
NATS, and does nothing else). Nodes are stateless regardless of role, so a large deployment can
scale socket capacity (more `gateway` nodes) independently of API/admin load (more `api`
nodes) without changing the software, only the flag.

## Membership revocation and live sockets

Room membership can be revoked while a member holds a live connection. Revocation (via the
admin API) does not wait for the connection to notice on its own: `RoomInterestManager`
tracks, per connection, which rooms it is subscribed to (spec §3.5), so a revocation can find
every locally-connected socket for that `(roomId, userId)` and act immediately — it sends
`MembershipRevoked(RoomId, UserId)` to the affected connection(s), unsubscribes them from the
room's SignalR group, and queues a presence-leave. `@dotwire/client` and `Dotwire.Host`/
`@dotwire/host` both surface this as a first-class event (`onMembershipRevoked` /
`MembershipRevoked`) rather than leaving hosts to infer revocation from a socket just going
quiet. Revocation propagates across a multi-node deployment the same way regular fanout does —
over the NATS-core backplane — so a revoked member is dropped from every node they happen to
be connected to, not just the node that served the admin request.

NATS core is at-most-once, so the broadcast alone is not the guarantee. The admin endpoints
retry the broadcast (three attempts, two seconds each); `Subscribe` and the SSE endpoint
re-check membership after registering the connection, closing the race where a revocation
lands between the check and the registration; and every gateway runs a membership sweep
(`Dotwire:MembershipSweepSeconds`, default 60, `0` disables) that re-validates every live
subscription against `room_members` and `user_roles` in one batched, `room_id`-keyed query and
drops the ones that no longer match. Changing a user's role through `PUT /admin/users/{id}/role`
also revokes their live subscriptions, since their outstanding tokens now carry a stale role.
The worst-case window for a lost broadcast is therefore one sweep interval, not the token TTL.
If the NATS fanout loop for a room dies unexpectedly, the node drops that room's local
subscribers so they reconnect and gap-fill instead of silently going deaf.

With `Dotwire:AuthCacheSeconds` above `0`, REST room routes can skip the per-request database read:
they reuse an allowed decision for up to that many seconds (at most 60) per
node. Revocations evict it over the same NATS core subject. A lost broadcast, or a direct database edit
that publishes nothing, leaves REST access open for that window. The cache suspends while NATS is
disconnected and flushes on reconnect, because NATS core drops revocations published during an outage.
The cache is off by default.

## Data layout

Storage is PostgreSQL with the Timescale extension. The `messages` table is a hypertable keyed
on `(room_id, time)`, with the JetStream `seq` stored alongside each row so history rows can be
correlated back to their position in the ordering token from the write path. Two Npgsql data
sources are split in code from day one — a read pool and a write pool — and history reads are
routed to the read pool; this split exists from the start specifically so it never has to be
retrofitted under load. Authorization lookups (`user_roles`, `room_members`) are reads and go
through the read pool too, behind one `IAccessStore` seam. When the read pool points at an
asynchronous replica, a demotion or membership removal takes effect after replica lag; deploy
the read pool against the primary or a synchronous replica if that window matters. With
`Dotwire:AuthBatching:Enabled` (opt-in, default `false`),
`AccessLookupBatcher` sends room authorization lookups to `IAccessStore.GetRolesAndMembershipsAsync`,
a single `unnest` query over `(room_id, user_id)` pairs. A request joins only a batch that has not
been sent yet, so every decision still comes from a read that started after the request arrived,
and a batch of one uses the single-row lookup. The hub `Subscribe` checks and the SSE re-check use the
batcher too, and never the decision cache. At most `Dotwire:AuthBatching:MaxInFlight` batches run
per node (default `2`, range `1..64`), each with at most `Dotwire:AuthBatching:MaxBatchSize` pairs
(default `512`, range `1..4096`). The optional REST decision cache (`Dotwire:AuthCacheSeconds`, default
`0`, range `0..60`) is described under "Concurrency and fanout disciplines." **Shard-key discipline:** every hot-path query includes `room_id`.
Sharding itself is out of scope for v1 (see PRODUCT.md's out-of-scope list), but the schema and
query discipline are shard-*ready* by construction — nothing is built that would foreclose
sharding later.

**Compressed history (opt-in).** `Dotwire:Compression:AfterDays` (unset by default, which runs no
compression SQL) adds a TimescaleDB compression policy to `messages`, segmented by `room_id` and
ordered by `seq, time`. Chunks older than `AfterDays` are compressed in the background; measured on
TimescaleDB 2.31, a 100-byte body goes from 516 B per message uncompressed to about 177 B (2.9x).
History pages stay index-backed on compressed chunks. The startup step runs only when migrations
run, on the migrator connection, and is gated on the Timescale License and version 2.11 or later
(`MessageCompression.Supported`): on an Apache-only build, or an older TimescaleDB, it logs a
warning and leaves the table uncompressed. `0` removes the policy. Chunks already compressed stay
compressed; decompressing them (`decompress_chunk`) is a manual operator action. `CompressionRules`
requires `AfterDays * 24` to exceed `Nats:RoomsMaxAgeHours` (default 48), because the batch writer may
still insert into chunks younger than that. Migration `0010_drop_time_index.sql` drops the
`messages_time_idx` index on upgrade for every deployment (`DROP INDEX IF EXISTS`; no rebuild, a brief
ACCESS EXCLUSIVE lock on `messages` that blocks reads and writes while held). Redaction and the
redaction tombstone still operate on compressed chunks (see "Redaction mechanics" and COMPLIANCE.md).

**Authoritative tables:**
- `user_roles` — role per user (`member` | `auditor` | `admin`), preseeded but fully
  configurable; can also be populated via the admin API.
- `room_members` — room membership, host-managed via the admin API. This table, not the JWT, is
  the authoritative record of who belongs to which room.

**Authorization pipeline order**, which AUTH.md treats as normative: **signature →
standard claims (`exp`, `aud`, `iss`) → role cross-check against `user_roles` → membership check
against `room_members`.** The JWT proves identity and a claimed role only; `user_roles` is
authoritative and a mismatch denies. This pipeline order — and the `dw:role` claim it
cross-checks — is the contract AUTH.md builds its normative host-integration language on top
of; it must not drift between the two documents.

## Audit log

Audit events flow through a dedicated JetStream subject, distinct from room traffic. A
**single durable consumer** reads that subject, computes
`hash = SHA-256(prev_hash ‖ canonical_event)` for each event in order, and batch-inserts the
results into an append-only Postgres table.

WHY single-writer: this is what makes hash-chaining and batched writes compatible at all.
Hash-chaining requires a strict total order to compute each link from the previous one;
batching requires grouping writes for throughput. A single ordered consumer gives the chain its
order once, up front, and batching happens downstream of that — with multiple writers, the two
requirements would fight each other. The active writer pings its locked session every 30 s while
idle, so it notices a dead session (whose lock the server has already released), clears `lock_held` and re-contests.

Append-only is enforced at the database level, not just by convention: the service role has no
UPDATE or DELETE grants on the audit table, and a guard trigger backs that up. A daily
checkpoint anchors the chain so that verifying integrity later doesn't require scanning the
entire history from genesis. Reading the audit log is itself an audited action — it emits its
own audit event, so "who looked at the audit trail" is always answerable from the trail itself.
**Audit events carry message/room/user ids only, never message content** — that invariant (see
"Redaction mechanics" under "Encryption at rest & data lifecycle" for how it's enforced) is
what lets erasure never rewrite an audit entry, so the hash chain survives every redaction
intact.

**Compliance event types.** Migration `0011` and the compliance endpoints add these `event_type`
values, on the same seven-field event, so the canonical form is unchanged: `hold.placed` (the room
or user id as the target, `value` = hold id), `hold.released` (`value` = hold id),
`message.redacted.emergency` (`value` = reason code: `1` illegal content, `2` court order),
`user.erasure.requested` and `user.erased` (`subject_id` = user, `value` = mode code: `1` anonymize,
`2` delete). A redaction writes `message.redacted` only when it succeeds, and a refused one writes
nothing. The per-message steps of an erasure write no event of their own: the requested and
completed events bracket them. Erasure revocation also writes `role.deleted` and `member.removed`,
as role deletion does.

**Canonical form.** Before hashing, each event is reduced to a fixed, order-stable canonical
form (`AuditCanonicalForm.Compute`) — the same event must always serialize to the same bytes
regardless of how it arrived, or the chain would be unverifiable against independently
reconstructed events. Timestamps are truncated to microsecond precision
(`TruncateToMicroseconds`) before hashing, so Postgres's own timestamp rounding can never
produce a hash mismatch against a value computed elsewhere. The chain itself is
`hash = SHA-256(prev_hash ‖ canonical_event)`; the very first event chains from a fixed genesis
hash (`AuditCanonicalForm.GenesisHash()`) rather than a null or empty predecessor, so link 0 is
verifiable the same way every later link is.

**Checkpoints.** Once per day (tracked by `_latestCheckpointDay`, one checkpoint per calendar
day), the writer inserts a row into the append-only `audit_checkpoints` table
(`(day, last_id, hash)` — same revoked-grants-plus-guard-trigger protection as the audit table
itself) recording the chain's tail id and hash at that point. `GET /audit/verify` can start
verification from the most recent checkpoint at or before the requested range instead of
walking the chain from genesis every time — checkpoints are anchors for cheap partial
verification, not a replacement for the full chain, which remains available and verifiable in
full at any time. Operationally, archiving checkpoints (e.g. exporting `audit_checkpoints`
rows to cold storage on the same cadence as other compliance backups) gives an auditor a
trusted, independently-held anchor to verify against, without depending on the live database
being uncompromised.

**Integrity hardening.** `audit_log.prev_hash` is unique (migration 0009), so two writers that
lost the advisory lock can never fork the chain silently: the second insert fails. A
`BEFORE INSERT` trigger on `audit_checkpoints` rejects checkpoints dated in the future or whose
`(last_id, hash)` does not match the `audit_log` row, and `/audit/verify` re-checks the anchor
row against the checkpoint hash before trusting it (a mismatch reports `ok: false` at the
anchor). Checkpoints dated after today are ignored by both the writer and the verifier. The
writer also records the JetStream publish time in the unhashed `stream_time` column next to
the node-stamped `event_time`, and turns an unparseable stream entry into a hash-chained
`audit.malformed` placeholder instead of skipping it, so `stream_seq` has no silent gaps.
Admin mutations publish their audit event before committing the database change: a failed
commit can leave an audit event for a change that did not happen (a retry then succeeds), which
is the accepted direction — a duplicate or orphaned event is detectable, a missing one is not.
The chain hash is unkeyed SHA-256: anyone with write access to the database can recompute it,
so the real tamper anchor is exporting `audit_checkpoints` to storage the database cannot
write. Default verification starts at the latest checkpoint; run `?full=true` (single-flight
per node) to re-check rows below it.

**The AUDIT stream is a queue, not the record.** The stream uses interest retention: an event
leaves JetStream once the `audit-writer` consumer acks it, and the writer acks only after the
Postgres transaction that chained it commits. It has no `MaxAge`; instead `Nats:AuditMaxBytes`
(default 1 GiB) caps the unwritten backlog with `discard: new`, so a stalled writer makes new
audit publishes fail (`503 audit_unavailable`, the admin change rolls back) rather than drop an
event nobody has stored. An event published while no consumer exists is dropped under interest
retention, so never delete the `audit-writer` consumer by hand (startup provisioning recreates
it), and any extra consumer on `AUDIT` must ack, or the backlog fills to the cap. Existing
streams switch from limits to interest retention in place on the next startup.

**Single-writer via Postgres advisory lock.** Exactly one process may run the audit writer at
a time — required for the strict total order hash-chaining depends on (see WHY above) — and
that exclusivity is enforced with a Postgres session-level advisory lock
(`pg_try_advisory_lock`, held for the writer's lifetime on a fixed lock key), not by
application-level coordination or a NATS durable-consumer property alone. A node that fails to
acquire the lock (another node already holds it) goes into standby, retrying acquisition every
`Nats:AuditWriter:StandbyRetrySeconds` (default 5s), so a multi-node deployment always has
exactly one active writer and a hot standby ready to take over if the active writer's
connection drops (which also releases the advisory lock, since it is session-scoped).

## Access log

The access log records what dotwire serves to a member, not what the member saw. It holds two kinds
of record: a **live window** (a hub subscription or an SSE stream, from open to close) and a **history
read** (one history page served, with its seq range and row count). It is off by default
(`Dotwire:AccessLog:Enabled=false`), holds ids only, never message content, and lives in its own
hypertable rather than the audit chain, so chat-volume reads do not pass through the single audit
writer. Live message delivery adds nothing to it.

**Producers.** Each producer publishes an `AccessEvent` to the `ACCESS` stream (subject
`dotwire.access`) before the data leaves the server:

- Hub `Subscribe` publishes `live.opened` (`via=hub`) and waits for the ack before the connection joins
  the room. A failed publish refuses the subscribe with `HubException("AccessLogUnavailable")`. A
  duplicate subscribe writes nothing.
- SSE `GET /rooms/{id}/events` publishes `live.opened` (`via=sse`) and waits for the ack before the
  response starts, so a failure still answers `503 access_log_unavailable`. Each replay page publishes
  one `history.read` (`via=sse`) before its rows are written. The page is recorded as read from storage, so rows skipped as undecryptable or cut by `MaxReplayRows` are recorded but not sent. A failure part-way ends the stream; the
  client resumes with `Last-Event-ID`.
- REST `GET /rooms/{id}/messages` publishes one `history.read` (`via=rest`) after the page is read and
  decrypted, before it is returned. A failure answers `503 access_log_unavailable` with no rows. The SDK
  history export pages this endpoint, so it is covered too.

Each window has a new `window_id`, per connection and room. **Closes:** every way a window leaves a room
publishes `live.closed` with that id and a reason: `left`, `disconnected` (client close, token expiry,
laggard abort, node shutdown), `revoked` (admin broadcast, membership sweep, a failed membership
re-check) or `error`. The first removal path wins; later ones publish nothing. Closes are not acked on
the request path. They go through a bounded in-memory queue of 10,000 events, each tried up to three times, and a
full queue or a final failure drops the close and counts it in `dotwire.access_log.close_dropped`. The
open row stores the token's `expires_at`, and both transports end the connection at that time, so a
window whose close was lost ends no later than `expires_at`. The query returns it with `end` null.

**Fail closed.** Opens and history reads have no fail-open setting. If the log cannot record one, dotwire
refuses to serve it. A failed open also queues a compensating `live.closed` with reason `error`, so if
the open was stored after all, the window ends at once. The same happens when the client disconnects
during the publish.

**Writer.** `AccessLogWriterService` runs on every `All` and `Api` node with NATS enabled, once the
`ACCESS` stream exists (it rechecks every 30 s). It drains the stream whether or not logging is enabled
on that node, so a flag set on only some nodes still gets written, and turning it off does not strand
events already in the stream. The stream uses interest retention, `discard: new` and a 1 GiB cap
(`Nats:AccessLogMaxBytes`), so a full stream fails the publish and the producer refuses the request. Each
batch (up to 500 messages or 1 second) is inserted in one transaction on the write pool with
`ON CONFLICT DO NOTHING` on `(time, stream_seq)`, then acked. There is no advisory lock, since there is no
chain to order. A message that fails to parse or validate is logged by stream sequence, counted in
`dotwire.access_log.malformed` and acked.

**Query.** `GET /audit/access` (auditor role, read pool, `Cache-Control: no-store`) pairs each open with
its close (same room and `window_id`, closed no later than `expires_at` plus clock skew) and lists history
reads, sorted by start time. Filters: `from` (required), `to`, `roomId`, `userId`, `limit`, `cursor`. The
lookback uses the query node's `Auth:MaxTokenLifetimeMinutes`, so a window opened under a larger cap can
fall outside it after the cap is lowered. Before answering, the query publishes `access_log.read` to the
audit chain. If that fails, the answer is `503 audit_unavailable`. The DSAR export
(`GET /admin/users/{id}/export`) includes rows where the user is the subject or the `actor_id`. Erasure
keeps them.

**Actor.** `actor_id` is the token's optional `dw:actor` claim (AUTH.md). Both host SDKs set it on their
own member calls, so a host-side read is attributed to the host. Public mints do not set it.

**Retention, holds and compression.** `Dotwire:AccessLog:RetentionDays` (`0` keeps rows) is applied at
startup by `set_access_log_retention`, whether or not logging is enabled. Legal holds pause access-log
retention as they pause message retention. `Dotwire:Compression:AfterDays` also compresses `access_log`.

**Startup.** Each node records an `access_log.config` event in the audit chain at startup (`value` `1`
enabled, `0` disabled). `Enabled` and `Auth:MaxTokenLifetimeMinutes` must match on every node. Startup
refuses `Enabled` with NATS off, `Enabled` with no token cap, and a `RetentionDays` that is out of range
or between `0` and `Dotwire:Compliance:MinimumKeepDays`.

## Observability

Metrics go to an OTLP collector and nowhere else. Every custom instrument lives in `DotwireMetrics`,
a DI singleton on `IMeterFactory` under the meter name `Dotwire`, so parallel test hosts keep separate
measurements. The built-in ASP.NET Core, Kestrel, SignalR, rate-limiting, `System.Net.Http`,
`System.Runtime`, Npgsql and NATS.Net meters are added to the same provider.

`JetStreamMetricsPoller` runs on `All` and `Api` nodes only. Every 30 s it reads the ROOMS and AUDIT
stream and consumer state (and the ACCESS stream and `access-writer` consumer when the access log is
enabled), so each of those nodes reports the same cluster-wide values and dashboards
take `max()`. A failed poll clears that stream's snapshot, so its gauges go absent rather than freeze. Gateway nodes do not run the poller.

The access log adds three instruments: `dotwire.access_log.unavailable` (`event`: `opened` or `read`),
`dotwire.access_log.close_dropped` (`reason`: `queue_full` or `publish_failed`) and
`dotwire.access_log.malformed` (writer). None carries an id.

No ids are ever tags. Room, message, user and sender ids, subjects and SQL text stay out of every metric.
Because third-party meters can add tags on upgrade, OpenTelemetry views enforce this rather than
convention: `messaging.client.*` is dropped, `nats.client.*` carries no tags, and `db.client.*` keeps an
allowlist of four tags. Its pool-name tag is safe only because both data sources are built with a fixed
`Name` (`read`, `write`); without one, Npgsql fills it with connection-string fragments. The instrument
table and alert thresholds are in README, "Metrics."

Traces are opt-in (`Dotwire:EnableTracing`). A raw trace carries the URL path, SQL text and span
attributes, which would put room, message and user ids in a third-party APM, so `TraceScrubber`
enforces the same rule as the metric views: it runs before the exporter, keeps an allowlist of tags,
clears status descriptions and incoming `tracestate`, and drops any span with a tagged event, because
events cannot be stripped and a recorded exception can quote parameter values. Server spans are named by
route template. NATS.Net spans are not collected: their names carry subjects, and a listener would make
NATS.Net inject trace headers into persisted JetStream messages. Logs are not exported over OTLP.

The backend is the operator's choice and outside the topology: dotwire only speaks OTLP and never depends
on a collector being up. `compose.observability.yaml` is an optional overlay with a single
`grafana/otel-lgtm` container and a provisioned dashboard, for local runs and demos.

## Concurrency and fanout disciplines

In a chat system, ingest is cheap; concurrency and fanout are where systems bleed — most
connections are idle at any given instant, but every one of them still costs memory, and every
message sent fans out to all of them. The rules below are how dotwire spends its discipline
budget on that specific axis. They are **binding design rules, not suggestions**: they are all
free in the sense that they cost no new components, only configuration and code discipline, so
there is no excuse to relax them under schedule pressure.

**Transport / per-connection cost:**
- **WebSockets-only, `skipNegotiation`.** No long-polling or SSE fallback. WHY: eliminates the
  sticky-session requirement at the load balancer entirely, which is what lets a dumb L4/TCP
  proxy sit in front of the cluster.
- **SignalR stateful reconnect buffering disabled.** Reconnect means resubscribe plus
  sequence-based gap-fill (see the write path's ordering token), not a client replaying from a
  server-held buffer. WHY: per-connection replay buffers cost memory per connection held
  indefinitely; the gap-fill contract already provides recovery, so the buffer is pure
  duplicated cost.
- **WebSocket per-message compression (`permessage-deflate`) disabled.** WHY: per-connection
  compression contexts cost memory multiplied by connection count, for negligible gain on
  already-small JSON payloads.
- **Long keep-alive/ping intervals (~30s).** WHY: idle connections are the majority at any
  moment; halving ping frequency halves their chatter with no loss of liveness detection that
  matters at this timescale.

**Per-message / fanout cost:**
- **Authorize at connect, not per message.** Membership is checked against `room_members` once,
  at join time, cached in connection state, and invalidated via membership-change events
  carried on NATS core. WHY: this keeps the database off the send/fanout hot path entirely —
  the expensive check happens once per connection lifetime, not once per message.
- **Optional REST auth cache, off by default.** `Dotwire:AuthCacheSeconds` (default `0`, range
  `0..60`; a value outside the range fails startup). `0` registers no cache, subscription or NATS
  handler. Only allowed room decisions are cached, so denials always reach the database. Expiry is
  absolute from the start of the read, never sliding. A read whose epoch changed before it was stored
  is not cached. A revocation evicts the key and tombstones it for `AuthCacheSeconds`, so a
  lagging replica read cannot re-cache the old row. A node-wide NATS core subscription on
  `room.*.ephemeral.revoked` runs on `All` and `Api` nodes only; Gateway nodes never use the cache. A
  dropped message or slow consumer on that subscription flushes the cache. A disconnect suspends it,
  and it is usable again only after the subscription is confirmed. The node's NATS user needs
  subscribe permission on `room.*.ephemeral.revoked`; if it is denied, the cache can run without
  receiving revocations. With `Nats:Enabled=false` the cache
  never serves, and startup logs a warning. WHY: this removes one database read per REST room request
  at the cost of a bounded revocation window (see AUTH.md, "Threat notes").
- **Serialize once per message, not once per connection.** JSON-only AOT source-generation
  makes a single serialized payload naturally shareable across every fanout target. WHY:
  fanout cost would otherwise scale with connections × messages instead of just messages.
- **Bounded per-connection send queues, disconnect-the-laggard policy.** WHY: one slow client
  must never be able to stall fanout for an entire room; a bounded queue plus disconnection
  caps the blast radius of a single bad connection.
- **Presence coalescing.** Presence transitions per room are debounced server-side into windows
  (roughly one delta every few seconds) rather than emitted per raw transition; typing
  indicators are throttled by the same convention. WHY: presence event volume runs 10–100x
  message volume at scale, so leaving it unthrottled would dwarf actual message traffic.
- **Per-user token-bucket rate limiting**, enforced in-process. WHY: bounds worst-case
  per-user cost without a dependency on an external rate-limiting service. The hub bucket is
  keyed by `sub`, so opening more sockets does not buy more Subscribe calls, and each node caps
  concurrent hub plus SSE connections per user (`Dotwire:MaxConnectionsPerUser`, default 100;
  over the cap a hub connection is refused and SSE answers `429`). Typing is throttled per
  `(user, room)` across connections, and when a connection's send queue is more than half full
  typing and presence events are shed so only durable messages can trigger
  disconnect-the-laggard.
- **Per-route token-bucket rate limits** (`Dotwire:RateLimits`, on by default), keyed per user
  (`sub`) for the `send`, `read` (history, ticket request, SSE connect, hub connect, `/audit`),
  `admin` (every `/admin` route, including DSAR and retention) and `hub` (Subscribe/Unsubscribe —
  typing keeps its own separate cooldown, unaffected by this bucket) buckets. Requests without a valid token
  share a per-client-IP `Unauthenticated` bucket that runs after authentication and before
  authorization, so bad-token floods are limited too (behind a proxy every client shares the
  proxy's IP; size that bucket accordingly). Request bodies are capped at
  `Dotwire:MaxRequestBodyBytes` (default 256 KiB) before any parsing.
  Each is a standard ASP.NET Core token-bucket limiter (`PermitLimit`/`TokensPerPeriod`/
  `PeriodSeconds`, independently tunable per bucket). WHY: in-process limiting needs no new
  infrastructure component (PRODUCT.md's out-of-scope list rules out Redis) and is enough at
  this scale contract; the documented cost is that with N API nodes behind a load balancer the
  effective limit is N× the configured value, since nodes don't coordinate counters — stated
  plainly here rather than solved with a shared store that would be redundant infrastructure
  for the traffic this system targets.

**Deployment posture (documented defaults, not code):**
- **dotwire terminates TLS itself, post-quantum hybrid only.** Every TLS connection dotwire
  accepts or makes (clients, Postgres, NATS, webhooks) uses TLS 1.3 with the `X25519MLKEM768`
  group and nothing else, enforced by `/etc/dotwire/pq-openssl.cnf`, which the image loads through
  `OPENSSL_CONF`; Kestrel, Npgsql, NATS.Net and `HttpClient` all go through that one OpenSSL
  configuration. A peer that can't negotiate the group is refused. A hybrid is acceptable even
  though dotwire treats lattices as unproven: an attacker has to break both X25519 and ML-KEM-768,
  and no hash-only key exchange exists to choose instead.
  - **Client TLS:** Kestrel serves HTTPS from PEM files (ECDSA P-384 recommended). Configure the
    certificate on the endpoint, which reloads it without a restart when the files change:

    ```
    Kestrel__Endpoints__Http__Url=http://127.0.0.1:8080
    Kestrel__Endpoints__Https__Url=https://+:8443
    Kestrel__Endpoints__Https__Certificate__Path=/certs/dotwire.pem
    Kestrel__Endpoints__Https__Certificate__KeyPath=/certs/dotwire.key
    ```

    Once `Kestrel:Endpoints` is set, Kestrel ignores `ASPNETCORE_URLS`, so the loopback HTTP
    endpoint must be declared too. `Kestrel__Certificates__Default__Path` / `__KeyPath` with
    `ASPNETCORE_URLS` also works and passes the production guard, but loads the certificate once:
    picking up a renewed certificate then needs a restart. The image defaults to
    `ASPNETCORE_URLS=http://127.0.0.1:8080;https://+:8443`; the loopback HTTP port serves only the
    Docker `--healthcheck` probe and is unreachable through port mappings.
  - **Production guard.** In any environment other than `Development` (an unset
    `ASPNETCORE_ENVIRONMENT` is Production), startup refuses unless the `PostgresRead`,
    `PostgresWrite` and `PostgresMigrator` connection strings use `SslMode=VerifyFull` (a private
    CA goes in `Root Certificate=`), every NATS URL is `tls://` (a private CA goes in
    `Nats:TlsCaFile`), webhook URLs are `https`, at least one HTTPS endpoint has a certificate, and
    plain HTTP is bound only to `127.0.0.1`, `[::1]` or `localhost`. Each refusal is logged at
    `Critical` before the process exits.
  - **No GSSAPI session encryption.** Every Postgres connection is built with
    `GssEncryptionMode=Disable`, overriding the connection string and `PGGSSENCMODE`. Npgsql
    otherwise prefers Kerberos encryption and, when it succeeds, skips TLS even with
    `SslMode=VerifyFull`, which would bypass the `X25519MLKEM768` requirement. The image ships no
    `libgssapi_krb5`; don't add it.
  - **PostgreSQL 18+ is required**, with `ssl_groups = 'X25519MLKEM768'` in production; PostgreSQL
    17 can't negotiate the group (tested). Managed Postgres that doesn't offer PostgreSQL 18 or
    doesn't expose `ssl_groups` is unsupported. When the migrating node's startup handshake fails,
    it logs `Postgres TLS handshake failed. dotwire requires PostgreSQL 18+ with
    ssl_groups=X25519MLKEM768.` at `Critical`. A read
    replica connects to the primary with `sslmode=verify-full` and the same `ssl_groups`.
  - **NATS:** `tls { curve_preferences: ["X25519MLKEM768"] }` on the client port and on cluster
    routes (`tls/nats.conf`, `tls/nats-cluster.conf`).
  - **Proxies must be TCP passthrough.** A proxy that terminates TLS breaks the post-quantum
    guarantee on the browser hop, and with 256s keys the ~40 KB token exceeds the URL limits of
    L7 edges (Cloudflare's 16 KB, AWS ALB, nginx in `http` mode). With 128s keys (~11 KB) an L7 edge
    whose URL limit is at least 16 KB works, but the edge sees plaintext and post-quantum TLS on
    the browser side becomes the edge's responsibility (Cloudflare does reach origins over
    `X25519MLKEM768`, so dotwire's enforcement still holds on the hop it terminates).
  - **Dev compose stays plain.** `compose.yaml` and `compose.multinode.yaml` set
    `ASPNETCORE_ENVIRONMENT: Development` and `ASPNETCORE_URLS: http://+:8080`, and publish plain
    HTTP on loopback ports for local use only. The optional overlays `compose.tls.yaml` (single
    node) and `compose.multinode.tls.yaml` (SNI routing, node certificates, NATS route TLS, replica
    `verify-full`) run the production topology in `Production` mode with a local ECDSA P-384 CA
    from `tls/certs.sh`. Client tooling must speak `X25519MLKEM768` too: macOS's system `curl`
    (LibreSSL) can't connect, so use a curl built on OpenSSL 3.5+ (for example Homebrew's) or run
    curl in a container.
  - Browsers cannot set headers on a WebSocket upgrade, so `@dotwire/client` sends a connect ticket
    as `?access_token=`. The access token itself goes only in the `Authorization` header of
    `POST /realtime/ticket` (AUTH.md, "Transport"). dotwire accepts a query credential only on
    `GET /hub/rooms` and `GET /rooms/{uuid}/events`, never when an `Authorization` header is
    present, and a raw token there is refused unless `Auth:AllowTokenConnects=true` (deprecated,
    removed in v0.8.0). dotwire's own traces never record it (`TraceScrubber` drops `url.query` and
    `url.full`, and the ASP.NET Core instrumentation redacts query values), and its logs never
    include request URLs (`LogSwitches` holds `Microsoft.AspNetCore.Hosting.Diagnostics` at
    `Warning` regardless of configuration). Keep ticket and token lifetimes short and keep URL
    logging off (or scrubbed) at anything else in the path.
- **CORS is an allowlist.** Set `Cors:AllowedOrigins` to the host app's origins; with no list
  configured dotwire allows any origin but never sends `Access-Control-Allow-Credentials`
  (authentication is bearer-only). Set `AllowedHosts` to the real host names as well.
- **Gateways hold no owner credentials.** Only the migrating node (or a one-shot migrator job)
  gets `ConnectionStrings:PostgresMigrator`; runtime-only nodes connect as `dotwire_app`.
  Applied migrations are checksummed in `schema_migrations`, and startup fails if an applied
  script was edited.
- **Server GC with DATAS**, plus raised file-descriptor limits and socket backlog, documented
  in deployment docs and set in the compose file. WHY: connection-dense workloads need GC and
  OS limits tuned away from their interactive-workload defaults.
- **Kestrel inline scheduling stays off.** `Dotwire:Kestrel:PreferInlineScheduling` (default
  `false`) runs socket continuations on Kestrel's I/O threads; one slow handler then stalls every
  other connection on that thread, so enable it only after measuring a gain on your own workload.
- **L4/TCP passthrough load-balancer guidance.** WHY: WebSockets-only with no sticky sessions
  permits a dumb TCP proxy, which minimizes per-connection proxy overhead compared to an L7
  proxy terminating and inspecting every connection. Both bundled HAProxy configs run in
  `mode tcp`: `haproxy.cfg` (plain dev cluster) gives each role its own port, and
  `haproxy.tls.cfg` routes on the SNI hostname (see "Realtime and node roles").

**Expected effect:** these disciplines make horizontal scale genuinely linear — the interest-based
backplane, stateless nodes, and the role flag mean adding nodes adds capacity without adding
coordination overhead, up to a modest cluster's 5,000–10,000 messages per second sustained.
Connection density is stated from measurements, not from the scale contract. On the 0.7.1 image,
measured on a 2-CPU Docker VM with 5,000 idle hub connections and Info logging off, a 256s token in
the URL cost about 320 KB per connection and the same token in an `Authorization` header about
229 KB. On the shipped 0.7.2 AOT image, on the same 2-CPU Docker VM with 5,000 connections, a ticket
connection costs 50–54 KB (52 KB with the ticket in the query, 50 KB in the query and subscribed,
54 KB in the header), and a raw token on the deprecated switch about 319 KB. The 0.4.1 RS256 baseline
was 44–53 KB per subscribed connection, and 2.2 GB at 50,000 connections on the benchmark box; the
target for tickets was at most 1.2x that baseline. The 50,000-connection figures for the 0.7.x
credentials are projections from the per-connection numbers, not runs, and the small VM means the
ratios matter more than the absolute values.

## What "sent" means

The ack ladder, stated plainly so it isn't relitigated: **client ack = JetStream persisted.**
That is the only guarantee "sent" carries. Fanout to other connected clients is
best-effort-immediate — it happens right after JetStream ack, off the same event, but it is not
itself part of the ack contract. History durability in Postgres lags behind by roughly one
batch interval, per the write path above; a message being "sent" never implies it is already
queryable from Postgres.

**Reconnect story:** a client that reconnects — after a network blip, a redeploy, or simply
falling behind — gap-fills by sequence number ("room X, seq > N"), exactly as described in the
write path's ordering token section. A connection that falls too far behind a room's fanout
(per the bounded-queue, disconnect-the-laggard policy above) is disconnected outright rather
than allowed to stall the room, and recovers through that same gap-fill path on reconnect —
there is exactly one recovery mechanism, not a special case for laggards versus a special case
for network blips.

## Read path

Reading is two distinct paths, not one, and the distinction matters. **History reads** —
fetching past messages — go against Postgres via the dedicated read pool (see "Data layout"),
never the write pool. Because Postgres trails the JetStream ack by up to one batch interval,
the newest page and `afterSeq` pages are topped up from the `ROOMS` stream's tail (redaction
tombstones still apply), so a just-acked message is normally readable at once; if that
JetStream read fails or does not answer within 3 seconds, the endpoint serves Postgres rows alone. **Live delivery** — messages as they're sent — comes through SignalR
fanout off NATS, not through Postgres at all; a connected client never polls the database for
new messages. The two paths reconnect at gap-fill: a client rejoining after a blip or falling
behind is served "room X, seq > N" (see the write path's ordering token section), which itself
may be satisfied from either path depending on how far back the gap runs. Content is decrypted
at the point of delivery in both cases — at the fanout edge for live messages, on the history
read itself for stored ones — per "Encryption at rest & data lifecycle" below; neither Postgres
nor the NATS file store ever hands back plaintext. SignalR hubs are the primary way to receive
live delivery; history reads, by contrast, are ordinary REST calls and don't require a socket.

**SSE read path.** `GET /rooms/{roomId}/events` (`Dotwire.Api.Events`, gated the same as any
room-scoped route: authenticated, role-cross-checked, membership-checked, rate-limited under
the `read` bucket) is a second, zero-dependency live-delivery path alongside SignalR, aimed at
agents and harnesses that want plain HTTP rather than a full SignalR client (PRODUCT.md's
"who it's for" — agents are a supported secondary audience). It streams
`text/event-stream`, replaying history via `afterSeq` when given one (paged at
`Dotwire:Sse:ReplayPageSize`, default 100) before switching to live delivery off the same NATS
fanout SignalR uses, so ordering and gap-fill semantics match the SignalR path exactly — an
SSE consumer is not a second, divergent notion of "what happened in this room." Each connection
gets a bounded channel (`Dotwire:Sse:BufferSize`, default 256); a laggard consumer that fills
it is disconnected, mirroring the bounded-queue/disconnect-the-laggard fanout discipline below.
A resume replays at most `Dotwire:Sse:MaxReplayRows` (default 1000) messages per connection;
past that the server ends the stream and the client resumes with `Last-Event-ID`, so each
replay chunk is paid for by a rate-limited request. Rows that cannot be decrypted are skipped
without stalling the replay cursor. The JetStream tail top-up reads at most twice the page size
per request.
Periodic keep-alive comments (`Dotwire:Sse:KeepAliveSeconds`, default 15) keep idle connections
from being reaped by intermediate proxies. Runs on the Gateway node role; toggled off entirely
via `Dotwire:Sse:Enabled` for deployments that don't want the surface.

**Participant IDs.** `GET /rooms/{roomId}/participants` reads `room_members` through the read
pool and returns a sorted JSON array of user IDs. It uses the same JWT, role cross-check,
room-membership check, and `read` rate limit as other member-facing room reads. It is a
membership list, not a live presence snapshot. Usernames and avatars remain in the host
application's user directory.

## Encryption at rest & data lifecycle

Application-level encryption is **on by default**. The gateway encrypts message content with
**AES-256-GCM** before publishing to JetStream — encrypt-before-JetStream-publish — so the
ciphertext is what both the NATS file store and Postgres persist; neither store ever holds
plaintext content at rest. Decryption happens only at delivery: at the fanout edge for live
messages, and on history reads for stored ones.

Ciphertext envelopes are **key-id-tagged**: rotation means introducing a new key id for new
messages while old keys are retained to decrypt old messages — there is no mass re-encryption
step, ever, on rotation.

**Envelope v1.** New messages use `0x01 ‖ salt(32) ‖ ciphertext ‖ tag(16)`. A per-message
AES-256 key and nonce are derived with HKDF-SHA256 from the configured key and the random salt,
so the random-nonce usage limit of AES-GCM never applies to the configured key, and the
associated data binds the ciphertext to `room_id`, `key_id` and `sender_id`: a row copied into
another room or attributed to another sender fails authentication instead of decrypting.
Envelopes written before v1 (`nonce(12) ‖ ciphertext ‖ tag(16)`, no associated data) still
decrypt while `Dotwire:Encryption:AllowLegacyEnvelopes` is `true` (the default); set it to
`false` once every legacy row has aged out of both stores to make relocation impossible.

**Key source:** keys come from configuration (`Dotwire:Encryption:Keys:<id>`, base64, exactly
32 bytes), supplied through an environment variable or an external secret store.
`Dotwire:Encryption:ActiveKeyId` must name one of them. **There is no auto-generated fallback
and no off-switch:** dotwire refuses to start without a valid active key, so a deployment can
never silently write plaintext or depend on a key that only ever lived on the data volume.

**Threat model, stated plainly:** this protects against stolen disks, stolen backups, and
direct SQL/`pg_dump` access. It is explicitly **not** a defense against a malicious server —
the server necessarily reads message content in order to fan it out to other clients. True
end-to-end encryption is out of scope for the same reason it's out of scope in PRODUCT.md: it
is a different problem than the one dotwire's threat model addresses, left to the open-source
community.

These are dotwire's own symmetric at-rest keys, entirely distinct from the host's JWT signing
keys: dotwire's **AES-256-GCM** at-rest encryption keys have nothing to do with the host's
**SLH-DSA** JWT signing keys covered in AUTH.md — the two key systems must never be conflated,
and AUTH.md presents them side by side precisely to prevent that confusion.

**Performance note:** AES-GCM runs at gigabytes-per-second on modern hardware; encryption does
not move the scale numbers stated in PRODUCT.md's scale contract.

**Data lifecycle.** Retention is configurable independently in each store, because they serve
different purposes: Timescale chunk drops govern Postgres history retention (default:
indefinite, host-configured — Postgres is the durable archive), while JetStream's `MaxAge`
governs how long the stream itself retains messages (default: roughly 48 hours — it only needs
to cover the batch-writer's lag plus the reconnect gap-fill window, not serve as long-term
storage). Retention policy applies to **metadata too, not just content** — who messaged whom
and when live in plaintext columns (ids, timestamps, room references), and a retention policy
that only touched encrypted content while leaving that metadata untouched would not actually be
a retention policy. State this plainly rather than letting it be assumed.

**Redaction mechanics.** The redact/delete message API (an admin-only endpoint) is the GDPR
Art. 17 erasure mechanism, built as a first-class feature rather than a workaround: it removes
the message's content from Postgres and deletes the message from JetStream by stream sequence
(per-message deletion with secure erase), so erasure is physical, not a soft-delete flag.
Redaction emits an audit event carrying ids only — never content. That contract, combined with
the audit log's ids-only invariant (see "Audit log" above), is what makes erasure and the audit
chain compatible: redacting a message never requires rewriting an audit entry, so the hash
chain survives every redaction intact.

Since 0.6.0 the checked form of `redact_message` (migration `0011`) decides eligibility under the
hold lock and the per-room advisory lock. It refuses with `-1` for an active legal hold, `-2`
inside `Dotwire:Compliance:MinimumKeepDays`, and `-3` when `Dotwire:Compliance:AllowChanges` is
`false`. The endpoint runs the check inside a write transaction and publishes `message.redacted`
before commit. On a refusal it rolls back and answers `409 legal_hold`, `409 minimum_keep` or
`409 changes_not_allowed`, with no audit row. The JetStream delete, the `retracted` broadcast and
the erasure notice run after the commit, as before. Injection cleanup (`EraseUnauditedInjectionAsync`)
and the emergency path call the unchecked form, so an injection nobody was shown can still be
removed from a held room. `POST /admin/rooms/{roomId}/messages/{seq}/emergency-delete` takes a
required `reason` (`illegal_content` or `court_order`), bypasses holds, minimum keep and write-once,
and writes `message.redacted.emergency` before the delete. There is no free-text reason, because
free text could carry personal data into the ids-only log. Both paths publish a `message.redacted`
erasure notice once the stores are clean. If that publish fails the endpoint answers
`503 notice_unavailable`, and a retry is safe.

**Retention mechanics.** `set_message_retention(p_days)` / `get_message_retention()` are
narrow `SECURITY DEFINER` Postgres functions (search_path pinned, same hardening pattern as
`redact_message` — see "Redaction mechanics" — so a `SECURITY DEFINER` function can't be
hijacked via a temp schema), granted to `dotwire_app` and nothing else, so the runtime role can
manage retention without holding broad DDL/administrative privileges on the hypertable itself.
Applying a retention window drops entire Timescale chunks (`drop_chunks`, chunk-level, not
row-level `DELETE`) once every row in a chunk is older than the window — this is why retention
is O(1) per chunk rather than an O(n) scan-and-delete, and why it produces zero vacuum bloat
(there are no per-row tombstones to vacuum). Manage retention from exactly one place at a
time — either `Dotwire:Retention:MessagesDays` at startup or the admin API/SDK retention
methods, not both — since the config path only takes effect at startup and an unset config
value means "leave whatever the API last set" rather than "clear it," so mixing the two is how
an operator loses track of which one is authoritative. Retention works the same on compressed
chunks (see "Data layout"): `drop_chunks` removes whole compressed chunks once they are past the window.

While any legal hold is active, the retention job is paused. `set_message_retention` re-creates the
policy and then calls `sync_retention_schedule()`, which leaves the job unscheduled; a bare
`alter_job` pause would be undone by the policy re-add (confirmed on TimescaleDB 2.32). `GET
/admin/retention` reports `paused: true` in that state (and `GET /admin/compliance` reports `retentionPaused: true`), for the messages and access-log jobs alike. `PUT /admin/retention` answers
`409 minimum_keep` for `0 < days < MinimumKeepDays`, and a hold does not reject the change: the new
policy is created paused. `alter_job` does not stop a run already in progress, so `POST /admin/holds`
waits up to `Dotwire:Compliance:HoldRetentionWaitSeconds` (default 30) for the job to stop running,
then returns `201` either way and logs a warning. Chunks that run has already dropped stay dropped.
Releasing the last hold resumes retention, and the next run drops every overdue chunk at once.
Compression is not paused: it is lossless, so held data stays compressed. JetStream `MaxAge` is not
paused either, because Postgres is the record.

**DSAR export mechanics.** The DSAR export endpoint (also admin-only) is the GDPR Art. 15
access mechanism: given a `sub`, it exports that user's messages, room memberships, and role
and audit-reference metadata across every room they touch. Message content is decrypted at
export time — the same delivery-edge decryption used for history reads (see "Read path"
above) — so the export is human-readable rather than a dump of ciphertext. By design the export
is not gated by `room_members`: it is an admin compliance operation over everything the
subject sent, and it is audited (`dsar.exported`) before the first byte is written. Admin and
audit responses carry `Cache-Control: no-store`.

**Legal holds.** A hold is a row in `legal_holds` (scope `room` with a `room_id`, or scope `user`
with a `user_id`, which covers every message that user sent), and a release is a row in
`legal_hold_releases`. Both tables are granted `SELECT, INSERT` only, with the same row and truncate
guard triggers as `message_redactions`, so a release is a new row and the original hold stays. A hold
is active while it has no release row. `matter_ref` is stored in plaintext, so hosts should use an
opaque reference, never a description. It is validated like an id and never written to the audit
log. Placing and releasing a hold take an exclusive transaction-scoped advisory lock on a fixed key.
Every eligibility-checking mutation (redaction, re-attribution, erasure deletion) takes the same key
shared, inside its `SECURITY DEFINER` function. A hold therefore either commits before a mutation
checks it, or after the mutation has committed. Live `MessagesErased` events never list a held
message, so clients do not hide it. Holds pause retention (see "Retention mechanics") and leave
compression running.

**Account erasure.** `POST /admin/users/{userId}/erase` takes an optional `mode`, `anonymize` (the
default, from `Dotwire:Compliance:Erasure:Mode`) or `delete`, and returns `202` with an
`ErasureStatus`. Before any work it refuses an invalid id with `400`, the caller's own `sub` with
`409 self_erasure`, and the only remaining admin with `409 last_admin`. The last two use the same
role-mutation lock as role changes. A request for a user who already has an open erasure returns that
erasure with `202` when the mode matches, and `409 erasure_mode_conflict` when it differs, because the
mode is final. The request inserts the `erasures` row, then revokes access the way
`DELETE /admin/users/{id}/role` does: `room_members` and `user_roles` rows are removed, `role.deleted`
and `member.removed` are audited, and `ephemeral.revoked` is published per room after the commit. It
then wakes the worker. While an erasure is open, `PUT /admin/users/{id}/role`, room member adds for
that user and admin injections with that user as `senderId` answer `409 erasure_open`, so an erasure
that is still running cannot sweep up new messages.
The check runs inside the same locked transaction as the erasure insert. The anonymized sender id is
the constant `dotwire:erased`, which `IdValidation` rejects as a token `sub`, an admin path id and an
injection sender.

The worker is `ErasureWorkerService`. It runs on `All` and `Api` nodes, with one active instance under
a session advisory lock and standby retry. It wakes on an erase request or a hold release (both over
the core subject `dotwire.erasure.wake`, best effort), and on a timer (`Dotwire:Compliance:Erasure:RecheckMinutes`).
On each pass it handles every open erasure in four steps:

1. **Revocation window**, first pass only. The window must have passed, measured from the request:
   the larger of `Dotwire:MembershipSweepSeconds` and `Dotwire:AuthCacheSeconds`, with a 5 s floor. If
   the sweep is disabled, `Auth:MaxTokenLifetimeMinutes` is used instead, and if that is `0` too, a
   60-minute window with a startup warning. The read pool must also have replayed past the LSN that was
   captured when the revocation committed. Access checks read the read pool, so revocation only takes
   effect there after replay. After this step, no session the user held before the erasure can still
   send.
2. **Writer and replica catch-up.** The worker reads the ROOMS `LastSeq`, then waits until the
   `postgres-writer` consumer's ack floor reaches it (when NATS is enabled). It then takes the primary's
   WAL position and waits for the read pool to replay past it. Afterwards every message the user sent is
   either visible on the read pool or tombstoned, so JetStream copies are found by `seq` and the stream is
   never scanned.
3. **Process eligible rows in pages.** The scan is `SELECT ... WHERE sender_id = $1 ORDER BY time, seq`
   on the read pool. Each row is then changed on the write pool, keyed by `(room_id, seq)`. `delete` calls
   the checked `redact_message`, which leaves a tombstone. `anonymize` decrypts the row with its old
   sender in the associated data, re-encrypts it with the active key and `dotwire:erased` in the
   associated data, and calls `reattribute_message`. That `SECURITY DEFINER` function changes only rows
   whose `sender_id` matches the old id, sets `dotwire:erased` itself, requires an open erasure for that
   id, and runs the same eligibility check and locks. Rows that cannot be decrypted are deleted instead,
   and logged by id. Plaintext lives only in a local buffer, which is zeroed after use and never logged.
   A JetStream copy newer than `Nats:RoomsMaxAgeHours` is deleted by `seq`, with the subject check used
   for redaction, and not-found is ignored.
4. **Notify.** After each page commits, the worker publishes `user.erased` notices with `status: partial`
   for the `(roomId, seq)` pairs it just processed (see "Erasure notices"), and a `MessagesErased` event
   on each room's `ephemeral.erased` subject.

To finish, the worker takes the primary's WAL position, waits for the read pool to replay past it, and
recounts the user's rows on the read pool. If none remain, it writes the `user.erased` audit event,
inserts `erasure_completions`, and publishes a final `completed` notice with no pairs. Otherwise the
erasure stays open until the next wake. Every step can be re-run after a crash, and no progress state is
stored. `GET /admin/erasures/{id}` computes its status live: `completed` once a completion row exists,
otherwise `in_progress`, or `waiting` with `blockedBy` drawn from `legal_hold`, `minimum_keep` and
`changes_not_allowed`. A held room therefore shows `waiting` until the hold is released.

Read and write split: the scan reads the read pool, and the LSN gates above keep it current. Every
mutation runs on the write pool through a `SECURITY DEFINER` function. The worker never writes through
the read pool. On compressed chunks, each row update decompresses one batch (about 169 tuples, 1.3 ms
in the TimescaleDB 2.32 probe), and the updated rows stay uncompressed until the policy recompresses
the chunk. The sender scan is bloom-filtered on 2.32, so it skips most batches. Older versions may read
every batch. Messages still in the postsend queue when an erasure starts can reach the postsend
webhook after it, and the completion notice covers them. Audit events keep their ids after erasure.

**Erasure notices.** Notices are a durable feed to the host's own receivers, enabled by
`Dotwire:Webhooks:Erasure:Url`. Unset means nothing is published. The URL follows the usual webhook rule:
`https` outside Development. Startup warns when
`Dotwire:Webhooks:PostSend:Url` is set without it, because the postsend receiver holds copies that it is
never told to erase. When the URL is set, `JetStreamProvisioner` creates the `ERASURES` stream (subject
`dotwire.erasures`, file storage, work-queue retention, `Nats:ErasureNoticesMaxAgeHours`) and the durable
pull consumer `erasure-notifier`. The consumer uses explicit acks, an ack wait of at least 30 s and twice
`Dotwire:Webhooks:Erasure:TimeoutMs`, unlimited deliveries, and backoff. `ErasureNotifierService` runs on
`All` and `Api` nodes. It POSTs each notice as a sealed envelope, the same way postsend is sealed
(`X-Dotwire-Event: erasure`, `X-Dotwire-Timestamp`; see "Webhooks"). It acks on `2xx` and naks with a
delay otherwise. Several
nodes may pull from the one consumer, and each notice goes to one puller at a time.

Delivery is at-least-once, so receivers must be idempotent. A notice older than `MaxAge` expires silently,
because JetStream drops it without telling any consumer. Each failed attempt is therefore logged and
counted in `dotwire.webhook.erasure.failed`, and the README tells operators to alert on it. The payload is
`ErasureNotice { event: "message.redacted" | "user.erased", time, roomId?, seq?, reason?, userId?, mode?,
erasureId?, status?, messages? }`. It carries ids only, and `messages` lists at most 1,000 `{roomId, seq}`
pairs per notice. `reason` appears only for emergency deletions. The contract for receivers is:

- On `user.erased` with `status: partial`, apply `mode` to exactly the listed messages: delete them, or set
  their sender to `dotwire:erased`.
- On `status: completed`, drop any remaining non-message data for `userId`, because dotwire holds no more
  messages from that user.
- Never re-derive hold or keep rules. dotwire has already applied them, and only lists what it changed.

When the URL is unset, nothing is published, and redaction and erasure skip the `notice_unavailable` step.
