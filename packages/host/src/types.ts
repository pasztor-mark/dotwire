export type DotwireRole = 'member' | 'auditor' | 'admin';

export interface DotwireHostConfig {
  baseUrl: string;
  realtimeUrl?: string;
  issuer: string;
  audience?: string;
  keyId: string;
  privateKeyPem: string;
  adminUserId?: string;
  auditorUserId?: string;
  /** Duration as a whole number plus s, m, h or d (e.g. "15m"). */
  defaultTokenTtl?: string;
  requestTimeoutMs?: number;
  /** b64 at least 32 random bytes, same value as Dotwire:Webhooks:Secret*/
  webhookSecret?: string;
  webhookToleranceSeconds?: number;
  maxWebhookBodyBytes?: number;
  roleCacheTtlMs?: number;
  /** Every request goes through this so tests can inject a fake. Defaults to global `fetch`. */
  fetch?: typeof fetch;
  /**
   * Runs in-process before {@link DotwireHostClient.sendAsUser} and {@link DotwireHostClient.handleClientSend},
   * and inside {@link DotwireHostClient.handlePresendWebhook} - one place for moderation logic that
   * covers both host-initiated sends and messages sent directly by `@dotwire/client`.
   */
  presend?: (ctx: PresendContext) => Promise<PresendResult> | PresendResult;
  /** Same idea as {@link presend}, run after a message is accepted; see {@link PostSendContext}. */
  postSend?: (ctx: PostSendContext) => Promise<void> | void;
  onErasure?: (notice: ErasureNotice) => Promise<void> | void;
}

export interface MintTokenOptions {
  role?: DotwireRole;
  displayName?: string;
  /** Whole number plus s, m, h or d, e.g. "15m". Defaults to `config.defaultTokenTtl`. */
  ttl?: string;
  actor?: string;
}
export interface WebhookHeaders {
  timestamp?: string | null;
}
export interface PresendContext {
  roomId: string;
  content: string;
  senderUserId: string;
}

export interface PresendResult {
  allow: boolean;
  /** Rewritten content; only meaningful when `allow` is true. */
  content?: string;
  rejectionReason?: string;
}

export const PresendResult = {
  accept(content?: string): PresendResult {
    return { allow: true, content };
  },
  reject(reason: string): PresendResult {
    return { allow: false, rejectionReason: reason };
  }
};

/** What a postSend hook sees: the accepted message plus its ack, so it can be found again by (roomId, seq). */
export interface PostSendContext {
  roomId: string;
  seq: number;
  time: string;
  content: string;
  senderUserId: string;
}

export interface SendAsUserOptions {
  idempotencyKey?: string;
}

export interface SendMessageResult {
  seq: number;
  time: string;
}

export interface HistoryMessage {
  seq: number;
  time: string;
  senderId: string;
  /** `null` when `undecryptable` is set. */
  content: string | null;
  /** The stored message exists but its encryption key is not configured on the server, so its content cannot be read. */
  undecryptable?: boolean;
}

export interface RoomHistoryResponse {
  roomId: string;
  messages: HistoryMessage[];
  hasMore: boolean;
}

export interface UserRoleResponse {
  userId: string;
  role: DotwireRole;
}

export interface RoomMembersResponse {
  roomId: string;
  members: string[];
}

export interface UserRoomsResponse {
  userId: string;
  roomIds: string[];
}

export interface RedactMessageResponse {
  roomId: string;
  seq: number;
  removedFromHistory: boolean;
  removedFromStream: boolean;
}

export interface RetentionResponse {
  messagesDays: number;
}

export interface AuditEntry {
  id: number;
  eventType: string;
  roomId: string | null;
  messageSeq: number | null;
  actorId: string | null;
  subjectId: string | null;
  value: number | null;
  time: string;
  hash: string;
}

export interface AuditPageResponse {
  events: AuditEntry[];
  hasMore: boolean;
}

export interface AuditVerificationResponse {
  ok: boolean;
  fromId: number;
  toId: number;
  checked: number;
  firstInvalidId: number | null;
  anchor: string | null;
}

export interface AuditCheckpointEntry {
  day: string;
  lastId: number;
  hash: string;
  createdAt: string;
}

export interface AuditCheckpointsResponse {
  checkpoints: AuditCheckpointEntry[];
}

export interface AuditArchiveResult {
  count: number;
  lastId: number;
  lastHash: string | null;
}

export interface UserExportMessage {
  roomId: string;
  seq: number;
  time: string;
  content: string | null;
  undecryptable?: boolean;
}

export interface UserExportAuditEvent {
  id: number;
  eventType: string;
  roomId: string | null;
  messageSeq: number | null;
  actorId: string | null;
  subjectId: string | null;
  value: number | null;
  time: string;
}

export interface UserExportAccessEvent {
  time: string;
  event: string;
  roomId: string;
  userId: string;
  actorId: string | null;
  role: string;
  via: string;
  windowId: string | null;
  expiresAt: string | null;
  reason: string | null;
  fromSeq: number | null;
  toSeq: number | null;
  count: number | null;
}

export interface UserExport {
  userId: string;
  exportedAt: string;
  role: DotwireRole | null;
  roomIds: string[];
  messages: UserExportMessage[];
  auditEvents: UserExportAuditEvent[];
  accessLog: UserExportAccessEvent[];
}

export interface AccessLogQuery {
  from: string | Date;
  to?: string | Date;
  roomId?: string;
  userId?: string;
  limit?: number;
  cursor?: string;
}

export interface AccessLogEntry {
  kind: string;
  roomId: string;
  userId: string;
  actorId: string | null;
  role: string;
  via: string;
  start: string;
  windowId: string | null;
  end: string | null;
  endReason: string | null;
  expiresAt: string | null;
  fromSeq: number | null;
  toSeq: number | null;
  count: number | null;
}

export interface AccessLogPage {
  entries: AccessLogEntry[];
  next: string | null;
}

export interface GetMessagesOptions {
  asUserId: string;
  afterSeq?: number;
  beforeSeq?: number;
  limit?: number;
}

export interface AddRoomMembersOptions {
  /** Grants `member` to any listed user with no existing role, without touching an existing auditor/admin. Default true. */
  ensureMemberRole?: boolean;
}

export interface SendSystemMessageOptions {
  /** Defaults to "system". */
  senderId?: string;
}

export interface StreamRoomEventsOptions {
  asUserId: string;
  afterSeq?: number;
  /** Reconnect on drop with `Last-Event-ID`, exponential backoff 1s..30s, until cancelled or revoked. Default true. */
  autoResume?: boolean;
  signal?: AbortSignal;
}

export interface TokenResponseOptions {
  userId: string;
  role?: DotwireRole;
  displayName?: string;
  ttl?: string;
}

/** Discriminated union of everything `GET /rooms/{roomId}/events` can emit (spec §3.9). */
export type RoomEvent =
  | { type: 'message'; roomId: string; seq: number; senderId: string; time: string; content: string | null; replayed?: boolean; undecryptable?: boolean }
  | { type: 'retracted'; roomId: string; seq: number }
  | { type: 'erased'; roomId: string; mode: 'anonymize' | 'delete'; seqs: number[] }
  | { type: 'typing'; roomId: string; userId: string; isTyping: boolean }
  | { type: 'presence'; roomId: string; joined: string[]; left: string[] }
  | { type: 'revoked'; roomId: string };

/** Result of {@link DotwireHostClient.handleClientSendBody} / the Request-based `handleClientSend`. */
export interface ClientSendResult {
  status: number;
  body: { seq: number; time: string } | { error: string; reason?: string };
}

/** Result of the two webhook handlers' body-based variants. */
export interface WebhookResult {
  status: number;
  contentType: string;
  body: Uint8Array;
}

export interface ComplianceSettings {
  allowChanges: boolean;
  minimumKeepDays: number;
  erasureMode: string;
  activeHolds: number;
  retentionPaused: boolean;
  accessLogEnabled: boolean;
  accessLogRetentionDays: number;
}

export interface LegalHold {
  id: number;
  scope: string;
  roomId: string | null;
  userId: string | null;
  matterRef: string;
  placedBy: string;
  placedAt: string;
  releasedAt: string | null;
  releasedBy: string | null;
}

export type EmergencyDeleteReason = 'illegal_content' | 'court_order';

export type ErasureMode = 'anonymize' | 'delete';

export interface ErasureStatus {
  id: number;
  userId: string;
  mode: string;
  requestedAt: string;
  status: string;
  remaining: number;
  blockedBy: string[];
  completedAt: string | null;
}

export interface ErasedMessageRef {
  roomId: string;
  seq: number;
}

export interface ErasureNotice {
  event: string;
  time: string;
  roomId?: string;
  seq?: number;
  reason?: string;
  userId?: string;
  mode?: string;
  erasureId?: number;
  status?: string;
  messages?: ErasedMessageRef[];
}
