/**
 * A slow link in front of an SSH fixture: a relay on 127.0.0.1 that delays what it passes on, carries only so many bits a second and
 * holds everything back for a round trip when a packet is "lost", as TCP does while the packet is sent again. Its queue is what a
 * router's would be: what is on the way, and 100 ms more. Then it stops reading, so the sender feels a full link.
 *
 * TCP also sends more slowly after a loss. That is not here, so a real link with loss is a little worse.
 */
import net, { type AddressInfo } from 'node:net';

export interface LinkIs {
  /** Milliseconds there and back. */
  roundTrip: number;
  mbit: number;
  /** The share of packets lost: 0.01 is 1 %. */
  loss: number;
}

const PACKET = 1448;

/** One direction of one connection. */
function carry(from: net.Socket, to: net.Socket, link: LinkIs, random: () => number, carried: (bytes: number) => void): void {
  const bytesPerMs = (link.mbit * 1e6) / 8 / 1000;
  const most = bytesPerMs * (link.roundTrip / 2 + 100);
  const queue: { at: number; data: Buffer }[] = [];
  let queued = 0;
  let sentUntil = 0;
  let arrivesAfter = 0;
  let timer: NodeJS.Timeout | undefined;

  const deliver = () => {
    timer = undefined;
    const now = performance.now();
    while (queue.length > 0 && queue[0].at <= now) {
      const { data } = queue.shift()!;
      queued -= data.length;
      carried(data.length);
      if (!to.destroyed) to.write(data);
    }
    if (queued < most && from.isPaused()) from.resume();
    if (queue.length > 0) timer = setTimeout(deliver, Math.max(1, queue[0].at - performance.now()));
  };
  from.on('data', (all: Buffer) => {
    for (let i = 0; i < all.length; i += PACKET) {
      const data = all.subarray(i, i + PACKET);
      sentUntil = Math.max(sentUntil, performance.now()) + data.length / bytesPerMs;
      const lost = random() < link.loss ? link.roundTrip + 2 : 0;
      // In order: what comes after a lost packet waits for it.
      arrivesAfter = Math.max(arrivesAfter, sentUntil + link.roundTrip / 2 + lost);
      queue.push({ at: arrivesAfter, data });
      queued += data.length;
    }
    if (queued >= most) from.pause();
    timer ??= setTimeout(deliver, Math.max(1, queue[0].at - performance.now()));
  });
  from.on('error', () => to.destroy());
  from.on('close', () => { clearTimeout(timer); to.destroy(); });
}

export interface SlowLink {
  readonly port: number;
  /** Bytes brought from the host so far. */
  brought(): number;
  close(): Promise<void>;
}

/** Listens on a free port and carries every connection to 127.0.0.1:`target`. The same `seed` loses the same packets. */
export async function slowLink(target: number, link: LinkIs, seed = 1): Promise<SlowLink> {
  let state = seed;
  // mulberry32
  const random = () => {
    state = (state + 0x6d2b79f5) | 0;
    let t = Math.imul(state ^ (state >>> 15), 1 | state);
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t;
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
  };
  const open = new Set<net.Socket>();
  let brought = 0;
  const server = net.createServer((near) => {
    const far = net.connect(target, '127.0.0.1');
    for (const socket of [near, far]) {
      socket.setNoDelay(true);
      open.add(socket);
      socket.on('close', () => open.delete(socket));
    }
    carry(near, far, link, random, () => {});
    carry(far, near, link, random, (bytes) => { brought += bytes; });
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  return {
    port: (server.address() as AddressInfo).port,
    brought: () => brought,
    async close() {
      for (const socket of open) socket.destroy();
      await new Promise((resolve) => server.close(resolve));
    }
  };
}
