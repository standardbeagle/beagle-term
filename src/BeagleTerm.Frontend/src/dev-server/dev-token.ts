// The dev backend's per-launch token (src/BeagleTerm/App/DevServerToken.cs), as Vite's dev proxy uses it: read from
// the file the backend writes and added to every request and WebSocket upgrade the proxy forwards to it. The page
// never sees the token, so a page from another origin cannot learn it, and the agnt proxy (which fronts this server)
// gets it for free. Dev only: none of this is in a build.
import { readFileSync, statSync } from 'node:fs';
import { resolve } from 'node:path';

export const DEV_TOKEN_HEADER = 'x-beagle-dev-token';

/** A token file larger than this is not one the backend wrote (it writes 43 characters); it is refused, not read. */
export const MAX_DEV_TOKEN_BYTES = 256;

/** The file the backend writes for `port`: what scripts/start-backend.* name, unless BEAGLE_DEV_TOKEN_FILE says. */
export function devTokenFile(port: string, env: Record<string, string | undefined>, repoRoot: string): string {
  const configured = env.BEAGLE_DEV_TOKEN_FILE;
  return configured ? resolve(configured) : resolve(repoRoot, '.beagle-dev', `devserver-${port}.token`);
}

export interface DevTokenFs {
  statSync(path: string): { size: number; mtimeMs: number };
  readFileSync(path: string, encoding: 'utf8'): string;
}

/**
 * A reader for the token file: re-read only when the file changes (a restarted backend writes a new token), bounded
 * in size, and silent about the token itself. Null when there is no usable file; the backend then answers 401,
 * which is the message.
 */
export function createDevTokenReader(file: string, fs: DevTokenFs = { statSync, readFileSync }): () => string | null {
  let cachedKey = '';
  let cached: string | null = null;
  return () => {
    let stat: { size: number; mtimeMs: number };
    try {
      stat = fs.statSync(file);
    } catch {
      cachedKey = '';
      return (cached = null);
    }
    if (stat.size > MAX_DEV_TOKEN_BYTES) return (cached = null);
    const key = `${stat.mtimeMs}:${stat.size}`;
    if (key === cachedKey) return cached;
    try {
      const value = fs.readFileSync(file, 'utf8').trim();
      cached = value.length > 0 && value.length <= MAX_DEV_TOKEN_BYTES ? value : null;
    } catch {
      cached = null;
    }
    cachedKey = key;
    return cached;
  };
}

/** The proxy hook: sets the header on an outgoing request when there is a token. */
export function withDevToken(read: () => string | null) {
  return (proxyReq: { setHeader(name: string, value: string): void }) => {
    const token = read();
    if (token) proxyReq.setHeader(DEV_TOKEN_HEADER, token);
  };
}
