import { describe, it, expect, vi } from 'vitest';
import { base64UrlToBytes, createPushClient, PushError, type PushEnv } from './push-client';
import { rowKeyForRef, type MobileInbox } from './inbox-model';

const KEY = 'BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4';

interface Server {
  subscribed: boolean;
  includeName: boolean;
  state: 'none' | 'subscribed' | 'failing';
}

/** A browser and a web host, both fake: records what the page asked of each. */
function fakeEnv(opts: { permission?: NotificationPermission; answer?: NotificationPermission; push?: boolean; ios?: boolean; standalone?: boolean } = {}) {
  const server: Server = { subscribed: false, includeName: false, state: 'none' };
  const posts: Array<{ url: string; body: Record<string, unknown> }> = [];
  let browserSub: { endpoint: string; options: { applicationServerKey: ArrayBuffer }; toJSON(): object; unsubscribe(): Promise<boolean> } | null = null;
  const subscribe = vi.fn(async (o: { applicationServerKey: Uint8Array }) => {
    const sub = {
      endpoint: 'https://fcm.googleapis.com/fcm/send/abc',
      options: { applicationServerKey: o.applicationServerKey.slice().buffer },
      toJSON: () => ({ endpoint: 'https://fcm.googleapis.com/fcm/send/abc', keys: { p256dh: 'P', auth: 'A' } }),
      unsubscribe: vi.fn(async () => {
        browserSub = null;
        return true;
      })
    };
    browserSub = sub;
    return sub;
  });
  const notification = {
    permission: opts.permission ?? ('default' as NotificationPermission),
    requestPermission: vi.fn(async () => {
      notification.permission = opts.answer ?? 'granted';
      return notification.permission;
    })
  };
  const reply = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });
  const env: PushEnv = {
    fetch: vi.fn(async (url: string, init?: RequestInit) => {
      if (init?.method === 'POST') {
        const body = JSON.parse(String(init.body)) as Record<string, unknown>;
        posts.push({ url, body });
        if (url === '/api/push/subscribe') Object.assign(server, { subscribed: true, state: 'subscribed', includeName: body.includeName === true });
        if (url === '/api/push/unsubscribe') Object.assign(server, { subscribed: false, state: 'none' });
        if (url === '/api/push/settings') {
          if (!server.subscribed) return reply({ error: 'not-subscribed' }, 409);
          server.includeName = body.includeName === true;
        }
      }
      return reply({ publicKey: KEY, ...server });
    }),
    serviceWorker: {
      register: vi.fn(async () => ({})),
      ready: Promise.resolve({
        pushManager: { getSubscription: vi.fn(async () => browserSub), subscribe },
        getNotifications: async () => []
      }),
      addEventListener: vi.fn()
    },
    hasPushManager: opts.push ?? true,
    notification,
    isIos: opts.ios ?? false,
    standalone: opts.standalone ?? false
  };
  return { env, server, posts, subscribe, notification, browser: () => browserSub };
}

describe('turning notifications on from the phone', () => {
  it('asks the browser first, then subscribes with the host’s key and tells the host', async () => {
    const f = fakeEnv();
    const client = createPushClient(f.env);
    expect((await client.status()).state).toBe('off');
    expect(f.notification.requestPermission).not.toHaveBeenCalled(); // never asked without a tap

    const status = await client.enable(false);
    expect(status).toEqual({ state: 'on', includeName: false });
    // The prompt is the first thing a tap does (iOS refuses one that is not straight from the gesture).
    const firstFetch = (f.env.fetch as ReturnType<typeof vi.fn>).mock.invocationCallOrder.at(-1)!;
    expect(f.notification.requestPermission.mock.invocationCallOrder[0]).toBeLessThan(firstFetch);
    expect(f.subscribe).toHaveBeenCalledWith({ userVisibleOnly: true, applicationServerKey: base64UrlToBytes(KEY) });
    expect(f.posts.at(-1)).toEqual({
      url: '/api/push/subscribe',
      body: { endpoint: 'https://fcm.googleapis.com/fcm/send/abc', keys: { p256dh: 'P', auth: 'A' }, includeName: false }
    });
  });

  it('sends the name opt-in, and changes it', async () => {
    const f = fakeEnv();
    const client = createPushClient(f.env);
    expect((await client.enable(true)).includeName).toBe(true);
    expect((await client.setIncludeName(false)).includeName).toBe(false);
    expect(f.posts.at(-1)).toEqual({ url: '/api/push/settings', body: { includeName: false } });
  });

  it('a refusal in the prompt subscribes nothing', async () => {
    const f = fakeEnv({ answer: 'denied' });
    expect((await createPushClient(f.env).enable(false)).state).toBe('denied');
    expect(f.subscribe).not.toHaveBeenCalled();
    expect(f.posts).toEqual([]);
  });

  it('on an iPhone in a browser tab, says to add it to the Home Screen and offers nothing that cannot work', async () => {
    const f = fakeEnv({ push: false, ios: true, standalone: false });
    const client = createPushClient(f.env);
    expect((await client.status()).state).toBe('install');
    await expect(client.enable(false)).rejects.toBeInstanceOf(PushError);
    expect(f.notification.requestPermission).not.toHaveBeenCalled();
    expect((await createPushClient(fakeEnv({ push: false }).env).status()).state).toBe('unsupported');
  });

  it('turning off unsubscribes the browser and the host', async () => {
    const f = fakeEnv();
    const client = createPushClient(f.env);
    await client.enable(false);
    expect((await client.disable()).state).toBe('off');
    expect(f.browser()).toBeNull();
    expect(f.server.subscribed).toBe(false);
  });

  it('a device already allowed whose subscription the host lost is subscribed again without asking', async () => {
    const f = fakeEnv();
    const client = createPushClient(f.env);
    await client.enable(false);
    f.server.subscribed = false; // e.g. the host made a new key
    f.server.state = 'none';
    const status = await client.status();
    expect(status.state).toBe('on');
    expect(f.notification.requestPermission).toHaveBeenCalledTimes(1);
  });

  it('shows failing when the host says the last push did not land', async () => {
    const f = fakeEnv({ permission: 'granted' });
    const client = createPushClient(f.env);
    await client.enable(false);
    f.server.state = 'failing';
    expect((await client.status()).state).toBe('failing');
  });
});

describe('a tapped notification focuses its row', () => {
  const activity = (processId: string) => ({ processId, sessionManagerId: null, hostKey: 'local', via: null, state: 'needs-input' as const, background: false, evidence: null, title: null, agent: 'claude', lastOutputAt: null, outcome: null, since: 0, project: null });
  const inbox: MobileInbox = {
    needs: [
      { kind: 'terminal', key: 'term:p1', section: 'needs', at: 0, activity: activity('p1'), stalled: false },
      { kind: 'post', key: 'post:q1', section: 'needs', at: 0, post: { from: { processId: 'p2', name: null, agent: null } } as never }
    ],
    review: [],
    done: [],
    working: [],
    noStatus: [],
    idle: [],
    snoozed: [],
    unreachable: []
  };

  it('by its key, or a terminal by the post that asks for it', () => {
    expect(rowKeyForRef('term:p1', inbox)).toBe('term:p1');
    expect(rowKeyForRef('post:q1', inbox)).toBe('post:q1');
    expect(rowKeyForRef('term:p2', inbox)).toBe('post:q1');
    expect(rowKeyForRef('term:gone', inbox)).toBeNull();
    expect(rowKeyForRef(null, inbox)).toBeNull();
  });
});
