/**
 * A phone away from the computer, for specs that need the web host's real addresses: the host under a name of its own, its
 * HTTPS ports as `tailscale serve` gives them, and a network that reaches those and nothing else. So 127.0.0.1 and localhost are
 * the phone's own, where nothing listens, as on a real one.
 */
import { execFileSync, spawn, type ChildProcess } from 'node:child_process';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import net, { type AddressInfo } from 'node:net';
import tls from 'node:tls';
import { expect } from '@playwright/test';
import type { TestTempDir } from './temp';

const NAME = 'computer.beagle-e2e.test';
const APP = `${NAME}:8443`;
const PAGES = [8444, 8445, 8446, 8447].map((port) => `${NAME}:${port}`);

export async function freePort(): Promise<number> {
  const probe = net.createServer();
  await new Promise<void>((resolve) => probe.listen(0, '127.0.0.1', resolve));
  const { port } = probe.address() as AddressInfo;
  await new Promise((resolve) => probe.close(resolve));
  return port;
}

/** Joins two sockets; when one is gone, so is the other. */
function join(a: net.Socket, b: net.Socket): void {
  a.pipe(b).pipe(a);
  for (const [one, other] of [[a, b], [b, a]]) {
    one.on('error', () => other.destroy());
    one.on('close', () => other.destroy());
  }
}

async function listen(server: net.Server): Promise<number> {
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return (server.address() as AddressInfo).port;
}

export interface PhoneNetwork {
  /** The app's address on the phone. */
  readonly app: string;
  /** The addresses the computer's localhost pages have on the phone, in the order they are given out. */
  readonly pages: readonly string[];
  /** The proxy a phone's browser context uses. */
  readonly proxy: string;
  close(): Promise<void>;
}

/** Starts the web host add-on (`webDll`) and the network in front of it. `dir` holds the certificate. */
export async function phoneNetwork(webDll: string, wwwroot: string, dir: TestTempDir): Promise<PhoneNetwork> {
  const [appPort, pagesPort] = [await freePort(), await freePort()];
  const env = {
    ...process.env,
    // The backend's own instance and UID, or Settings finds no web host (web-pairing.spec.ts).
    BEAGLETERM_INSTANCE: process.env.BEAGLE_E2E_INSTANCE ?? process.env.BEAGLETERM_INSTANCE ?? 'e2e',
    UID: process.env.BEAGLE_E2E_UID ?? 'beagle-e2e'
  };
  let web: ChildProcess | null = null;
  const start = () => {
    web = spawn('dotnet', [webDll, '--port', String(appPort), '--wwwroot', wwwroot, '--allow-host', APP,
      ...PAGES.flatMap((host) => ['--pages-host', host]), '--pages-port', String(pagesPort)], { env, stdio: 'ignore' });
  };
  start();
  await expect
    .poll(async () => {
      // A spec before this one ends its web host without waiting, and there is one per instance.
      if (web!.exitCode !== null) start();
      return (await fetch(`http://127.0.0.1:${appPort}/pair`).catch(() => null))?.status ?? 0;
    }, { timeout: 30_000, message: 'the web host never answered' })
    .toBe(200);

  const [key, cert] = [dir.file('key.pem'), dir.file('cert.pem')];
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '2', '-subj', `/CN=${NAME}`,
    '-addext', `subjectAltName=DNS:${NAME}`, '-keyout', key, '-out', cert], { stdio: 'ignore' });
  const certificate = { key: readFileSync(key), cert: readFileSync(cert) };
  const fronts = [appPort, pagesPort].map((to) => tls.createServer(certificate, (phone) => join(phone, net.connect(to, '127.0.0.1'))));
  for (const front of fronts) front.on('tlsClientError', () => {});
  const [appFront, pagesFront] = [await listen(fronts[0]), await listen(fronts[1])];
  // Every address of a page leads to the one listener, which tells them apart by the Host.
  const reach = new Map([[APP, appFront], ...PAGES.map((host): [string, number] => [host, pagesFront])]);

  const open = new Set<net.Socket>();
  const proxy = http.createServer((_, res) => res.writeHead(502).end('nothing listens there'));
  proxy.on('connection', (socket) => {
    open.add(socket);
    socket.on('close', () => open.delete(socket));
  });
  proxy.on('connect', (req, phone: net.Socket, head: Buffer) => {
    const to = reach.get(req.url!);
    if (!to) {
      phone.end('HTTP/1.1 502 Bad Gateway\r\n\r\n');
      return;
    }
    const front = net.connect(to, '127.0.0.1', () => {
      phone.write('HTTP/1.1 200 Connection Established\r\n\r\n');
      front.write(head);
      join(phone, front);
    });
    front.on('error', () => phone.destroy());
  });
  const proxyPort = await listen(proxy);

  return {
    app: `https://${APP}`,
    pages: PAGES.map((host) => `https://${host}`),
    proxy: `http://127.0.0.1:${proxyPort}`,
    async close() {
      for (const socket of open) socket.destroy();
      proxy.close();
      for (const front of fronts) front.close();
      const ending = web!;
      if (ending.exitCode === null) {
        const ended = new Promise((resolve) => ending.once('exit', resolve));
        ending.kill();
        await ended;
      }
    }
  };
}
