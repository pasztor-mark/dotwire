# Dotwire.Host (.NET)

For coding agents adding dotwire to an application, see the [SDK integration guide](https://github.com/pasztor-mark/dotwire/blob/main/docs/SDK_AGENT_GUIDE.md).

Full documentation: [https://dotwire.dev/docs](https://dotwire.dev/docs)

Host-side SDK for **dotwire**, the compliance-first, self-hosted chat backend. It mints
post-quantum SLH-DSA (FIPS 205) tokens with the host's private key and talks to dotwire over HTTP,
including the compliance surface: audit trail and chain verification, legal holds, retention,
redaction, account erasure, DSAR export and the access log. Every admin and compliance action lands
in a hash-chained, tamper-evident audit log. dotwire is compliance-ready, not certified: it gives you the technical controls, and certification attaches to your deployment ([COMPLIANCE.md](https://github.com/pasztor-mark/dotwire/blob/main/COMPLIANCE.md)).

Every message reaches dotwire *through the host backend*, which is what makes the moderation hooks
below both cheap and complete.

**Requirements:** targets `net10.0` only (`SlhDsa` exists only there; .NET 8 and 9 reached end of
life on 2026-11-10) and needs **Linux with OpenSSL 3.5 or later**, for example the
`mcr.microsoft.com/dotnet/*:10.0-resolute` (Ubuntu 26.04) images. .NET on Windows and macOS has no
SLH-DSA, so `DotwireTokenSigner` throws `PlatformNotSupportedException` there: run the host in
Docker, or use [`@dotwire/host`](../packages/host) on Node 24.8.0 or later. Upgrading from 0.6.0?
See [UPGRADING.md](../UPGRADING.md), v0.7.0.

```bash
dotnet add package Dotwire.Host
```

```csharp
var options = new DotwireHostOptions
{
    BaseUrl = new Uri("http://localhost:8080"),
    Issuer = "my-host",
    KeyId = "host-key-1",
    PrivateKeyPem = File.ReadAllText("host-jwt.key"), // PKCS#8 SLH-DSA private key
};
var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
{
    BaseAddress = options.BaseUrl,
};
IDotwireHostClient client = new DotwireHostClient(http, new DotwireTokenSigner(options), options);

var ack = await client.SendAsUserAsync(roomId, "user-42", "hello");
// ack.Seq is the JetStream ordering token - the handle a later redaction targets.

var participantIds = await client.GetRoomParticipantsAsync(roomId, "user-42");
// The caller must be a room member. Resolve names and avatars in the host app.
```

## Signing key

`PrivateKeyPem` is a PKCS#8 SLH-DSA private key (`-----BEGIN PRIVATE KEY-----`) of variant
`SLH-DSA-SHA2-256s` (recommended) or `SLH-DSA-SHA2-128s`. The key decides the token's `alg`, which
`DotwireTokenSigner.Algorithm` exposes; any other key, including RSA, throws at construction. Its
public half goes into dotwire's `Auth:Keys:{KeyId}`. Generate a pair with Node 24.8+ or OpenSSL
3.5+:

```sh
openssl genpkey -algorithm SLH-DSA-SHA2-256s -out host-jwt.key
openssl pkey -in host-jwt.key -pubout -out host-jwt.pub
```

AUTH.md, "Key exchange & rotation," has the Node one-liner and the rotation steps.

**Cache tokens.** A 256s signature takes 0.23–0.40 s of CPU and the token is about 40 KB. The
client caches its own admin, auditor and per-user tokens (see "Identity rules"), but
`MintToken` mints a new one every call: cache the tokens you hand to browsers per user, and reuse
each until about a minute before it expires.

**Multinode:** set `RealtimeUrl` to the gateway hostname (for example
`https://rt.chat.example.com`) when gateways and API nodes have separate hostnames. Only the SSE
stream (`StreamEventsAsync`) and `CreateConnectTicketAsync` use it; every other REST call stays on `BaseUrl`. Unset, it falls back to
`BaseUrl`.

## Dependency injection (`AddDotwireHost`) - requires two extra packages

The SDK itself has no package dependencies, so it stays usable in any .NET app without pulling in ASP.NET Core or the generic host. Real DI
registration (`services.AddDotwireHost(...)`) needs `Microsoft.Extensions.DependencyInjection.Abstractions`
and `Microsoft.Extensions.Configuration.Abstractions`, which this project deliberately does
**not** reference - add them yourself if you want the extension method:

```bash
dotnet add package Microsoft.Extensions.DependencyInjection.Abstractions
dotnet add package Microsoft.Extensions.Configuration.Abstractions
```

Until those are referenced by your project, `Dotwire.Host` ships without an
`AddDotwireHost` method at all - there is nothing to call. Once you've added the packages,
wire it up yourself with the same shape this SDK would otherwise generate for you (config
keys match `DotwireHostOptions` property names exactly, no reflection binder):

```csharp
public static class DotwireHostServiceCollectionExtensions
{
    public static IServiceCollection AddDotwireHost(this IServiceCollection services, IConfiguration section)
    {
        var options = new DotwireHostOptions
        {
            BaseUrl = new Uri(section["BaseUrl"]!),
            RealtimeUrl = section["RealtimeUrl"] is { } rt0 ? new Uri(rt0) : null,
            Issuer = section["Issuer"]!,
            Audience = section["Audience"] ?? "dotwire",
            KeyId = section["KeyId"]!,
            PrivateKeyPem = section["PrivateKeyPem"]!,
            AdminUserId = section["AdminUserId"] ?? DotwireHostOptions.DefaultAdminUserId,
            AuditorUserId = section["AuditorUserId"] ?? DotwireHostOptions.DefaultAuditorUserId,
            DefaultTokenTtl = section["DefaultTokenTtl"] is { } ttl ? TimeSpan.Parse(ttl) : TimeSpan.FromMinutes(15),
            RequestTimeout = section["RequestTimeout"] is { } rt ? TimeSpan.Parse(rt) : TimeSpan.FromSeconds(15),
            WebhookSecret = section["WebhookSecret"],
            RoleCacheTtl = section["RoleCacheTtl"] is { } rc ? TimeSpan.Parse(rc) : TimeSpan.FromMinutes(5),
        };
        return services.AddDotwireHost(o =>
        {
            o.BaseUrl = options.BaseUrl; o.RealtimeUrl = options.RealtimeUrl; o.Issuer = options.Issuer; o.Audience = options.Audience;
            o.KeyId = options.KeyId; o.PrivateKeyPem = options.PrivateKeyPem;
            o.AdminUserId = options.AdminUserId; o.AuditorUserId = options.AuditorUserId;
            o.DefaultTokenTtl = options.DefaultTokenTtl; o.RequestTimeout = options.RequestTimeout;
            o.WebhookSecret = options.WebhookSecret; o.RoleCacheTtl = options.RoleCacheTtl;
        });
    }

    public static IServiceCollection AddDotwireHost(this IServiceCollection services, Action<DotwireHostOptions> configure)
    {
        var options = new DotwireHostOptions { BaseUrl = null!, Issuer = null!, KeyId = null!, PrivateKeyPem = null! };
        configure(options);
        services.AddSingleton(options);
        services.AddSingleton(sp => new DotwireTokenSigner(sp.GetRequiredService<DotwireHostOptions>()));
        services.AddSingleton<HttpClient>(_ => new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        { BaseAddress = options.BaseUrl });
        services.AddSingleton<IDotwireHostClient>(sp => new DotwireHostClient(
            sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<DotwireTokenSigner>(), options));
        return services;
    }
}
```

## Identity rules

- Roles/membership/injection/redaction/DSAR/retention are minted as `AdminUserId`
  (default `host-admin`, preseeded by migration 0004 with the `admin` role).
- Audit read/verify/checkpoints are minted as `AuditorUserId` (default `host-auditor`,
  preseeded by migration 0007 with the `auditor` role).
- Send-as-user / history-as-user / SSE-as-user / `HandleClientSendAsync` mint as that user
  id and resolve role automatically: try `member` first, and on a `403` look the role up via
  `GET /admin/users/{userId}/role`, cache it for `RoleCacheTtl`, and retry once. A second
  `403` surfaces as `DotwireApiException` with `Kind == Forbidden`.
- `MintToken(userId, role, ...)` bypasses resolution entirely - you assert the role.

Member-scoped calls the SDK makes on a user's behalf (history, send, participants, SSE) also carry
`dw:actor` = `AdminUserId`, so the access log attributes the read to the host rather than to the
member. `MintToken` sets `dw:actor` only when you pass `actor`: tokens you hand to end-user clients stay unattributed.
`GetAccessLogAsync` is auditor-scoped and throws `Kind == Unavailable` (503) only when the read
cannot be recorded in the audit log (`audit_unavailable`). The query works whether or not logging is
enabled; a disabled log returns whatever earlier enabled periods recorded.

Admin and auditor tokens, and the per-user tokens for member-scoped calls (keyed by user, role
and actor, at most 1024), are cached internally and re-minted one minute before their own expiry,
so calling these methods in a hot loop doesn't re-mint a token per call.

## System messages

```csharp
var ack = await client.SendSystemMessageAsync(roomId, "system announcement");
var botAck = await client.SendSystemMessageAsync(roomId, "build finished", senderId: "bot:ci");
```

Calls `POST /admin/rooms/{roomId}/messages` as `AdminUserId`. The sender id defaults to
`system`; the admin doesn't need to be a room member, and every injection is audited. If the
audit event can't be written, dotwire erases the message before anyone sees it and the call
throws `DotwireApiException` with `Kind == Unavailable`, so retrying is safe.

## Moderation: two hooks, two speeds

| Hook | When it runs | Cost it adds to a send | Put here |
|---|---|---|---|
| `Presend` | before the HTTP call (direct SDK sends) or before the webhook responds (server call-outs) | its own runtime, *blocking* | cheap, local, deterministic checks: blocklists/regex, length caps, per-user rate limits |
| `PostSend` | after dotwire's `202`/postsend call-out, with `Seq` | a channel write (µs) | hand-off to asynchronous review - anything that calls a network service |

Both hooks run in **four** places, so one implementation covers every path a message can
take through your host: `SendAsUserAsync`, `HandleClientSendAsync` (your own client-send
endpoint), and `HandlePresendWebhookAsync`/`HandlePostSendWebhookAsync` (dotwire's own
webhook call-outs, if you've pointed `Dotwire:Webhooks:Presend:Url`/`PostSend:Url` at your
host instead of calling the SDK directly). They never run for `SendSystemMessageAsync`
(host-authored injection).

`Presend` can reject (`PresendRejectedException` from `SendAsUserAsync`; a `422`
`presend_rejected` webhook/`HandleClientSendAsync` response otherwise) or rewrite content.
`PostSend` runs only for accepted messages, because only those have a `(RoomId, Seq)` that a
verdict can act on; if it throws from `SendAsUserAsync` you get `PostSendException` carrying
the ack (the send already happened - never retry it). The webhook handler variant swallows a
throwing `PostSend` instead, since the server's own postsend contract is best-effort and the
send it describes has already happened either way.

When the server runs with `Dotwire:HubSend:Enabled=true` (the default), `POST /rooms/{roomId}/messages`
shares one per-user send bucket with the hub `Send` method. The bucket is checked before the
role and membership checks (a malformed body still gets `400` first), and an exhausted bucket
returns `429` with `Retry-After`, surfaced as `DotwireApiException` with `Kind ==
DotwireErrorKind.RateLimited` and `RetryAfter` set. Other errors keep their mapping: `403`
`Forbidden`, `422` `PresendRejected`, `503` `Unavailable`. `SendAsUserAsync` never retries a
`429` itself, and `Idempotency-Key` semantics are unchanged. This SDK has no hub transport:
hub sending is member-facing and lives in `@dotwire/client` (`hubSend`, on by default), as with
`Typing`.

```csharp
client.Presend = (ctx, ct) => Task.FromResult(
    Blocklist.Hits(ctx.Content) ? PresendResult.Reject("blocked term") : PresendResult.Accept());

var queue = new ModerationQueue();          // bounded; back-pressures sends when full
client.PostSend = queue.PostSendHook;
```

### Client-send and webhook handlers

If your host exposes its own "send a message" endpoint for browser/mobile clients (rather
than having them call dotwire directly), route the request body through
`HandleClientSendAsync` and write its `Json`/`StatusCode` straight back:

```csharp
app.MapPost("/my-app/rooms/{roomId}/send", async (HttpRequest req, string userId) =>
{
    var result = await client.HandleClientSendAsync(req.Body, userId);
    return Results.Text(result.Json, "application/json", statusCode: result.StatusCode);
});
```

If instead you've configured dotwire's own `Dotwire:Webhooks:Presend:Url`/`PostSend:Url` to
point at your host, wire the same `Presend`/`PostSend` delegates through the matching
handlers. dotwire sends every webhook body as an AES-256-GCM envelope
(`application/octet-stream`, ARCHITECTURE.md "Webhooks"), and the handlers open it with
`DotwireHostOptions.WebhookSecret`: base64 of at least 32 random bytes (`openssl rand -base64 32`),
the same value as the server's `Dotwire:Webhooks:Secret`. An invalid or short secret throws in the
`DotwireHostClient` constructor, and the handlers throw when no secret is set. They reject a
timestamp more than `WebhookTimestampTolerance` (default five minutes) off and bodies larger than
`MaxWebhookBodyBytes` (default 1 MiB, `413`); a stale timestamp or an envelope that doesn't open
gets a bare `401` with body `{}`. The presend handler seals its verdict for that request, so the
reply is binary too.

`WebhookHeaders` carries only `X-Dotwire-Timestamp`, and `WebhookResult` is
`(StatusCode, ContentType, Body)`: write all three to the response.

```csharp
static WebhookHeaders Headers(HttpRequest req) => new(req.Headers["X-Dotwire-Timestamp"]);

static async Task Write(HttpResponse res, WebhookResult result)
{
    res.StatusCode = result.StatusCode;
    res.ContentType = result.ContentType;
    await res.Body.WriteAsync(result.Body);
}

app.MapPost("/webhooks/presend", async (HttpRequest req, HttpResponse res) =>
    await Write(res, await client.HandlePresendWebhookAsync(req.Body, Headers(req), req.HttpContext.RequestAborted)));

app.MapPost("/webhooks/postsend", async (HttpRequest req, HttpResponse res) =>
    await Write(res, await client.HandlePostSendWebhookAsync(req.Body, Headers(req), req.HttpContext.RequestAborted)));
```

A postsend or erasure request can be replayed within the timestamp window, so dedupe on
`(RoomId, Seq)`. Webhook URLs must be `https` outside Development, and with hub sends on, presend
runs on gateway nodes, so they need outbound access to your webhook URL. `AllowUnsignedWebhooks`,
`AllowLegacyWebhookSignatures` and the `(Stream, string? signatureHeader)` overloads were removed
in 0.7.0.

### Erasure notices

`HandleErasureWebhookAsync` opens and parses dotwire's erasure notices, using the same envelope,
timestamp window and body cap as the postsend handler. Set `Erasure` to apply them. Delivery is
at least once, so the handler must be idempotent. If `Erasure` throws, the handler answers `500`, and
dotwire retries the notice. Notices carry ids only and never content.

```csharp
client.Erasure = async (notice, ct) =>
{
    // message.redacted: RoomId and Seq name the message.
    // user.erased, Status "partial": apply notice.Mode to notice.Messages (delete, or set the sender to dotwire:erased).
    // user.erased, Status "completed": drop any remaining non-message data for notice.UserId.
    await myStore.ApplyErasureAsync(notice, ct);
};

app.MapPost("/webhooks/erasure", async (HttpRequest req, HttpResponse res) =>
    await Write(res, await client.HandleErasureWebhookAsync(req.Body, Headers(req), req.HttpContext.RequestAborted)));
```

Do not re-derive hold or keep rules in the receiver. dotwire applied them before it listed a message.

### Batched asynchronous review

`BatchModerationWorker` drains the queue in size-or-time bounded batches, asks an
`IModerationClassifier` for verdicts, and runs an action for each flagged one - by default,
physical redaction through the admin API, retrying up to three times on a `429` and honoring
the server's `Retry-After`:

```csharp
IModerationClassifier classifier = yourClassifier; // your IModerationClassifier implementation
var worker = new BatchModerationWorker(
    queue,
    classifier,
    onFlagged: BatchModerationWorker.RedactWith(client),
    new BatchModerationOptions { MaxBatchSize = 100, MaxBatchDelay = TimeSpan.FromSeconds(30) },
    onError: ex => logger.LogError(ex, "moderation"));

// e.g. inside a BackgroundService:
await worker.RunAsync(stoppingToken);
```

The classifier is yours to implement: any `IModerationClassifier` that returns a verdict per
message works, and the batching, retry and redaction plumbing above stays the same. Batched
verdicts arrive in minutes rather than seconds, which is the right trade for a second line of
defense behind `Presend`.

## Redaction

```csharp
var result = await client.RedactMessageAsync(roomId, seq);
// result.RemovedFromHistory, result.RemovedFromStream
```

Calls `DELETE /admin/rooms/{roomId}/messages/{seq}` as `AdminUserId` (default `host-admin`,
preseeded with the `admin` role). dotwire physically erases the message from Postgres and
from the JetStream stream, appends an ids-only audit event, and sends `MessageRetracted`
to live subscribers of the room. It is idempotent: a retry after success is a `200` with both
flags `false`. See ARCHITECTURE.md, "Redaction mechanics".

A redaction that a legal hold or a setting refuses throws `DotwireApiException` with
`Kind == Conflict` (`legal_hold`, `minimum_keep` or `changes_not_allowed`). Nothing is deleted, and no
audit row is written.

## Compliance, holds and erasure

```csharp
var settings = await client.GetComplianceSettingsAsync();
// AllowChanges, MinimumKeepDays, ErasureMode, ActiveHolds, RetentionPaused,
// AccessLogEnabled, AccessLogRetentionDays

var hold = await client.PlaceRoomLegalHoldAsync(roomId, "matter-2026-114");
await client.ReleaseLegalHoldAsync(hold.Id);
var active = await client.ListLegalHoldsAsync(activeOnly: true);
```

`matterRef` is stored in plaintext, so pass an opaque reference, never a name or a description. A room
hold covers every message in that room, and a user hold covers every message that user sent. While any
hold is active, retention is paused (`RetentionPaused`). Releasing a hold twice answers `409`.

```csharp
var started = await client.EraseUserAsync("user-42", ErasureMode.Anonymize); // 202
var status = await client.GetErasureAsync(started.Id);
// status.Status: "in_progress", "waiting" (status.BlockedBy names legal_hold, minimum_keep or
// changes_not_allowed), or "completed" (status.CompletedAt is set)
```

Erasure revokes the user's room memberships and role at once, as `DeleteUserRoleAsync` does. The
messages are handled in the background: `Anonymize` re-attributes them to `dotwire:erased`, and `Delete`
removes them and leaves tombstones. Holds, minimum keep and write-once settings still apply, so a held
message keeps the erasure `waiting`. Erasing the caller's own id, or the last admin, is refused with
`Conflict`. While an erasure is open, role changes and member adds for that user are refused with
`Conflict` (`erasure_open`). Use `ListUserErasuresAsync(userId)` if you lost the erasure id. Erasure does
not delete the identity from your own user table; that is your job.

```csharp
var result = await client.EmergencyDeleteMessageAsync(roomId, seq, EmergencyDeletionReason.CourtOrder);
// or: await room.EmergencyDeleteAsync(seq, EmergencyDeletionReason.IllegalContent);
```

The reason is required and is recorded as a code only (`IllegalContent` or `CourtOrder`), because free
text could carry personal data into the audit log. Emergency deletion bypasses holds, minimum keep and
write-once. It is audited (`message.redacted.emergency`) before the delete. There is no second approver.

## Audit, retention, DSAR export

```csharp
var page = await client.ReadAuditLogAsync(afterId: 0, limit: 100);
var verification = await client.VerifyAuditLogAsync(full: true);
var checkpoints = await client.GetAuditCheckpointsAsync();

await client.SetMessageRetentionDaysAsync(365); // 0 = indefinite
var days = await client.GetMessageRetentionDaysAsync();

var access = await client.GetAccessLogAsync(new AccessLogQuery(
    From: DateTimeOffset.UtcNow.AddDays(-7), RoomId: roomId, Limit: 200));
// access.Entries (Kind "live" | "history"), access.Next is the cursor for the next page, or null

var export = await client.ExportUserAsync(userId);          // buffered UserExport, includes AccessLog
await client.ExportUserAsync(userId, someStream);            // streamed straight through
```

### Archiving and exporting

```csharp
await using var archive = File.Create("audit.ndjson");
var last = await client.ArchiveAuditLogAsync(archive, afterId: 0);
// later: ArchiveAuditLogAsync(archive, last.LastId, last.LastHash), since previousHash is required when afterId > 0
```

`ArchiveAuditLogAsync` pages the audit log to NDJSON. It recomputes each hash from its predecessor and
throws `InvalidDataException` at the first break. It also writes the checkpoints. Every page emits an
`audit.read` event, as any audit read does.

```csharp
await using var export = File.Create("room-history.ndjson");
var count = await client.ExportRoomHistoryAsync(roomId, "host-export", export);
```

`ExportRoomHistoryAsync` reads history as the named user, so that user must be a room member. Add a
dedicated export member through `AddRoomMembersAsync` (audited as `member.added` and visible to
participants), and remove it afterwards. The export pages from the oldest message and writes one
`HistoryMessage` per line. A message whose encryption key id is no longer configured on the server is written as a placeholder with `content: null` and `undecryptable: true`, so the export never skips a row silently.

## SSE event streaming

```csharp
await foreach (var evt in client.StreamEventsAsync(roomId, asUserId: "user-42"))
{
    switch (evt)
    {
        case MessageEvent m: Console.WriteLine($"{m.SenderId}: {m.Content}"); break;
        case RetractedEvent r: Console.WriteLine($"redacted {r.Seq}"); break;
        case ErasedEvent e: Console.WriteLine($"erased {e.Mode}: {string.Join(',', e.Seqs)}"); break;
        case TypingEvent t: break;
        case PresenceEvent p: break;
        case RevokedEvent: return; // membership revoked - server closed the stream, we stop
    }
}
```

By default (`StreamOptions.AutoResume = true`) a dropped connection reconnects with
`Last-Event-ID` set to the last seen message seq, using exponential backoff (1s, capped at
30s) and the cached per-user token (re-minted near expiry) on each attempt - until cancelled or a
`RevokedEvent` is yielded, which never triggers a reconnect. The stream connects to `RealtimeUrl`
when set, otherwise to `BaseUrl`.

`StreamEventsAsync` authenticates with a connect ticket automatically: before every connect
attempt it posts the user's token to `POST /realtime/ticket` and opens the stream with the
returned single-use ticket (valid 30 s), so the long-lived stream never carries the token. A
server older than 0.7.2 answers `404`, and only then does the stream fall back to sending the
token. Any other ticket failure (`401`, `429`, `5xx`) fails the attempt without sending the token:
with `AutoResume`, a `429` or `5xx` is retried with backoff and a `401` ends the stream. A `401` on
the stream itself, after a ticket was sent (for example during an `Auth__TicketSecret` rotation), is
retried once with a fresh ticket; a second `401` ends the stream.

To hand a ticket to a client yourself (for example a browser opening the hub or an
`EventSource`), call `CreateConnectTicketAsync`:

```csharp
var ticket = await client.CreateConnectTicketAsync("user-42");
```

`role` defaults to the cached role for that user, else `member`. The request goes to
`RealtimeUrl` when set, otherwise to `BaseUrl`. Any non-success status, `404` included, throws
`DotwireApiException`. Request a fresh ticket for every connect: each one opens one connection.

## Errors

`DotwireApiException` carries `Kind` (`BadRequest`, `Unauthorized`, `Forbidden`, `NotFound`,
`Conflict`, `PresendRejected`, `RateLimited`, `Unavailable`, `Unknown`), the wire `ErrorCode`/`Reason`
(the response body's `error`/`reason` fields, when present), and `RetryAfter` (parsed from
the `Retry-After` header on a `429`). A `409` is `Conflict`, with codes such as `legal_hold`,
`minimum_keep`, `changes_not_allowed`, `already_released`, `erasure_open`, `self_erasure` and
`last_admin`.
