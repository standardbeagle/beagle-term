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

/** The port the dev page is served on (vite.config.ts `server.port`), and the backend's own default for it. */
export const DEV_PAGE_PORT = 5273;

/**
 * The ports a dev page may be served from: Vite's, plus BEAGLE_FRONTEND_PORT (comma-separated) — the same list the
 * backend accepts an Origin from (WebSocketTransport.AllowedOriginPorts), so the token goes exactly where the backend
 * would let a browser page in anyway.
 */
export function devPagePorts(env: Record<string, string | undefined>, vitePort: number = DEV_PAGE_PORT): Set<number> {
  const ports = new Set<number>([vitePort, DEV_PAGE_PORT]);
  for (const part of (env.BEAGLE_FRONTEND_PORT ?? '').split(',')) {
    const port = Number.parseInt(part.trim(), 10);
    if (Number.isInteger(port) && port > 0) ports.add(port);
  }
  return ports;
}

type Headers = Record<string, string | string[] | undefined>;

function header(headers: Headers, name: string): string | undefined {
  const value = headers[name];
  return Array.isArray(value) ? value[0] : value;
}

/** `http://<host>` is a loopback host on one of `ports` (an Origin, or a Host header with a scheme put in front). */
function isLoopbackOn(url: string, ports: ReadonlySet<number>): boolean {
  let parsed: URL;
  try {
    parsed = new URL(url);
  } catch {
    return false;
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') return false;
  const host = parsed.hostname.toLowerCase();
  const loopback = host === 'localhost' || host === '127.0.0.1' || host === '[::1]';
  const port = parsed.port ? Number(parsed.port) : parsed.protocol === 'https:' ? 443 : 80;
  return loopback && ports.has(port);
}

/**
 * Whether a request reaching Vite's proxy is the dev page's own, and so may be signed with the backend's token.
 * Vite fronts the backend for the page; without this, it signed whatever reached it, and since the backend lets a
 * request with no Origin through its Origin check, any local process could open ws://127.0.0.1:5273/ws and be
 * authenticated by the proxy.
 *
 * - The Host must be loopback on a dev-page port: a DNS-rebound page (evil.example:5273 resolving to 127.0.0.1)
 *   sends its own name, and is refused even when everything else about it looks same-origin.
 * - With an Origin (every WebSocket a browser opens, every fetch/XHR that is not a plain GET): it must be that same
 *   loopback page origin. A foreign page's Origin is set by the browser and cannot be changed by the page.
 * - With no Origin: only a browser's same-origin subresource load (an <img> of a session file, a plugin's script),
 *   which Chromium marks `Sec-Fetch-Site: same-origin`, a header a page cannot set. A plain client (curl, a `ws`
 *   script) sends neither and gets no token.
 *
 * What this cannot do: a local process that FORGES these headers. Vite serves the page itself to any local
 * process, so the page cannot carry a secret that one would lack; the boundary for those is the token file
 * (readable by this user only) for direct clients and the loopback bind, as it was before the token.
 */
export function isDevPageRequest(req: { headers: Headers }, ports: ReadonlySet<number>): boolean {
  const host = header(req.headers, 'host');
  if (!host || !isLoopbackOn(`http://${host}`, ports)) return false;
  const origin = header(req.headers, 'origin');
  if (origin !== undefined) return isLoopbackOn(origin, ports);
  return header(req.headers, 'sec-fetch-site') === 'same-origin';
}

export function isForeignPeer(_socket: { localPort?: number; remotePort?: number }, _uid: number | undefined, _read: (file: string) => string): boolean {
  return false;
}

export function devPagePortsPlugin(_ports: Set<number>) {
  return { name: 'beagle-dev-page-ports' };
}

interface ProxyRequestLike {
  setHeader(name: string, value: string): void;
  removeHeader(name: string): void;
}

/**
 * The proxy hook: on a request from the dev page, sets the header when there is a token. On any other request the
 * header is removed, so a client cannot have the proxy pass on a header it was never given.
 */
export function withDevToken(read: () => string | null, ports: ReadonlySet<number>, _foreign?: unknown) {
  return (proxyReq: ProxyRequestLike, req: { headers: Headers }) => {
    if (!isDevPageRequest(req, ports)) {
      proxyReq.removeHeader(DEV_TOKEN_HEADER);
      return;
    }
    const token = read();
    if (token) proxyReq.setHeader(DEV_TOKEN_HEADER, token);
  };
}

type Sign = (proxyReq: ProxyRequestLike, req: { headers: Headers }) => void;

/** The two events of Vite's http-proxy server this uses (its `on` is overloaded per event, so is this). */
interface ProxyEmitter {
  on(event: 'proxyReq', listener: Sign): unknown;
  on(event: 'proxyReqWs', listener: Sign): unknown;
}

/** Vite's `server.proxy[...].configure`: signs what the dev page sends, HTTP and WebSocket upgrades alike. */
export function devTokenProxy(read: () => string | null, ports: ReadonlySet<number>) {
  const sign = withDevToken(read, ports);
  return (proxy: ProxyEmitter) => {
    proxy.on('proxyReq', sign);
    proxy.on('proxyReqWs', sign);
  };
}
