import test from 'node:test';
import assert from 'node:assert/strict';
import { randomBytes } from 'node:crypto';
import { decodeSecret, openReply, openRequest, saltOf, sealReply, sealRequest } from '../src/envelope.js';

const SECRET = randomBytes(32);
const JSON_BYTES = Buffer.from('{"roomId":"r","content":"hi"}');
const TS = 1_800_000_000;

test('a request round-trips in the v1 layout', () => {
  const envelope = sealRequest(SECRET, 'presend', TS, JSON_BYTES);

  assert.equal(envelope.length, 1 + 32 + JSON_BYTES.length + 16);
  assert.equal(envelope[0], 0x01);
  assert.deepEqual(openRequest(SECRET, 'presend', TS, envelope), JSON_BYTES);
});

test('another event, timestamp, secret or one flipped bit does not open', () => {
  const envelope = sealRequest(SECRET, 'presend', TS, JSON_BYTES);
  const flipped = Buffer.from(envelope);
  flipped[40] ^= 1;

  assert.equal(openRequest(SECRET, 'postsend', TS, envelope), null);
  assert.equal(openRequest(SECRET, 'presend', TS + 1, envelope), null);
  assert.equal(openRequest(randomBytes(32), 'presend', TS, envelope), null);
  assert.equal(openRequest(SECRET, 'presend', TS, flipped), null);
});

test('a reply opens only for the request it was sealed for', () => {
  const a = sealRequest(SECRET, 'presend', TS, JSON_BYTES);
  const b = sealRequest(SECRET, 'presend', TS, JSON_BYTES);
  const reply = sealReply(SECRET, TS, saltOf(a), Buffer.from('{"allow":true}'));

  assert.notEqual(openReply(SECRET, TS, saltOf(a), reply), null);
  assert.equal(openReply(SECRET, TS, saltOf(b), reply), null);
});

test('a secret must be base64 of at least 32 bytes', () => {
  for (const bad of ['', 'shh', 'not base64!', Buffer.alloc(31).toString('base64')]) {
    assert.throws(() => decodeSecret(bad, 'webhookSecret'), /webhookSecret/);
  }
  assert.equal(decodeSecret(SECRET.toString('base64'), 'webhookSecret').length, 32);
});