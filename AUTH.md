# dotwire — Auth & Host Integration Contract

## Model

dotwire issues nothing and stores no credentials. It has no signup flow, no password table,
no session store — no user system of its own at all. The HOST application holds an SLH-DSA
(FIPS 205) private key and mints JWTs; dotwire holds only public keys (inline PEM in its
configuration) and verifies signatures. dotwire never mints a token and never could — it is not
in possession of anything that would let it, and its signature provider throws if anything asks
it to sign.

Because dotwire has no users, `sub` is the host's user id, an opaque string dotwire never
interprets. dotwire doesn't know or care what identity system produced
it — a UUID, a database primary key — it only needs `sub` to be stable and unique
per host user, since it's the join key against dotwire's own `user_roles` and `room_members`
tables. Use an opaque id rather than an email address or other personal data: dotwire stores
`sub` in plaintext in those tables, in the audit log and in the erasure records, and audit
entries keep their ids after an erasure. Trust flows in one direction: the host asserts identity and a claimed role via the
JWT; dotwire verifies the signature, then re-derives authorization from its own tables rather
than taking the token's word for anything beyond "this request is from `sub`."

## Token contract (normative)

Every JWT presented to dotwire must satisfy the following. This table is the contract host
integrators build against; nothing beyond it is required, and nothing on it is optional
except where marked.

| Claim | Required | Meaning |
|---|---|---|
| `iss` | yes | Host identifier; must match dotwire's configured issuer. |
| `sub` | yes | The host's user id — an opaque string, never interpreted by dotwire beyond identity/lookup. 1–256 characters, no control characters (U+0000–U+001F, U+007F); a token whose `sub` breaks this is rejected. |
| `aud` | yes | Must match dotwire's configured audience. |
| `exp` / `iat` | yes | Standard expiry/issued-at claims, both enforced: a token without `iat`, with `iat` in the future, or with `exp - iat` above `Auth:MaxTokenLifetimeMinutes` (default 60, `0` disables the cap) is rejected. Clock skew tolerance is `Auth:ClockSkewSeconds` (default 30). Short TTLs are recommended (guidance: 5–60 minutes) — see "Threat notes" for why. |
| `dw:role` | yes | Namespaced custom claim; one of `member` \| `auditor` \| `admin`. Cross-checked against the service-side `user_roles` table (see "Authorization pipeline") — the JWT's claim is treated as a hint, not a grant. |
| `dw:name` | no | Optional display name. |
| `dw:actor` | no | Optional id of the host service acting for `sub`, such as the host's admin identity. Validated like `sub` (`IdValidation`); a token whose `dw:actor` is invalid is rejected. It grants nothing: dotwire copies it into the access log as `actorId` and makes no other decision from it. Host SDKs set it on their own member calls; tokens you hand to end users should not carry it. |

**Reserved id.** `dotwire:erased` is reserved. Account erasure writes it as the sender of anonymized
messages, so dotwire rejects it as a token `sub`, in admin path ids and as an injection `senderId`. This
is technically breaking for a host whose user id is literally `dotwire:erased`: such an id must be
renamed before upgrading to 0.6.0 (see UPGRADING.md).

**Header:** `{"alg":<variant>,"kid":<kid>,"typ":"JWT"}`. `kid` (key id) is required in every
token's header — it is how dotwire selects which configured public key to verify against.

**Signing:** SLH-DSA (FIPS 205, the stateless hash-based signature) only. Exactly two `alg`
values are accepted:

| `alg` | NIST level | Use |
|---|---|---|
| `SLH-DSA-SHA2-256s` | 5 | Default and recommended. |
| `SLH-DSA-SHA2-128s` | 1 | For deployments behind an L7 edge such as Cloudflare (see "Token size" below). |

No other parameter set is accepted (192s, the `f` variants, SHAKE), and neither is RS256, HS256,
ML-DSA or any hybrid; there is no transition window. **The key decides the variant:** the SPKI PEM
encodes it, and a token whose `alg` doesn't match the variant of the key its `kid` selects is
rejected with `401`. There is no configuration flag for the variant. Different `kid`s may use
different variants, which is how a deployment rotates between 256s and 128s. See "Threat notes"
for why an asymmetric, hash-based signature is load-bearing rather than incidental.

**Wire format** (what both host SDKs emit, and what a hand-written signer must produce): a
compact JWS. The payload carries `iss`, `sub`, `aud`, `iat`, `nbf`, `exp`, `dw:role`, and `dw:name`
/ `dw:actor` when present. The signature is pure SLH-DSA with an empty context over the ASCII
string `base64url(header).base64url(payload)`, and every segment is base64url without padding.

**Token size:** a 256s signature is 29,792 bytes, so a token is about 40 KB (39,918 characters
measured); a 128s token is about 11 KB. Kestrel accepts request lines, total headers and HTTP/2
header fields up to 64 KiB. Any proxy in front of dotwire must allow at least that, which in
practice means TCP passthrough for 256s keys (ARCHITECTURE.md, "Deployment posture").

**Cost:** measured signing takes 0.23–0.40 s of CPU for 256s and about 0.19 s for 128s;
verification takes about 0.3–0.44 ms (256s) and 0.2 ms (128s). Verification stays cheap on
dotwire: each node remembers, per key, the SHA-256 of every signing input and signature that
verified (up to 200,000, each for 10 minutes), so a reused token costs a hash (about 11 µs for
256s) instead of a full verification. Only valid signatures are remembered, and `exp`, `aud`,
`iss` and the later pipeline stages are still checked on every request. When the cache is full,
expired entries are removed first. Only if it is still above 90% of capacity are other entries
removed, down to 90%. Only those tokens are verified again. Signing is the host's cost, so **hosts must cache tokens** and reuse each one until
shortly before it expires. Both host SDKs cache their own admin, auditor and per-user actor
tokens (refreshed a minute before expiry, at most 1024 cached actor tokens). Tokens a host
mints for its browsers must be cached by the host as well; `@dotwire/client`'s token manager
already caches on the browser side.

**Transport:** the access token travels only in the `Authorization: Bearer` header, unless
`Auth:AllowTokenConnects=true` lets a hub or SSE connect carry it (below). REST routes take it
there as before, and `POST /realtime/ticket` exchanges it for a connect ticket. Hub and SSE
connects never carry the token, only a ticket: the endpoint answers `200` with
`{ "ticket": "dwt1.…" }`, and the client sends the ticket in the `Authorization: Bearer` header or,
for the browser WebSocket upgrade (which cannot carry headers), in `?access_token=`; the hub takes
it on an HTTP/1.1 `GET` upgrade and on an HTTP/2 extended `CONNECT` (RFC 8441). A ticket is
redeemable for 30 seconds plus `Auth:ClockSkewSeconds` after it is issued (60 seconds with the
default skew of 30), or until the token's expiry plus that skew if that is sooner. It opens one
connection, is bound to nothing but the token's claims and expiry, and is sealed with AES-256-GCM
under a key derived with HKDF-SHA256 from `Auth:TicketSecret`. A ticket is refused on every other
route, including REST and the ticket endpoint itself. Single use is
enforced per node: on multinode a replay that reaches a different gateway within the lifetime is
accepted. An access token on a hub or SSE connect is refused with `401`, whether it arrives in the
URL or in a header, unless `Auth:AllowTokenConnects=true`. That switch is deprecated, and the
raw-token path is removed in v0.8.0. A connection opened with a ticket still closes when its token
expires. The authorization pipeline order is unchanged. A token crosses the wire once per connect
(in its ticket request) and once per REST call, not once per hub message, because members send over
the open hub connection by default. A ticket in a URL can reach proxy logs, but it is useful there
for 30 seconds plus the clock skew at most, and for one connection only. dotwire's own OpenTelemetry traces never record `access_token` (README,
"Tracing"), and its logs never include request URLs: the ASP.NET Core request log
(`Microsoft.AspNetCore.Hosting.Diagnostics`) stays at `Warning` whatever `Logging:LogLevel` says.

## Key exchange & rotation

Verification keys are **inline only**: `Auth:Keys:{kid}` is an SLH-DSA public key (SPKI PEM,
`-----BEGIN PUBLIC KEY-----`) of variant `SLH-DSA-SHA2-256s` or `SLH-DSA-SHA2-128s`. At least
one key is required, and keys are read at startup. Verification itself is ASP.NET's
`JwtBearer` handler; dotwire's only custom pieces are a small key ring (`SigningKeyRing`) that
hands the handler the public key matching each token's `kid`, and the SLH-DSA verification
provider behind it.

**Why there is no JWKS URL any more.** dotwire would fetch a JWKS document over TLS, and a TLS
certificate is an RSA or elliptic-curve signature. Under dotwire's threat model (COMPLIANCE.md,
"Post-quantum posture") a forged certificate for the JWKS host is a realistic attack, and it would
let an attacker inject their own verification key, which means minting any token for any user.
Inline keys take that path away. `Auth:JwksUrl`, `Auth:JwksRefreshMinutes` and
`Auth:AllowInsecureJwksUrl` are removed, and setting any of them stops startup with a message
pointing to UPGRADING.md rather than being silently ignored.

**Startup refuses** (logged at `Critical` as `dotwire refused to start. Reason: ...` before the
process exits):
- a private key in `Auth:Keys`, an RSA or other non-SLH-DSA key, or another SLH-DSA parameter set;
- any of the removed JWKS settings;
- a platform without SLH-DSA. dotwire and `Dotwire.Host` need **Linux with OpenSSL 3.5 or later**
  (the dotwire image is Ubuntu 26.04). .NET on macOS and Windows has no SLH-DSA, so run dotwire in
  Docker, and on those machines run the host in Docker or use `@dotwire/host` (Node 24.8.0 or
  later). The refusal reads "SLH-DSA requires Linux with OpenSSL 3.5 or later (e.g. dotwire
  image)" and names macOS and Windows as unsupported.

**Rotation:** every node must hold the same `Auth:Keys`.
1. Add the new key under a new `kid` on every node and restart them (a rolling restart is fine).
2. Switch the host signer to the new private key and `kid`.
3. Once the longest token lifetime (`Auth:MaxTokenLifetimeMinutes`) has passed, remove the old
   `kid` and restart again.

Keys of different variants can sit side by side under different `kid`s, so the same steps move
a deployment from 256s to 128s or back.

**Generating keys for development.** With Node 24.8 or later (no OpenSSL 3.5 needed on the
machine):

```sh
node -e "const {generateKeyPairSync}=require('node:crypto');const k=generateKeyPairSync('slh-dsa-sha2-256s',{publicKeyEncoding:{type:'spki',format:'pem'},privateKeyEncoding:{type:'pkcs8',format:'pem'}});require('fs').writeFileSync('dev-jwt.key',k.privateKey);require('fs').writeFileSync('dev-jwt.pub',k.publicKey)"
```

With OpenSSL 3.5 or later:

```sh
openssl genpkey -algorithm SLH-DSA-SHA2-256s -out dev-jwt.key
openssl pkey -in dev-jwt.key -pubout -out dev-jwt.pub
```

Use `slh-dsa-sha2-128s` / `SLH-DSA-SHA2-128s` for a 128s key. `dev-jwt.pub` goes into
`Auth:Keys:{kid}`; `dev-jwt.key` (PKCS#8) stays with the host and is its signer's private key.
In production, generate the key on the host's own infrastructure and keep it in a secret store.

## Authorization pipeline

Every authenticated request or connection goes through this pipeline, in this exact order.
The order matters: each stage is only meaningful once the stage before it has passed.

1. **Signature verification.** The token's `kid` selects a public key from `Auth:Keys`, the
   token's `alg` must equal that key's SLH-DSA variant, and the signature is verified against it.
   Fails closed — an unrecognized `kid`, a mismatched `alg` or a bad signature is rejected before
   anything else is inspected.
2. **Standard claims.** `exp`, `aud`, and `iss` are checked. An expired token, wrong audience,
   or wrong issuer is rejected here, before any dotwire-specific claim is consulted.
3. **Role cross-check.** The token's `dw:role` claim is compared against the service-side
   `user_roles` table for that `sub`. **The table is authoritative, not the claim** — if they
   disagree, the request is denied. This is what makes a stolen or stale token claiming
   `admin` harmless if the table says otherwise: revoking or demoting a user in `user_roles`
   takes effect immediately, without waiting for outstanding tokens to expire. This holds with
   the default configuration. When `Dotwire:AuthCacheSeconds` is above `0` (opt-in, default `0`,
   maximum `60`), REST room routes reuse an allowed decision for up to that many seconds on each
   node. Admin-API revocations invalidate it over NATS core, but a missed revocation (for example a lost
   broadcast, a direct database edit, or a concurrent membership add during a role change) can
   leave a revoked user authorized on REST for up to that window (at most 60 seconds) per node.
   `Dotwire:AuthBatching:Enabled` changes how lookups reach the database, not this guarantee.
4. **Room membership check.** For room-scoped operations, membership is checked against the
   `room_members` table (host-managed via the admin API). This check happens **at CONNECT,
   not per message** — the result is cached on the connection and invalidated only by
   membership-change events, per ARCHITECTURE.md's "Concurrency and fanout disciplines." A
   per-message membership query would put the database on the fanout hot path; this contract
   is what keeps it off. **Sends are the exception, and they are checked per send.** A hub send
   (`Dotwire:HubSend:Enabled`, on by default) runs the same role and membership check as a REST
   send (`RoomAccessCheck`, shared by `RoomAccessFilter` and `RoomHub.Send`), on top of requiring
   a live subscription. A demoted or removed user's next send is refused with `Forbidden`, without
   waiting for the membership sweep. On gateways this is one read-pool query per hub send; on
   `All` and `Api` nodes it uses the opt-in REST decision cache when `Dotwire:AuthCacheSeconds`
   is above `0`, with the same window as REST. Subscribe, typing and fanout are unchanged: there
   is no per-message query on the receive path.

**Audit access is not room access.** The `auditor` role grants read access to the audit log
and nothing else — it does not, by itself, grant membership in any room. `admin` manages the
service (roles, room membership, redaction, DSAR exports) but participates in rooms only if
also listed in `room_members` like anyone else. The three roles are independent axes, not a
hierarchy where a higher role silently subsumes a lower one's room access.

**Audit is auditor-only.** The `GET /audit`, `GET /audit/verify` and `GET /audit/access` surface checks for the
`auditor` role specifically — `admin` does **not** get audit access by holding the `admin`
role alone. `user_roles` holds exactly one role per `sub`, so the same `sub` can never be both:
an operator who also needs to read the audit trail uses a second identity that holds
`auditor` (the host SDKs use `host-admin` and `host-auditor` for exactly this). This is a
deliberate separation-of-duties boundary, not
an oversight: the role that can mutate the service (admin) is not automatically the role that
can review the tamper-evident record of what happened.

**Admins cannot change their own role, and cannot remove the last admin.** `PUT`/`DELETE
/admin/users/{id}/role` on the caller's own `sub` answers `409 self_role_change`, and demoting
or deleting the only remaining `admin` answers `409 last_admin` (role mutations are serialized
with a transaction-scoped advisory lock). Beyond that, any admin can still grant `admin` or
`auditor` to any `sub`: dotwire has no second approver for privileged grants. Every grant is
audited (`role.set.*`, including the `member` rows `ensureMemberRole` creates), so separation of
duties for privileged grants is enforced by reviewing the audit trail, and by the host keeping
admin tokens out of reach of the people who hold the auditor identity. A host that wants approvers for
admin actions builds the approval step in its own backend; see COMPLIANCE.md, "Approving admin actions."

**Message injection is audited, and does not grant room read access.** The admin API lets an
admin inject a message into any room as an asserted sender (`SendSystemMessageAsync` /
`sendSystemMessage`), without needing membership in that room. The sender id on the wire is
whatever the admin asserts — dotwire does not verify that id is a real member. Every
injection emits an audit event (ids only, never content, per "Audit log" in ARCHITECTURE.md).
The event is written after the JetStream ack but before live fanout: if it can't be written,
dotwire erases the injected message from both stores (the same tombstone-and-delete path as
redaction) and answers `503 audit_unavailable`, so no client ever sees an unaudited injection
and retrying the call can't duplicate the message. Rooms have no table of their own (a room is its UUID plus its `room_members` rows), so an
injection into a room nobody belongs to is accepted and simply has no audience; it is still
audited and rate-limited under the `admin` bucket. Injecting into a room still does not let the admin *read* that room's history or live
traffic; write-by-injection and read access remain separate grants, consistent with "Audit
access is not room access" above.

**Compliance powers are admin powers, and they do not read content.** Legal holds, emergency
deletion and account erasure are admin-only, and like message injection they act on data without room
membership. None of them returns message content to the caller: a hold changes what may be deleted,
emergency deletion removes a message and audits the reason code, and erasure rewrites or removes the
user's messages in the background. Admins can place and release holds, delete any message through the
emergency path (`reason` is `illegal_content` or `court_order`), and erase any account other than their
own and not the last admin. Each action is audited (`hold.placed`, `hold.released`,
`message.redacted.emergency`, `user.erasure.requested`, `user.erased`). There is no second approver, so
separation of duties for these powers depends on reviewing the audit trail and on keeping admin tokens
scoped to the people who should hold them. COMPLIANCE.md, "Approving admin actions," describes how a host
adds approvers in front of every admin action.

**Account erasure revokes access like role deletion.** `POST /admin/users/{id}/erase` removes the user's
room memberships and role at once, the same way `DELETE /admin/users/{id}/role` does, so live connections
close and REST access ends within the same window as a role deletion. The self and last-admin rules apply
as they do to role changes: `409 self_erasure` for the caller's own `sub`, and `409 last_admin` for the only
admin. While an erasure is open, role changes, room member adds and admin injections as that user answer `409 erasure_open`.
Once it completes, grants work again, and any new data falls under a new erasure. Hosts must not reuse a
`sub` for a different person: a completed erasure does not cover a new person, and a later erasure of that
`sub` would also remove the new person's messages.

**History reads follow room membership, not role.** Fetching a room's message history is
gated the same way live delivery is — by `room_members`, checked at the point of the
request — regardless of whether the caller is `member`, `auditor`, or `admin`. There is no
role-based bypass of the membership check for history: an `auditor` or `admin` who wants to
read a room's messages needs to actually be a member of that room, same as anyone else.
`GET /rooms/{roomId}/participants` follows the same rule and returns only member user IDs.

**DSAR export is the one deliberate exception.** `GET /admin/users/{id}/export` returns every
message the subject sent, decrypted, across all rooms, without the caller being a member of
those rooms. It is a compliance operation (GDPR Art. 15/20) rather than room access, it is
admin-only, and it is audited (`dsar.exported`) before any data is written. Admin reads of
role and membership metadata (`GET /admin/...`) are not individually audited; treat admin
credentials accordingly.

**Role checks read the read pool.** `user_roles`/`room_members` lookups go through the read
data source. With an asynchronous read replica, a demotion takes effect after replica lag;
point the read pool at the primary or a synchronous replica where that matters.

## Roles

**`member`** is the default role for ordinary chat participants. A member's room access is
governed entirely by `room_members` — being a `member` grants no rooms by itself, it only
establishes that this `sub` is a normal (non-privileged) participant wherever it is added.

**`auditor`** grants read access to the audit log and the access log (`GET /audit/access`; see
ARCHITECTURE.md's "Audit log" and "Access log" sections) and nothing else — the role itself grants zero room access. If that same `sub` is also listed
in `room_members`, room access follows membership like anyone else, the same as it would for
any other role; audit access is not room access, and the two paths are unrelated. Reading the
audit log is itself an audited action, so auditor access is self-documenting in the trail it
reads.

**`admin`** manages the service: populating and editing `user_roles`, managing `room_members`
via the admin API, and operating the compliance surface (redact and emergency-delete messages,
place and release legal holds, erase accounts, DSAR exports — see COMPLIANCE.md). Admin is a service-management role, not an automatic room
membership or audit-read grant. An admin who needs to read a room's messages must be added to
`room_members`, same as any other role; reading the audit log takes a separate identity with
the `auditor` role, since one `sub` holds one role.

Migration 0004 seeds `host-admin` with `admin`; migration 0007 seeds `host-auditor` with
`auditor`, so a host has a working auditor identity to mint tokens for (or reuse for its own
compliance tooling) without first having to grant itself the role via the admin API.

All three roles live in the service-side `user_roles` table, **preseeded with sensible
defaults but fully configurable** — an operator can rename the boundary of what each role can
do at the policy layer, though the three role names themselves (`member`, `auditor`, `admin`)
are what dotwire's own authorization code checks against. Roles are populated by seed data at
first run and can subsequently be managed via the admin API, so a host never needs direct
database access to grant or revoke a role.

## Example: minting a token (host side)

**host-side example — this code does NOT run in dotwire.** It illustrates what a host
backend's token-minting endpoint looks like; dotwire only ever consumes the result.

Both host SDKs ship the signer, so a host normally never builds a JWS by hand. The key is the
PKCS#8 SLH-DSA private key generated under "Key exchange & rotation"; its variant sets the
token's `alg`.

C# (`Dotwire.Host`, .NET 10 on Linux with OpenSSL 3.5+):

```csharp
// Runs in the HOST application, not in dotwire.
using Dotwire.Host;

var options = new DotwireHostOptions
{
    BaseUrl = new Uri("https://api.chat.example.com"),
    Issuer = "my-host-app",
    KeyId = "2026-12-key-1",                                    // must match a kid in Auth:Keys
    PrivateKeyPem = File.ReadAllText("/run/secrets/dotwire-signing.key"), // PKCS#8 SLH-DSA
};
using var signer = new DotwireTokenSigner(options);             // signer.Algorithm is the variant

string token = signer.MintToken(
    hostUserId,                                                 // opaque to dotwire
    role: "member",                                             // member | auditor | admin
    displayName: displayName,                                   // optional
    ttl: TimeSpan.FromMinutes(15));                             // short TTL — see Threat notes
```

Node.js (`@dotwire/host`, Node 24.8.0 or later):

```typescript
// Runs in the HOST application, not in dotwire.
import { readFileSync } from "node:fs";
import { DotwireTokenSigner } from "@dotwire/host";

const signer = new DotwireTokenSigner({
  baseUrl: "https://api.chat.example.com",
  issuer: "my-host-app",
  keyId: "2026-12-key-1",                                       // must match a kid in Auth:Keys
  privateKeyPem: readFileSync("/run/secrets/dotwire-signing.key", "utf8"), // PKCS#8 SLH-DSA
});

const token = await signer.mintToken(hostUserId, {             // opaque to dotwire
  role: "member",                                               // member | auditor | admin
  displayName,                                                  // optional
  ttl: "15m",                                                   // whole number + s, m, h or d
});
```

Signing takes a few hundred milliseconds of CPU (Node runs it on the thread pool), so cache each
user's token and hand out the cached one until it is about a minute from expiry instead of minting
per request. A host on another language implements the wire format under "Token contract"
directly; any library that can produce a pure SLH-DSA signature (FIPS 205, empty context) over the
signing input works.

## Threat notes

- **Why the role cross-check exists.** A JWT's claims are only as trustworthy as the moment
  they were signed — a token can be stolen, or a role legitimately granted at mint time can be
  revoked before the token expires. Cross-checking `dw:role` against `user_roles` on every
  authorization decision means a demotion or revocation in the table takes effect immediately
  (with the default configuration; see the cache caution below), independent of how long the
  outstanding token has left to live.
- **Why the REST decision cache is opt-in.** `Dotwire:AuthCacheSeconds` (default `0`, capped at
  `60`) lets REST room routes reuse an allowed decision for that many seconds per node. A revoked
  user can keep REST access for up to that window if a revocation is missed (for example a lost
  broadcast, a direct database edit, or a concurrent membership add during a role change). The
  node's NATS user needs subscribe permission on `room.*.ephemeral.revoked`; if it is denied, the
  cache can run without receiving revocations. Enable it only if that window is acceptable, and keep it as low as
  the load allows. Denials are never cached. With an asynchronous read replica, the replica-lag
  note in ARCHITECTURE.md still applies, and the cache does not extend it while replica lag is
  shorter than `AuthCacheSeconds`, because a post-revocation tombstone blocks re-caching for that
  long. If replica lag is longer, a stale read after the tombstone expires can be cached for one
  more window, so read from the primary or a synchronous replica in that case.
- **Why live sockets are re-checked.** Revocation is broadcast over NATS core, which can drop
  a message; gateways therefore re-check membership right after registering a subscription and
  sweep all live subscriptions against `user_roles`/`room_members` every
  `Dotwire:MembershipSweepSeconds` (default 60). A role change also revokes the user's live
  subscriptions.
- **Why short TTLs.** Because dotwire has no token revocation list, revoking access to a
  *specific still-valid token* is bounded entirely by its TTL — the role cross-check protects
  against role drift, but a token that hasn't expired yet is still a valid credential for
  whatever it was scoped to at mint time. Short TTLs (guidance: 5–60 minutes) keep that window
  small; hosts needing tighter control should mint short-lived tokens and refresh them, not
  rely on long-lived ones. Because a forged TLS certificate could let an attacker on the network
  path copy a bearer token in transit (COMPLIANCE.md, "Post-quantum posture"), production
  deployments should set `Auth:MaxTokenLifetimeMinutes` to 15 or less; dotwire closes hub
  connections when their token expires.
- **Why an asymmetric, hash-based signature.**
  - *Asymmetric, so dotwire can't mint.* The host holds the private key and dotwire holds only
    public keys, so dotwire is structurally incapable of minting a valid token: it can only
    verify. A symmetric scheme such as HS256 would require dotwire to hold the signing secret,
    so any compromise of dotwire's config (or any bug that leaked the secret) would let an
    attacker mint arbitrary tokens. Asymmetric signing keeps dotwire permanently
    non-mint-capable by construction, not by policy.
  - *Not RSA or elliptic curves.* dotwire's threat model assumes RSA is broken and treats
    elliptic curves the same way (COMPLIANCE.md, "Post-quantum posture"). A forged token is
    full read, write and delete access as any user, including `admin`.
  - *Not ML-DSA or a hybrid.* Lattice schemes are treated as unproven, and a hybrid would still
    rest partly on a curve or a lattice. SLH-DSA rests only on SHA-2, which the audit chain and
    the at-rest encryption already trust.
  - *Why 256s by default.* SHA2-256s is NIST level 5, the same strength as the AES-256 keys
    that protect content at rest. 128s (level 1) exists for deployments that must fit tokens
    under an L7 edge's URL limit.
- **The `alg` is bound to the key.** A token's `alg` must equal the variant of the key its `kid`
  selects, so a key is never checked against a parameter set it wasn't generated for, and there
  is no algorithm a token can name to change how dotwire verifies it.
- **Transport consequences of 40 KB tokens.** A 256s token is about 40 KB. Hub and SSE connects
  carry a connect ticket of about 230 characters instead, so the token never reaches a WebSocket
  URL and is not held for the life of a connection. It travels once per ticket request, in the
  `Authorization` header of `POST /realtime/ticket`, and that request still needs a proxy that
  allows a 40 KB header: with 256s keys every proxy in front of dotwire must be TCP passthrough
  (ARCHITECTURE.md, "Deployment posture"). If an edge in your path rejects that request, use 128s
  keys (about 11 KB), at the cost of that edge seeing plaintext.

## The two key systems (do not confuse them)

dotwire involves two entirely separate key systems that must never be conflated. AUTH.md
covers the first; ARCHITECTURE.md's "Encryption at rest & data lifecycle" section covers the
second in full.

| | Host JWT signing keys | dotwire encryption keys |
|---|---|---|
| Algorithm | SLH-DSA-SHA2-256s or -128s (asymmetric, hash-based) | AES-256-GCM (symmetric) |
| Who holds the secret | The HOST app (PKCS#8 private key) | dotwire (service key) |
| dotwire holds | Public key only (inline SPKI PEM in `Auth:Keys`) | The key itself |
| Purpose | Prove who a user is | Encrypt content at rest |
| Rotation | New `kid` in `Auth:Keys` on every node | New key id; old keys retained to decrypt old messages |

One sentence to keep them apart for good: JWT keys authenticate people; encryption keys
protect disks. Losing the first means impersonation — someone else can mint tokens claiming to
be your users; losing the second means unreadable history — dotwire's own encrypted message
content becomes permanently unrecoverable, so back it up like the archive it is.
