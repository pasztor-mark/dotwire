# v0.7.3

| Area | Behavior | What to do |
|---|---|---|
| Hub `Send` errors | On the published (Native AOT) image, a refused hub `Send` reached the client as `An unexpected error occurred invoking 'Send' on the server.` instead of its code. It now carries the code (`Forbidden`, `stream_unavailable`, and the rest), so `toDotwireHubError` maps it. | Nothing. |
| SignalR failure logging | SignalR's per-failure Error log (a full stack trace, about 2.8 KB, for every failed hub invocation including every refused send) is off by default. One line per real failure replaces it: method, exception type and message, no stack trace. Refusals with a `HubException` code are not logged. | Set `Logging__LogLevel__Microsoft.AspNetCore.SignalR.Internal.DefaultHubDispatcher` (for example to `Error`) to get SignalR's own log back. |
| Overloaded publish path | A node now refuses a send with `stream_unavailable` (HTTP 503, `Retry-After: 1`) when its oldest unacknowledged JetStream publish is older than `Nats__Publish__LatencyTargetMs` (default `1000`, `0` disables). The refusal comes before the presend webhook runs and before anything is sent to NATS, and records `dotwire.rejections` with `reason=overloaded`. | Make sure clients retry `stream_unavailable` with the same idempotency key. |
| Publish failure logging | A failed JetStream publish no longer logs one Error line each. One Error line per 10 s carries the count of failures, the latest room, the kind (`send` or `inject`), and the exception type and message. | Alert on `dotwire.jetstream.publish.duration` with `outcome=error` (or `dotwire.message.send.duration` with `outcome=unavailable`) instead of on line volume. |

# v0.7.2

An upgraded server refuses 0.7.1 and older clients on hub and SSE connects until they are upgraded or `Auth__AllowTokenConnects=true` is set.

| Area | Behavior | What to do |
|---|---|---|
| Connect tickets | The hub and the SSE endpoint take a short-lived connect ticket instead of the access token. Clients get one from `POST /realtime/ticket`; `@dotwire/client`, `Dotwire.Host` and `@dotwire/host` 0.7.2 do it automatically. **An access token sent on a hub or SSE connect is refused by default**, in the URL or in a header: every connection opened that way keeps the whole token in server memory for its lifetime (about 319 KB with 256s keys, against 50–54 KB with a ticket, measured at 5,000 connections on a 2-CPU Docker VM) and puts a long-lived credential in a URL. | Upgrade the SDKs together with the server. Hand-written clients: request a ticket and connect with it. Multinode: set `Auth__TicketSecret` (`openssl rand -base64 32`) to the same value on every gateway. If some clients cannot be upgraded yet, set `Auth__AllowTokenConnects=true`, watch `dotwire.auth.connects` until `credential="token"` reaches zero, then turn it off. The switch is removed in v0.8.0. |

Within that upgrade, upgrade the SDKs first, then the server: the 0.7.2 SDKs fall back to the access token when `POST /realtime/ticket` answers `404`, so they work against older servers. Browser tabs that are already open keep the old bundle until they reload.

During a rolling gateway upgrade, a connect whose ticket request and connect land on gateways running different versions can fail.

A connect now spends two `read` rate-limit permits, one for the ticket request and one for the connect.

| Area | Behavior | What to do |
|---|---|---|
| Readiness | New `GET /readyz` on every node: `200` when the node's Postgres pools and NATS answer, `503` otherwise, with an empty body. `/healthz` is unchanged. Each node opens one extra Postgres connection for the check (two on `All`/`Api`). The bundled HAProxy still checks `/healthz`. | Nothing required. Point your load balancer's health check at `/readyz` if you want nodes that lose Postgres or NATS taken out of rotation, and allow for the extra connections in `max_connections`. |
| Group commit (opt-in) | `Nats__GroupCommit__Enabled` (default `false`) sends concurrent message-send and access-log publishes to JetStream as one atomic batch. It needs NATS 2.15.3 or later (dotwire refuses to start on an older server), `jetstream { sync_interval: always }` to be useful, and NATS batch limits at their defaults. While it is on, a send fails with `stream_unavailable` within about two NATS request timeouts (5 s each) instead of waiting while NATS is unreachable. See README, "Performance notes." | Nothing, unless you opt in. Set the same value on every node; a mismatch falls back to single publishes and logs a warning. |
| Messages that cannot be decrypted | A stored message whose encryption key id is no longer configured used to be left out of `GET /rooms/{id}/messages` and the SSE replay without an error, so `exportRoomHistory` / `ExportRoomHistoryAsync` could return a short export and still succeed. Both now return it as a placeholder with `content: null` and `undecryptable: true`, the way the DSAR export already did, and count it in `dotwire.messages.undecryptable` (`surface` = `history`, `sse_replay`, `dsar_export`). `@dotwire/client` keeps `content` a string (`''`) and sets `undecryptable: true`. | Keep every key id that still has stored messages in `Dotwire:Encryption:Keys`. Alert on `dotwire.messages.undecryptable` above zero. Host code that reads history or SSE content in .NET or `@dotwire/host` should handle `null` content. |

**Compatibility rule (from v0.7.0 on).** Each release's database migrations and NATS messages (room
traffic, audit events, revocation and access-cache broadcasts, erasure notices) stay readable by the
previous release. New fields are optional, and nothing is removed or renamed within one release. The
audit canonical form stays frozen. Each release's notes say whether rolling back is supported.

**Rolling back to v0.7.1 is supported.** v0.7.2 adds no migration (`dotwire/Migrations` is unchanged)
and no NATS message changes. The 0.7.2 SDKs fall back to the access token when the server answers
`POST /realtime/ticket` with `404`, so they keep working against a 0.7.1 server.

# v0.7.0

A breaking security release. Every security-relevant public-key dependency moves to primitives
that rest on hash functions and AES (COMPLIANCE.md, "Post-quantum posture"). There is **no
compatibility mode and no rolling upgrade**: 0.6.0 nodes accept only RS256 and send the old webhook
format, 0.7.0 nodes the opposite, so servers, host backends and frontends change together, with
downtime. Follow the cutover order below. No database migration is added (`dotwire/Migrations` is
unchanged since 0.6.0), but PostgreSQL itself moves to 18.

| Area | Behavior | What to do |
|---|---|---|
| 1. Token signatures | RS256 is removed. Tokens must be signed with SLH-DSA (FIPS 205): `SLH-DSA-SHA2-256s` (recommended, NIST level 5) or `SLH-DSA-SHA2-128s` (level 1, for L7 edges). The key decides the variant, and a token whose `alg` doesn't match its key's variant gets `401`. `kid` is still required. | Generate new SLH-DSA keys (AUTH.md, "Key exchange & rotation"). Put the public key in `Auth:Keys:{kid}` on every node and the private key in the host signer. |
| 2. JWKS removed | `Auth:JwksUrl`, `Auth:JwksRefreshMinutes` and `Auth:AllowInsecureJwksUrl` are removed; setting any of them stops startup with a message pointing here. Keys are inline only, because a forged TLS certificate for the JWKS host would let an attacker inject a key. A private key, an RSA key or another SLH-DSA parameter set in `Auth:Keys` also stops startup. | Remove the JWKS settings and configure `Auth:Keys:{kid}` inline. Rotation is a config change plus a restart on every node. |
| 3. Token size | A 256s token is about 40 KB (39,918 characters), a 128s token about 11 KB. Kestrel now accepts request lines, total headers and HTTP/2 header fields up to 64 KiB. | Make sure every proxy in front of dotwire allows at least 64 KiB, which in practice means TCP passthrough (row 14). |
| 4. Host signers and token caching | `Dotwire.Host` `PrivateKeyPem` and `@dotwire/host` `privateKeyPem` take a PKCS#8 SLH-DSA private key; any other key throws at construction. Signing costs 0.23–0.40 s of CPU for 256s (about 0.19 s for 128s). Both SDKs cache their own admin, auditor and per-user actor tokens (refreshed a minute before expiry, at most 1024 actor tokens). `DotwireTokenSigner.Algorithm` / `algorithm` exposes the variant. | Cache the end-user tokens your backend mints for browsers, and reuse each one until shortly before it expires instead of minting per request. |
| 5. Runtime requirements | `Dotwire.Host` targets `net10.0` only (.NET 8 and 9 reached end of life on 2026-11-10) and no longer depends on `Microsoft.IdentityModel.*`. It needs Linux with OpenSSL 3.5 or later; .NET on Windows and macOS has no SLH-DSA, so the signer throws there. `@dotwire/host` needs Node 24.8.0 or later and no longer depends on `jose`. dotwire itself needs Linux with OpenSSL 3.5+, which the image provides. | Move .NET hosts to .NET 10 on Linux (or Docker). On macOS or Windows, run the host in Docker or use `@dotwire/host`. Upgrade Node hosts to 24.8.0+. |
| 6. Hub sends on by default | `Dotwire:HubSend:Enabled` and `@dotwire/client`'s `hubSend` now default to `true`. The client sends over the open hub connection when connected and subscribed, and uses REST otherwise or when `sendUrl` is set. Presend runs on the node that accepts the send. | Give gateway nodes outbound access to the webhook URLs. Set `hubSend: false` only if you need every send on REST. |
| 7. Per-send authorization | Every hub send now checks role and membership like a REST send (database, or the opt-in access cache on `All`/`Api` nodes). A demoted or removed user's next send is refused with `Forbidden` immediately, not at the next sweep. Gateways do one read-pool query per hub send. | Nothing, unless your read pool is tight on gateways; size it for one query per hub send. |
| 8. Sealed webhook bodies | Every presend, postsend and erasure body is an AES-256-GCM envelope (`application/octet-stream`) with `X-Dotwire-Event` and `X-Dotwire-Timestamp` headers; the plaintext is the same JSON as before. Format: ARCHITECTURE.md, "Webhooks." | Upgrade to the 0.7.0 host SDK handlers, or implement the envelope in a hand-written receiver (`packages/host/src/envelope.ts` is the reference). |
| 9. Sealed presend replies | The presend reply must be sealed for its request (status `200`, `application/octet-stream`). A plain-JSON reply, a non-200 status or a reply sealed for another request counts as unavailable and goes through `Presend:FailPolicy`. | The SDK handlers seal the verdict for you. Hand-written receivers must seal it (ARCHITECTURE.md, "Webhooks"). |
| 10. Webhook signatures and secret | `X-Dotwire-Signature`, `X-Dotwire-Signature-V2`, HMAC verification, unsigned webhooks and the legacy options are removed: `AllowUnsignedWebhooks`, `AllowLegacyWebhookSignatures`, `allowUnsignedWebhooks`, `allowLegacyWebhookSignatures`, and the .NET `Handle*WebhookAsync(Stream, string? signatureHeader)` overloads. `Dotwire:Webhooks:Secret` / `WebhookSecret` / `webhookSecret` must be base64 of **at least 32 random bytes**, the same on dotwire and the host. With any webhook URL set, a missing, invalid or short secret stops dotwire; the SDK constructors throw on an invalid or short one. | Generate a new secret with `openssl rand -base64 32` and set it on every node and in the host. |
| 10a. .NET webhook API | `WebhookHeaders` is now `(string? Timestamp)`. `WebhookResult` is now `(int StatusCode, string ContentType, byte[] Body)`; presend replies are binary, so write all three to the response. | Pass `new WebhookHeaders(req.Headers["X-Dotwire-Timestamp"])`, then set `Response.StatusCode` and `Response.ContentType` from the result and write `Body` to the response stream (`Dotwire.Host` README has a minimal-API helper). |
| 10b. TypeScript webhook API | `handlePresendWebhookBody`, `handlePostSendWebhookBody` and `handleErasureWebhookBody` take `(body: Uint8Array, headers: { timestamp })` and return `{ status, contentType, body: Uint8Array }`. The `Request`-based handlers still return a `Response`. | Read the raw body (Express: `express.raw({ type: '*/*' })`), pass `{ timestamp: req.get('x-dotwire-timestamp') }`, and send `Buffer.from(r.body)` with `r.status` and `r.contentType`. |
| 10c. TypeScript `ttl` format | `ttl` and `defaultTokenTtl` are a whole number followed by `s`, `m`, `h` or `d` (for example `"15m"`), narrower than `jose`'s format; anything else throws. | Replace values such as `"1 hour"` or `"90 minutes"` with `"1h"` or `"90m"`. |
| 11. Container base image | The image is built on Ubuntu 26.04 (`runtime-deps:10.0-resolute`) for OpenSSL 3.5, and ships `/etc/dotwire/pq-openssl.cnf` through `OPENSSL_CONF`. It defaults to `ASPNETCORE_URLS=http://127.0.0.1:8080;https://+:8443`. | Nothing if you use the image. A custom image needs OpenSSL 3.5+ and the same `OPENSSL_CONF`. |
| 12. TLS key exchange | Every TLS connection dotwire accepts or makes uses TLS 1.3 with `X25519MLKEM768` only. Peers without it (Postgres before 18, NATS without the group, webhook receivers, browsers or tools on older OpenSSL, macOS system `curl`) are refused. | Check every peer. Use a curl built on OpenSSL 3.5+ (for example Homebrew's), or run it in a container. |
| 13. Production guard | Outside `Development` (unset means Production), startup refuses unless the Postgres read, write and migrator connection strings use `SslMode=VerifyFull` (private CA: `Root Certificate=`), every NATS URL is `tls://` (private CA: `Nats:TlsCaFile`), webhook URLs are `https`, dotwire has an HTTPS endpoint with a certificate, and plain HTTP is bound only to `127.0.0.1`, `[::1]` or `localhost`. `Dotwire:Webhooks:AllowInsecureUrls` and the loopback webhook exception now work only in Development. Each refusal is logged at `Critical`. The bundled `compose.yaml` and `compose.multinode.yaml` set `ASPNETCORE_ENVIRONMENT: Development`. | Set the TLS configuration on every production node (`.env.example` has a production example). Never run production as `Development`. |
| 14. dotwire terminates TLS | Kestrel serves HTTPS itself from PEM files. Certificates set on the endpoint (`Kestrel__Endpoints__Https__Certificate__Path` / `__KeyPath`) reload when the files change; `Kestrel__Certificates__Default__*` loads once and needs a restart for a new certificate. With 256s keys every proxy in front must be TCP passthrough, because the ~40 KB token exceeds the URL limits of L7 edges (Cloudflare 16 KB, AWS ALB, nginx `http`). With 128s keys (~11 KB) an L7 edge whose URL limit is at least 16 KB works, at the cost of the edge seeing plaintext. | Issue certificates (ECDSA P-384 recommended) and use the endpoint form (ARCHITECTURE.md, "Deployment posture"). Switch any TLS-terminating proxy to TCP passthrough, or move to 128s keys and accept the edge's plaintext view. |
| 15. PostgreSQL 18+ | PostgreSQL 18 or later is required, with `ssl_groups = 'X25519MLKEM768'` in production; PostgreSQL 17 can't negotiate the group. All 12 migrations apply unchanged on PostgreSQL 18 (TimescaleDB 2.32.0). The compose files move to `timescale/timescaledb:2.32.0-pg18` and mount the volume at `/var/lib/postgresql`, because the pg18 image keeps its data in `/var/lib/postgresql/18/docker`. Managed Postgres without PostgreSQL 18 or without `ssl_groups` is unsupported. | Upgrade Postgres (cutover step 4). Existing dev compose volumes hold PostgreSQL 17 data, so dump them on 0.6.0 and restore into the new stack, or recreate them if the data doesn't matter. |
| 16. Multinode | HAProxy routes by SNI hostname instead of path (`haproxy.tls.cfg`: `rt.<domain>` to gateways, `api.<domain>` to API nodes), so gateways and API nodes need separate hostnames and certificates. All three SDKs gain `realtimeUrl` / `RealtimeUrl` (SignalR hub in `@dotwire/client`, SSE in the host SDKs), falling back to `baseUrl`. The plain dev cluster routes by port: `:8080` API, `:8081` gateways. NATS routes use TLS, and the replica connects with `sslmode=verify-full`. | Give each role a hostname and certificate, point `realtimeUrl` at the gateway hostname, and use `compose.multinode.tls.yaml` as the reference. |

**Cutover order.**

1. **Prepare.** Generate SLH-DSA keys (256s, or 128s behind an L7 edge), a new webhook secret
   (`openssl rand -base64 32`), and certificates (ECDSA P-384) for dotwire, Postgres and NATS.
   Write the new configuration for every node: inline `Auth:Keys`, the JWKS settings removed,
   `SslMode=VerifyFull` connection strings, `tls://` NATS URLs, the Kestrel endpoint certificate,
   the endpoint URLs, and the environment.
2. **Build and test the clients.** Move the host backends to the 0.7.0 SDKs (signer key, sealed
   webhook handlers, `realtimeUrl`, token caching) and the frontend to `@dotwire/client` 0.7.0.
3. **Announce downtime, then stop every dotwire node.**
4. **Postgres.** Back up the database. Upgrade to PostgreSQL 18 (`pg_upgrade`, or `pg_dump` with
   the old version and restore into the new cluster), set `ssl_groups = 'X25519MLKEM768'`,
   `ssl_min_protocol_version = 'TLSv1.3'` and the server certificate. Re-clone any read replica
   from a base backup taken with `sslmode=verify-full` (`pg_basebackup -d '... sslmode=verify-full
   sslrootcert=...'`).
5. **NATS.** Enable TLS on the client port and on cluster routes, with
   `curve_preferences: ["X25519MLKEM768"]` (`tls/nats.conf`, `tls/nats-cluster.conf`), and
   restart the cluster.
6. **Deploy the host backends and the frontend.**
7. **Start dotwire:** the migrating API node first, then the remaining API nodes, then the
   gateways.
8. **Check:** `/healthz` answers on every node (over HTTPS with an OpenSSL 3.5+ client), no
   `crit` lines in the logs (`dotwire refused to start`, `Postgres TLS handshake failed`), a
   token connects to the hub, a presend round trip succeeds, and an erasure notice is accepted.

**Rollback.** Going back to 0.6.0 means restoring the whole previous setup: RSA keys, HMAC webhook
handlers on the old SDKs, the old NATS configuration, and the PostgreSQL 17 backup from step 4.
Anything written while 0.7.0 ran lives only in the PostgreSQL 18 cluster and is lost by that
restore unless you dump and re-import it yourself.

**Not breaking:** stored messages, `MessageCipher` content encryption and its keys, the audit
chain, the `dw:*` claims, roles, the REST API shapes and the NATS subjects.

**Roadmap:** the planned "NATS TLS (opt-in)" release is dropped, because NATS TLS is now mandatory in
production, and so are NATS NKeys: they are Ed25519, an elliptic curve, so they add nothing under
this threat model.

# v0.6.0

One technically breaking edge: the reserved id `dotwire:erased`. Other changes are additive, except
that existing 409 responses now classify as `Conflict` in the SDKs (see the table), and the access-log
rows add required members to two SDK types. Migrations `0011` and `0012` run on upgrade, so take a
Postgres backup first and roll the migrating node first.

| Area | Behavior | What to do |
|---|---|---|
| Database | Migration `0011_compliance_holds_erasure.sql` adds the legal hold, erasure, erasure-revocation and erasure-completion tables (append-only, with guard triggers) and the functions `redact_message_checked`, `reattribute_message`, `sync_retention_schedule`, `get_retention_paused` and `retention_job_running`. `set_message_retention` is replaced. | Back up Postgres. Roll the migrating node first. |
| Reserved id `dotwire:erased` | Erasure writes this constant as the sender of anonymized messages. `IdValidation` now rejects it as a token `sub`, in admin path ids and as an injection `senderId`. **Technically breaking:** a user or sender whose id is literally `dotwire:erased` is rejected from now on. No migration renames existing rows. | Search your user ids for this exact value before upgrading. Rename such ids in your host, or accept that they stop working. |
| Redaction refusals | `DELETE /admin/rooms/{roomId}/messages/{seq}` answers `409 legal_hold`, `409 minimum_keep` or `409 changes_not_allowed` when a hold or setting applies. A refusal writes no audit row. Other responses are unchanged. | Handle the 409 codes in admin tooling. Emergency deletion (`POST .../emergency-delete`) is new and bypasses all three. |
| Retention | `GET /admin/retention` adds `paused: bool`. While a hold is active, retention is paused, and the pause survives restarts and policy changes. `PUT /admin/retention` answers `409 minimum_keep` for `0 < days < Dotwire:Compliance:MinimumKeepDays`. Startup fails if `Dotwire:Retention:MessagesDays` is above `0` and below that value. | Read `paused` if you show retention status. Set retention with holds in mind. |
| Error kind `Conflict` | Both host SDKs gain a `Conflict` error kind. Every existing 409 (`self_role_change`, `last_admin`, `already_released`, and the new codes) now classifies as `Conflict` instead of `Unknown`. In .NET, `Conflict` is inserted before `PresendRejected`, so the numeric values of `PresendRejected`, `RateLimited`, `Unavailable` and `Unknown` shift by one. Compare by name, not by number. | Update any `switch` or lookup that matched `Unknown` for 409s, or compared the numeric enum values. |
| Members POST lock | `POST /rooms/{id}/members` now takes the role-mutation lock, so it serializes with role changes and erasure. It answers `409 erasure_open` for a user with an open erasure, as `PUT /admin/users/{id}/role` does. `POST /admin/rooms/{id}/messages` answers the same when `senderId` has an open erasure. | Handle `erasure_open`. Member adds may wait briefly during concurrent role changes. |
| Account erasure and holds | New admin endpoints: `POST /admin/users/{id}/erase`, `GET /admin/erasures/{id}`, `GET /admin/users/{id}/erasures`, `POST /admin/holds`, `DELETE /admin/holds/{id}`, `GET /admin/holds` and `GET /admin/compliance`. Nothing runs unless an admin calls them. An erase request revokes the user's access at once, the same way role deletion does. Anonymize and delete run in the background and are idempotent. | Decide your erasure mode and retention with counsel. Settings are under `Dotwire:Compliance` (README, "Compliance settings"). |
| Erasure webhook (optional) | Set `Dotwire:Webhooks:Erasure:Url` to receive erasure notices. Delivery is **at least once**, so receivers must dedupe and be idempotent. A notice that is not delivered within `Nats:ErasureNoticesMaxAgeHours` (168 by default) expires, and JetStream drops it silently. Startup warns when `PostSend:Url` is set without `Erasure:Url`. | Set the URL, handle notices in your receiver (`onErasure` / `Erasure`), and alert on `dotwire.webhook.erasure.failed`. |
| TimescaleDB 2.32 | The erasure and DSAR sender scans rely on a bloom filter that TimescaleDB 2.32 builds for `sender_id` on compressed chunks. Behavior on 2.11 to 2.31 is not verified for this release. Each erasure update on a compressed chunk decompresses one batch (about 1.3 ms per row in our probe), and the row stays uncompressed until the policy recompresses the chunk. | Use the compose-pinned TimescaleDB 2.32.0, or test your version before relying on erasure throughput. |
| Database (access log) | Migration `0012_access_log.sql` adds the `access_log` hypertable (append-only, with guard triggers), its indexes and `set_access_log_retention`. It replaces `sync_retention_schedule`, `retention_job_running` and `get_retention_paused`, so a legal hold also pauses access-log retention, and `paused` (`/admin/retention`) and `retentionPaused` (`/admin/compliance`) report a held access-log retention job too. The migration always runs; the flag below only gates writes. | Back up Postgres. Roll the migrating node first. |
| Access log (off by default) | `Dotwire:AccessLog:Enabled` defaults to `false`, so nothing is recorded and nothing changes for members. When on, each live window (hub subscribe or SSE stream) and each history page is recorded before it is served, and an open or read the log cannot record is refused: `503 access_log_unavailable` on REST and SSE, `AccessLogUnavailable` on the hub. With NATS unreachable the refusal comes after a 3 s publish timeout; REST history first waits up to 3 s for the JetStream tail, so it answers `503` after about 6 s. New `GET /audit/access` for auditors. `Dotwire:AccessLog:RetentionDays` defaults to `0`, which keeps rows. | Leave it off, or turn it on knowingly. It needs NATS on and `Auth:MaxTokenLifetimeMinutes` above `0`, and must be the same on every node. Record the choice in your risk analysis (COMPLIANCE.md). |
| History during a NATS outage | `GET /rooms/{id}/messages` and SSE replay wait at most 3 s for the JetStream tail top-up, then serve Postgres rows alone; they used to wait for NATS to return. A page can miss messages acked in the last writer batch interval until NATS is back. With the access log on, the read is still refused with `503 access_log_unavailable`, because its record cannot be published. | Nothing. |
| Startup refusals (access log) | With `Dotwire:AccessLog:Enabled=true`, startup refuses `Nats:Enabled=false` and `Auth:MaxTokenLifetimeMinutes=0`. `Dotwire:AccessLog:RetentionDays` must be `0..36500`, and above `0` it must be at least `Dotwire:Compliance:MinimumKeepDays`. | Check these keys before you turn the log on or set `RetentionDays`. |
| Token claim `dw:actor` | New optional claim (AUTH.md), validated like `sub`; a token with an invalid value is rejected. Both host SDKs set it on their own member calls (history, send, participants, SSE), to `AdminUserId` / `adminUserId`, so access-log rows name the host rather than the member. Public mints (`MintToken`, `mintToken`, `tokenResponse`) do not set it unless you pass `actor` (`tokenResponse` takes no `actor`). `IDotwireHostClient.MintToken` gains a trailing optional `actor` parameter: callers compile unchanged, and a class that implements the interface itself must add the parameter. | Nothing, unless you mint tokens yourself and want reads attributed. Then set `dw:actor` on those tokens. |
| Admin responses gain fields | `GET /admin/compliance` adds `accessLogEnabled` and `accessLogRetentionDays`. The DSAR export (`GET /admin/users/{id}/export`) adds an `accessLog` array of the user's access-log rows, where the user is the subject or the actor. | Nothing for JSON consumers. |
| SDK types gain required members | In both host SDKs, `UserExport` gains `AccessLog` / `accessLog` and `ComplianceSettings` gains `AccessLogEnabled` and `AccessLogRetentionDays` (`accessLogEnabled`, `accessLogRetentionDays`). These are required members: code that constructs these records or types by hand (in tests or fixtures, for example) must pass them, which is a source-level break. A missing `accessLog` in an export from an older server parses as an empty list. | Pass the new members wherever you construct these types. |

# v0.5.1

No breaking changes. Disk usage is now tunable: compression of old messages is available and off
by default (`Dotwire__Compression__AfterDays`). The only database change on upgrade is migration
`0010`, which drops the `messages_time_idx` index for every deployment.

| Area | Behavior | What to do |
|---|---|---|
| Index drop | Migration `0010_drop_time_index.sql` runs `DROP INDEX IF EXISTS messages_time_idx`, once, at upgrade. It rebuilds nothing, but takes a brief ACCESS EXCLUSIVE lock on `messages` that blocks reads and writes while held. | Plan a brief pause in reads and writes for the upgrade startup. No other action needed. |
| Compression (opt-in) | `Dotwire__Compression__AfterDays` (unset by default) adds a TimescaleDB compression policy to `messages`, compressing chunks older than N days. `0` removes the policy. Unset runs no compression SQL. Values must be `0` to `36500`, and `AfterDays * 24` must exceed `Nats:RoomsMaxAgeHours` (48 by default). See README, "Recommended settings by scenario." | Nothing, unless you want smaller history on disk. Measured 2.9x smaller at a 100-byte body on TimescaleDB 2.31. |
| First run | The first policy run compresses the whole eligible backlog in one go, which causes heavy I/O. | Enable it in a quiet window, or on a database with spare I/O headroom. |
| Build and version | Compression needs the Timescale License (TSL) and TimescaleDB 2.11 or later, for example the `timescale/timescaledb` image. Apache-only builds (Azure Database for PostgreSQL, `timescaledb-2-oss`) and older versions log a warning naming the reason and stay uncompressed. Our reading of the TSL is that it allows free self-hosting but not offering TimescaleDB itself as a hosted service. Confirm against TimescaleDB's license terms before any hosted offering. | Use the `timescale/timescaledb` image or a self-hosted TSL build, or leave the setting unset. |
| Decompressing | Setting `0` stops new chunks from compressing. Chunks already compressed stay compressed until you run `decompress_chunk` by hand. | Run `decompress_chunk` per chunk if you need the uncompressed layout back. |
| Redaction, DSAR, history | Redaction still removes rows on compressed chunks, and the redaction tombstone still blocks re-inserts. History pages stay index-backed. On TimescaleDB 2.32 a bloom filter skips most compressed batches in the DSAR export's sender-based scan. Older versions may read every compressed batch, which makes DSAR exports slower over compressed history. | Expect slower DSAR exports on compressed databases running TimescaleDB older than 2.32. See COMPLIANCE.md. |
| Dependencies | The compose files now pin NATS 2.15.3 and TimescaleDB 2.32.0 (`timescale/timescaledb:2.32.0-pg17`). The server uses `NATS.Net` 3.4.1, the host SDK uses `jose` 6.2.18, and CI uses `actions/setup-dotnet` 6.1.0. | Nothing if you use the compose files. If you run your own NATS or TimescaleDB, upgrading them is optional. The compression measurements above are from 2.31. |

# v0.5.0

No breaking changes and no database migrations.

| Area | Behavior | What to do |
|---|---|---|
| Metrics | OpenTelemetry metrics are pushed over OTLP and on by default. The exporter uses `OTEL_EXPORTER_OTLP_ENDPOINT`, which compose files set to `http://localhost:4317` unless overridden. `Dotwire__DisableMetrics=true` turns metrics off. No ids or content are exported. See README, "Metrics." | Set `OTEL_EXPORTER_OTLP_ENDPOINT` to your collector in compose, or set `Dotwire__DisableMetrics=true` if you do not run one. |
| Diagnostic metrics | New instruments for the send path (`dotwire.message.send.duration`, `dotwire.jetstream.publish.duration`), fanout (`dotwire.fanout.lag`, `dotwire.fanout.dropped`) and auth lookups (`dotwire.auth.*`). Npgsql pool metrics now carry `db.client.connection.pool.name` = `read` or `write`. See README, "Metrics." | Nothing. Dashboards that summed `db.client.connection.*` across pools still work. |
| Tracing | Opt-in OpenTelemetry traces over OTLP, off by default. `Dotwire__EnableTracing=true` turns them on. Spans are scrubbed to an allowlist of tags, with no paths, SQL text, ids or content. See README, "Tracing." | Nothing, unless you want traces. |
| Local dashboard | New optional `compose.observability.yaml` overlay runs Grafana with Prometheus and Tempo and a provisioned dotwire dashboard (`observability/grafana/dotwire.json`). See README, "Local dashboard (Grafana)." | Nothing. |
| Audit writer | An idle active audit writer runs `SELECT 1` on its locked Postgres session every 30 s, so a dead session is noticed and the advisory lock re-contested sooner. | Nothing. |

# v0.4.3

No breaking changes and no database migrations.

| Area | Behavior | What to do |
|---|---|---|
| AUDIT stream | Switches from limits to interest retention on startup: events leave JetStream once written to Postgres, freeing the space they held. `Nats:AuditMaxBytes` (default 1 GiB) caps the unwritten backlog; at the cap audited admin calls answer `503 audit_unavailable` instead of dropping events. | Nothing. Keep the `audit-writer` consumer; make any extra `AUDIT` consumer ack. |
| Health check | `/healthz` is exempt from rate limiting, so a flood of unauthenticated traffic through a proxy can no longer fail the proxy's health checks. | Nothing. |
| SDK | `global.json` requires SDK `10.0.403` or a later `10.0` feature band; older SDKs ship a Native AOT compiler with GHSA-p3jp-9v83-76w9. | Install a current .NET 10 SDK before building. |

# Upgrading to 0.4.0

Applies to upgrading from 0.3.x. No breaking changes and no database migrations. 0.3 SDKs work
against a 0.4 server, and a 0.4 `@dotwire/client` with `hubSend: true` falls back to REST against
a 0.3 server.

| Area | 0.4.0 behavior | What to do |
|---|---|---|
| Hub sends | `Dotwire:HubSend:Enabled` (default `false`) adds the hub `Send(roomId, content, idempotencyKey)` method, returning `{ seq, time }`. Same validation, presend/postsend and idempotency as REST. | Optional: enable on `All`/`Gateway` nodes, then set `hubSend: true` in `@dotwire/client`. |
| Send rate limit | With hub sends on, REST sends and hub `Send` share one per-user `send` bucket per node. | Raise `RateLimits:Send` if clients use both paths at once. |
| Hub send authorization | Authorized by the live subscription: revocations apply at once, role changes at the next `Dotwire:MembershipSweepSeconds` sweep. REST still checks per request by default. `Dotwire:AuthBatching:Enabled` (default `false`) batches those lookups without changing decisions. `Dotwire:AuthCacheSeconds` (default `0`, max `60`) opts REST room routes into a bounded cache of allowed decisions, which widens the REST revocation window. | Lower the sweep interval if role changes must apply faster. Leave `AuthCacheSeconds` at `0` unless that window is acceptable. |
| Gateways | With hub sends on, gateways publish to JetStream and call the presend/postsend webhooks. | Let gateways reach your webhook URLs. |
| Read pool | `compose.yaml` sets `Minimum Pool Size=20;Maximum Pool Size=100` on `PostgresRead`; each node opens the minimum on startup (5 s budget, warning on shortfall). | Size pools for your node count against Postgres `max_connections`. |
| Room access | Role cross-check and membership run as one query (`RoomAccessFilter`). Responses unchanged. | Nothing. |
| Auth batching | `Dotwire:AuthBatching:Enabled` (opt-in, default `false`) batches REST room authorization lookups. It helps only when the database read pool is saturated and is slightly slower at light to moderate load; see README, "Performance notes." `Dotwire:AuthBatching:MaxInFlight` (default `2`, range `1..64`) caps concurrent batched auth queries per node. `Dotwire:AuthBatching:MaxBatchSize` (default `512`, range `1..4096`) caps lookups per batched query. | Nothing. Set `Enabled` to `true` to opt in, ideally after benchmarking. Out-of-range values fail startup. |
| REST decision cache | `Dotwire:AuthCacheSeconds` (default `0`, range `0..60`) enables the opt-in REST decision cache when above `0`. Out-of-range values fail startup. See AUTH.md, "Threat notes." | Leave at `0` unless the wider revocation window is acceptable. |
| Logging switches | `Dotwire:DisableDebugLogging` (default `false`) raises the default log level to Warning, dropping Trace, Debug and Information. `Dotwire:DisableAllLogging` (default `false`) turns all logging off, including warnings and errors, and wins over `DisableDebugLogging`. Blank values in `.env` fall back to the defaults. | Nothing. Set one to `true` if logging shows up in your CPU profile. |

Rollout: roll servers with hub sends off, then SDKs, then enable `Dotwire:HubSend:Enabled` on every
`All`/`Gateway` node and ship clients with `hubSend: true`. Roll back by unsetting the flag.

# Upgrading to 0.3.0

Applies to upgrading from 0.2.x. The server image, `Dotwire.Host` and `@dotwire/client`,
`@dotwire/host` and `@dotwire/react` all move to `0.3.0` together; mixing a 0.2 SDK with a 0.3
server is not supported.

## Breaking changes

| Area | 0.3.0 behavior | What to do |
|---|---|---|
| Webhook signing | Host SDK webhook handlers throw unless `WebhookSecret` / `webhookSecret` is set. Calls are verified with `X-Dotwire-Signature-V2` (HMAC of `"<X-Dotwire-Timestamp>.<body>"`), reject timestamps older than five minutes and bodies over 1 MiB. | Set the secret on both sides, or opt out with `AllowUnsignedWebhooks = true` / `allowUnsignedWebhooks: true`. Pass the new headers to the handlers (see the SDK READMEs). The body-only `X-Dotwire-Signature` needs `AllowLegacyWebhookSignatures` / `allowLegacyWebhookSignatures`. In .NET, the old `HandlePresendWebhookAsync(body, signatureHeader)` overload still compiles but answers `401` to every call: switch to the `WebhookHeaders` overload. |
| Webhook URLs | Server refuses `http` webhook URLs except loopback. Post-send queue default is 1000 items and 64 MiB (was 10000). | Use `https`, or set `Dotwire:Webhooks:AllowInsecureUrls=true`. Raise `QueueCapacity` / `MaxQueueBytes` if you relied on the old depth. |
| Token lifetime | `iat` is required, must not be in the future, and `exp - iat` may not exceed `Auth:MaxTokenLifetimeMinutes` (default 60). | Mint shorter tokens, or raise the cap (`0` disables it). |
| Keys | `Auth:Keys` must be public-key PEM of at least 2048-bit RSA; a private key fails startup. JWKS URLs must be `https` unless `Auth:AllowInsecureJwksUrl=true`. | Check your key config before rolling. |
| Query-string tokens | `?access_token=` is accepted only on `GET /hub/rooms` and `GET /rooms/{uuid}/events`, and only when no `Authorization` header is present. | Send tokens in the `Authorization` header everywhere else. |
| CORS | 0.2 reflected any origin and allowed credentials. 0.3 allows `Cors:AllowedOrigins` (any origin when empty) and never allows credentials. | The default `@dotwire/client` transport (`'websockets'`) is unaffected. With `transport: 'negotiate'` on a cross-origin page, the negotiate request carries credentials and is blocked; switch back to `'websockets'`. Set `Cors:AllowedOrigins` before exposing dotwire. |
| Role changes | Admins cannot change their own role (`409 self_role_change`) or remove the last admin (`409 last_admin`). | Update admin tooling that did either. |
| Compose | Port 8080 binds to `127.0.0.1`. The multinode stack needs `NATS_USER`, `NATS_PASSWORD`, `POSTGRES_REPLICATION_PASSWORD` and `HAPROXY_STATS_PASSWORD` in `.env`. Images are pinned (`DOTWIRE_VERSION`, default `0.3.0`). | Front it with TLS before exposing it; fill in `.env`. |
| Node | The npm packages require Node 22 or newer (was 20). | Upgrade your runtime. |
| Room ids | `@dotwire/host` throws a `TypeError` on a room id that is not a UUID. | Use UUIDs. |
| `IDotwireHostClient` | Gains `SendAsUserAsync(..., idempotencyKey, ct)` and the `WebhookHeaders` overloads of both webhook handlers. | Add them to any fake or custom implementation. |

Already true in 0.2.1, so not a change: the hub is WebSockets-only, and hub and SSE connections
close when the token expires.

## Non-breaking, but new defaults to know about

- Limits: 256 KiB request body (`413` above it), 100 hub plus SSE connections per user (a hub
  connection is refused and SSE answers `429` above it), 1000 SSE replay rows per resume, and a
  per-IP bucket for unauthenticated requests (`RateLimits:Unauthenticated`).
- Hub connects now count against the `read` rate-limit bucket.
- The `hub` bucket (Subscribe/Unsubscribe) is keyed per user instead of per connection, so a
  user with many tabs shares one budget. Raise `RateLimits:Hub` if clients subscribe to many
  rooms at once.
- `Dotwire:MembershipSweepSeconds` (default 60) re-checks live subscriptions against current roles
  and membership.
- New messages use encryption envelope v1 (HKDF-derived per-message key, associated data bound to
  room, sender and key id). Older envelopes still decrypt while
  `Dotwire:Encryption:AllowLegacyEnvelopes` is `true` (the default); set it to `false` once every
  pre-0.3 row has aged out of Postgres and JetStream.
- Sends accept an optional idempotency key (`Idempotency-Key` header, `idempotencyKey` in the SDKs).

## Database

Migration `0009_audit_integrity.sql` runs on the migrating node at startup. It adds a unique index on `audit_log.prev_hash`, a `stream_time` column and a checkpoint validation trigger. Take a backup first and roll the migrating node before
the rest.

## Rollout order

1. Back up Postgres.
2. Update `.env` and config for the table above.
3. Roll the migrating node, then the remaining nodes.
4. Roll host applications with the 0.3.0 SDKs, with webhook secrets set.
5. Roll browser clients.

Normative detail lives in [AUTH.md](AUTH.md), [ARCHITECTURE.md](ARCHITECTURE.md) and
[COMPLIANCE.md](COMPLIANCE.md).
