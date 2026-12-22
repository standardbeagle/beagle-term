// The token through Vite's real proxy: a dev server configured as vite.config.ts configures it (devTokenProxy), in
// front of a stand-in backend that records the headers it is sent. The unit tests in dev-token.test.ts pin the rule;
// this pins that the proxy applies it to what actually crosses it, HTTP and WebSocket upgrade alike.
import { createServer as createHttpServer, request, type IncomingHttpHeaders, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { createServer, type ViteDevServer } from 'vite';
import { DEV_TOKEN_HEADER, devPagePorts, devPagePortsPlugin, devTokenProxy } from './dev-token';

const TOKEN = 'per-launch-token';

let backend: Server;
let vite: ViteDevServer;
let vitePort: number;
let root: string;
const seen: IncomingHttpHeaders[] = [];

beforeAll(async () => {
  backend = createHttpServer((req, res) => {
    seen.push(req.headers);
    res.end('ok');
  });
  backend.on('upgrade', (req, socket) => {
    seen.push(req.headers);
    socket.end('HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\n\r\n');
  });
  await new Promise<void>((done) => backend.listen(0, '127.0.0.1', done));
  const backendPort = (backend.address() as AddressInfo).port;

  root = mkdtempSync(join(tmpdir(), 'dev-token-proxy-'));
  // Vite is given a port nobody named to it in the environment, as each E2E lane's and CI's is (--port).
  const pagePorts = devPagePorts({});
  const configure = devTokenProxy(() => TOKEN, pagePorts);
  vite = await createServer({
    configFile: false,
    root,
    logLevel: 'silent',
    optimizeDeps: { noDiscovery: true }, // nothing here is imported, and a scan still running at close is an error
    plugins: [devPagePortsPlugin(pagePorts)],
    server: {
      host: '127.0.0.1',
      port: 0,
      hmr: false,
      watch: null,
      proxy: {
        '/ws': { target: `ws://127.0.0.1:${backendPort}`, ws: true, changeOrigin: true, configure },
        '/session-file': { target: `http://127.0.0.1:${backendPort}`, changeOrigin: true, configure },
      },
    },
  });
  await vite.listen();
  vitePort = (vite.httpServer!.address() as AddressInfo).port;
});

afterAll(async () => {
  await vite?.close();
  await new Promise<void>((done) => (backend ? backend.close(() => done()) : done()));
  if (root) rmSync(root, { recursive: true, force: true });
});

/** Sends one request through Vite and returns the headers the backend received for it. */
async function through(path: string, headers: Record<string, string>, upgrade = false): Promise<IncomingHttpHeaders> {
  const before = seen.length;
  await new Promise<void>((done, fail) => {
    const req = request({
      host: '127.0.0.1',
      port: vitePort,
      path,
      headers: upgrade
        ? { ...headers, Connection: 'Upgrade', Upgrade: 'websocket', 'Sec-WebSocket-Version': '13', 'Sec-WebSocket-Key': 'dGhlIHNhbXBsZSBub25jZQ==' }
        : headers,
    });
    req.on('response', (res) => { res.resume(); res.on('end', done); });
    req.on('upgrade', (_res, socket) => { socket.destroy(); done(); });
    req.on('error', (err) => (seen.length > before ? done() : fail(err)));
    req.setTimeout(5000, () => req.destroy(new Error('timed out')));
    req.end();
  });
  expect(seen.length).toBe(before + 1);
  return seen[seen.length - 1];
}

const page = () => `http://127.0.0.1:${vitePort}`;

describe("Vite's dev proxy signs only the dev page", () => {
  it('signs a WebSocket upgrade from the dev page', async () => {
    expect((await through('/ws', { Origin: page() }, true))[DEV_TOKEN_HEADER]).toBe(TOKEN);
  });

  it('does not sign a WebSocket upgrade with no Origin: any local process', async () => {
    expect((await through('/ws', {}, true))[DEV_TOKEN_HEADER]).toBeUndefined();
  });

  it('does not sign a WebSocket upgrade from a foreign page', async () => {
    expect((await through('/ws', { Origin: 'https://evil.example' }, true))[DEV_TOKEN_HEADER]).toBeUndefined();
  });

  it("does not pass on a token header the client brought itself", async () => {
    const got = await through('/ws', { Origin: 'https://evil.example', [DEV_TOKEN_HEADER]: 'guess' }, true);
    expect(got[DEV_TOKEN_HEADER]).toBeUndefined();
  });

  it('signs the page\'s own session-file load and nothing else', async () => {
    expect((await through('/session-file/x', { 'Sec-Fetch-Site': 'same-origin' }))[DEV_TOKEN_HEADER]).toBe(TOKEN);
    expect((await through('/session-file/x', {}))[DEV_TOKEN_HEADER]).toBeUndefined();
    expect((await through('/session-file/x', { Origin: 'https://evil.example' }))[DEV_TOKEN_HEADER]).toBeUndefined();
  });
});
