import { createCipheriv, createDecipheriv, hkdfSync, randomBytes } from 'node:crypto';

export const MIN_SECRET_BYTES = 32;

const VERSION = 0x01;
const SALT_SIZE = 32;
const KEY_SIZE = 32;
const NONCE_SIZE = 12;
const TAG_SIZE = 16;
const REQUEST_INFO = 'dotwire/webhook/v1/request';
const REPLY_INFO = 'dotwire/webhook/v1/reply';

export function decodeSecret(base64: string, setting: string): Buffer {
  const secret = Buffer.from(base64, 'base64');
  if (!/^[A-Za-z0-9+/]+={0,2}$/.test(base64) || secret.length < MIN_SECRET_BYTES) {
    throw new TypeError(`${setting} must be base64 of at least ${MIN_SECRET_BYTES} random bytes (openssl rand -base64 32)`);
  }
  return secret;
}

export function sealRequest(secret: Buffer, event: string, timestamp: number, json: Uint8Array): Buffer {
  return seal(secret, REQUEST_INFO, requestAad(event, timestamp), json);
}

export function openRequest(secret: Buffer, event: string, timestamp: number, envelope: Uint8Array): Buffer | null {
  return open(secret, REQUEST_INFO, requestAad(event, timestamp), envelope);
}

export function sealReply(secret: Buffer, timestamp: number, requestSalt: Uint8Array, json: Uint8Array): Buffer {
  return seal(secret, REPLY_INFO, replyAad(timestamp, requestSalt), json);
}

export function openReply(secret: Buffer, timestamp: number, requestSalt: Uint8Array, envelope: Uint8Array): Buffer | null {
  return open(secret, REPLY_INFO, replyAad(timestamp, requestSalt), envelope);
}

export function saltOf(envelope: Uint8Array): Buffer {
  return Buffer.from(envelope.subarray(1, 1 + SALT_SIZE));
}

function requestAad(event: string, timestamp: number): Buffer {
  return Buffer.from(`dotwire-webhook-v1\n${event}\n${timestamp}`, 'ascii');
}

function replyAad(timestamp: number, requestSalt: Uint8Array): Buffer {
  return Buffer.from(`dotwire-webhook-v1-reply\n${timestamp}\n${Buffer.from(requestSalt).toString('base64url')}`, 'ascii');
}

function derive(secret: Buffer, salt: Uint8Array, info: string): { key: Buffer; nonce: Buffer } {
  const okm = Buffer.from(hkdfSync('sha256', secret, salt, info, KEY_SIZE + NONCE_SIZE));
  return { key: okm.subarray(0, KEY_SIZE), nonce: okm.subarray(KEY_SIZE) };
}

function seal(secret: Buffer, info: string, aad: Buffer, plaintext: Uint8Array): Buffer {
  const salt = randomBytes(SALT_SIZE);
  const { key, nonce } = derive(secret, salt, info);
  const cipher = createCipheriv('aes-256-gcm', key, nonce, { authTagLength: TAG_SIZE });
  cipher.setAAD(aad);
  const ciphertext = Buffer.concat([cipher.update(plaintext), cipher.final()]);
  key.fill(0);
  return Buffer.concat([Buffer.from([VERSION]), salt, ciphertext, cipher.getAuthTag()]);
}

function open(secret: Buffer, info: string, aad: Buffer, envelope: Uint8Array): Buffer | null {
  if (envelope.length < 1 + SALT_SIZE + TAG_SIZE || envelope[0] !== VERSION) return null;
  const { key, nonce } = derive(secret, envelope.subarray(1, 1 + SALT_SIZE), info);
  const decipher = createDecipheriv('aes-256-gcm', key, nonce, { authTagLength: TAG_SIZE });
  decipher.setAAD(aad);
  decipher.setAuthTag(envelope.subarray(envelope.length - TAG_SIZE));
  try {
    return Buffer.concat([decipher.update(envelope.subarray(1 + SALT_SIZE, envelope.length - TAG_SIZE)), decipher.final()]);
  } catch {
    return null;
  } finally {
    key.fill(0);
  }
}