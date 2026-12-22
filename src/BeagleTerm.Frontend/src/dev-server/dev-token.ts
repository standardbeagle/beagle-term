// The dev backend's per-launch token (src/BeagleTerm/App/DevServerToken.cs), as Vite's dev proxy uses it: read from
// the file the backend writes and added to every request and WebSocket upgrade the proxy forwards to it. The page
// never sees the token, so a page from another origin cannot learn it, and the agnt proxy (which fronts this server)
// gets it for free. Dev only: none of this is in a build.
import { readFileSync, statSync } from 'node:fs';
import { resolve } from 'node:path';
import type { Plugin } from 'vite';

export const DEV_TOKEN_HEADER = 'x-beagle-dev-token';

/** A token file larger than this is not one the backend wrote (it writes 43 characters); it is refused, not read. */
export const MAX_DEV_TOKEN_BYTES = 256;

/** The file the backend writes for `port`: what scripts/start-backend.* name, unless BEAGLE_DEV_TOKEN_FILE says. */
export function devTokenFile(port: string, env: Record<string, string | undefined>, repoRoot: string): string {
  const configured = env.BEAGLE_DEV_TOKEN_FILE;
  return configured ? resolve(configured) : resolve(repoRoot, '.beagle-dev', `devserver-${port}.token`);
}

export interface DevTokenFs {
  statSync(path: string): { size: number; isFile(): boolean };
  readFileSync(path: string, encoding: 'utf8'): string;
}

/**
 * A reader for the token file: read each time (43 bytes, and a restarted backend writes a new one), bounded in size,
 * and silent about the token itself. Null when there is no usable file; the backend then answers 401. Something there
 * that is not a token file is said, once.
 */
export function createDevTokenReader(file: string, fs: DevTokenFs = { statSync, readFileSync }): () => string | null {
  let said = false;
  return () => {
    try {
      const stat = fs.statSync(file);
      if (!stat.isFile() || stat.size > MAX_DEV_TOKEN_BYTES) {
        if (!said) console.warn(`[dev-token] ${file} is not a token file (a file of at most ${MAX_DEV_TOKEN_BYTES} bytes); not used`);
        said = true;
        return null;
      }
      const value = fs.readFileSync(file, 'utf8').trim();
      return value.length > 0 && value.length <= MAX_DEV_TOKEN_BYTES ? value : null;
    } catch {
      return null; // not there, or being written: asked again at the next request
    }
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
 * A local process can send these headers too. On Linux the proxy then asks the kernel whose process it is
 * ({@link isForeignPeer}). On macOS and Windows it cannot: there another user of the same machine who forges them still
 * gets through the dev server, as before the token.
 */
export function isDevPageRequest(req: { headers: Headers }, ports: ReadonlySet<number>): boolean {
  const host = header(req.headers, 'host');
  if (!host || !isLoopbackOn(`http://${host}`, ports)) return false;
  const origin = header(req.headers, 'origin');
  if (origin !== undefined) return isLoopbackOn(origin, ports);
  return header(req.headers, 'sec-fetch-site') === 'same-origin';
}

/**
 * Whether the process at the other end of a loopback connection is another user's. Its headers are its own to write, so a
 * local program can send exactly what the page sends; the kernel's socket table (Linux) says whose it is. False where
 * there is no answer: another system, or a client outside this network namespace (a browser on Windows in front of WSL).
 * Root is not foreign: it can read the token file, and WSL's relay for a Windows browser runs as root.
 */
export function isForeignPeer(
  socket: { localPort?: number; remotePort?: number },
  uid: number | null = process.getuid?.() ?? null,
  read: (file: string) => string = (file) => readFileSync(file, 'utf8')
): boolean {
  if (uid === null || !socket.localPort || !socket.remotePort) return false;
  const hex = (port: number) => port.toString(16).toUpperCase().padStart(4, '0');
  const [theirs, ours] = [`:${hex(socket.remotePort)}`, `:${hex(socket.localPort)}`];
  for (const file of ['/proc/net/tcp', '/proc/net/tcp6']) {
    let table: string;
    try {
      table = read(file);
    } catch {
      continue;
    }
    for (const line of table.split('\n')) {
      // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid ...
      const field = line.trim().split(/\s+/);
      if (!field[1]?.endsWith(theirs) || !field[2]?.endsWith(ours)) continue;
      const owner = Number(field[7]);
      if (owner !== uid && owner !== 0) return true;
    }
  }
  return false;
}

/** Adds the port Vite really listens on (`--port`: CI's, each E2E lane's) to the page ports, once it does. */
export function devPagePortsPlugin(ports: Set<number>): Plugin {
  return {
    name: 'beagle-dev-page-ports',
    configureServer(server) {
      const http = server.httpServer;
      http?.once('listening', () => {
        const address = http.address();
        if (address && typeof address === 'object') ports.add(address.port);
      });
    },
  };
}

type PeerSocket = { localPort?: number; remotePort?: number };
type SignedRequest = { headers: Headers; socket?: PeerSocket };

interface ProxyRequestLike {
  setHeader(name: string, value: string): void;
  removeHeader(name: string): void;
}

/**
 * The proxy hook: on a request from the dev page, sets the header when there is a token. On any other request the
 * header is removed, so a client cannot have the proxy pass on a header it was never given.
 */
export function withDevToken(
  read: () => string | null,
  ports: ReadonlySet<number>,
  foreign: (socket: PeerSocket) => boolean = isForeignPeer
) {
  let said = false;
  return (proxyReq: ProxyRequestLike, req: SignedRequest) => {
    const page = isDevPageRequest(req, ports);
    const stranger = page && foreign(req.socket ?? {});
    if (stranger && !said) {
      said = true;
      console.warn("[dev-token] a request with the dev page's headers came from another user's process; not signed");
    }
    if (!page || stranger) {
      proxyReq.removeHeader(DEV_TOKEN_HEADER);
      return;
    }
    const token = read();
    if (token) proxyReq.setHeader(DEV_TOKEN_HEADER, token);
  };
}

type Sign = (proxyReq: ProxyRequestLike, req: SignedRequest) => void;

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
