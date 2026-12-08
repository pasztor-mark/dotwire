# dotwire — Compliance Posture

## Ready, not certified

dotwire is **compliance-ready** software. It is not, and cannot be, "SOC 2 compliant," "ISO
27001 certified," or "HIPAA compliant" on its own — certifications and attestations attach to
a **deployment** and the organization running it, not to a piece of open-source software.
Nobody audits a GitHub repository; auditors audit an operator's people, processes, and running
systems. dotwire's job is to make that audit easier by shipping the technical controls a host
needs and being honest about which controls it cannot provide.

This document exists to make that split explicit: it maps dotwire's built-in technical
controls to clauses in common frameworks (SOC 2, ISO 27001 Annex A, HIPAA technical
safeguards, GDPR, CCPA, PIPL, FADP, LGPD) and states plainly what remains the host's responsibility in every case.
Nothing in this document, and no other dotwire document, should be read as a claim that
dotwire itself is compliant or certified — where certification requires a control dotwire
cannot supply (a signed BAA, a security awareness training program, a documented change
management process), this document says so and hands the obligation to the host.

## Technical controls inventory

dotwire ships the following technical controls out of the box. Each is described in full in
the doc section linked.

- **At-rest encryption (AES-256-GCM, both stores).** Message content is encrypted
  before it is published to JetStream, so neither the NATS file store nor Postgres ever holds
  plaintext content at rest. See ARCHITECTURE.md, "Encryption at rest & data lifecycle."
- **TLS in transit (post-quantum hybrid).** dotwire terminates client TLS itself (Kestrel, from
  PEM files), and every TLS connection it accepts or makes, to clients, Postgres, NATS and webhook
  receivers, uses TLS 1.3 with the hybrid `X25519MLKEM768` key exchange only; peers without it are
  refused. Outside `Development`, startup refuses unless Postgres connections use
  `SslMode=VerifyFull`, every NATS URL is `tls://`, webhook URLs are `https`, and dotwire has an
  HTTPS endpoint with plain HTTP bound to loopback only. Postgres GSSAPI (Kerberos) session encryption is always
  disabled, so it can't take the place of TLS. Certificates, their CA and their renewal
  remain a host deployment concern (see "Shared responsibility matrix" below). The bundled
  `compose.yaml` and `compose.multinode.yaml` run in `Development`, plain HTTP on loopback, for
  local use only; `compose.tls.yaml` and `compose.multinode.tls.yaml` are reference TLS
  topologies. See ARCHITECTURE.md, "Deployment posture," and "Post-quantum posture" below.
- **Hash-chained, append-only audit log, with logged audit access and a verify endpoint.** A
  single durable consumer computes `hash = SHA-256(prev_hash ‖ canonical_event)` over every
  audit event and batch-inserts the results into an append-only Postgres table; UPDATE/DELETE
  are revoked at the database level and backed by a guard trigger. Daily checkpoints anchor
  the chain, and `GET /audit/verify` (auditor role) walks the chain from the most recent
  checkpoint at or before the requested range — rather than from genesis every time — and
  reports whether it verifies intact. Reading the audit log itself emits an audit event, so
  audit access is self-documenting. **Every admin mutation now emits an audit event** — role
  changes, membership grants/revocations, redaction, message injection, and retention changes
  all leave an ids-only trail, not just the message-lifecycle events the log originally
  covered. `audit_log.prev_hash` is unique and checkpoints are validated on insert and again
  by `/audit/verify`. The JetStream AUDIT stream only queues events until they are chained into
  Postgres: written events are removed, and a full queue (`Nats:AuditMaxBytes`) fails audited
  calls closed instead of discarding events. See ARCHITECTURE.md, "Audit log."
- **Opt-in access log (off by default).** With `Dotwire:AccessLog:Enabled=true`, dotwire writes an
  append-only record, in its own table, of each live window a member opens (hub subscribe or SSE stream,
  with its close and reason) and each history page served, as ids only. `GET /audit/access` (auditor role)
  queries it, and each query is itself audited. An open or a history read that cannot be recorded is
  refused, never served unlogged. Whether to enable it is the host's decision, and the risk analysis should
  record it either way. See ARCHITECTURE.md, "Access log."
- **Role cross-check + membership authorization pipeline.** Every authenticated request
  verifies the JWT signature (SLH-DSA) and standard claims, then cross-checks the token's `dw:role`
  claim against the service-side `user_roles` table — the table is authoritative, not the
  claim — before checking room membership against `room_members` at connect time, and again on
  every send, REST or hub. See AUTH.md, "Authorization pipeline."
- **Redact/delete message API** (admin role). Physically removes a message's content from
  Postgres and deletes it from JetStream by stream sequence (secure erase), rather than a
  soft-delete flag. Redaction emits an audit event carrying ids only, so the hash chain
  survives every redaction intact. Redaction is checked: it answers `409` when a legal hold covers
  the message's room or sender, when the message is inside `Dotwire:Compliance:MinimumKeepDays`,
  or when `Dotwire:Compliance:AllowChanges` is `false`, and a refused redaction writes no audit
  event. An admin-only emergency-delete path (`reason` = `illegal_content` or `court_order`) is the
  only bypass; its audit event carries the reason code only. When the erasure-notice webhook is
  configured, each redaction publishes a notice once the stores are cleaned. See ARCHITECTURE.md, "Encryption at rest & data lifecycle"
  ("Redaction mechanics").
- **DSAR export endpoint** (admin role). For a given `sub`, exports that user's messages
  (decrypted), memberships, roles, references to their audit entries, and access-log rows where the user
  is the subject or the actor (empty unless the access log is on). See ARCHITECTURE.md,
  "Encryption at rest & data lifecycle" ("DSAR export mechanics"). A message whose key id is no
  longer configured appears as a placeholder (`content: null`, `undecryptable: true`) in the DSAR
  export, room history and SSE replay, and is counted in `dotwire.messages.undecryptable`, so no
  export drops a row silently.
- **Configurable retention (content and metadata), API and startup config.** Postgres history
  retention (Timescale chunk drops, `O(1)` per chunk) is host-configured and defaults to
  indefinite, settable either at startup (`Dotwire:Retention:MessagesDays`) or live via the
  admin API/SDK retention methods (`GET`/`PUT /admin/retention`) — manage it from one of the
  two, not both, per ARCHITECTURE.md's "Retention mechanics." Every retention change emits a
  `retention.set` audit event. While any legal hold is active, the retention jobs for messages and the access log are
  paused (`GET /admin/retention` reports `paused`), and a non-zero retention below
  `MinimumKeepDays` is refused with `409 minimum_keep`. JetStream stream retention (`MaxAge`) defaults to roughly 48
  hours, since it only needs to cover batch-writer lag and reconnect gap-fill, not serve as
  long-term storage. Retention policy applies to metadata too — who messaged whom and when
  live in plaintext columns, and a retention policy that only touched encrypted content would
  not actually be a retention policy. Retention and redaction also apply to compressed history
  (opt-in `Dotwire:Compression:AfterDays`; see "Accepted limitations"). See ARCHITECTURE.md,
  "Encryption at rest & data lifecycle."
- **Account erasure (anonymize or delete).** `POST /admin/users/{userId}/erase` revokes the user's
  memberships and role at once, exactly as role deletion does. A background worker then either
  re-attributes the user's messages to the reserved sender id `dotwire:erased` (`anonymize`, the
  default) or deletes them (`delete`). The mode can be set per request and is final for that
  erasure. Messages that a legal hold or keep period protects are left in place, and the erasure
  finishes by itself once they become eligible. JetStream copies inside `Nats:RoomsMaxAgeHours` are
  deleted too. The request and its completion each emit an ids-only audit event, and
  `GET /admin/erasures/{id}` reports status computed from the stores. Anonymization is not the same
  as anonymity in small rooms; see "Accepted limitations." See ARCHITECTURE.md, "Encryption at rest
  & data lifecycle."
- **Legal hold.** An admin places a hold on a room or a user (`POST /admin/holds`, with an opaque
  `matterRef`). While it is active, redaction and erasure of held data answer `409 legal_hold`, and
  retention is paused. Only the audited emergency-delete path bypasses a hold. Placing and releasing a
  hold each emit an ids-only audit event, and `matterRef` never enters the audit log.
- **Erasure notices (durable webhook).** When `Dotwire:Webhooks:Erasure:Url` is set, every redaction
  and every erasure pass sends a sealed (AES-256-GCM) `ErasureNotice` that lists the exact `(roomId, seq)` pairs
  affected. Notices go through a durable JetStream work queue, so delivery is at-least-once and
  receivers must deduplicate. Notices carry ids only. Each failed delivery attempt is logged and
  counted as `dotwire.webhook.erasure.failed`.
- **Compliance settings (config-only).** `Dotwire:Compliance:AllowChanges`,
  `Dotwire:Compliance:MinimumKeepDays` and `Dotwire:Compliance:Erasure:Mode` are set per deployment in
  configuration and validated at startup. No API can change them, so a stolen admin token cannot
  weaken them. `GET /admin/compliance` reads them. dotwire ships no regime presets in code; the
  suggested settings per regime live in `docs/compliance-presets.md`. The access-log keys
  (`Dotwire:AccessLog:Enabled`, `Dotwire:AccessLog:RetentionDays`) are config-only in the same way.
- **Key rotation (both key systems).** dotwire's AES-256-GCM at-rest encryption keys rotate by
  introducing a new key id for new messages while old keys are retained to decrypt old
  messages — no mass re-encryption. The host's SLH-DSA JWT signing keys rotate independently,
  by adding a new `kid` to the inline `Auth:Keys` configuration on every node; there is no JWKS
  endpoint to fetch keys from. See AUTH.md, "The two key systems (do not confuse them)" and "Key
  exchange & rotation."
- **Operational metrics without identifiers.** dotwire exports OpenTelemetry metrics over OTLP, on by
  default; `Dotwire__DisableMetrics=true` turns them off. Metrics carry no room, message, user or
  sender ids, no subjects, no SQL text and no content. Third-party meter tags are dropped or
  allowlisted by OpenTelemetry views. Traces are off by default (`Dotwire__EnableTracing=true` turns
  them on). When on, an allowlist processor keeps only method, route template, status, error type,
  RPC and database-operation tags, and drops spans that carry exception events. See ARCHITECTURE.md,
  "Observability," and README, "Metrics" and "Tracing."

## Post-quantum posture

Since v0.7.0 dotwire assumes that RSA is broken and treats elliptic curves the same way, treats
lattice schemes (ML-KEM, ML-DSA) as unproven, and trusts only SHA-2 and AES. This follows the
2026-12-02 joint statement by ONCD, NSA and CISA urging a fast move away from cryptography that
recent advances affect. Whether this posture satisfies a given framework's "state of the art"
requirement is our reading; confirm it with counsel.

| Primitive | Used for | Rests on |
|---|---|---|
| SLH-DSA-SHA2-256s (or -128s) | Host token signatures (AUTH.md) | SHA-2 |
| AES-256-GCM, HKDF-SHA256 | Content at rest, webhook envelopes, presend verdicts and connect tickets | AES and SHA-2 |
| SHA-256 hash chain | Audit log integrity | SHA-2 |
| TLS 1.3, `X25519MLKEM768` | Every connection dotwire accepts or makes | X25519 *and* ML-KEM-768 (an attacker must break both) |
| TLS certificates (ECDSA P-384 recommended) | Server identity on every TLS connection | Elliptic curves: see the first residual risk |

**Residual risks.**

- **Forged TLS certificates (a real risk under this threat model, not a theoretical one).**
  Certificates are ECDSA or RSA signatures, so an attacker on the network path who can forge one
  can impersonate any TLS server; the hybrid key exchange doesn't stop that.
  - Still holds: tokens can't be forged (SLH-DSA), webhook bodies and presend verdicts stay
    sealed, message content stays encrypted in NATS and Postgres, verification keys are inline
    (no key fetch to hijack), and the audit chain shows tampering.
  - Doesn't hold: bearer tokens can be stolen in transit and reused until they expire; presence,
    typing and other metadata are readable; Postgres and NATS passwords are readable.
  - Recommended: `Auth:MaxTokenLifetimeMinutes` of 15 or less (dotwire closes hub connections when
    their token expires), and dotwire's internal links (Postgres, NATS, node to node) inside
    **WireGuard with a `PresharedKey`**. The symmetric preshared key keeps those links confidential
    even if X25519 and ML-KEM both fall; WireGuard without a preshared key is plain Curve25519 and
    doesn't help.
- **The key exchange.** With elliptic curves assumed broken, `X25519MLKEM768` is only as strong as
  ML-KEM-768, which this posture treats as unproven. It is still the best option available: no
  hash-only key exchange exists.
- **Webhook replay within the timestamp window.** A captured postsend or erasure request can be
  replayed within 300 s, as before; receivers dedupe on `(roomId, seq)` and handle erasure
  notices idempotently. Presend verdicts can't be replayed, because each is bound to its request.
- **L7 edges with 128s keys.** A deployment that puts an L7 edge (such as Cloudflare) in front of
  dotwire with 128s keys lets that edge see plaintext; post-quantum TLS on the browser side is
  then the edge's responsibility.
- **Everything rests on SHA-2 and AES**, as the audit chain and at-rest encryption already did. A
  break in either would affect every control above.

## Control mappings

The tables below map framework requirements to the dotwire mechanism that satisfies them, and
name what stays the host's obligation. These mappings are a starting point for a host's own
auditor conversation, not a substitute for one — frameworks are satisfied by an organization's
full control environment, of which dotwire's technical controls are one input.

### SOC 2 (trust services criteria)

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| CC6.1 / CC6.6 — logical access controls | JWT signature/claims verification + role cross-check pipeline against `user_roles` and `room_members` (AUTH.md) | Manage who holds `admin`/`auditor` roles; issue and scope host-side JWTs correctly |
| CC6.7 — transmission and at-rest protection | TLS 1.3 with `X25519MLKEM768` only, terminated by dotwire, with `VerifyFull` Postgres and `tls://` NATS enforced outside Development; sealed webhook bodies; AES-256-GCM at-rest encryption (ARCHITECTURE.md) | Issue, custody and renew dotwire's, Postgres's and NATS's certificates; keep any proxy TCP passthrough; supply and custody the encryption key in production |
| CC7.2 / CC7.3 — system monitoring and incident detection | Hash-chained audit log, including self-logging of audit access (ARCHITECTURE.md); with `Dotwire:AccessLog:Enabled=true`, the access log of member windows and history reads, with self-logged queries (ARCHITECTURE.md, "Access log"); OpenTelemetry metrics for writer lag against the ROOMS max age, audit backlog against its cap, audit-writer presence, audit `503`s, and access-log `503`s and dropped closes (README, "Metrics") | Monitor the audit and access logs and the OTLP metrics operationally, alert on the README thresholds; define and run an incident response process |
| CC8.1 — change management | Compatibility rule (from v0.7.0): each release's migrations and NATS messages stay readable by the previous release, and every release's notes say whether rolling back is supported (UPGRADING.md) | Host owns change management for its deployment: release approval, testing, and rollout process for dotwire and its configuration |
| A1.2 — availability: redundancy and recovery infrastructure (our reading; confirm with counsel) | `GET /readyz` on every node returns `503` when the node cannot reach its Postgres pools or NATS, so a load balancer can route around it (ARCHITECTURE.md, "Realtime and node roles") | Run more than one node behind a balancer that checks `/readyz`; back up Postgres and JetStream; plan capacity |

### ISO 27001 Annex A (2022)

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| A.5.15 — access control | Role cross-check pipeline (`dw:role` vs. `user_roles`) + room membership check against `room_members` (AUTH.md) | Define the organizational access-control policy; grant/revoke roles and memberships correctly |
| A.8.10 — information deletion | Redact/delete message API, account erasure (`anonymize` or `delete`), legal holds that block erasure and pause retention, and configurable retention (content and metadata) (ARCHITECTURE.md) | Choose and enforce a retention policy and a hold procedure; record hold placement and release; invoke redaction, erasure and DSAR endpoints as part of an operational process |
| A.8.12 — data leakage prevention | AES-256-GCM at-rest encryption; audit events never contain message content, only ids | Prevent leakage in host-side systems (logs, backups, exports) outside dotwire's boundary |
| A.8.14 — redundancy of information processing facilities (our reading; confirm with counsel) | `GET /readyz` lets a load balancer take a node that cannot reach Postgres or NATS out of rotation | Run redundant nodes and redundant Postgres and NATS; check `/readyz` at the balancer |
| A.8.15 — logging | Hash-chained, append-only audit log of admin, auditor and compliance actions (ARCHITECTURE.md). With `Dotwire:AccessLog:Enabled=true`, an append-only access log of member live windows and history reads, ids only, queried through `GET /audit/access`. With the access log off (the default), member reads and live deliveries are not logged | Ship/retain logs per organizational policy; enable the access log or record in the risk analysis why it is off; review the audit and access logs periodically |
| A.8.24 — use of cryptography | Both key systems: AES-256-GCM at-rest encryption keys and SLH-DSA JWT signing keys (AUTH.md, "The two key systems"); AES-256-GCM webhook envelopes from a shared secret; TLS key exchange limited to `X25519MLKEM768` (this document, "Post-quantum posture") | Custody and rotate the encryption key, the JWT private key, the webhook secret and the TLS certificates; document key management procedures |
| A.8.32 — change management | Compatibility rule (from v0.7.0): migrations and NATS messages stay readable by the previous release; rollback support stated per release (UPGRADING.md) | Approve, test and roll out each upgrade; keep the previous version ready for rollback |

**Operator note (CC6.1, CC6.6 and A.5.15):** the mappings above describe the default configuration,
with the REST auth cache off. Enabling `Dotwire:AuthCacheSeconds` widens the REST revocation window to
that many seconds (at most 60) per node, so that choice is the operator's to make and record in access-control
policy. Keep the value as low as load allows.

### HIPAA technical safeguards (§164.312)

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| §164.312(a) — access control | Role cross-check + membership authorization pipeline (AUTH.md) | Assign unique user identities on the host side; manage emergency access procedures |
| §164.312(b) — audit controls | **Covered when `Dotwire:AccessLog:Enabled=true`**, subject to the access-log limitations under "Accepted limitations" (our reading; confirm with counsel). The hash-chained audit log (ARCHITECTURE.md) records admin, auditor and compliance actions. The access log records each member's live windows (who, which room, via hub or SSE, when opened and closed, and why, or the upper bound if the close was lost) and each history page served (who, which room, seq range, count, when), queryable through `GET /audit/access`. With the access log off (the default), member activity is not recorded anywhere | Enable the access log, review its output as part of an operational compliance program, and set `RetentionDays` per `docs/compliance-presets.md`; or record in the risk analysis why it is off, and record access to ePHI in chat by other means |
| §164.312(c)(1) — integrity | Hash chain (`hash = SHA-256(prev_hash ‖ canonical_event)`) with daily checkpoint anchors and a `GET /audit/verify` endpoint, enabling tamper detection via chain verification | Act on integrity-verification failures; archive `audit_checkpoints` rows to independent cold storage on a regular cadence so a verification anchor survives even if the live database is compromised, and retain checkpoint verification records |
| §164.312(e) — transmission security | TLS 1.3 with `X25519MLKEM768` only on every connection dotwire accepts or makes, enforced outside Development; sealed webhook bodies; AES-256-GCM at-rest encryption for content that traverses JetStream | Issue and renew certificates, keep proxies TCP passthrough, and run Postgres 18+ and NATS with the hybrid group for the deployment's network topology |
| *(not addressed by dotwire)* | — | Business Associate Agreement (BAA), and all administrative and physical safeguards, are entirely host obligations — dotwire is software, not a covered entity or business associate |

### GDPR

The article mappings below are our reading of each clause. Confirm them with counsel.

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| Art. 15 — right of access | DSAR export endpoint (decrypted messages, memberships, roles, audit references, and access-log rows where the user is the subject or the actor) | Authenticate and fulfill the data subject's request through the endpoint within the legal deadline |
| Art. 17 — right to erasure | Redaction and account erasure (`anonymize` or `delete`); legal holds and keep periods are respected, and an erasure that is blocked finishes automatically when they end; JetStream copies are deleted; the hash chain survives because audit events carry ids only, never content | Delete the identity in the host's user table; review identifying free text, which anonymization does not remove; choose `delete` for DMs and small rooms; decide and execute erasure for host-side copies dotwire has no visibility into |
| Art. 17(2) and Art. 19 — notification of recipients | Erasure-notice webhook: a sealed `ErasureNotice` per redaction and per erasure pass, listing the affected `(roomId, seq)` pairs, through a durable queue | Forward the notice to every recipient the host gave the data to; deduplicate, since delivery is at-least-once; apply the listed changes without re-deriving hold or keep rules |
| Art. 17(3) — exceptions to erasure | Legal hold blocks erasure of held data (our reading: Art. 17(3)(e), legal claims). The audit log and the access log keep the erased user's `sub` (our reading: Art. 17(3)(b) and (e), records kept for a legal obligation or legal claims) | Record which exceptions the host relies on and for which data; use an opaque `sub`, so the retained audit id identifies no one once the host deletes its identity row; use the emergency path only with a reason code and a documented basis |
| Art. 18, Art. 21 and Art. 22 — restriction, objection, automated decisions | *(no dotwire mechanism)* — dotwire makes no decisions about people and does no profiling | Operate restriction, objection and automated-decision processes in the host application; see "Host responsibilities" |
| Art. 20 — data portability | DSAR export as JSON (decrypted messages, memberships, roles, audit references, access-log rows) | Deliver the export to the data subject through the host's own channel |
| Art. 25 — data protection by design and by default | AES-256-GCM at-rest encryption on by default | Keep encryption enabled; document the design choice in the host's own DPIA/records |
| Art. 30 — records of processing activities | Hash-chained audit log as an input to the host's processing-activity records | Compile and maintain the actual Art. 30 record; the audit log is a source, not the record itself |
| Art. 32 — security of processing | AES-256-GCM at-rest encryption + post-quantum hybrid TLS in transit + hash-chain integrity + hash-based token signatures | Perform the host's own risk assessment and select organizational measures beyond dotwire's boundary |

### CCPA

Our reading of the California Consumer Privacy Act, as amended. Confirm it with counsel.

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| §1798.100 and §1798.110 — right to know | DSAR export endpoint | Verify the requester and respond through the host's process |
| §1798.105 — right to delete | Account erasure (`anonymize` or `delete`). The exceptions are legal holds and the audit trail: the audit ids and access-log ids are kept (our reading: §1798.105(d)) | Delete the identity in the host's user table; decide which §1798.105(d) exceptions apply and record them; review identifying free text |
| §1798.130 — response procedures and deadlines | *(no dotwire mechanism)* | Track request intake, identity verification and response deadlines in the host's process |

### PIPL

Our reading of the Personal Information Protection Law of the People's Republic of China. Confirm it with counsel.

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| Art. 45 — right to access and copy | DSAR export endpoint (JSON) | Verify the requester and respond through the host's process |
| Art. 47 — deletion | Account erasure. The retention-period carve-out is covered by keep periods and legal holds: data inside them is erased when they end (our reading) | Delete the identity in the host's user table; define retention periods and holds; respond within the host's deadlines |
| Art. 44, Art. 46 and Art. 48 — choice, correction, explanation of rules | *(no dotwire mechanism)* | Host obligations; dotwire does not track consent (see "What dotwire deliberately does not do") |

### FADP

Our reading of the Swiss Federal Act on Data Protection (revised law, in force since 1 September 2023)
and its Ordinance. Confirm it with counsel.

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| Art. 25 — right of access (30 days) | DSAR export endpoint (decrypted messages, memberships, roles, audit references, access-log rows where the user is the subject or the actor) | Verify the requester and answer within 30 days. The export is the data only. Also tell the person the purpose, the retention period, the recipients and the source, from the host's own records |
| Art. 28 — data portability | DSAR export as JSON | Deliver the export to the person through the host's own channel |
| Art. 32 and Art. 6(4) — deletion, destruction when no longer needed | Redaction and account erasure (`anonymize` or `delete`), configurable retention for content and metadata. Legal holds and keep periods are respected, and a blocked erasure finishes by itself when they end | Set a retention period, because the default is unlimited. Delete the identity in the host's user table; choose `delete` for DMs and small rooms; review identifying free text |
| Art. 32 — correction and objection | *(no dotwire mechanism)* — messages cannot be edited. An objection is applied through memberships, redaction or erasure | Decide on and apply corrections and objections in the host application (see "Host responsibilities") |
| Art. 7 — data protection by design and by default | AES-256-GCM at-rest encryption on by default; ids-only audit events | Choose a retention period and keep encryption on. Unlimited retention is dotwire's default and is not a by-default choice for a Swiss deployment; record the decision |
| Art. 8 — data security | AES-256-GCM at-rest encryption, post-quantum hybrid TLS terminated by dotwire, hash-chained audit log, role and membership pipeline | Perform the host's own risk assessment; issue and renew certificates; custody the keys |
| Ordinance on logging (our reading: needed when sensitive data is processed on a large scale or the risk is high, and measures alone do not protect it) | Opt-in access log of member live windows and history reads, with `RetentionDays` | Turn the access log on for such deployments and set `RetentionDays` to at least `365` (our reading of the one-year minimum). The log shares the database with the data it describes, so export it to separate storage if the Ordinance applies |
| Art. 24 — notification of a breach to the FDPIC | *(no dotwire mechanism)*. `GET /audit/verify` and the metrics help detect a breach | Run the incident process. Report a breach likely to cause high risk to the FDPIC as soon as possible, and inform the people affected where required |
| Art. 16 and Art. 17 — disclosure abroad | *(no dotwire mechanism)* — dotwire sends data only to the URLs the host configures (webhooks, the OTLP endpoint) | Check that each destination abroad has an adequate level of protection or a safeguard, and record it |
| Art. 12, Art. 22, Art. 14 and Art. 21 — records of processing, impact assessment, Swiss representative, automated decisions | *(no dotwire mechanism)* — the audit log is an input to the records of processing | Keep the records of processing (unless an exemption for small organizations applies), perform the impact assessment, appoint a Swiss representative where the host is based abroad, and operate any automated-decision process |
| Art. 31 — keeping the audit trail after erasure | The audit log and the access log keep the erased user's `sub` (our reading: processing justified by a legal obligation or an overriding interest) | Use an opaque `sub`, so the retained id identifies no one once the host deletes its identity row |

### LGPD

Our reading of Brazil's Lei Geral de Proteção de Dados (Law 13.709/2018). Confirm it with counsel.

| Framework requirement | dotwire mechanism | Host obligation |
|---|---|---|
| Art. 18 I and II, Art. 19 — confirmation and access | DSAR export endpoint (decrypted messages, memberships, roles, audit references, access-log rows) | Verify the requester. Answer at once in simplified form, or within **15 days** with the full declaration, which is a shorter deadline than the GDPR's. The export is the data only; the origin, the purpose and the retention period come from the host's own records |
| Art. 18 IV and VI, Art. 12 and Art. 16 — anonymization or deletion, end of processing | Account erasure (`anonymize` or `delete`), redaction and configurable retention. Keep periods and legal holds cover the retention exceptions in Art. 16 and finish the erasure when they end | Use `delete`. Anonymized messages count as anonymous only if they cannot be traced back, and free text in a small room often can be. Delete the identity in the host's user table. Set a retention period, because the default is unlimited |
| Art. 18 IV — blocking | *(no dotwire mechanism)* — removing a person's room memberships stops live access and is audited as `member.removed` | Keep the record of the block and apply it through memberships (see "Host responsibilities") |
| Art. 18 III — correction | *(no dotwire mechanism)* — messages cannot be edited | Decide on and apply corrections in the host application |
| Art. 18 V — portability | DSAR export as JSON | Deliver the export through the host's own channel |
| Art. 18 §6 — tell recipients about deletion, anonymization, blocking or correction | Erasure-notice webhook for each redaction and each erasure pass, listing the affected `(roomId, seq)` pairs | Forward the notices to every recipient and deduplicate. Notify recipients of blocks and corrections yourself, because dotwire sends no notice for them |
| Art. 18 VII — information on who the data was shared with | *(no dotwire mechanism)* | Keep the list of recipients, including whatever runs behind the webhook URLs |
| Art. 46 and Art. 47 — security | AES-256-GCM at-rest encryption, post-quantum hybrid TLS terminated by dotwire, hash-chained audit log, role and membership pipeline | Perform the host's own risk assessment; issue and renew certificates; custody the keys |
| Art. 48 — notification of a security incident to the ANPD and the people affected | *(no dotwire mechanism)*. `GET /audit/verify` and the metrics help detect an incident | Run the incident process. Our reading is that ANPD Resolution 15/2024 sets a deadline of three business days for relevant incidents; confirm the current rule |
| Art. 20 — review of automated decisions | *(no dotwire mechanism)* — dotwire makes no decisions about people | Operate and explain any automated decision the host builds on chat content (for example moderation) |
| Art. 33 — international transfer | *(no dotwire mechanism)* — dotwire sends data only to the URLs the host configures | Check each destination abroad against the legal grounds for transfer, and record it |
| Art. 37, Art. 38, Art. 41 and Art. 14 — records of processing, impact report (RIPD), data protection officer (encarregado), children's data | *(no dotwire mechanism)* — the audit log is an input to the records | Keep the records, prepare the RIPD, appoint the encarregado and publish their contact, and handle children's data under Art. 14 |
| Art. 7 and Art. 16 — keeping the audit trail after erasure | The audit log and the access log keep the erased user's `sub` (our reading: legal obligation and the exercise of rights) | Use an opaque `sub`, so the retained id identifies no one once the host deletes its identity row |

## Shared responsibility matrix

| dotwire provides | Host must do |
|---|---|
| AES-256-GCM at-rest encryption, on by default, both stores | Custody and back up the encryption key (external secret in production; dotwire won't start without one) |
| TLS 1.3 with `X25519MLKEM768` only, terminated by dotwire, with a production guard for Postgres, NATS and webhooks | Issue, custody and renew certificates (ECDSA P-384 recommended); keep proxies TCP passthrough; run Postgres 18+ with `ssl_groups` and NATS with `curve_preferences` |
| Hash-chained, append-only audit log with self-logged audit access | Custody and rotate the host's SLH-DSA JWT private key and the webhook secret; cache tokens; set the token TTL policy (15 minutes or less recommended) |
| Role cross-check + membership authorization pipeline | Grant and revoke roles/memberships correctly via the admin API; keep `user_roles` and `room_members` accurate |
| Redact/delete message API (GDPR Art. 17 mechanism) | Choose and enforce retention policy (content and metadata) for both Postgres and JetStream |
| DSAR export endpoint (GDPR Art. 15 mechanism) | Operate the org-level compliance program: policies, security training, DPAs, BAAs, DPIAs, consent management |
| Configurable retention, applied consistently to content and metadata | Encrypt and secure backups; dotwire's at-rest encryption does not automatically cover backup storage the host controls |
| Documentation mapping controls to common frameworks (this document) | Harden the surrounding infrastructure: host OS, network, container runtime, secrets store |
| Legal holds (`POST`/`DELETE /admin/holds`) and the emergency-delete path | Decide when to place and release a hold; keep the matter record outside dotwire (only an opaque `matterRef` is stored); document the basis for each emergency deletion |
| Account erasure (`POST /admin/users/{id}/erase`) | Delete the identity in the host's user table; review identifying content; choose `delete` for DMs and small rooms; keep `sub` values unique to one person |
| Erasure notices (`ErasureNotice` webhook) | Verify and deduplicate notices; forward them to the host's own recipients; alert on `dotwire.webhook.erasure.failed` |
| Compliance settings (`Dotwire:Compliance:*`) | Set `AllowChanges`, `MinimumKeepDays` and `Erasure:Mode` per deployment in configuration, using the suggested settings in `docs/compliance-presets.md` as a starting point |
| Opt-in access log (`Dotwire:AccessLog:*`), `GET /audit/access` and the DSAR `accessLog` array | Enable it per deployment, or record in the risk analysis why it is off; set `RetentionDays`; keep `Enabled` and `Auth:MaxTokenLifetimeMinutes` the same on every node; set `dw:actor` on tokens your backend uses for member reads; review the log and alert on the access-log metrics |

## Accepted limitations (read before mapping a control)

- **Erasure and retention functions are callable by the runtime role.** `redact_message` (the
  unchecked form, used by the emergency path), `redact_message_checked`, `reattribute_message`,
  `set_message_retention`, `get_message_retention` and `sync_retention_schedule` are `SECURITY
  DEFINER` functions granted to `dotwire_app` and emit no audit event themselves; the API audits
  before calling them. The hold and erasure tables also accept `INSERT` from `dotwire_app`. Anyone
  holding `dotwire_app` credentials can call them directly without an audit trail, so treat
  those credentials as privileged and monitor database access.
- **The audit chain is unkeyed.** `hash = SHA-256(prev_hash ‖ canonical_event)` detects edits
  only relative to an anchor the attacker cannot rewrite. Export `audit_checkpoints` rows to
  WORM or otherwise independent storage on a schedule, and alert on DDL against the audit
  tables; the database-side checkpoint trigger and `/audit/verify` anchor check stop forged
  checkpoints written through the app role, not an attacker with owner access.
- **Audit events are published before the database commit.** A failed commit can leave an
  audit event for a change that did not happen; retrying the (idempotent) admin call then
  produces the change and a second event. The chain never misses a change that did happen.
- **Messages are readable only while their key is configured.** Removing a key id that still
  protects stored messages leaves those messages as placeholders in every export. The export lists
  them, but their content is gone for as long as the key is.
- **DSAR export bypasses room membership by design** (see AUTH.md) and is audited as
  `dsar.exported`. Admin reads of role and membership metadata are not individually audited.
- **Revocation of live sockets is eventually consistent.** A lost NATS broadcast is caught by
  the gateway membership sweep, so the window is `Dotwire:MembershipSweepSeconds` (default 60),
  plus read-replica lag where the read pool is a replica.
- **REST revocation is eventually consistent when the auth cache is enabled.** With
  `Dotwire:AuthCacheSeconds` above `0` (opt-in, default `0`, maximum `60`), a revoked user can keep
  REST room access on a node for up to `Dotwire:AuthCacheSeconds`, plus read-replica lag where the
  read pool is a replica. With the default `0`, REST checks the database on every request.
- **Applied migrations are checksummed.** Startup fails if an already-applied migration file
  changed, so schema drift from edited history is visible rather than silent.
- **Compressed history is a storage measure, not a control.** With `Dotwire:Compression:AfterDays`
  set (opt-in, off by default), older `messages` and `access_log` chunks are compressed. Compression changes the
  storage layout only: it adds no encryption or access control, and it does not change how
  content is protected (content is already encrypted before it is written). Redaction still
  physically removes rows from compressed chunks, and the redaction tombstone still blocks
  re-inserts. Retention (`drop_chunks`) still removes whole compressed chunks. On TimescaleDB 2.32
  a bloom filter skips most batches for the sender scans that DSAR export and erasure use; older
  versions may read every batch, which makes those scans slower over compressed history.
  An erasure update on a compressed chunk decompresses one batch per row; the updated rows stay
  uncompressed until the compression policy recompresses the chunk. Held data stays compressed.
  Compression is a TimescaleDB Timescale License feature, included in the `timescale/timescaledb`
  image. Our reading of the TSL is that it allows free self-hosting but not offering TimescaleDB
  itself as a hosted service. Confirm against TimescaleDB's license terms before any hosted
  offering. Apache-only builds stay uncompressed.
- **Third-party processors behind your webhooks are your subprocessors.** dotwire sends presend,
  postsend and erasure-notice payloads to URLs the host configures. Whatever a host runs behind
  those URLs (moderation services, archives, search indexes) processes that data under the host's
  own arrangements, so the host covers it in its DPA, records of processing and DPIA.
- **Audit ids are kept after erasure.** The `sub` appears in the audit events `role.set.*`,
  `role.deleted`, `member.added`, `member.removed`, `dsar.exported`, `message.injected`,
  `user.erasure.requested` and `user.erased`. The table is append-only and hash-chained, so these
  ids cannot be removed. Our reading is that the audit trail may be kept under GDPR Art. 17(3)(b)
  and (e), CCPA §1798.105(d) and the PIPL retention-period carve-out; confirm this with counsel. Use
  an opaque `sub` (see "Host responsibilities"), so the retained id identifies no one once the host
  deletes its identity row.
- **Anonymization is weak in small rooms.** Anonymized messages keep their room and timestamp, and
  free text can identify a person. In a DM or a three-person room, the remaining messages can still
  point to the person; our reading is that this is not erasure under GDPR Recital 26. dotwire cannot
  tell a DM from a group room, so the host uses `delete` for those rooms or redacts their messages first.
- **Erasure completeness depends on the revocation window.** Access is revoked at once, but a live
  socket can keep sending until the window passes. The window is `Dotwire:MembershipSweepSeconds`,
  or `Dotwire:AuthCacheSeconds` if that is larger, with a 5-second minimum. If the sweep is `0`, the
  token lifetime (`Auth:MaxTokenLifetimeMinutes`) is used instead. If both are `0`, the worker uses
  60 minutes and startup logs a warning. Completion waits for the window to pass.
- **A hold cannot stop a retention run already in progress.** Pausing the retention job does not
  stop a run that has started, so chunks it has already dropped stay dropped. `POST /admin/holds`
  waits up to `Dotwire:Compliance:HoldRetentionWaitSeconds` (default 30) for a running job to finish.
  It answers `201` either way, and logs a warning if the wait times out.
- **JetStream retention is not paused by a hold.** The `ROOMS` stream keeps its `MaxAge`
  (`Nats:RoomsMaxAgeHours`, default 48). Postgres is the record, so JetStream copies of held messages
  expire on schedule.
- **Erasure notices expire.** Notices wait in the `ERASURES` stream for
  `Nats:ErasureNoticesMaxAgeHours` (default 168). A receiver that is down for longer never gets them,
  and JetStream drops them without telling anyone. Alert on `dotwire.webhook.erasure.failed` and on
  receiver downtime.
- **Member activity is not recorded while the access log is off.** The audit log records admin, auditor
  and compliance actions. With `Dotwire:AccessLog:Enabled=false` (the default), a member subscribing to a
  room, reading its history or receiving its live messages is not recorded anywhere, so dotwire cannot
  answer "who read this conversation, and when". Sends are stored with their sender and time in the
  messages table, but they are not audit events. Regimes that expect access logging for sensitive data,
  such as HIPAA's audit controls (§164.312(b)), need the access log on or another record.
- **Access-log closes are best-effort.** A `live.closed` event waits in an in-memory queue (10,000
  events) and is tried up to three times. A full queue, a failed publish, or a shutdown that does not finish
  draining within 5 seconds drops it, and `dotwire.access_log.close_dropped` counts the drops. A window
  whose close was dropped reads as open until its `expires_at` (the token's `exp`), so that is its upper
  bound, not its real end. Alert on the counter.
- **An ambiguous publish failure can leave a phantom record.** A timeout can fail a publish that
  JetStream already stored. For a failed open, a compensating `error` close is queued, so that window
  has zero length. A history read answered `503` can still have been stored, and that phantom
  `history.read` cannot be compensated. The log errs toward recording too much.
- **`dw:actor` covers only calls the SDKs make, or calls the host tags.** Both host SDKs set it on their
  own member calls (history, send, participants, SSE). Tokens minted for end users (`MintToken`,
  `mintToken`, `tokenResponse`) do not carry it unless the host passes `actor` (`tokenResponse` never does), so a member's own client is logged without an actor. A
  host that mints tokens for its own services and wants attribution passes `actor` (or sets `dw:actor` itself).
- **Access ids are kept after erasure.** Erasure does not delete `access_log` rows, so they keep the
  erased user's `sub` and any `dw:actor`. Our reading is that GDPR Art. 17(3)(b) and (e) and CCPA
  §1798.105(d) cover keeping them, and that with an opaque `sub` and the host's identity row deleted they
  identify no one. Confirm this with counsel.
- **`Enabled` and the token cap must match on every node.** Gateway nodes publish opens and SSE reads,
  `Api` nodes publish REST reads, and the query uses the answering node's `Auth:MaxTokenLifetimeMinutes`.
  A node with a different setting records differently. Each node's `access_log.config` audit event shows
  its `Enabled` setting at startup, so a flag mismatch is visible in the trail. The token cap is not
  recorded there, so check it in configuration.
- **Lowering the token cap can hide older windows.** The query looks back `Auth:MaxTokenLifetimeMinutes`
  (plus clock skew) from `from`. After the cap is lowered, a window opened under the older, larger cap can
  be missed by queries whose `from` falls within the old cap's length of the change.
- **Denials, participant reads and client IPs are not recorded.** A request refused before its window
  opens (for example a 403, or a denied subscribe), `GET /rooms/{id}/participants`, and the client's IP
  address or user agent are not in the access log. A window that opens and then fails the post-subscribe
  membership re-check is logged as an open with a `revoked` close.
- **The postsend webhook is best-effort, not an archive feed.** Its queue lives in memory: a full queue
  drops the newest message, a delivery that fails `MaxAttempts` times (default 3) is dropped, and a
  restart loses everything still queued. Each drop is logged and counted as
  `dotwire.webhook.postsend.dropped`. Admin-injected messages skip it unless `IncludeAdminSends` is set.
  A host that must archive every message, as MiFID II and SEC 17a-4 require, cannot rely on postsend
  alone. `seq` rises within a room but is not contiguous (it is the stream sequence), so a missing
  message cannot be spotted from a gap. The archive must instead page each room's history after the
  last archived `seq` on a schedule, as a room member, and treat postsend only as the fast path.
- **Admin actions have no built-in second approver.** Any admin can run any admin action, including
  emergency deletion with a reason code. Two-person control is built by the host, with audit review as
  the check (see "Approving admin actions" under "Host responsibilities", and AUTH.md).
- **Erasure retries in memory are lost on a worker restart.** The erasure worker keeps pending
  JetStream deletes and partial notices in memory. After a restart those retries are lost: JetStream
  copies remain until `Nats:RoomsMaxAgeHours`, and the partial notices are not re-sent. The erasure
  then completes from Postgres and the `completed` notice follows.
- **Erasure notice delivery is at-least-once.** A notice is re-sent after any failed or unacknowledged
  delivery, so receivers must deduplicate, for example on the event type, `roomId`, `seq` and
  `erasureId`.
- **A hold placed during a retry can block the retry.** If a redaction or emergency call answers `503`
  after the Postgres row is removed (a failed JetStream delete, or `503 notice_unavailable`), the retry
  runs against held data and answers `409 legal_hold` once a hold exists. The removed-data notice is
  then never re-sent, and the JetStream copy stays until it expires. The host's own process must
  notify its recipients in that case.
- **Erasure completion can lag.** Before it scans or declares completion, the erasure worker waits for
  the `postgres-writer` consumer to drain to the stream's last sequence, and for async read replicas to
  replay past the primary's WAL position. Under load, or with a lagging replica, an erasure reports
  `in_progress` or `waiting` for longer.

## Host responsibilities

dotwire does not do the following. They are the host's, in its own application, and the
mappings above assume the host handles them:

- **Restriction (GDPR Art. 18, CCPA, PIPL, and blocking under LGPD Art. 18 IV).** dotwire has no
  restriction flag. A host restricts processing for a person by removing that person's room
  memberships, which stops live access and is audited as `member.removed`. The host keeps its own
  record of the restriction and of when it applies, and tells the recipients of the data when the
  law requires it (LGPD Art. 18 §6); dotwire sends no notice for a restriction.
- **Correction (GDPR Art. 16, FADP Art. 32, LGPD Art. 18 III).** Messages cannot be edited, and
  dotwire has no correction workflow. The host decides whether a request is valid and applies it,
  for example by redacting the message and posting a corrected one. A host that must keep earlier
  versions can keep them through the postsend webhook.
- **Breach notification (FADP Art. 24, LGPD Art. 48, GDPR Art. 33, HIPAA).** dotwire detects but does
  not report. The audit chain check (`GET /audit/verify`), the access log and the metrics are inputs
  to the host's incident process. Deciding that a breach happened, notifying the regulator and
  informing the people affected, within the legal deadline, is the host's job. Prepare the process
  before an incident, because the deadlines are short (LGPD: three business days, our reading).
- **Transfers abroad (GDPR Chapter V, FADP Art. 16, LGPD Art. 33, PIPL).** dotwire sends data only to
  URLs the host configures: webhook receivers and the OTLP endpoint (metrics carry no personal
  data). The host checks and records the legal ground for every destination outside its region, and
  for the location of its own database, NATS and backups.
- **Objection (GDPR Art. 21).** dotwire has no objection workflow. The host decides whether an
  objection stops processing and applies the outcome through memberships, redaction or erasure.
- **Automated decisions (GDPR Art. 22).** dotwire makes no decisions about people and does no
  profiling. Any automated decision the host builds on chat content (moderation through the presend
  hook, ranking, scoring) is the host's, including its explanation and human-review duties.
- **Consent.** dotwire does not record or check consent (see "What dotwire deliberately does not
  do"). The host decides the lawful basis for processing, records consent or other basis in its own
  systems, and does not need to tell dotwire about it.
- **Identity deletion.** dotwire does not own identities. An erasure does not delete the host's user
  row. The host deletes its identity (and its own copies of the person's data) when it requests an
  erasure, so that the opaque `sub` no longer links to a person.
- **Opaque `sub`.** Use a random or otherwise meaningless `sub`, not an email address, a name or
  another personal identifier. Audit events keep the `sub` after erasure (see "Accepted
  limitations"), so an opaque value is what stops them from identifying anyone. Do not reuse a `sub`
  for a different person: while an erasure is open for a `sub`, role and membership grants for it
  answer `409 erasure_open`, and reusing it after completion would attach new data to the old audit trail.
- **Approval of admin actions.** dotwire has no approval step: one `admin` token can make any admin
  call. A host that needs two-person control builds it in front of dotwire, as described in
  "Approving admin actions" below.

### Approving admin actions

dotwire runs an admin call as soon as a valid `admin` token makes it. To require one or more approvers
for admin decisions, the host puts an approval step in its own application:

1. **Keep admin tokens in the host backend.** People never receive an `admin` token. They request an
   action in the host's application, and only the backend signs admin tokens and calls dotwire.
2. **Approve, record, then call once.** Before the backend makes the call, it records the requester,
   each approver, the time, the reason and the target ids (`roomId`, `seq`, `userId`, hold id). It
   makes the call only after the required approvals.
3. **Cover every admin decision**, not only the destructive ones. Each action below writes an audit
   event that carries the same target ids:

| Admin action | Endpoint | Audit event |
|---|---|---|
| Grant or change a role | `PUT /admin/users/{userId}/role` | `role.set.<role>` |
| Remove a role | `DELETE /admin/users/{userId}/role` | `role.deleted` |
| Add room members | `POST /admin/rooms/{roomId}/members` | `member.added` (and `role.set.member` when `ensureMemberRole` creates the role) |
| Remove a room member | `DELETE /admin/rooms/{roomId}/members/{userId}` | `member.removed` |
| Inject a message | `POST /admin/rooms/{roomId}/messages` | `message.injected` |
| Redact a message | `DELETE /admin/rooms/{roomId}/messages/{seq}` | `message.redacted` |
| Emergency deletion | `POST /admin/rooms/{roomId}/messages/{seq}/emergency-delete` | `message.redacted.emergency` |
| Change retention | `PUT /admin/retention` | `retention.set` |
| Export a person's data | `GET /admin/users/{userId}/export` | `dsar.exported` |
| Place a legal hold | `POST /admin/holds` | `hold.placed` |
| Release a legal hold | `DELETE /admin/holds/{id}` | `hold.released` |
| Erase an account | `POST /admin/users/{userId}/erase` | `user.erasure.requested`, then `user.erased` when it completes |

4. **Reconcile the audit log against the approvals.** The `auditor` identity periodically matches
   every audit event in the table to an approval record. An event without one means someone called
   dotwire outside the approval step, for example with the JWT signing key, a leaked admin token, or
   the `dotwire_app` database credentials (see "Accepted limitations").

The approval step prevents mistakes and abuse by people who go through the host's application.
Reconciliation detects calls that bypass it. Neither stops someone who holds the signing key, so key
custody stays the control that everything else rests on.

Calls the host's code makes on its own, such as adding a member who joined with an invite code or
posting a system message, follow the host's application rules instead of a per-call approval. Review
those code paths like any other code, and expect their audit events in the reconciliation.

The actor in each audit event is the `sub` of the admin token that made the call. If the backend uses
one service identity for every call (the SDKs default to `host-admin`), dotwire's log cannot tell
operators apart, and the host's approval record is the only record of who decided. A host that wants
dotwire's log to name the operator who executed the action can sign admin tokens per operator
(`adminUserId` in `@dotwire/host`, `AdminUserId` in `Dotwire.Host`), each holding the `admin` role in
dotwire.

## What dotwire deliberately does not do

dotwire does not attempt to be an org-level compliance product, and says so honestly rather
than half-building the org-level layer and calling it done:

- **No policy management.** dotwire has no concept of an organizational security policy
  document; that lives wherever the host already manages policy.
- **No consent tracking.** dotwire does not record or manage user consent for data processing
  — that is a host application concern, upstream of anything dotwire touches.
- **No DPIA tooling.** Data Protection Impact Assessments are the host's responsibility to
  produce; dotwire's control mappings above are an input to one, not a substitute for one.
- **No compliance dashboards.** dotwire ships APIs (redaction, DSAR, audit access) and audit
  data; a host builds or buys whatever reporting UI it wants on top, the same way PRODUCT.md
  scopes out an admin dashboard UI in general.
- **No end-to-end encryption.** Out of scope for the same reason PRODUCT.md states it: dotwire's
  threat model is stolen disks, stolen backups, and direct database access — not a malicious
  server — and the server must read message content to fan it out. See PRODUCT.md, "Out of
  scope."
- **Metadata is stored in plaintext, on purpose.** Who messaged whom and when live in plaintext
  columns (ids, timestamps, room references) because query patterns need them queryable —
  encrypting metadata would make basic operations like listing a room's history impractical.
  The control for metadata is **retention**, not encryption: a short, enforced retention window
  limits how long that plaintext metadata exists, and that is the honest tool for this job
  rather than pretending encryption covers something it doesn't.
