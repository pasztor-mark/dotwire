import { generateKeyPairSync } from 'node:crypto';

export function generateTestKeys(type: 'slh-dsa-sha2-128s' | 'slh-dsa-sha2-256s' | 'slh-dsa-sha2-192s' = 'slh-dsa-sha2-128s') {
  return generateKeyPairSync(type, {
    privateKeyEncoding: { type: 'pkcs8', format: 'pem' },
    publicKeyEncoding: { type: 'spki', format: 'pem' }
  });
}

const testKeys = generateTestKeys();

export const TEST_PRIVATE_KEY_PEM = testKeys.privateKey;
export const TEST_PUBLIC_KEY_PEM = testKeys.publicKey;