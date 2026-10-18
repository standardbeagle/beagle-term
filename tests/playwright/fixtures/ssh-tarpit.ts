import * as net from 'node:net';

/**
 * A TCP listener that accepts and never speaks: an SSH connect to it gets its socket at once and
 * then waits for a server banner that never comes. That holds the connect in the SSH handshake
 * until the backend's handshake-and-auth budget (`WorkspaceConnection.SshAuthTimeoutMs`, 15s).
 *
 * This is what a "Connecting..." spec needs since the TCP connect got its own 5s budget
 * (`SshTcpConnectWatch`): an unroutable TEST-NET host now fails as HostUnreachable in ~5s, which
 * races any test that cancels after a few seconds or waits out a 10s local fallback. The tarpit
 * keeps the production budgets — nothing on the backend is configured — and gives the test
 * something a blackholed address cannot: it SEES the connect arrive and end.
 */
export interface SshTarpit {
  readonly port: number;
  /** Connections accepted so far. */
  accepted(): number;
  /** Connections accepted and not yet closed by the client. */
  open(): number;
  /** Resolves once no accepted connection is open (immediately when none is). */
  idle(timeoutMs: number): Promise<void>;
  close(): Promise<void>;
}

export async function startSshTarpit(): Promise<SshTarpit> {
  const sockets = new Set<net.Socket>();
  let accepted = 0;
  let idleWaiters: Array<() => void> = [];

  const server = net.createServer((socket) => {
    accepted++;
    sockets.add(socket);
    socket.on('error', () => { /* the client resetting is how a cancelled connect ends */ });
    socket.on('close', () => {
      sockets.delete(socket);
      if (sockets.size === 0) for (const wake of idleWaiters.splice(0)) wake();
    });
    // Drain whatever the client sends (its own banner, then nothing); answer never.
    socket.resume();
  });
  await new Promise<void>((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => resolve());
  });
  const port = (server.address() as net.AddressInfo).port;

  return {
    port,
    accepted: () => accepted,
    open: () => sockets.size,
    idle(timeoutMs: number) {
      if (sockets.size === 0) return Promise.resolve();
      return new Promise<void>((resolve, reject) => {
        const timer = setTimeout(() => {
          idleWaiters = idleWaiters.filter((w) => w !== wake);
          reject(new Error(`tarpit: ${sockets.size} connection(s) still open after ${timeoutMs}ms`));
        }, timeoutMs);
        const wake = () => { clearTimeout(timer); resolve(); };
        idleWaiters.push(wake);
      });
    },
    close() {
      for (const socket of sockets) socket.destroy();
      return new Promise<void>((resolve) => server.close(() => resolve()));
    },
  };
}
