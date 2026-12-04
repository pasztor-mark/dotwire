import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { DotwireHostClient } from '../src/client.js';
import { openReply, openRequest, saltOf } from '../src/envelope.js';
import { baseConfig } from './helpers.js';

interface EnvelopeVectors {
  secret: string;
  timestamp: number;
  plaintext: string;
  request: string;
  replyPlaintext: string;
  reply: string;
}

function fixture(name: string): EnvelopeVectors {
  const path = fileURLToPath(new URL(`../../../../dotwire.Tests/Fixtures/${name}`, import.meta.url));
  return JSON.parse(readFileSync(path, 'utf8')) as EnvelopeVectors;
}

test('a request and reply sealed by the dotwire server open in @dotwire/host', () => {
  const v = fixture('pq-vectors.server.json');
  const secret = Buffer.from(v.secret, 'base64');
  const request = Buffer.from(v.request, 'base64');

  assert.equal(openRequest(secret, 'presend', v.timestamp, request)?.toString('utf8'), v.plaintext);
  assert.equal(openReply(secret, v.timestamp, saltOf(request), Buffer.from(v.reply, 'base64'))?.toString('utf8'), v.replyPlaintext);
});

test('the presend handler answers a server-sealed request with a reply the server can open', async () => {
  const v = fixture('pq-vectors.server.json');
  const client = new DotwireHostClient(baseConfig({ webhookSecret: v.secret, webhookToleranceSeconds: Number.MAX_SAFE_INTEGER }));
  const request = Buffer.from(v.request, 'base64');

  const result = await client.handlePresendWebhookBody(request, { timestamp: String(v.timestamp) });

  assert.equal(result.status, 200);
  assert.notEqual(openReply(Buffer.from(v.secret, 'base64'), v.timestamp, saltOf(request), result.body), null);
});