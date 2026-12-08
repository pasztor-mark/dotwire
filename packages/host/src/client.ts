import { decodeSecret, openRequest, saltOf, sealReply } from './envelope.js';
import { DotwireTokenSigner } from './signer.js';
import { DotwireHostRoom } from './room.js';
import { DotwireApiError, mapErrorKind, PresendRejectedError, PostSendError } from './errors.js';
import { parseSseStream, toRoomEvent } from './sse.js';
import { auditChainHash, GENESIS_HASH } from './audit-chain.js';
import { delay, isAbortError } from './util.js';
import type {
  AccessLogPage,
  AccessLogQuery,
  AddRoomMembersOptions,
  AuditArchiveResult,
  AuditCheckpointsResponse,
  AuditPageResponse,
  AuditVerificationResponse,
  ClientSendResult,
  ComplianceSettings,
  DotwireHostConfig,
  DotwireRole,
  EmergencyDeleteReason,
  ErasureMode,
  ErasureNotice,
  ErasureStatus,
  GetMessagesOptions,
  LegalHold,
  MintTokenOptions,
  PostSendContext,
  PresendContext,
  RedactMessageResponse,
  RetentionResponse,
  RoomEvent,
  RoomHistoryResponse,
  RoomMembersResponse,
  SendAsUserOptions,
  SendMessageResult,
  SendSystemMessageOptions,
  StreamRoomEventsOptions,
  TokenResponseOptions,
  UserExport,
  UserRoleResponse,
  UserRoomsResponse,
  WebhookHeaders,
  WebhookResult
} from './types.js';

const DEFAULT_ADMIN_USER_ID = 'host-admin';
const DEFAULT_AUDITOR_USER_ID = 'host-auditor';
const DEFAULT_AUDIENCE = 'dotwire';
const DEFAULT_TOKEN_TTL = '15m';
const DEFAULT_REQUEST_TIMEOUT_MS = 15_000;
const DEFAULT_ROLE_CACHE_TTL_MS = 300_000;
const MAX_CACHED_MEMBER_TOKENS = 1024;
const OCTET_STREAM = 'application/octet-stream';
/** Re-mints a cached admin/auditor token when less than this much life remains. */
const TOKEN_REFRESH_MARGIN_SECONDS = 60;
const DEFAULT_WEBHOOK_TOLERANCE_SECONDS = 300;
const DEFAULT_MAX_WEBHOOK_BODY_BYTES = 1024 * 1024;
const UUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export class PayloadTooLargeError extends Error {
  constructor() {
    super('request body exceeds the configured limit');
    this.name = 'PayloadTooLargeError';
  }
}

export function roomPath(roomId: string): string {
  if (typeof roomId !== 'string' || !UUID_PATTERN.test(roomId)) throw new TypeError('invalid roomId: expected a UUID');
  return roomId;
}

function isoString(value: string | Date): string {
  return typeof value === 'string' ? value : value.toISOString();
}

export function seqPath(seq: number): string {
  if (!Number.isSafeInteger(seq) || seq <= 0) throw new TypeError('invalid seq: expected a positive integer');
  return String(seq);
}

export async function readBoundedBytes(request: Request, maxBytes: number): Promise<Buffer> {
  const declared = Number(request.headers.get('content-length'));
  if (Number.isFinite(declared) && declared > maxBytes) throw new PayloadTooLargeError();
  if (!request.body) return Buffer.alloc(0);
  const reader = request.body.getReader();
  const chunks: Uint8Array[] = [];
  let total = 0;
  try {
    while (true) {
      const { done, value } = await reader.read();
      if (done) break;
      total += value.byteLength;
      if (total > maxBytes) {
        await reader.cancel().catch(() => undefined);
        throw new PayloadTooLargeError();
      }
      chunks.push(value);
    }
  } finally {
    reader.releaseLock();
  }
  return Buffer.concat(chunks);
}

export async function readBoundedText(request: Request, maxBytes: number): Promise<string> {
  return (await readBoundedBytes(request, maxBytes)).toString('utf8');
}

function jitter(ms: number): number {
  return Math.round(ms * (0.5 + Math.random() * 0.5));
}

interface RawFetchOptions {
  query?: Record<string, string | number | boolean | undefined>;
  body?: unknown;
  baseUrl?: string;
  token?: string;
  extraHeaders?: Record<string, string>;
  signal?: AbortSignal;
  /** When false, no `AbortSignal.timeout` is applied - used for the long-lived SSE GET. */
  timeout?: boolean;
  connectTicket?: boolean;
}

const TICKET_PATH = '/realtime/ticket';

/** Lazily mints a token and re-mints it once fewer than a minute of life remains. */
class CachedToken {
  private readonly mint: () => Promise<string>;
  private token: string | undefined;
  private refreshAtSeconds = 0;
  private pending: Promise<string> | undefined;

  constructor(mint: () => Promise<string>) {
    this.mint = mint;
  }

  get(): Promise<string> {
    const now = Date.now() / 1000;
    if (this.token && now < this.refreshAtSeconds) {
      return Promise.resolve(this.token);
    }
    this.pending ??= this.mint()
      .then((token) => {
        this.token = token;
        const expiresAt = decodeExpiry(token) ?? now + 900;
        this.refreshAtSeconds = expiresAt - Math.min(TOKEN_REFRESH_MARGIN_SECONDS, (expiresAt - now) / 2);
        return token;
      })
      .finally(() => {
        this.pending = undefined;
      });
    return this.pending;
  }
}

function decodeExpiry(jwt: string): number | undefined {
  try {
    const payloadSegment = jwt.split('.')[1];
    const json = Buffer.from(payloadSegment, 'base64url').toString('utf8');
    const payload = JSON.parse(json) as { exp?: number };
    return typeof payload.exp === 'number' ? payload.exp : undefined;
  } catch {
    return undefined;
  }
}

/** Caches a resolved role per user id for `roleCacheTtlMs`. */
class RoleCache {
  private readonly entries = new Map<string, { role: DotwireRole; expiresAt: number }>();
  private readonly ttlMs: number;

  constructor(ttlMs: number) {
    this.ttlMs = ttlMs;
  }

  get(userId: string): DotwireRole | undefined {
    const entry = this.entries.get(userId);
    if (!entry) return undefined;
    if (Date.now() > entry.expiresAt) {
      this.entries.delete(userId);
      return undefined;
    }
    return entry.role;
  }

  set(userId: string, role: DotwireRole): void {
    this.entries.set(userId, { role, expiresAt: Date.now() + this.ttlMs });
  }
}

/**
 * Node/TypeScript counterpart of `Dotwire.Host.DotwireHostClient` (.NET). Mints its own tokens
 * and talks to a dotwire server entirely over its frozen HTTP surface - see spec §3 for the
 * server's wire shapes and §4/§5 for the identity and role-resolution rules this class follows.
 */
export class DotwireHostClient {
  private readonly config: DotwireHostConfig;
  private readonly signer: DotwireTokenSigner;
  private readonly baseUrl: string;
  private readonly realtimeUrl: string;
  private readonly fetchImpl: typeof fetch;
  private readonly requestTimeoutMs: number;
  private readonly adminUserId: string;
  private readonly auditorUserId: string;
  private readonly defaultTtl: string;
  private readonly roleCache: RoleCache;
  private readonly adminToken: CachedToken;
  private readonly auditorToken: CachedToken;
  private readonly memberTokens = new Map<string, CachedToken>();
  private readonly webhookSecret: Buffer | undefined;

  presend?: (ctx: PresendContext) => Promise<import('./types.js').PresendResult> | import('./types.js').PresendResult;
  postSend?: (ctx: PostSendContext) => Promise<void> | void;

  constructor(config: DotwireHostConfig) {
    this.config = config;
    this.signer = new DotwireTokenSigner({
      ...config,
      audience: config.audience ?? DEFAULT_AUDIENCE,
      defaultTokenTtl: config.defaultTokenTtl ?? DEFAULT_TOKEN_TTL
    });
    this.baseUrl = config.baseUrl.replace(/\/$/, '');
        this.realtimeUrl = (config.realtimeUrl ?? config.baseUrl).replace(/\/$/, '');
    this.fetchImpl = config.fetch ?? fetch;
    this.requestTimeoutMs = config.requestTimeoutMs ?? DEFAULT_REQUEST_TIMEOUT_MS;
    this.adminUserId = config.adminUserId ?? DEFAULT_ADMIN_USER_ID;
    this.auditorUserId = config.auditorUserId ?? DEFAULT_AUDITOR_USER_ID;
    this.defaultTtl = config.defaultTokenTtl ?? DEFAULT_TOKEN_TTL;
    this.roleCache = new RoleCache(config.roleCacheTtlMs ?? DEFAULT_ROLE_CACHE_TTL_MS);
    this.adminToken = new CachedToken(() => this.signer.mintToken(this.adminUserId, { role: 'admin', ttl: this.defaultTtl }));
    this.auditorToken = new CachedToken(() => this.signer.mintToken(this.auditorUserId, { role: 'auditor', ttl: this.defaultTtl }));
    this.webhookSecret = config.webhookSecret === undefined ? undefined : decodeSecret(config.webhookSecret, 'webhookSecret');
    this.presend = config.presend;
    this.postSend = config.postSend;
  }

  // ---------------------------------------------------------------------
  // Tokens
  // ---------------------------------------------------------------------

  /** Mints a token directly. An explicit `role` bypasses all role resolution. */
  async mintToken(userId: string, options: MintTokenOptions = {}): Promise<string> {
    return this.signer.mintToken(userId, { ttl: this.defaultTtl, ...options });
  }

  /**
   * Returns a `Response` with body `{ token }`. When `role` is omitted, resolves it through the
   * cached admin lookup and falls back to `member` for an unknown user (404 on the lookup) since
   * there is no request of its own to fail here.
   */
  async tokenResponse(options: TokenResponseOptions): Promise<Response> {
    const role = options.role ?? (await this.resolveRoleForToken(options.userId));
    const token = await this.mintToken(options.userId, { role, displayName: options.displayName, ttl: options.ttl });
    return jsonResponse(200, { token });
  }

  private async resolveRoleForToken(userId: string): Promise<DotwireRole> {
    const cached = this.roleCache.get(userId);
    if (cached !== undefined) return cached;
    const looked = await this.lookupRole(userId);
    const role = looked ?? 'member';
    this.roleCache.set(userId, role);
    return role;
  }

  // ---------------------------------------------------------------------
  // Roles
  // ---------------------------------------------------------------------

  async setUserRole(userId: string, role: DotwireRole): Promise<UserRoleResponse> {
    const res = await this.adminRequest('PUT', `/admin/users/${encodeURIComponent(userId)}/role`, { body: { role } });
    await this.throwIfError(res, 'PUT', `/admin/users/${userId}/role`);
    this.roleCache.set(userId, role);
    return (await res.json()) as UserRoleResponse;
  }

  async getUserRole(userId: string): Promise<UserRoleResponse | null> {
    const path = `/admin/users/${userId}/role`;
    const res = await this.adminRequest('GET', `/admin/users/${encodeURIComponent(userId)}/role`);
    if (res.status === 404) return null;
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as UserRoleResponse;
  }

  async deleteUserRole(userId: string): Promise<void> {
    const path = `/admin/users/${userId}/role`;
    const res = await this.adminRequest('DELETE', `/admin/users/${encodeURIComponent(userId)}/role`);
    if (res.status === 404) return;
    await this.throwIfError(res, 'DELETE', path);
  }

  async getUserRooms(userId: string): Promise<string[]> {
    const path = `/admin/users/${userId}/rooms`;
    const res = await this.adminRequest('GET', `/admin/users/${encodeURIComponent(userId)}/rooms`);
    await this.throwIfError(res, 'GET', path);
    const data = (await res.json()) as UserRoomsResponse;
    return data.roomIds;
  }

  async exportUser(userId: string): Promise<UserExport> {
    const path = `/admin/users/${userId}/export`;
    const res = await this.adminRequest('GET', `/admin/users/${encodeURIComponent(userId)}/export`);
    await this.throwIfError(res, 'GET', path);
    const body = (await res.json()) as Omit<UserExport, 'accessLog'> & { accessLog?: UserExport['accessLog'] };
    return { ...body, accessLog: body.accessLog ?? [] };
  }

  /** Returns the raw response stream so the caller can pipe an arbitrarily large export without buffering it. */
  async exportUserStream(userId: string): Promise<ReadableStream<Uint8Array>> {
    const path = `/admin/users/${userId}/export`;
    const res = await this.adminRequest('GET', `/admin/users/${encodeURIComponent(userId)}/export`);
    await this.throwIfError(res, 'GET', path);
    if (!res.body) throw new Error('dotwire export response had no body');
    return res.body;
  }

  private async lookupRole(userId: string): Promise<DotwireRole | null> {
    const res = await this.adminRequest('GET', `/admin/users/${encodeURIComponent(userId)}/role`);
    if (res.status === 404) return null;
    await this.throwIfError(res, 'GET', `/admin/users/${userId}/role`);
    const data = (await res.json()) as UserRoleResponse;
    return data.role;
  }

  // ---------------------------------------------------------------------
  // Rooms
  // ---------------------------------------------------------------------

  room(roomId: string): DotwireHostRoom {
    return new DotwireHostRoom(this, roomId);
  }

  async addRoomMembers(roomId: string, userIds: string[], options: AddRoomMembersOptions = {}): Promise<string[]> {
    const ensureMemberRole = options.ensureMemberRole ?? true;
    const path = `/admin/rooms/${roomPath(roomId)}/members`;
    const res = await this.adminRequest('POST', path, { body: { userIds, ensureMemberRole } });
    await this.throwIfError(res, 'POST', path);
    const data = (await res.json()) as RoomMembersResponse;
    return data.members;
  }

  async removeRoomMember(roomId: string, userId: string): Promise<void> {
    const path = `/admin/rooms/${roomPath(roomId)}/members/${userId}`;
    const res = await this.adminRequest('DELETE', `/admin/rooms/${roomPath(roomId)}/members/${encodeURIComponent(userId)}`);
    if (res.status === 404) return;
    await this.throwIfError(res, 'DELETE', path);
  }

  async getRoomMembers(roomId: string): Promise<string[]> {
    const path = `/admin/rooms/${roomPath(roomId)}/members`;
    const res = await this.adminRequest('GET', path);
    await this.throwIfError(res, 'GET', path);
    const data = (await res.json()) as RoomMembersResponse;
    return data.members;
  }

  /** Reads participants under the user's own room membership, without admin access. */
  async getRoomParticipants(roomId: string, asUserId: string): Promise<string[]> {
    const path = `/rooms/${roomPath(roomId)}/participants`;
    const res = await this.fetchAsUser('GET', path, asUserId);
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as string[];
  }

  // ---------------------------------------------------------------------
  // Sending
  // ---------------------------------------------------------------------

  async sendAsUser(roomId: string, userId: string, content: string, options: SendAsUserOptions = {}): Promise<SendMessageResult> {
    const room = roomPath(roomId);
    if (this.presend) {
      const result = await this.presend({ roomId, content, senderUserId: userId });
      if (!result.allow) {
        throw new PresendRejectedError(result.rejectionReason ?? 'Message rejected by presend hook.');
      }
      if (result.content !== undefined) {
        content = result.content;
      }
    }

    const path = `/rooms/${room}/messages`;
    const res = await this.fetchAsUser('POST', path, userId, {
      body: { content },
      extraHeaders: options.idempotencyKey ? { 'Idempotency-Key': options.idempotencyKey } : undefined
    });
    await this.throwIfError(res, 'POST', path);
    const ack = (await res.json()) as SendMessageResult;

    if (this.postSend) {
      try {
        await this.postSend({ roomId, seq: ack.seq, time: ack.time, content, senderUserId: userId });
      } catch (err) {
        throw new PostSendError(ack, err);
      }
    }

    return ack;
  }

  /** Admin message injection (spec §3.3). Presend/postSend hooks do not run for system injections. */
  async sendSystemMessage(roomId: string, content: string, options: SendSystemMessageOptions = {}): Promise<SendMessageResult> {
    const senderId = options.senderId ?? 'system';
    const path = `/admin/rooms/${roomPath(roomId)}/messages`;
    const res = await this.adminRequest('POST', path, { body: { content, senderId } });
    await this.throwIfError(res, 'POST', path);
    return (await res.json()) as SendMessageResult;
  }

  async getMessages(roomId: string, options: GetMessagesOptions): Promise<RoomHistoryResponse> {
    const path = `/rooms/${roomPath(roomId)}/messages`;
    const res = await this.fetchAsUser('GET', path, options.asUserId, {
      query: { afterSeq: options.afterSeq, beforeSeq: options.beforeSeq, limit: options.limit }
    });
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as RoomHistoryResponse;
  }

  async exportRoomHistory(roomId: string, asUserId: string, sink: (line: string) => void | Promise<void>): Promise<number> {
    let afterSeq = 0;
    let count = 0;
    while (true) {
      const page = await this.getMessages(roomId, { asUserId, afterSeq, limit: 100 });
      for (const message of page.messages) {
        await sink(JSON.stringify(message));
        count++;
      }
      if (!page.hasMore) return count;
      const last = page.messages.at(-1);
      if (!last) throw new Error(`room history page after seq ${afterSeq} returned no readable messages`);
      afterSeq = last.seq;
    }
  }

  async createConnectTicket(userId: string, options: { role?: DotwireRole } = {}): Promise<string> {
    const role = options.role ?? this.roleCache.get(userId) ?? 'member';
    const res = await this.requestConnectTicket(await this.memberToken(userId, role));
    await this.throwIfError(res, 'POST', TICKET_PATH);
    return this.readTicket(res);
  }

  /** Parses SSE from `GET /rooms/{roomId}/events`, reconnecting on drop when `autoResume` (default true). */
  streamRoomEvents(roomId: string, options: StreamRoomEventsOptions): AsyncIterable<RoomEvent> {
    return this.streamRoomEventsGenerator(roomId, options);
  }

  private async *streamRoomEventsGenerator(roomId: string, options: StreamRoomEventsOptions): AsyncGenerator<RoomEvent> {
    const room = roomPath(roomId);
    const autoResume = options.autoResume ?? true;
    const signal = options.signal;
    let lastSeq = options.afterSeq;
    let backoffMs = 1000;
    const maxBackoffMs = 30_000;

    while (true) {
      if (signal?.aborted) return;

      let response: Response;
      try {
        response = await this.fetchAsUser('GET', `/rooms/${room}/events`, options.asUserId, {
          query: lastSeq === undefined ? {} : { afterSeq: lastSeq },
          extraHeaders: {
            Accept: 'text/event-stream',
            ...(lastSeq !== undefined ? { 'Last-Event-ID': String(lastSeq) } : {})
          },
          signal,

          baseUrl: this.realtimeUrl,
          timeout: false,
          connectTicket: true
        });
        if (!response.ok) {
          await this.throwIfError(response, 'GET', `/rooms/${room}/events`);
        }
      } catch (err) {
        if (signal?.aborted || isAbortError(err)) return;
        if (!autoResume || isTerminalStreamError(err)) throw err;
        await delay(jitter(backoffMs), signal).catch(() => undefined);
        backoffMs = Math.min(backoffMs * 2, maxBackoffMs);
        continue;
      }
      backoffMs = 1000;
      if (!response.body) return;

      let revoked = false;
      try {
        for await (const raw of parseSseStream(response.body, signal)) {
          const event = toRoomEvent(raw);
          if (!event) continue;
          if (event.type === 'message') lastSeq = event.seq;
          yield event;
          if (event.type === 'revoked') {
            revoked = true;
            break;
          }
        }
      } catch (err) {
        if (signal?.aborted || isAbortError(err)) return;
        if (!autoResume) throw err;
        await delay(jitter(backoffMs), signal).catch(() => undefined);
        backoffMs = Math.min(backoffMs * 2, maxBackoffMs);
        continue;
      }

      if (revoked || !autoResume || signal?.aborted) return;

      await delay(jitter(backoffMs), signal).catch(() => undefined);
    }
  }

  async redactMessage(roomId: string, seq: number): Promise<RedactMessageResponse> {
    const path = `/admin/rooms/${roomPath(roomId)}/messages/${seqPath(seq)}`;
    const res = await this.adminRequest('DELETE', path);
    await this.throwIfError(res, 'DELETE', path);
    return (await res.json()) as RedactMessageResponse;
  }

  // ---------------------------------------------------------------------
  // Audit
  // ---------------------------------------------------------------------

  async readAuditLog(afterId = 0, limit = 100): Promise<AuditPageResponse> {
    const path = '/audit';
    const res = await this.auditorRequest('GET', path, { query: { afterId, limit } });
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as AuditPageResponse;
  }

  async verifyAuditLog(full = false): Promise<AuditVerificationResponse> {
    const path = '/audit/verify';
    const res = await this.auditorRequest('GET', path, { query: { full } });
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as AuditVerificationResponse;
  }

  async getAccessLog(query: AccessLogQuery): Promise<AccessLogPage> {
    const path = '/audit/access';
    const res = await this.auditorRequest('GET', path, {
      query: {
        from: isoString(query.from),
        to: query.to === undefined ? undefined : isoString(query.to),
        roomId: query.roomId === undefined ? undefined : roomPath(query.roomId),
        userId: query.userId,
        limit: query.limit,
        cursor: query.cursor
      }
    });
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as AccessLogPage;
  }

  async getAuditCheckpoints(limit = 30): Promise<AuditCheckpointsResponse['checkpoints']> {
    const path = '/audit/checkpoints';
    const res = await this.auditorRequest('GET', path, { query: { limit } });
    await this.throwIfError(res, 'GET', path);
    const data = (await res.json()) as AuditCheckpointsResponse;
    return data.checkpoints;
  }

  async archiveAuditLog(
    sink: (line: string) => void | Promise<void>,
    options: { afterId?: number; previousHash?: string } = {}
  ): Promise<AuditArchiveResult> {
    const afterId = options.afterId ?? 0;
    if (afterId > 0 && options.previousHash === undefined) {
      throw new Error('previousHash is required when afterId is greater than zero');
    }
    let prev = options.previousHash ?? GENESIS_HASH;
    let cursor = afterId;
    let count = 0;
    while (true) {
      const page = await this.readAuditLog(cursor, 500);
      for (const entry of page.events) {
        const hash = auditChainHash(prev, entry);
        if (hash !== entry.hash) throw new Error(`audit chain broken at id ${entry.id}: stored hash does not match SHA256(previous hash || canonical form)`);
        await sink(JSON.stringify(entry));
        prev = hash;
        cursor = entry.id;
        count++;
      }
      if (!page.hasMore || page.events.length === 0) break;
    }
    for (const checkpoint of await this.getAuditCheckpoints(365)) {
      await sink(JSON.stringify({ checkpoint }));
    }
    return { count, lastId: cursor, lastHash: count === 0 ? (options.previousHash ?? null) : prev };
  }

  // ---------------------------------------------------------------------
  // Retention
  // ---------------------------------------------------------------------

  async getMessageRetentionDays(): Promise<number> {
    const path = '/admin/retention';
    const res = await this.adminRequest('GET', path);
    await this.throwIfError(res, 'GET', path);
    return ((await res.json()) as RetentionResponse).messagesDays;
  }

  async setMessageRetentionDays(days: number): Promise<number> {
    const path = '/admin/retention';
    const res = await this.adminRequest('PUT', path, { body: { messagesDays: days } });
    await this.throwIfError(res, 'PUT', path);
    return ((await res.json()) as RetentionResponse).messagesDays;
  }

  async getComplianceSettings(): Promise<ComplianceSettings> {
    const path = '/admin/compliance';
    const res = await this.adminRequest('GET', path);
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as ComplianceSettings;
  }

  placeRoomLegalHold(roomId: string, matterRef: string): Promise<LegalHold> {
    return this.placeLegalHold({ roomId: roomPath(roomId), matterRef });
  }

  placeUserLegalHold(userId: string, matterRef: string): Promise<LegalHold> {
    return this.placeLegalHold({ userId, matterRef });
  }

  private async placeLegalHold(body: { roomId?: string; userId?: string; matterRef: string }): Promise<LegalHold> {
    const path = '/admin/holds';
    const res = await this.adminRequest('POST', path, { body });
    await this.throwIfError(res, 'POST', path);
    return (await res.json()) as LegalHold;
  }

  async releaseLegalHold(holdId: number): Promise<void> {
    const path = `/admin/holds/${holdId}`;
    const res = await this.adminRequest('DELETE', path);
    await this.throwIfError(res, 'DELETE', path);
  }

  async listLegalHolds(options: { activeOnly?: boolean } = {}): Promise<LegalHold[]> {
    const path = '/admin/holds';
    const res = await this.adminRequest('GET', path, { query: { active: options.activeOnly ?? true } });
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as LegalHold[];
  }

  async emergencyDeleteMessage(roomId: string, seq: number, reason: EmergencyDeleteReason): Promise<RedactMessageResponse> {
    const path = `/admin/rooms/${roomPath(roomId)}/messages/${seqPath(seq)}/emergency-delete`;
    const res = await this.adminRequest('POST', path, { body: { reason } });
    await this.throwIfError(res, 'POST', path);
    return (await res.json()) as RedactMessageResponse;
  }

  async eraseUser(userId: string, options: { mode?: ErasureMode } = {}): Promise<ErasureStatus> {
    const path = `/admin/users/${encodeURIComponent(userId)}/erase`;
    const res = await this.adminRequest('POST', path, { body: { mode: options.mode ?? null } });
    await this.throwIfError(res, 'POST', path);
    return (await res.json()) as ErasureStatus;
  }

  async getErasure(erasureId: number): Promise<ErasureStatus> {
    const path = `/admin/erasures/${erasureId}`;
    const res = await this.adminRequest('GET', path);
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as ErasureStatus;
  }

  async listUserErasures(userId: string): Promise<ErasureStatus[]> {
    const path = `/admin/users/${encodeURIComponent(userId)}/erasures`;
    const res = await this.adminRequest('GET', path);
    await this.throwIfError(res, 'GET', path);
    return (await res.json()) as ErasureStatus[];
  }

  // ---------------------------------------------------------------------
  // Request handlers (web-standard Request/Response)
  // ---------------------------------------------------------------------

  /** Parses `{ roomId, content }`, calls {@link sendAsUser}, and mirrors the server's own send response shape/status. */
  async handleClientSend(request: Request, senderUserId: string): Promise<Response> {
    let parsed: unknown;
    try {
      parsed = JSON.parse(await readBoundedText(request, this.maxWebhookBodyBytes));
    } catch (err) {
      if (err instanceof PayloadTooLargeError) return jsonResponse(413, { error: 'payload_too_large' });
      return jsonResponse(400, { error: 'invalid_request' });
    }
    const result = await this.handleClientSendCore(parsed, senderUserId);
    return jsonResponse(result.status, result.body);
  }

  /** Express-friendly variant: `body` is already-parsed JSON. */
  async handleClientSendBody(body: unknown, senderUserId: string): Promise<ClientSendResult> {
    return this.handleClientSendCore(body, senderUserId);
  }

  private async handleClientSendCore(body: unknown, senderUserId: string): Promise<ClientSendResult> {
    const b = (body ?? {}) as { roomId?: unknown; content?: unknown; idempotencyKey?: unknown };
    if (typeof b.roomId !== 'string' || typeof b.content !== 'string' || !UUID_PATTERN.test(b.roomId)) {
      return { status: 400, body: { error: 'invalid_request' } };
    }
    if (b.idempotencyKey !== undefined && typeof b.idempotencyKey !== 'string') {
      return { status: 400, body: { error: 'invalid_request' } };
    }
    try {
      const ack = await this.sendAsUser(b.roomId, senderUserId, b.content, { idempotencyKey: b.idempotencyKey as string | undefined });
      return { status: 202, body: ack };
    } catch (err) {
      if (err instanceof PresendRejectedError) {
        return { status: 422, body: { error: 'presend_rejected', reason: err.reason } };
      }
      if (err instanceof DotwireApiError) {
        return { status: err.status, body: { error: err.code ?? 'unknown', reason: err.reason } };
      }
      if (err instanceof PostSendError) {
        return { status: 202, body: err.sent };
      }
      throw err;
    }
  }

  /** Opens the sealed request with `webhookSecret`, runs the local `presend` hook, and seals the presend verdict for this request. */
  async handlePresendWebhook(request: Request): Promise<Response> {
    return this.handleWebhookRequest(request, (body, headers) => this.handlePresendWebhookBody(body, headers));
  }

  async handlePresendWebhookBody(body: Uint8Array, headers: WebhookHeaders): Promise<WebhookResult> {
    const secret = this.requireWebhookSecret();
    const opened = this.openWebhook(secret, body, headers, 'presend');
    if (!opened) return UNAUTHORIZED;
    const payload = parseJson(opened.json) as { roomId?: unknown; senderId?: unknown; content?: unknown } | undefined;
    if (typeof payload?.roomId !== 'string' || typeof payload.senderId !== 'string' || typeof payload.content !== 'string') {
      return jsonResult(400, {});
    }

    let verdict: { allow: boolean; content?: string; reason?: string };
    if (!this.presend) {
      verdict = { allow: true };
    } else {
      try {
        const result = await this.presend({ roomId: payload.roomId, content: payload.content, senderUserId: payload.senderId });
        verdict = result.allow ? { allow: true, content: result.content } : { allow: false, reason: result.rejectionReason };
      } catch {
        verdict = { allow: false, reason: 'presend hook failed' };
      }
    }
    const reply = sealReply(secret, opened.timestamp, opened.salt, Buffer.from(JSON.stringify(verdict), 'utf8'));
    return { status: 200, contentType: OCTET_STREAM, body: reply };
  }

  async handlePostSendWebhook(request: Request): Promise<Response> {
    return this.handleWebhookRequest(request, (body, headers) => this.handlePostSendWebhookBody(body, headers));
  }

  async handlePostSendWebhookBody(body: Uint8Array, headers: WebhookHeaders): Promise<WebhookResult> {
    const opened = this.openWebhook(this.requireWebhookSecret(), body, headers, 'postsend');
    if (!opened) return UNAUTHORIZED;
    const payload = parseJson(opened.json) as
      | { roomId?: unknown; seq?: unknown; senderId?: unknown; content?: unknown; time?: unknown }
      | undefined;
    if (
      typeof payload?.roomId !== 'string' ||
      typeof payload.seq !== 'number' ||
      typeof payload.senderId !== 'string' ||
      typeof payload.content !== 'string' ||
      typeof payload.time !== 'string'
    ) {
      return jsonResult(400, {});
    }

    try {
      await this.postSend?.({ roomId: payload.roomId, seq: payload.seq, time: payload.time, content: payload.content, senderUserId: payload.senderId });
    } catch {
      return jsonResult(200, {});
    }
    return jsonResult(200, {});
  }

  async handleErasureWebhook(request: Request): Promise<Response> {
    return this.handleWebhookRequest(request, (body, headers) => this.handleErasureWebhookBody(body, headers));
  }

  async handleErasureWebhookBody(body: Uint8Array, headers: WebhookHeaders): Promise<WebhookResult> {
    const opened = this.openWebhook(this.requireWebhookSecret(), body, headers, 'erasure');
    if (!opened) return UNAUTHORIZED;
    const notice = parseJson(opened.json) as ErasureNotice | undefined;
    if (typeof notice?.event !== 'string' || typeof notice.time !== 'string') {
      return jsonResult(400, {});
    }

    if (this.config.onErasure) {
      try {
        await this.config.onErasure(notice);
      } catch {
        return jsonResult(500, { error: 'erasure_handler_failed' });
      }
    }
    return jsonResult(200, {});
  }

  private async handleWebhookRequest(
    request: Request,
    handle: (body: Uint8Array, headers: WebhookHeaders) => Promise<WebhookResult>
  ): Promise<Response> {
    this.requireWebhookSecret();
    let body: Buffer;
    try {
      body = await readBoundedBytes(request, this.maxWebhookBodyBytes);
    } catch (err) {
      if (err instanceof PayloadTooLargeError) return toResponse(jsonResult(413, { error: 'payload_too_large' }));
      throw err;
    }
    return toResponse(await handle(body, { timestamp: request.headers.get('x-dotwire-timestamp') }));
  }

  private openWebhook(
    secret: Buffer,
    body: Uint8Array,
    headers: WebhookHeaders,
    event: string,
    nowMs = Date.now()
  ): { json: Buffer; timestamp: number; salt: Buffer } | null {
    if (body.byteLength > this.maxWebhookBodyBytes) return null;
    if (!headers.timestamp || !/^\d+$/.test(headers.timestamp)) return null;
    const timestamp = Number(headers.timestamp);
    const tolerance = this.config.webhookToleranceSeconds ?? DEFAULT_WEBHOOK_TOLERANCE_SECONDS;
    if (Math.abs(nowMs / 1000 - timestamp) > tolerance) return null;
    const json = openRequest(secret, event, timestamp, body);
    return json ? { json, timestamp, salt: saltOf(body) } : null;
  }

  private get maxWebhookBodyBytes(): number {
    return this.config.maxWebhookBodyBytes ?? DEFAULT_MAX_WEBHOOK_BODY_BYTES;
  }

  private requireWebhookSecret(): Buffer {
    if (!this.webhookSecret) {
      throw new Error('webhookSecret is required to handle webhooks: base64 of at least 32 random bytes (openssl rand -base64 32), the same value as Dotwire:Webhooks:Secret');
    }
    return this.webhookSecret;
  }

  // ---------------------------------------------------------------------
  // HTTP plumbing
  // ---------------------------------------------------------------------

  private async adminRequest(method: string, path: string, opts: Omit<RawFetchOptions, 'token'> = {}): Promise<Response> {
    const token = await this.adminToken.get();
    return this.rawFetch(method, path, { ...opts, token });
  }

  private async auditorRequest(method: string, path: string, opts: Omit<RawFetchOptions, 'token'> = {}): Promise<Response> {
    const token = await this.auditorToken.get();
    return this.rawFetch(method, path, { ...opts, token });
  }

  /**
   * Role resolution for user-scoped operations (spec §4.3 / §5): try the cached role (or
   * `member` when nothing is cached); on 403, look the role up through the admin API, cache it,
   * and retry once. A second 403 surfaces as a `Forbidden` {@link DotwireApiError}.
   */
  private async fetchAsUser(method: string, path: string, userId: string, opts: Omit<RawFetchOptions, 'token'> = {}): Promise<Response> {
    const cachedRole = this.roleCache.get(userId);
    const firstRole = cachedRole ?? 'member';

    const attempt = async (role: DotwireRole): Promise<Response> => {
      const token = await this.memberToken(userId, role);
      if (!opts.connectTicket) return this.rawFetch(method, path, { ...opts, token });
      const credential = await this.ticketOrToken(token, opts.signal);
      const res = await this.rawFetch(method, path, { ...opts, token: credential });
      if (res.status !== 401 || credential === token) return res;
      await res.body?.cancel();
      return this.rawFetch(method, path, { ...opts, token: await this.ticketOrToken(token, opts.signal) });
    };

    let res = await attempt(firstRole);
    if (res.status === 403) {
      const looked = await this.lookupRole(userId);
      const resolvedRole = looked ?? 'member';
      this.roleCache.set(userId, resolvedRole);
      res = await attempt(resolvedRole);
    }
    return res;
  }
  private requestConnectTicket(token: string, signal?: AbortSignal): Promise<Response> {
    return this.rawFetch('POST', TICKET_PATH, { baseUrl: this.realtimeUrl, token, signal });
  }

  private async ticketOrToken(token: string, signal?: AbortSignal): Promise<string> {
    const res = await this.requestConnectTicket(token, signal);
    if (res.status === 404) {
      await res.body?.cancel();
      return token;
    }
    await this.throwIfError(res, 'POST', TICKET_PATH);
    return this.readTicket(res);
  }

  private async readTicket(res: Response): Promise<string> {
    const body = (await res.json().catch(() => undefined)) as { ticket?: unknown } | undefined;
    if (typeof body?.ticket === 'string' && body.ticket.length > 0) return body.ticket;
    throw new DotwireApiError({ status: res.status, kind: 'Unknown', code: 'invalid_ticket_response', method: 'POST', path: TICKET_PATH });
  }

  private memberToken(userId: string, role: DotwireRole): Promise<string> {
    const actor = this.adminUserId;
    const key = JSON.stringify([userId, role, actor]);
    let cached = this.memberTokens.get(key);
    if (!cached) {
      if (this.memberTokens.size >= MAX_CACHED_MEMBER_TOKENS) this.memberTokens.clear();
      cached = new CachedToken(() => this.signer.mintToken(userId, { role, actor, ttl: this.defaultTtl }));
      this.memberTokens.set(key, cached);
    }
    return cached.get();
  }
  private async rawFetch(method: string, path: string, opts: RawFetchOptions): Promise<Response> {
        const url = new URL((opts.baseUrl ?? this.baseUrl) + path);
    if (opts.query) {
      for (const [key, value] of Object.entries(opts.query)) {
        if (value !== undefined) url.searchParams.set(key, String(value));
      }
    }

    const headers: Record<string, string> = { ...opts.extraHeaders };
    if (opts.token) headers.Authorization = `Bearer ${opts.token}`;
    if (opts.body !== undefined) headers['Content-Type'] = 'application/json';

    const useTimeout = opts.timeout ?? true;
    let signal = opts.signal;
    if (useTimeout) {
      const timeoutSignal = AbortSignal.timeout(this.requestTimeoutMs);
      signal = opts.signal ? AbortSignal.any([opts.signal, timeoutSignal]) : timeoutSignal;
    }

    return this.fetchImpl(url.toString(), {
      method,
      headers,
      body: opts.body !== undefined ? JSON.stringify(opts.body) : undefined,
      signal
    });
  }

  private async throwIfError(res: Response, method: string, path: string): Promise<void> {
    if (res.ok) return;
    let code: string | undefined;
    let reason: string | undefined;
    try {
      const clone = res.clone();
      const body = (await clone.json()) as { error?: string; reason?: string };
      code = body?.error;
      reason = body?.reason;
    } catch {
      // bare error response (e.g. plain 401/403/404) - no body to parse.
    }
    const retryAfterHeader = res.headers.get('retry-after');
    const retryAfterMs = retryAfterHeader ? Number(retryAfterHeader) * 1000 : undefined;
    throw new DotwireApiError({
      status: res.status,
      kind: mapErrorKind(res.status, code),
      code,
      reason,
      retryAfterMs,
      method,
      path
    });
  }
}

function isTerminalStreamError(err: unknown): boolean {
  return err instanceof DotwireApiError && (err.status === 401 || err.status === 403 || err.status === 404);
}

const UNAUTHORIZED: WebhookResult = { status: 401, contentType: 'application/json', body: Buffer.from('{}') };

function jsonResult(status: number, body: unknown): WebhookResult {
  return { status, contentType: 'application/json', body: Buffer.from(JSON.stringify(body), 'utf8') };
}

function toResponse(result: WebhookResult): Response {
  return new Response(new Uint8Array(result.body), { status: result.status, headers: { 'content-type': result.contentType } });
}

function parseJson(bytes: Buffer): unknown {
  try {
    return JSON.parse(bytes.toString('utf8'));
  } catch {
    return undefined;
  }
}

function jsonResponse(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
}
