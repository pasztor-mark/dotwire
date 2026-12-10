<img width="3200" height="1440" alt="Hero - Compliance" src="https://github.com/user-attachments/assets/aa8fd60b-ccf1-4952-a4e0-8684f2fad3e6" />



[![.NET 10](https://img.shields.io/badge/.NET-10.0%20Native%20AOT-512BD4?style=flat&logo=dotnet)](https://dotnet.microsoft.com/)
[![TimescaleDB](https://img.shields.io/badge/TimescaleDB-PostgreSQL%2018-336791?style=flat&logo=postgresql)](https://www.timescale.com/)
[![NATS JetStream](https://img.shields.io/badge/NATS-JetStream%202.15-27AAE1?style=flat&logo=natsdotio)](https://nats.io/)
[![Encryption](https://img.shields.io/badge/At--Rest-AES--256--GCM-blueviolet?style=flat)]()
[![License](https://img.shields.io/badge/License-Apache%202.0-green.svg)](LICENSE)
[![Benchmark DOI](https://zenodo.org/badge/DOI/10.5281/zenodo.24406317.svg)](https://doi.org/10.5281/zenodo.24406317)
[![OpenSSF Scorecard](https://api.scorecard.dev/projects/github.com/pasztor-mark/dotwire/badge)](https://scorecard.dev/viewer/?uri=github.com/pasztor-mark/dotwire)
[![OpenSSF Best Practices](https://www.bestpractices.dev/projects/17203/badge)](https://www.bestpractices.dev/projects/17203)

**[Key highlights](#key-highlights) · [Architecture](#architecture) · [Quickstart](#quickstart) · [Benchmarks](#benchmarks) · [Official SDKs](#official-sdks) · [Docs](#docs) · [Contributing](#contributing) · [License](#license)**

## v0.7.2: connect tickets and readiness

Hub and SSE connects use a connect ticket from `POST /realtime/ticket`, not the access token. Raw
tokens on those connects are refused unless the deprecated switch below is set. Follow
[UPGRADING.md](UPGRADING.md), v0.7.2. Every node also gets `GET /readyz` for load balancer health checks
(see [Verify Health](#4-verify-health)).

| Key | Default | What it does |
|---|---|---|
| `Auth__TicketSecret` | unset | Base64 of at least 32 random bytes (`openssl rand -base64 32`), the key that seals connect tickets. Required on `Gateway` nodes, which refuse to start without it. On `All` nodes, unset means a random key per process, so tickets work only on that node. Several `All` nodes behind a balancer must share it. |
| `Auth__AllowTokenConnects` | `false` | Deprecated. `true` accepts a raw access token on hub and SSE connects, in the URL or a header, for clients that cannot request a ticket yet. Removed in v0.8.0. See UPGRADING.md, v0.7.2. |

## Important! v0.7.0 is a breaking security release

On December 2, 2026, the Office of the National Cyber Director, the NSA and CISA issued a
[joint statement](https://www.whitehouse.gov/wp-content/uploads/2026/12/Encryption-Statement.pdf):
frontier AI models have made discoveries that "impact the security of some cryptography currently
in use". The agencies assess that this is not "an immediate and widespread threat", and urge
industry to "expeditiously upgrade" its infrastructure. The statement doesn't name the affected
algorithms. I assumed the worst case: RSA and elliptic-curve cryptography are broken. From
v0.7.0, every security-relevant part of dotwire rests on hash functions and AES, or on hybrid
post-quantum key exchange. The reasoning and remaining risks are in
[COMPLIANCE.md, "Post-quantum posture"](COMPLIANCE.md).


There is no compatibility mode: servers, host backends and frontends upgrade together, with
downtime. Follow [UPGRADING.md](UPGRADING.md), v0.7.0.

If you need to stay on RSA-based tokens, v0.6.0 is the last release that supports them, though I don't recommend it.
v0.6 gets no further fixes, including security fixes.


### Tokens and auth

1. RS256 is removed. Hosts sign tokens with SLH-DSA (`SLH-DSA-SHA2-256s`, recommended, or
   `-128s`) and generate new keys. `kid` is still required, and each key fixes which variant it accepts.
2. JWKS URLs are removed. Verification keys are inline public keys in config; changing them needs a restart.
3. A 256s token is about 40 KB (128s: about 11 KB). Anything in front of dotwire must be a TCP
   passthrough proxy; the bundled HAProxy configs are.
4. The host SDKs take an SLH-DSA private key. Signing costs about 0.25–0.3 s of CPU, and the SDKs
   cache tokens until they're close to expiry.
5. Runtime requirements: the .NET host SDK needs Linux with OpenSSL 3.5+ (not macOS; Windows is
   unverified, so use Docker there). `@dotwire/host` needs Node 24.8.0 or later.

### Sending

6. Hub sends are on by default, on the server and in `@dotwire/client`. Gateway nodes must reach the webhook URLs.
7. Hub sends check role and membership on every send, so role changes apply immediately.
8. Clients can set `realtimeUrl` to send realtime traffic to gateway nodes.

### Webhooks

9. Webhook bodies and presend replies are sealed with AES-256-GCM using the webhook secret. An
   unsealed reply counts as "webhook unavailable". The SDKs handle this; hand-written receivers
   must implement the envelope.
10. HMAC signature headers and unsigned webhooks are removed. Webhook secrets must be at least 32 random bytes.

### Deployment and TLS

11. The image is based on Ubuntu 26.04 (OpenSSL 3.5). dotwire terminates TLS itself, on port 8443.
12. Every TLS connection uses TLS 1.3 with the hybrid `X25519MLKEM768` key exchange only. Clients,
    Postgres, NATS and webhook receivers that can't negotiate it are refused, and so are older
    browsers and macOS's built-in curl.
13. PostgreSQL 18 or later is required.
14. Outside `Development`, dotwire refuses to start unless Postgres uses `SslMode=VerifyFull`, NATS
    uses `tls://`, webhook URLs use HTTPS and plain HTTP is bound to loopback only.
15. Running dotwire or the .NET host SDK natively on macOS isn't supported. Use Docker.


---

dotwire is a compliance-first, self-hosted chat backend. You embed it in your own application: your app keeps owning its users and signs the JWTs, and dotwire verifies them and handles realtime delivery, message persistence and ordering. Every admin and compliance action lands in a hash-chained, tamper-evident audit log, and legal holds, retention, redaction, account erasure and DSAR export ship in the free, Apache-2.0 build, where many chat vendors sell them as an Enterprise tier. It ships APIs and SDKs, not a chat UI, so you build the interface your product needs.

dotwire is compliance-ready, not certified: it gives you the technical controls, and certification attaches to your deployment and organization. [COMPLIANCE.md](COMPLIANCE.md) maps each control to SOC 2, ISO 27001, HIPAA, GDPR and more, with its limitations, and the [compliance comparison](https://dotwire.dev/docs/concepts/compliance-comparison) sets it against Stream, Sendbird, Matrix, Mattermost and others.

> **Early release (v0.7).** APIs and deployment guidance may still change, and dotwire isn't used in production yet, so evaluate it carefully before relying on it. Feedback and issues are welcome.


---

<img width="3200" height="480" alt="section-0-demo" src="https://github.com/user-attachments/assets/5521ccd2-2dab-4d60-851e-136f60c9f47b" />

Try [dotwire in your browser](https://demo.dotwire.dev) (Next.js +
`@dotwire/react`). Pass a Turnstile check, get a random name, create a private room, and share
the invite code with a friend or a second tab. You get realtime messages, typing indicators,
presence, and a live panel of dotwire's own OpenTelemetry metrics (msg/s, p50/p99 send latency,
fanout lag, connections). **Note:** The demo might become unavailable until encryption is migrated to new, safer standards per the CISA guidance.

![Demo: two dotwire chat clients exchanging messages next to the Grafana metrics dashboard](docs/banners/demo-2x.gif)

The whole stack (dotwire, Postgres + TimescaleDB, NATS JetStream, Next.js, Caddy) runs on one serverless instance that scales to zero. Every boot starts with an empty database and new secrets, so expect a few seconds of "Waking up the demo…" on the first visit, and don't expect anything to persist.

<a id="key-highlights"></a>

![Key highlights: what it does](docs/banners/key-highlights.png)

* **Tamper-Evident Audit Chain:** Append-only compliance log hash-chained with SHA-256, anchored by periodic checkpoints, verifiable via `GET /audit/verify`, and protected with database-level revoked grants and guard triggers.
* **Compliance Surface:** Redaction, emergency deletion, legal holds, account erasure with optional erasure notices, DSAR export, an opt-in access log of member live windows and history reads, and configurable retention (Postgres chunk drops + JetStream `MaxAge`) via the admin API and both host SDKs. Settings are in [Compliance settings](#compliance-settings).
* **Envelope Encryption at Rest:** Payloads are encrypted with AES-256-GCM (`nonce(12) ‖ ciphertext ‖ tag(16)`) at the gateway before publishing to JetStream or writing to disk. Key IDs travel alongside envelopes for zero-downtime key rotation.
* **Stateless Host-Owned Identity:** Authenticates via host-signed SLH-DSA (FIPS 205, hash-based) JWTs with authoritative database role cross-checks. dotwire owns zero user tables and can't mint a token.
* **Post-Quantum Transport:** dotwire terminates TLS itself and allows only TLS 1.3 with the hybrid `X25519MLKEM768` key exchange, to clients, Postgres, NATS and webhooks; webhook bodies are AES-256-GCM sealed. See [TLS and post-quantum](#tls-and-post-quantum).
* **Native AOT:** Compiled ahead-of-time with .NET 10 Native AOT into a standalone binary.
* **Decoupled Persistence Pipeline:** Client send acknowledgements (`202 Accepted`) confirm NATS JetStream persistence, independently of background TimescaleDB batch ingestion.
* **Shard-Key Discipline:** Hot-path queries include `room_id`; TimescaleDB hypertables support time-based retention through chunk drops.
* **Webhooks & SSE:** Optional presend/postsend webhook call-outs for host-side moderation, and a resumable Server-Sent Events read path alongside SignalR.
* **Per-Node Rate Limiting:** In-process token-bucket limits on send, read, admin, and hub routes — no external dependency.
* **OpenTelemetry Observability:** OTLP metrics for the send path, fanout, auth lookups, JetStream lag and database pools, opt-in traces scrubbed to an allowlist of tags (no ids, SQL, or content), and an optional Grafana overlay with a provisioned dashboard. See [Metrics](#metrics) and [Tracing](#tracing).

---

<a id="architecture"></a>

![Architecture: how it does it](docs/banners/architecture.png)

![Write path: the host signs JWTs and posts to /rooms/{roomId}/messages. The dotwire gateway node (.NET 10 Native AOT) runs JwtBearer SLH-DSA validation, a RoomAccessFilter role and membership check in one query, MessageCipher AES-256-GCM encryption, a JetStream publish to subject room.{roomId}, then returns HTTP 202 with (seq, time). JetStream (file-backed) feeds a Postgres writer that batch-inserts up to 500 messages per second into the TimescaleDB messages hypertable.](docs/banners/architecture-diagram.png)

---

<a id="quickstart"></a>

![Quickstart: how you can do it](docs/banners/quickstart.png)

The quickstart runs the full stack with Docker Compose.

### 1. Prerequisites
* [Docker](https://docs.docker.com/get-docker/) & Docker Compose
* OpenSSL (for the encryption key), and Node 24.8+ or OpenSSL 3.5+ for the SLH-DSA signing key

### 2. Configure Environment
```bash
# Clone the repository
git clone https://github.com/pasztor-mark/dotwire.git
cd dotwire

# Create .env from template
cp .env.example .env

# Generate a 32-byte AES-256-GCM symmetric encryption key
echo "Dotwire__Encryption__Keys__k1=$(openssl rand -base64 32)" >> .env

# Generate a dev SLH-DSA-SHA2-256s keypair for token minting (Node 24.8+)
node -e "const {generateKeyPairSync}=require('node:crypto');const k=generateKeyPairSync('slh-dsa-sha2-256s',{publicKeyEncoding:{type:'spki',format:'pem'},privateKeyEncoding:{type:'pkcs8',format:'pem'}});require('fs').writeFileSync('dev-jwt.key',k.privateKey);require('fs').writeFileSync('dev-jwt.pub',k.publicKey)"
# or, with OpenSSL 3.5+:
#   openssl genpkey -algorithm SLH-DSA-SHA2-256s -out dev-jwt.key
#   openssl pkey -in dev-jwt.key -pubout -out dev-jwt.pub

# Set test passwords in .env
echo "POSTGRES_PASSWORD=dotwire_dev_password" >> .env
echo "POSTGRES_APP_PASSWORD=dotwire_app_password" >> .env
echo "Auth__Issuer=dev-host" >> .env
echo "Auth__Audience=dotwire" >> .env
echo "Auth__Keys__dev=\"$(awk '{printf "%s\\n",$0}' dev-jwt.pub)\"" >> .env
```

### 3. Launch Stack
```bash
docker compose up -d --build
```

Omit `--build` to run the published image, `ghcr.io/pasztor-mark/dotwire:<version>` (`linux/amd64` and `linux/arm64`; set `DOTWIRE_VERSION`, default `0.7.3`).

The compose stacks run in `Development` and publish plain HTTP on `127.0.0.1` only. Production runs dotwire's own TLS (see [TLS and post-quantum](#tls-and-post-quantum)); `compose.tls.yaml` is the reference overlay. Before exposing dotwire, set `Cors:AllowedOrigins` and `AllowedHosts` to your real origins and host names, keep `ConnectionStrings:PostgresMigrator` on the migrating node only, and for `compose.multinode.yaml` set `NATS_USER`, `NATS_PASSWORD`, `POSTGRES_REPLICATION_PASSWORD`, `HAPROXY_STATS_PASSWORD` and `Auth__TicketSecret` in `.env` (the dev cluster serves the API on `:8080` and the gateways on `:8081`, so clients set `realtimeUrl: http://localhost:8081`). Connection strings in compose `environment:` are visible through `docker inspect`; in production supply them from your secret store instead. Point the host SDKs at an `https` `baseUrl` outside localhost. See ARCHITECTURE.md, "Deployment posture". Existing pre-0.7.0 dev volumes hold PostgreSQL 17 data; see UPGRADING.md, v0.7.0.

### 4. Verify Health
```bash
curl http://localhost:8080/healthz
# Response: 200 OK
curl -i http://localhost:8080/readyz
# Response: 200 once the node can serve requests, 503 otherwise
```

`/healthz` is liveness: it answers `200` whenever the process is up. `/readyz` is readiness: `200`
only when the Postgres read pool, the write pool (`All`/`Api` nodes) and NATS (when enabled) all
answered within the last 6 s, otherwise `503`. Both have an empty body and no rate limit, and
`/readyz` sends `Cache-Control: no-store`. The reason a node is not ready goes to its log only
(`Readiness: not ready (postgres-write: TimeoutException)`). `/readyz` does no I/O per request: a
background loop runs the checks every 2 s on two dedicated one-connection pools, so add 1 Postgres
connection per gateway node and 2 per `All`/`Api` node to your `max_connections` budget. The Docker
`HEALTHCHECK` stays on `/healthz`, because failing liveness on a Postgres outage would restart
healthy containers. Point your load balancer's health check at `/readyz` instead. A shared Postgres
outage takes every node out of rotation at once, so new requests get the balancer's `503` while
open WebSockets stay connected.

### 5. Seed Test Room & Users
```bash
docker compose exec postgres psql -U dotwire -d dotwire -c "
  INSERT INTO user_roles (user_id, role) VALUES ('user-1', 'member'), ('admin-user', 'admin') ON CONFLICT DO NOTHING;
  INSERT INTO room_members (room_id, user_id) VALUES ('00000000-0000-0000-0000-000000000001', 'user-1') ON CONFLICT DO NOTHING;
"
```

### 6. Send Your First Message
Follow the [`@dotwire/host`](packages/host/README.md) and [`@dotwire/client`](packages/client/README.md) quickstarts to mint a token and connect. For this stack, use `dev-jwt.key` as the private key, with key ID `dev`, issuer `dev-host`, and audience `dotwire`. Signing a token takes a few hundred milliseconds of CPU, so the host caches tokens rather than minting one per request.

---

<a id="benchmarks"></a>

![Benchmarks: how it performs](docs/banners/benchmarks.png)

![v0.4.1 benchmarks on 2× Hetzner CCX33, 3 reps: 10× the sustained msg/s of Tinode at default durability; 6 ms p99 at 100 msg/s across 100 rooms × 10 members; 50k concurrent connections with 0 failures; 0 messages lost, even saturated at ~7.5k msg/s.](docs/banners/benchmarks-results.png)

Open-loop load, with latency measured from the intended send time. dotwire acks once JetStream accepts a message; Tinode acks after a disk flush. At 5,000-member rooms, fanout is even.

[![Benchmark DOI](https://zenodo.org/badge/DOI/10.5281/zenodo.24406317.svg)](https://doi.org/10.5281/zenodo.24406317) Methodology, raw data and notebook: [dw-benchmarks](https://github.com/pasztor-mark/dw-benchmarks) · [full results](https://dotwire.dev/docs/benchmarks)

---

<a id="official-sdks"></a>

![Official SDKs: how you can implement it](docs/banners/official-sdks.png)

Coding agents integrating chat into a host app can start with the [SDK guide](docs/SDK_AGENT_GUIDE.md), which maps each package to its responsibility and shows the participant lookup flow.

| Package | Environment | Purpose | Documentation |
|---|---|---|---|
| [`@dotwire/client`](packages/client) | Browser / Web / React / Vue / Node.js | Real-time chat, scoped rooms, SignalR subscription with gap-fill, typing, presence, history | [Client README](packages/client/README.md) |
| [`@dotwire/host`](packages/host) | Node.js 24.8+ / Next.js / Express Backend | SLH-DSA JWT minting, zero-SQL room provisioning, role administration, system messages, webhooks, moderation, audit, retention, DSAR | [Host README](packages/host/README.md) |
| [`@dotwire/react`](packages/react) | React 18+ | `DotwireProvider`, `useRoom`, `useTyping`, `usePresence`, `useConnectionState` hooks over `@dotwire/client` | [React README](packages/react/README.md) |
| [`Dotwire.Host`](Dotwire.Host) | .NET 10 C# Backend on Linux with OpenSSL 3.5+ | C# SLH-DSA JWT minting, `Presend`/`PostSend` moderation hooks, batched async review, redaction, webhooks, audit, retention, DSAR | [.NET Host README](Dotwire.Host/README.md) |

Compliance methods, present in both host SDKs (the .NET names carry an `Async` suffix and use `ErasureMode` and `EmergencyDeletionReason` enums):

* Settings and holds: `getComplianceSettings`, `placeRoomLegalHold`, `placeUserLegalHold`, `releaseLegalHold`, `listLegalHolds`.
* Deletion and erasure: `emergencyDeleteMessage`, `eraseUser`, `getErasure`, `listUserErasures`.
* Erasure notices: `handleErasureWebhook` (or `handleErasureWebhookBody`) with the `onErasure` handler (`Erasure` in .NET).
* Export and archive: `exportRoomHistory` (room history as NDJSON), `archiveAuditLog` (audit log as NDJSON with hash re-verification).

`@dotwire/client` adds `onMessagesErased` on the client and room handles, and `@dotwire/react` applies erasures in `useRoom`. Signatures are in the [Host README](packages/host/README.md) and the [.NET Host README](Dotwire.Host/README.md).

---

<a id="docs"></a>

![Docs: all of the above, but for nerds and agents](docs/banners/docs.png)

Browse the full docs site at [https://dotwire.dev/docs](https://dotwire.dev/docs).

The architecture is governed by normative contracts:

1. **[PRODUCT.md](PRODUCT.md)** — Product scope, user personas, and the hard out-of-scope contract.
2. **[ARCHITECTURE.md](ARCHITECTURE.md)** — Write path, read path, NATS backplane, node roles, and fanout disciplines.
3. **[AUTH.md](AUTH.md)** — Token specification, claims format, key rotation, and 4-stage authorization pipeline.
4. **[COMPLIANCE.md](COMPLIANCE.md)** — Compliance controls inventory, encryption, redaction, and audit logging.
5. **[AGENTS.md](AGENTS.md)** — Hard architectural conventions for AI pair programmers and human contributors.

Upgrading? See **[UPGRADING.md](UPGRADING.md)** (0.6.0 to 0.7.0 is a breaking security release with a full cutover; 0.5 to 0.6 has one technically breaking edge, the reserved id `dotwire:erased`; 0.3 to 0.4 has no breaking changes; 0.2 to 0.3 does). Compliance presets and a privacy-notice template are in [docs/compliance-presets.md](docs/compliance-presets.md) and [docs/privacy-notice-template.md](docs/privacy-notice-template.md).

---

<a id="contributing"></a>

![Contributing: how you can help build it](docs/banners/contributing.png)

Issues, bug reports, and pull requests are welcome. dotwire is early, so feedback from real integration attempts is the most useful contribution of all.

See **[CONTRIBUTING.md](CONTRIBUTING.md)** for the conventions to follow, how to build and test locally, and the pull request checklist. Report security issues privately as described in **[SECURITY.md](SECURITY.md)**, and follow the **[Code of Conduct](CODE_OF_CONDUCT.md)**. For anything else, email [info@dotwire.dev](mailto:info@dotwire.dev).

---

## TLS and post-quantum

dotwire assumes RSA is broken and treats elliptic curves the same way, treats lattice schemes as unproven, and so uses ML-KEM only inside the hybrid TLS key exchange; tokens, webhooks and stored data rest on SHA-2 and AES alone ([COMPLIANCE.md, "Post-quantum posture"](COMPLIANCE.md#post-quantum-posture)).

* **Tokens** are SLH-DSA signatures (`SLH-DSA-SHA2-256s` by default, `-128s` for L7 edges), verified against inline public keys only. A 256s token is about 40 KB, so hosts cache tokens, and clients trade a token for a 30-second connect ticket before each hub or SSE connect. See [AUTH.md](AUTH.md).
* **TLS** is terminated by dotwire itself, TLS 1.3 with `X25519MLKEM768` only, on every connection it accepts or makes. Configure the certificate on the Kestrel endpoint (`Kestrel__Endpoints__Https__Certificate__Path` / `__KeyPath`, ECDSA P-384 recommended) so a renewed certificate reloads without a restart.
* **Production guard:** outside `Development`, startup refuses without `SslMode=VerifyFull` Postgres, `tls://` NATS, `https` webhooks and an HTTPS endpoint, with plain HTTP only on loopback. **PostgreSQL 18+** with `ssl_groups = 'X25519MLKEM768'` is required; managed Postgres without it is unsupported.
* **Proxies** must be TCP passthrough. Multinode routes by SNI hostname, and clients set `realtimeUrl` to the gateway hostname. See [ARCHITECTURE.md, "Deployment posture"](ARCHITECTURE.md).
* **Platform:** dotwire and `Dotwire.Host` need Linux with OpenSSL 3.5+ (the image is Ubuntu 26.04); macOS isn't supported and Windows is unverified, so run them in Docker there. `@dotwire/host` needs Node 24.8+. macOS's system `curl` can't connect; use a curl built on OpenSSL 3.5+.
* **Recommended hardening:** `Auth__MaxTokenLifetimeMinutes` of `15` or less, and dotwire's internal links (Postgres, NATS, node to node) inside WireGuard with a `PresharedKey`, which keeps them safe even if certificates are forged or both X25519 and ML-KEM fall. WireGuard without a preshared key doesn't help here.
* **Reference overlays** (optional tooling, local ECDSA P-384 CA from `tls/certs.sh`):

  ```bash
  docker compose -f compose.yaml -f compose.tls.yaml up -d --build                       # single node on https://localhost:8443
  docker compose -f compose.multinode.yaml -f compose.multinode.tls.yaml up -d --build   # https://api.dotwire.localhost:8443 and https://rt.dotwire.localhost:8443
  ```

  The multinode overlay adds SNI routing (`haproxy.tls.cfg`), per-role node certificates, NATS route TLS and a replica connected with `verify-full`.

Upgrading from 0.6.0 is a full cutover with downtime; follow [UPGRADING.md](UPGRADING.md), v0.7.0.

## Recommended settings by scenario

Pick the row that matches your expected traffic; no benchmarking is needed. Defaults suit most deployments, so change only what your row says. Values marked *untested* are guidance, not benchmark results. Every key is listed in [`.env.example`](.env.example).

| Scenario | Set | Leave at default |
|---|---|---|
| **Local development, or most apps (up to about 100 concurrent REST clients, up to a few thousand messages/s)** | `Dotwire__Role=All`. Nothing else. The v0.4.1 benchmark reached ~7.5k msg/s with 0 messages lost before batching existed. | Auth batching and cache off, rate limits on. |
| **Production, single node** | `Cors__AllowedOrigins__0`, the real `AllowedHosts`, and dotwire's own TLS: the Kestrel endpoint certificate, `SslMode=VerifyFull` to PostgreSQL 18+, `tls://` NATS (see [TLS and post-quantum](#tls-and-post-quantum)). `Auth__MaxTokenLifetimeMinutes` of `15` or less. `Dotwire__DisableDebugLogging=true`. | Auth batching and cache off. |
| **About 100 to 1,000 concurrent REST clients** | `Dotwire__AuthBatching__Enabled=true`. The read pool in compose (`Maximum Pool Size=100`) is enough. | `MaxInFlight=2` and `MaxBatchSize=512`. Raise `MaxInFlight` to 8 to 16 only if the database is on another network (*untested*). |
| **1,000+ concurrent REST clients** | Batching on, plus a larger `Maximum Pool Size` on `PostgresRead` (e.g. `200`, *untested*) with Postgres `max_connections` above all pools combined. | The cache, unless you accept delayed revocation (next row). |
| **High traffic (tuned)** | `Dotwire__AuthBatching__Enabled=true`, in `.env` or the service environment. Nothing else. It is the same key as the 100 to 1,000 REST clients row, recommended here because batching now also covers hub sends, Subscribe and the SSE connect. The bundled compose files pass it through on every dotwire service, on single node and multinode, with or without the TLS overlays. It batches authorization lookups for REST room routes, hub sends, hub Subscribe and the SSE connect. The guarantee is unchanged: every send still reads the database, nothing is cached, and revocation is as immediate as with the default. Cost (*untested*): at light load, a check that arrives while two lookups are already running waits for one of them, so its latency can rise by up to one query round trip. Memory is unchanged apart from the batcher's small queues. | Rate limits, logging, GC settings, the auth cache and key sizes. |
| **Read-heavy, can accept delayed revocation** | `Dotwire__AuthCacheSeconds` of `1` to `5`. A revoked user can keep REST access for up to that many seconds if a broadcast is lost. The node's NATS user must be allowed to subscribe to `room.*.ephemeral.revoked`. | Off unless you accept that window. |
| **Load testing** | Raise `Dotwire__RateLimits__Send__PermitLimit` (and `TokensPerPeriod`) so the per-user limit is not what you measure. `Dotwire__DisableAllLogging=true` for peak numbers only. | Production runs keep rate limits on. |
| **Beyond one node (sustained above ~7k messages/s, or ~100k+ connections)** | `Dotwire__Role=Gateway` on socket nodes, `Api` on REST/admin nodes, each role on its own hostname behind a TCP-passthrough proxy that routes by SNI; clients set `realtimeUrl` to the gateway hostname. `Auth__TicketSecret` (`openssl rand -base64 32`) is required on every gateway, with the same value on all of them. Gateways hold no migrator credentials, run one read-pool query per hub send, and need outbound access to the webhook URLs. Point the read pool at the primary or a synchronous replica if demotions must apply at once. | Batching and cache stay per-node and off unless needed; the cache runs on `All` and `Api` nodes only. |
| **Durable on disk before every ack** | `Nats__GroupCommit__Enabled=true`, with NATS 2.15.3 or later and `jetstream { sync_interval: always }` in the NATS config. The same value on every node. See "Performance notes." | NATS batch limits (at least 256 messages per batch). |
| **Compliance-strict** | `Dotwire__Retention__MessagesDays` (manage it here or through the admin API, not both). `Dotwire__Encryption__AllowLegacyEnvelopes=false` on new installs, or once no legacy rows remain. Archive `audit_checkpoints` off the database. | `RateLimits__Enabled=true`, auth cache off, encryption keys per [COMPLIANCE.md](COMPLIANCE.md). |
| **Compliance: write-once or minimum keep** | `Dotwire__Compliance__AllowChanges=false` (redaction and erasure never change a message) and/or `Dotwire__Compliance__MinimumKeepDays` set to the period your counsel confirms. Placing a hold pauses retention, so set retention with holds in mind. | Erasure mode `anonymize` (the default) and the other keys in "Compliance settings" below. |
| **Long-lived history, disk-bound** | `Dotwire__Compression__AfterDays=7`. Compresses chunks older than 7 days. It is opt-in and needs TimescaleDB 2.11 or later with the Timescale License (the `timescale/timescaledb` image). Apache-only builds, such as Azure Database for PostgreSQL, log a warning and stay uncompressed. Expect heavy I/O on the first policy run, which compresses the whole eligible backlog. `AfterDays * 24` must exceed `Nats:RoomsMaxAgeHours` (48 by default, so at least 3 days), or startup fails. Set `Dotwire__Retention__MessagesDays` too if history needs a bound. | Compression off (the default). Setting `0` only stops compressing new chunks; decompress old ones by hand. |
| **Agents / harnesses** | `Dotwire__Sse__Enabled=true` (default). Raise `Dotwire__Sse__BufferSize` if consumers get disconnected as laggards. | `MaxReplayRows` and `ReplayPageSize`. |
| **Moderation through webhooks** | `Dotwire__Webhooks__Secret` (base64 of at least 32 random bytes: `openssl rand -base64 32`), `https` URLs, `Presend__FailPolicy=Closed` if unmoderated content is unacceptable, `Open` if availability matters more. Size `Presend__TimeoutMs` to your endpoint's p99. | `PostSend__QueueCapacity` and `MaxAttempts`. |

### Compliance settings

Every compliance key, with its default. Out-of-range values fail startup. Effective values are logged once at startup. They set technical behavior only; whether they meet your obligations is for you and your counsel to decide. See [COMPLIANCE.md](COMPLIANCE.md) and [docs/compliance-presets.md](docs/compliance-presets.md).

| Key | Default | Range | What it does |
|---|---|---|---|
| `Dotwire__Compliance__AllowChanges` | `true` | bool | `false` makes redaction and erasure write-once: they never alter or remove a message. Retention and emergency deletion still remove data. |
| `Dotwire__Compliance__MinimumKeepDays` | `0` | `0..36500` | Messages younger than this cannot be redacted, re-attributed or erased. Startup fails if `Dotwire__Retention__MessagesDays` is above `0` and below this value. |
| `Dotwire__Compliance__Erasure__Mode` | `anonymize` | `anonymize`, `delete` | Mode used when an erase request omits `mode`. `anonymize` re-attributes messages to `dotwire:erased`; `delete` removes them. |
| `Dotwire__Compliance__Erasure__RecheckMinutes` | `60` | `1..1440` | How often the erasure worker re-checks open erasures, besides its wake-ups on request and hold release. |
| `Dotwire__Compliance__HoldRetentionWaitSeconds` | `30` | `0..600` | How long placing a hold waits for a running retention job to stop. The hold is placed even when the wait times out. |
| `Dotwire__AccessLog__Enabled` | `false` | bool | Records each member's live windows (hub or SSE, open to close) and each history page served, ids only, queryable by auditors at `GET /audit/access`. Refuses an open or a history read it cannot record. Needs `Nats__Enabled=true` and `Auth__MaxTokenLifetimeMinutes` above `0`, and must be the same on every node. See ARCHITECTURE.md, "Access log." |
| `Dotwire__AccessLog__RetentionDays` | `0` | `0..36500` | Days to keep access-log rows; `0` keeps them indefinitely. When above `0`, must be at least `Dotwire__Compliance__MinimumKeepDays`. Applies whether or not logging is enabled. Legal holds pause it. |
| `Dotwire__Webhooks__Erasure__Url` | unset | `https` or loopback | Enables erasure notices. Unset publishes nothing. `Dotwire__Webhooks__AllowInsecureUrls` applies as for other webhooks. |
| `Dotwire__Webhooks__Erasure__TimeoutMs` | `2000` | integer | Timeout for one erasure-notice POST. The consumer's ack wait is the larger of 30 s and twice this value. |
| `Nats__ErasureNoticesStream` | `ERASURES` | name | JetStream stream for erasure notices. Keep the default. |
| `Nats__ErasureNoticesSubject` | `dotwire.erasures` | subject | Subject for erasure notices. Keep the default. |
| `Nats__ErasureNoticesConsumer` | `erasure-notifier` | name | Durable pull consumer that delivers notices. Keep the default. |
| `Nats__ErasureNoticesMaxAgeHours` | `168` | hours | A notice not delivered within this time expires, and JetStream drops it without telling anyone. Alert on `dotwire.webhook.erasure.failed`. |

Keep these at their defaults in every scenario: `Nats__RoomsSubjectFilter`, NATS stream, subject and consumer names, `Dotwire__Encryption__Keys`, the `AllowInsecure*` switches and the `nofile`, GC and socket-backlog settings.

## Performance notes

* **Group commit is opt-in.** `Nats__GroupCommit__Enabled` (default `false`) sends concurrent message-send and access-log publishes to JetStream as one atomic batch, which NATS flushes to disk once. It helps only when NATS runs with `jetstream { sync_interval: always }`, which makes NATS flush every write to disk before it acknowledges; without group commit, that caps a stream at the disk's fsync rate. A lone message is published as before, and audit events and erasure notices are never batched. It needs NATS 2.15.3 or later; on an older server dotwire refuses to start. Set the same value on every node; a mismatch falls back to single publishes and logs a warning once, so alert on `outcome=fallback` of the `dotwire.jetstream.batch.size` metric to catch it later. Leave NATS's batch limits at their defaults (at least 256 messages per batch). Behaviour changes while it is on: while NATS is unreachable a send fails with `stream_unavailable` within about two NATS request timeouts (5 s each) instead of waiting, a duplicate `Idempotency-Key` sends that batch's keyed messages singly, and with the access log on, one duplicate access event sends its whole batch singly. Nothing has been measured on real hardware yet.
* **A node refuses sends it cannot publish in time.** When its oldest unacknowledged JetStream publish is older than `Nats__Publish__LatencyTargetMs` (default `1000`, `0` disables), the node refuses a send with `stream_unavailable` (HTTP 503, `Retry-After: 1`). A refused send was never sent to NATS, so retrying it cannot duplicate it. Retry a `stream_unavailable` send with the same `Idempotency-Key`, because one that timed out inside NATS may have been stored.
* **Auth batching is opt-in.** `Dotwire__AuthBatching__Enabled` (default `false`) groups concurrent room-authorization lookups (REST room routes, hub sends, the hub Subscribe checks and the SSE re-check) into one query, with at most `Dotwire__AuthBatching__MaxInFlight` (default `2`) queries in flight per node. Requests are grouped only when they have to wait for a free slot, so a small limit batches more and a large limit rarely batches at all. A local test showed no difference at light load and clear gains at 128 to 1024 concurrent requests (about +44%, +63% and +38% throughput with a limit of 16). Turn it on from about 100 concurrent REST clients upward (see "Recommended settings by scenario"). Raise `MaxInFlight` (8 to 16, untested guidance) if lookups are slow, for example a database on another network.
* **Kestrel inline scheduling is opt-in.** `Dotwire__Kestrel__PreferInlineScheduling` (default `false`) makes Kestrel run socket continuations on its I/O threads instead of the thread pool. Application code then runs on the I/O threads, so one slow handler stalls every other connection on that thread. It is not part of the tuned profile. Leave it off unless you have measured a gain on your own workload.
* **Logging costs CPU under load.** `Dotwire__DisableDebugLogging=true` drops Trace, Debug and Information logs; `Dotwire__DisableAllLogging=true` turns all logging off. ASP.NET Core's own categories default to `Warning` (set `Logging__LogLevel__Microsoft.AspNetCore` to change that), and the per-request log line is never written, because it would carry the `access_token` query value.

## Metrics

dotwire pushes OpenTelemetry metrics over OTLP. Metrics are on by default. Traces are opt-in (see "Tracing"). Logs are not exported. No room, message, user or sender id, no subject, no SQL text and no message content is ever exported as a metric or tag.

* **Turn off:** `Dotwire__DisableMetrics=true`. With it set, no meter provider is registered and the JetStream poller does not run.
* **Exporter:** the standard OTel variables apply: `OTEL_EXPORTER_OTLP_ENDPOINT` (default `http://localhost:4317`), `OTEL_EXPORTER_OTLP_PROTOCOL`, `OTEL_EXPORTER_OTLP_HEADERS`, `OTEL_METRIC_EXPORT_INTERVAL`, `OTEL_SERVICE_NAME` and `OTEL_RESOURCE_ATTRIBUTES`.
* **Compose:** inside a container, `localhost` is the container itself. `compose.yaml` and `compose.multinode.yaml` pass `OTEL_EXPORTER_OTLP_ENDPOINT` through with the default, so set it to your collector's address.
* **Multi-node:** the JetStream gauges describe the cluster, not one node. Every `All` and `Api` node runs the poller and reports the same values, so take `max()` across nodes, never a sum. Each process is its own series (`service.instance.id`).

Instruments (meter `Dotwire`):

| Instrument | Kind | Unit | Tags | Recorded at |
|---|---|---|---|---|
| `dotwire.jetstream.consumer.pending` | ObservableGauge<long> | `{message}` | `stream`, `consumer` | poller snapshot: `NumPending + NumAckPending` |
| `dotwire.jetstream.consumer.oldest_pending.age` | ObservableGauge<double> | `s` | `stream`, `consumer` | poller snapshot; `0` when pending is 0 |
| `dotwire.jetstream.stream.bytes` | ObservableGauge<long> | `By` | `stream` | poller snapshot: `StreamState.Bytes` |
| `dotwire.jetstream.stream.messages` | ObservableGauge<long> | `{message}` | `stream` | poller snapshot: `StreamState.Messages` |
| `dotwire.jetstream.stream.max_bytes` | ObservableGauge<long> | `By` | `stream` | server `StreamConfig.MaxBytes`, only when > 0 (AUDIT, ACCESS) |
| `dotwire.jetstream.stream.max_age` | ObservableGauge<double> | `s` | `stream` | server `StreamConfig.MaxAge`, only when > 0 (ROOMS) |
| `dotwire.audit.writer.lock_held` | ObservableGauge<int> | `1` | none | `AuditWriterService`: 1 while the advisory lock is held, else 0 |
| `dotwire.audit.unavailable` | Counter<long> | `{response}` | none | `ApiResults.AuditUnavailable()` |
| `dotwire.access_log.unavailable` | Counter<long> | `{event}` | `event` (`opened`, `read`) | `AccessLogPublisher.RecordAsync` failures: a subscribe, SSE open or history page refused because its event could not be recorded |
| `dotwire.access_log.close_dropped` | Counter<long> | `{event}` | `reason` (`queue_full`, `publish_failed`) | `AccessLogPublisher` close pump: a `live.closed` that was not recorded. The window then ends at its token's `expires_at` |
| `dotwire.access_log.malformed` | Counter<long> | `{event}` | none | `AccessLogWriterService`: a stream message that failed to parse or validate. It is counted and acked, not stored |
| `dotwire.rejections` | Counter<long> | `{rejection}` | `transport` (`hub`, `rest`, `sse`), `reason` (`rate_limited`, `too_many_connections`, `busy`, `overloaded`, `token_connect_refused`, `ticket_invalid`, `ticket_expired`, `ticket_replayed`, `ticket_store_full`), `operation` (`connect`, `subscribe`, `unsubscribe`, `send`, `inject`, `audit_verify`) | sites that bypass the rate-limit middleware: `RoomHub.OnConnectedAsync`, `RoomHub.Send`, `MessageSend` and admin injection (`overloaded`: the publish gate refused a send before anything reached NATS), `HubRateLimitFilter.InvokeMethodAsync`, `SendRateLimitFilter` (REST send when `HubSend:Enabled=true`), the SSE connection cap in `Events`, the full-verify gate in `Audit`, and the hub and SSE connect authentication (`token_connect_refused` and the `ticket_*` reasons). The `ticket_*` refusals also write at most one Warning a minute with a count per reason; `ticket_invalid` on multinode usually means `Auth__TicketSecret` differs between gateways |
| `dotwire.messages.undecryptable` | Counter<long> | `{message}` | `surface` (`history`, `sse_replay`, `dsar_export`) | A stored message whose encryption key id is not configured, returned as a placeholder (`content: null`, `undecryptable: true`) instead of its content. Above zero means a key that still protects stored messages is missing |
| `dotwire.auth.connects` | Counter<long> | `{connection}` | `transport` (`hub`, `sse`), `credential` (`ticket`, `token`) | JWT bearer events: a hub or SSE connect that authenticated with a connect ticket, or with a raw access token that validated while `Auth:AllowTokenConnects=true`. When `token` stays at 0, the switch can be turned off |
| `dotwire.sse.active_connections` | ObservableGauge<long> | `{connection}` | none | `RoomInterestManager`: sum of `_sseChannels` per-room counts |
| `dotwire.webhook.presend.results` | Counter<long> | `{call}` | `outcome` (`allowed`, `allowed_with_rewrite`, `rejected`, `unavailable`, `failed_open`) | `PresendWebhookClient.EvaluateAsync` / `Unavailable` |
| `dotwire.webhook.postsend.dropped` | Counter<long> | `{event}` | `reason` (`queue_bytes`, `queue_full`, `max_attempts`) | `PostSendWebhookService` |
| `dotwire.webhook.erasure.failed` | Counter<long> | `{attempt}` | none | `ErasureNotifierService`: each erasure-notice delivery attempt that fails (non-2xx, timeout or transport error). The notice is retried, but one that expires first is never delivered |
| `dotwire.message.send.duration` | Histogram<double> | `s` | `transport` (`hub`, `rest`), `outcome` (`accepted`, `rejected`, `unavailable`) | `MessageSend.SendAsync`: validation, presend, encrypt, JetStream ack and live republish. Admin injection is not included |
| `dotwire.jetstream.publish.duration` | Histogram<double> | `s` | `outcome` (`ok`, `error`) | `MessagePublisher`: the JetStream publish and ack only, for member sends and admin injection. With group commit on, it includes the wait for the batch in flight |
| `dotwire.fanout.lag` | Histogram<double> | `s` | none | `RoomInterestManager`: message timestamp (set by the sending node before the publish) to local fanout. Includes clock skew between nodes |
| `dotwire.fanout.dropped` | Counter<long> | `{event}` | `transport` (`hub`, `sse`), `reason` (`slow_consumer`, `ephemeral_shed`) | `RoomInterestManager`: `slow_consumer` is an event that found the client's buffer full, which disconnects that client; `ephemeral_shed` is a typing/presence event skipped because the buffer was half full |
| `dotwire.auth.cache.lookups` | Counter<long> | `{lookup}` | `result` (`hit`, `miss`) | `RoomAccessFilter`, only when `Dotwire__AuthCacheSeconds` > 0 |
| `dotwire.auth.lookup.duration` | Histogram<double> | `s` | `path` (`direct`, `batched`) | `RoomAccessFilter`: membership lookups that missed the cache |
| `dotwire.auth.batch.size` | Histogram<int> | `{lookup}` | none | `AccessLookupBatcher`, only when `Dotwire__AuthBatching__Enabled=true` |
| `dotwire.jetstream.publish.in_flight` | ObservableGauge<long> | `{publish}` | `stream` | `JetStreamGroupCommitter`: publishes sent and not yet acknowledged. Only present when `Nats__Publish__LatencyTargetMs` > 0 (the gate is on) |
| `dotwire.jetstream.batch.size` | Histogram<int> | `{message}` | `stream` (`rooms`, `access_log`), `outcome` (`committed`, `fallback`, `error`) | `JetStreamGroupCommitter`, only when `Nats__GroupCommit__Enabled=true` |

Built-in meters are exported too: ASP.NET Core (`Microsoft.AspNetCore.Hosting`, Kestrel, SignalR connections, rate limiting, which includes `aspnetcore.rate_limiting.requests` for middleware rejections), `System.Net.Http`, `System.Runtime`, `Npgsql` and `NATS.Net`. Third-party tags are scrubbed by views: `NATS.Net` `messaging.client.*` is dropped (it carries subjects), `nats.client.*` has no tags, and `db.client.*` keeps only `db.client.connection.state`, `db.client.connection.pool.name`, `db.operation.name` and `error.type`. The pool name is `read` or `write`: both data sources are given a fixed name, because without one Npgsql fills that tag with connection-string fragments.

A JetStream gauge that disappears means the poller is failing or NATS is unreachable. Alert on its absence. The ACCESS stream and `access-writer` gauges are reported only when `Dotwire__AccessLog__Enabled=true`, so their absence alerts only then.

In Prometheus (via OTLP) names become snake case with unit suffixes: `dotwire.rejections` is `dotwire_rejections_total`, `dotwire.jetstream.consumer.oldest_pending.age` is `dotwire_jetstream_consumer_oldest_pending_age_seconds`, and `dotwire.audit.writer.lock_held` is `dotwire_audit_writer_lock_held_ratio`. `service.name` and `service.instance.id` become the `service_name` and `service_instance_id` labels; the node role is on `target_info` as `dotwire_node_role`.

### Local dashboard (Grafana)

`compose.observability.yaml` adds a single `grafana/otel-lgtm` container (OTel Collector, Prometheus, Tempo, Loki and Grafana) with a provisioned **dotwire** dashboard: health stats with the thresholds below, traffic and latency by route, connections, send duration, JetStream ack time, fanout lag and drops, rejections and webhooks, JetStream lag, database (per pool) and .NET runtime, auth lookups, and recent traces.

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://lgtm:4317 Dotwire__EnableTracing=true \
  docker compose -f compose.yaml -f compose.observability.yaml up -d
```

Open http://localhost:3000 and go to Dashboards → dotwire. The same overlay works with `compose.multinode.yaml`; every node reports to it.

* **Dev and demo use.** Grafana runs with anonymous admin access, so the overlay publishes it on `127.0.0.1` only and keeps the OTLP ports internal. Data lives in the `lgtmdata` volume. For production, point `OTEL_EXPORTER_OTLP_ENDPOINT` at your own collector and import `observability/grafana/dotwire.json` into your Grafana; it expects Prometheus and Tempo data sources with uids `prometheus` and `tempo`.
* **Editing the dashboard:** Grafana in this image loads `observability/grafana/dotwire.json` at startup only, so run `docker compose -f compose.yaml -f compose.observability.yaml restart lgtm` after changing it. Data survives the restart.
* **Empty panels are normal** until something happens: webhook panels stay empty without webhooks configured, and `dotwire_rejections_total` appears on the first hub or SSE rejection.

### Suggested alert thresholds

Each limit is emitted as its own gauge, so these are ratios. The thresholds are starting points.

| Signal | Warn | Critical |
|---|---|---|
| ROOMS `oldest_pending.age / max_age` (take `max()` across nodes) | > 0.25 | > 0.5 |
| AUDIT `stream.bytes / max_bytes` | > 0.5 | > 0.8 |
| `sum(audit.writer.lock_held)` across nodes | | == 0 for 5 min (no audit writer) |
| `rate(audit.unavailable)` | | > 0 |
| ACCESS `stream.bytes / max_bytes` (access log enabled) | > 0.5 | > 0.8 |
| ACCESS `access-writer` `oldest_pending.age` (writer stalled; a full stream follows) | > 300 s | > 3600 s |
| `rate(access_log.unavailable)` (members are being refused) | | > 0 |
| `rate(access_log.close_dropped)` (windows fall back to `expires_at`) | > 0 | |
| `rate(webhook.presend.results{outcome=unavailable or failed_open})` | > 0 for 5 min | |
| `rate(webhook.postsend.dropped)` | > 0 | |
| JetStream gauges absent | | 5 min (poller failing or NATS unreachable) |
| `rate(webhook.erasure.failed)` | > 0 for 5 min | > 0 for 1 h. An unacknowledged notice expires after `Nats__ErasureNoticesMaxAgeHours` (168 h by default), so sustained failure needs action before then |
| Rejections (`dotwire.rejections`, `aspnetcore.rate_limiting.requests`) | deployment-specific, no default | |

## Tracing

Traces are off by default. `Dotwire__EnableTracing=true` turns them on, independently of `Dotwire__DisableMetrics`. Spans go to the same OTLP endpoint as metrics.

* **Spans:** ASP.NET Core server requests (named by route template, e.g. `GET /rooms/{roomId}/participants`), SignalR hub invocations (`Dotwire.Realtime.RoomHub/Send`), outbound HTTP (webhooks) and Npgsql commands. NATS spans are not exported: their names carry subjects, and enabling them would inject trace headers into stored JetStream messages.
* **Scrubbing:** `TraceScrubber` runs before the exporter and keeps only these tags: `http.request.method`, `http.response.status_code`, `http.route`, `url.scheme`, `network.protocol.version`, `server.address`, `server.port`, `error.type`, `rpc.system`, `rpc.service`, `rpc.method`, `db.system.name`, `db.operation.name`, `db.response.status_code`. URL paths and queries (including `access_token`), SQL text, client addresses, user agents and connection-string fragments are removed. Status descriptions and incoming `tracestate` are cleared.
* **Exception events:** span events cannot be stripped, and a failed query's exception message can contain parameter values. A span with any tagged event (in practice, a recorded exception) is not exported. The parent request span still carries `error.type` and the status code.
* **Sampling:** the default is parent-based always-on, so an incoming `traceparent` decides. Set the standard `OTEL_TRACES_SAMPLER` and `OTEL_TRACES_SAMPLER_ARG` (e.g. `parentbased_traceidratio` and `0.1`) to sample less under load.

## Contributors

Thanks to everyone who has contributed to dotwire. Starter templates are open for contribution; see [CONTRIBUTING.md](CONTRIBUTING.md).

* [@pasztor-mark](https://github.com/pasztor-mark) (maintainer)

## License

Licensed under the [Apache License, Version 2.0](LICENSE).

[![As seen on Open Source Alternatives](https://www.opensourcealternatives.to/badge-osa.svg)](https://www.opensourcealternatives.to)
