import { createPrivateKey, sign, type KeyObject } from "node:crypto";
import type { DotwireHostConfig, MintTokenOptions } from "./types.js";

const VALID_ROLES = new Set<string>(["member", "auditor", "admin"]);
const VARIANTS: Record<string, string> = {
  "slh-dsa-sha2-256s": "SLH-DSA-SHA2-256s",
  "slh-dsa-sha2-128s": "SLH-DSA-SHA2-128s",
};
const TTL_UNITS: Record<string, number> = { s: 1, m: 60, h: 3600, d: 86400 };

export function parseTtl(ttl: string): number {
  const match = /^(\d+)([smhd])$/.exec(ttl);
  if (!match)
    throw new TypeError(
      `invalid ttl '${ttl}': expected a whole number followed by s, m, h or d, e.g. "15m"`,
    );
  return Number(match[1]) * TTL_UNITS[match[2]];
}

function requireNode24_8(): void {
  const [major, minor] = process.versions.node.split(".").map(Number);
  if (major < 24 || (major === 24 && minor < 8)) {
    throw new Error(
      `@dotwire/host needs Node 24.8.0 or later for SLH-DSA signing (running ${process.versions.node})`,
    );
  }
}

export class DotwireTokenSigner {
  readonly algorithm: string;
  private readonly config: DotwireHostConfig;
  private readonly key: KeyObject;
  private readonly encodedHeader: string;
  private readonly defaultTtlSeconds: number;

  constructor(config: DotwireHostConfig) {
    requireNode24_8();
    let key: KeyObject;
    try {
      key = createPrivateKey(config.privateKeyPem);
    } catch {
      throw new TypeError(
        "privateKeyPem is not a PKCS#8 private key; RSA keys are no longer supported (UPGRADING.md, v0.6.1)",
      );
    }
    const algorithm = VARIANTS[key.asymmetricKeyType ?? ""];
    if (!algorithm) {
      throw new TypeError(
        `privateKeyPem is ${key.asymmetricKeyType ?? "unknown"}; use SLH-DSA-SHA2-256s (recommended) or SLH-DSA-SHA2-128s`,
      );
    }
    this.config = config;
    this.key = key;
    this.algorithm = algorithm;
    this.encodedHeader = base64url(
      JSON.stringify({ alg: algorithm, kid: config.keyId, typ: "JWT" }),
    );
    this.defaultTtlSeconds = parseTtl(config.defaultTokenTtl ?? "15m");
  }

  async mintToken(
    userId: string,
    options: MintTokenOptions = {},
  ): Promise<string> {
    const role = options.role ?? "member";
    if (!VALID_ROLES.has(role))
      throw new TypeError(`unknown dotwire role '${String(role)}'`);
    const now = Math.floor(Date.now() / 1000);
    const ttl =
      options.ttl === undefined
        ? this.defaultTtlSeconds
        : parseTtl(options.ttl);
    const payload = {
      iss: this.config.issuer,
      sub: userId,
      aud: this.config.audience ?? "dotwire",
      iat: now,
      nbf: now,
      exp: now + ttl,
      "dw:role": role,
      ...(options.displayName ? { "dw:name": options.displayName } : {}),
      ...(options.actor ? { "dw:actor": options.actor } : {}),
    };
    const signingInput = `${this.encodedHeader}.${base64url(JSON.stringify(payload))}`;
    const signature = await new Promise<Buffer>((resolve, reject) =>
      sign(null, Buffer.from(signingInput, "ascii"), this.key, (err, sig) =>
        err ? reject(err) : resolve(sig),
      ),
    );
    return `${signingInput}.${signature.toString("base64url")}`;
  }
}

function base64url(json: string): string {
  return Buffer.from(json, "utf8").toString("base64url");
}
