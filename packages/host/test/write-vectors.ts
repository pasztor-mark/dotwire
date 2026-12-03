import { randomBytes } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { saltOf, sealReply, sealRequest } from '../src/envelope.js';
import { DotwireTokenSigner } from '../src/signer.js';
import { generateTestKeys } from './keys.js';

const timestamp = 1_800_000_000;
const secret = randomBytes(32);
const plaintext = JSON.stringify({
  roomId: '44444444-4444-4444-8444-444444444444',
  senderId: 'golden-node',
  content: 'golden',
  time: '2027-01-15T08:00:00Z',
  source: 'member'
});
const replyPlaintext = JSON.stringify({ allow: true, content: 'golden!' });
const request = sealRequest(secret, 'presend', timestamp, Buffer.from(plaintext, 'utf8'));
const reply = sealReply(secret, timestamp, saltOf(request), Buffer.from(replyPlaintext, 'utf8'));

async function token(type: 'slh-dsa-sha2-128s' | 'slh-dsa-sha2-256s') {
  const keys = generateTestKeys(type);
  const signer = new DotwireTokenSigner({
    baseUrl: 'https://dotwire.test',
    issuer: 'golden-host',
    keyId: type,
    privateKeyPem: keys.privateKey,
    defaultTokenTtl: '3650d'
  });
  return { kid: type, publicPem: keys.publicKey, token: await signer.mintToken('golden-user') };
}

const vectors = {
  secret: secret.toString('base64'),
  timestamp,
  plaintext,
  request: request.toString('base64'),
  replyPlaintext,
  reply: reply.toString('base64'),
  tokens: [await token('slh-dsa-sha2-128s'), await token('slh-dsa-sha2-256s')]
};

const out = fileURLToPath(new URL('../../../../dotwire.Tests/Fixtures/pq-vectors.node.json', import.meta.url));
writeFileSync(out, `${JSON.stringify(vectors, null, 2)}\n`);
console.log(`wrote ${out}`);