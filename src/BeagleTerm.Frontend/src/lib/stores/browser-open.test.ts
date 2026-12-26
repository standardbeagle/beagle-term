import { describe, it, expect, vi } from 'vitest';
import {
  handleUrlRequested, PAGE_NOT_OPENED, ONLY_ON_ITS_HOST, NOT_A_WEB_ADDRESS, reachUrl, loopbackPort, loopbackTargets, withPort, createBrowserOpen, openPage, openInSystemApp, resolveOpenTarget, installWindowOpenGuard, isSignInUrl,
  type BrowserOpenDeps, type OpenTarget, type EnsuredPort, type UrlRequestedPayload
} from './browser-open';

function deps(ports: Record<number, EnsuredPort | Error> = {}) {
  const calls = {
    ensured: [] as Array<[string, number]>,
    external: [] as string[],
    panels: [] as Array<[string, string]>,
    decisions: [] as Array<{ reusePanelId?: string | null; besideProcessId?: string | null }>,
    notes: [] as Array<{ title: string; body: string; severity: string }>
  };
  const d: BrowserOpenDeps = {
    subscribe: () => () => {},
    ensurePort: async (sm, port) => {
      calls.ensured.push([sm, port]);
      const answer = ports[port] ?? { localPort: port, forwarded: false };
      if (answer instanceof Error) throw answer;
      return answer;
    },
    openExternal: async (url) => { calls.external.push(url); },
    openPanel: async (url, where) => {
      calls.panels.push([where.desktopId, url]);
      calls.decisions.push({ reusePanelId: where.reusePanelId, besideProcessId: where.besideProcessId });
    },
    desktopFor: (pid) => (pid === 'p-on-d2' ? 'd2' : 'd1'),
    notify: (title, body, severity) => { calls.notes.push({ title, body, severity }); }
  };
  return { d, calls };
}

describe('loopback addresses', () => {
  it('knows the loopback hosts and their default ports', () => {
    expect(loopbackPort('http://localhost:5173/')).toBe(5173);
    expect(loopbackPort('http://127.0.0.1/')).toBe(80);
    expect(loopbackPort('https://[::1]/x')).toBe(443);
    expect(loopbackPort('http://0.0.0.0:8000')).toBe(8000);
    expect(loopbackPort('http://app.localhost:8000')).toBe(8000);
    expect(loopbackPort('http://evillocalhost:8000')).toBeNull();
    expect(loopbackPort('https://example.com:5173')).toBeNull();
    expect(loopbackPort('not a url')).toBeNull();
  });

  it('finds a redirect port in the query, apart from the page', () => {
    const t = loopbackTargets(
      'https://accounts.example.com/o/auth?client_id=x&redirect_uri=http%3A%2F%2Flocalhost%3A8085%2Fcb&state=s');
    expect(t).toEqual({ page: null, redirects: [8085] });
    expect(loopbackTargets('http://localhost:3000/?next=http://localhost:3000/a')).toEqual({ page: 3000, redirects: [] });
  });

  it('replaces the port and keeps the host', () => {
    expect(withPort('http://localhost:5173/app?x=1#h', 15173)).toBe('http://localhost:15173/app?x=1#h');
  });
});

describe('handleUrlRequested', () => {
  it('a panel open carries the daemon\'s decision: which panel, and beside which terminal', async () => {
    const { d, calls } = deps();
    await handleUrlRequested({
      url: 'http://localhost:8765/open.html', target: 'panel', processId: 'p-on-d2',
      reusePanelId: 'browser-rabc', besideProcessId: 'p-on-d2'
    }, d);
    expect(calls.panels).toEqual([['d2', 'http://localhost:8765/open.html']]);
    expect(calls.decisions).toEqual([{ reusePanelId: 'browser-rabc', besideProcessId: 'p-on-d2' }]);
  });

  const ssh: UrlRequestedPayload = { url: 'http://localhost:5173/', sessionManagerId: 'sm-ssh', processId: 'p1' };

  it('forwards the page port and opens the system browser on the local port', async () => {
    const { d, calls } = deps({ 5173: { localPort: 15173, forwarded: true } });
    await handleUrlRequested(ssh, d);
    expect(calls.ensured).toEqual([['sm-ssh', 5173]]);
    expect(calls.external).toEqual(['http://localhost:15173/']);
    expect(calls.notes[0].severity).toBe('info');
    expect(calls.notes[0].body).toContain('local port 15173');
  });

  it('a host sharing localhost opens the address unchanged, without a notice', async () => {
    const { d, calls } = deps();
    await handleUrlRequested(ssh, d);
    expect(calls.external).toEqual(['http://localhost:5173/']);
    expect(calls.notes).toEqual([]);
  });

  it('takes the session manager from the bridge-injected sessionId too', async () => {
    const { d, calls } = deps();
    await handleUrlRequested({ url: 'http://localhost:8080', sessionId: 'sm-x' }, d);
    expect(calls.ensured).toEqual([['sm-x', 8080]]);
  });

  it('never rewrites a sign-in redirect, and says when its port landed elsewhere', async () => {
    const auth = 'https://accounts.example.com/auth?redirect_uri=http%3A%2F%2Flocalhost%3A8085%2F';
    const { d, calls } = deps({ 8085: { localPort: 18085, forwarded: true } });
    await handleUrlRequested({ url: auth, sessionManagerId: 'sm-ssh' }, d);
    expect(calls.ensured).toEqual([['sm-ssh', 8085]]);
    expect(calls.external).toEqual([auth]);
    expect(calls.notes[0].severity).toBe('warning');
    expect(calls.notes[0].body).toContain('8085');
  });

  it('a forward that fails still opens the page, and warns', async () => {
    const { d, calls } = deps({ 5173: new Error('connection not ready') });
    await handleUrlRequested(ssh, d);
    expect(calls.external).toEqual(['http://localhost:5173/']);
    expect(calls.notes[0].severity).toBe('warning');
  });

  it('a panel opens on the desktop holding the terminal', async () => {
    const { d, calls } = deps();
    await handleUrlRequested({ ...ssh, target: 'panel', processId: 'p-on-d2' }, d);
    expect(calls.panels).toEqual([['d2', 'http://localhost:5173/']]);
    expect(calls.external).toEqual([]);
  });

  it('without a session manager nothing is forwarded', async () => {
    const { d, calls } = deps();
    await handleUrlRequested({ url: 'http://localhost:5173/' }, d);
    expect(calls.ensured).toEqual([]);
    expect(calls.external).toEqual(['http://localhost:5173/']);
  });

  it('ignores anything that is not http or https', async () => {
    const { d, calls } = deps();
    await handleUrlRequested({ url: 'file:///etc/passwd', sessionManagerId: 'sm' }, d);
    await handleUrlRequested({ url: 'javascript:alert(1)' }, d);
    expect(calls.external).toEqual([]);
    expect(calls.ensured).toEqual([]);
  });

  it('says whether the page opened, so a caller with its own error line can show a failure', async () => {
    const { d } = deps();
    await expect(handleUrlRequested({ url: 'https://example.com/' }, d)).resolves.toBeNull();
    await expect(handleUrlRequested({ url: 'mailto:me@example.com' }, d)).resolves.toBe(NOT_A_WEB_ADDRESS);
    d.openExternal = async () => { throw new Error('C:\\secret\\path exploded'); };
    // A fixed reason, never the exception's text: the detail is in the toast.
    await expect(handleUrlRequested({ url: 'https://example.com/' }, d)).resolves.toBe(PAGE_NOT_OPENED);
  });

  it('an open that fails is an error notice carrying the address', async () => {
    const { d, calls } = deps();
    d.openExternal = async () => { throw new Error('no browser'); };
    await handleUrlRequested({ url: 'https://example.com/' }, d);
    expect(calls.notes).toHaveLength(1);
    expect(calls.notes[0].severity).toBe('error');
    expect(calls.notes[0].body).toContain('https://example.com/');
  });
});

describe('in-app links (openPage)', () => {
  it('a link that knows only its source is forwarded through the source session manager', async () => {
    const { d, calls } = deps({ 5173: { localPort: 15173, forwarded: true } });
    d.sessionManagerOf = (source) => (source === 'pty-7' ? 'sm-ssh' : undefined);
    const opener = createBrowserOpen(d);
    opener.start();
    try {
      await openPage({ url: 'http://localhost:5173/', sourceId: 'pty-7' });
      expect(calls.ensured).toEqual([['sm-ssh', 5173]]);
      expect(calls.external).toEqual(['http://localhost:15173/']);
    } finally {
      opener.stop();
    }
  });

  it('a terminal link resolves its manager from the daemon process id when it has no manager', async () => {
    const { d, calls } = deps();
    d.sessionManagerOf = (source) => (source === 'proc-1' ? 'sm-wsl' : undefined);
    const opener = createBrowserOpen(d);
    opener.start();
    try {
      await openPage({ url: 'http://localhost:3000', processId: 'proc-1' });
      expect(calls.ensured).toEqual([['sm-wsl', 3000]]);
    } finally {
      opener.stop();
    }
  });

  it('an explicit session manager wins over the source', async () => {
    const { d, calls } = deps();
    d.sessionManagerOf = () => 'sm-wrong';
    await handleUrlRequested({ url: 'http://localhost:3000', sessionManagerId: 'sm-right', sourceId: 'x' }, d);
    expect(calls.ensured).toEqual([['sm-right', 3000]]);
  });

  it('before the opener starts, falls back to window.open for web addresses only', async () => {
    const open = vi.fn();
    vi.stubGlobal('window', { open });
    try {
      await openPage({ url: 'https://example.com/' });
      await openPage({ url: 'file:///etc/passwd' });
      expect(open).toHaveBeenCalledTimes(1);
      expect(open).toHaveBeenCalledWith('https://example.com/', '_blank', 'noopener');
    } finally {
      vi.unstubAllGlobals();
    }
  });
});

describe('where a page opens (the setting and explicit targets)', () => {
  it('resolves an explicit target over the setting, and the setting over the system default', () => {
    const panelSetting = { defaultTarget: (): OpenTarget => 'panel' };
    const systemSetting = { defaultTarget: (): OpenTarget => 'system' };
    expect(resolveOpenTarget(undefined, {})).toBe('system');
    expect(resolveOpenTarget('default', {})).toBe('system');
    expect(resolveOpenTarget(undefined, panelSetting)).toBe('panel');
    expect(resolveOpenTarget('default', panelSetting)).toBe('panel');
    expect(resolveOpenTarget('nonsense', panelSetting)).toBe('panel');
    expect(resolveOpenTarget('system', panelSetting)).toBe('system');
    expect(resolveOpenTarget('panel', systemSetting)).toBe('panel');
  });

  // setting × the request's target × a remote host (forwarded to another local port) or this machine.
  const hosts = {
    remote: { payload: { sessionManagerId: 'sm-ssh', processId: 'p-on-d2' }, opened: 'http://localhost:15173/' },
    local: { payload: {}, opened: 'http://localhost:5173/' }
  } as const;
  const cases: Array<{ setting: OpenTarget; target?: string; lands: OpenTarget }> = [
    { setting: 'system', target: undefined, lands: 'system' },
    { setting: 'system', target: 'default', lands: 'system' },
    { setting: 'system', target: 'panel', lands: 'panel' },
    { setting: 'system', target: 'system', lands: 'system' },
    { setting: 'panel', target: undefined, lands: 'panel' },
    { setting: 'panel', target: 'default', lands: 'panel' },
    { setting: 'panel', target: 'panel', lands: 'panel' },
    { setting: 'panel', target: 'system', lands: 'system' }
  ];
  for (const [hostName, host] of Object.entries(hosts)) {
    for (const c of cases) {
      it(`${hostName}: setting ${c.setting}, target ${c.target ?? '(none)'} -> ${c.lands}`, async () => {
        const { d, calls } = deps({ 5173: { localPort: 15173, forwarded: true } });
        d.defaultTarget = () => c.setting;
        await handleUrlRequested({ url: 'http://localhost:5173/', target: c.target, ...host.payload }, d);
        // Forwarding and the rewrite are the same whichever way the page goes.
        expect(calls.ensured).toEqual(hostName === 'remote' ? [['sm-ssh', 5173]] : []);
        if (c.lands === 'panel') {
          expect(calls.panels).toEqual([[hostName === 'remote' ? 'd2' : 'd1', host.opened]]);
          expect(calls.external).toEqual([]);
        } else {
          expect(calls.external).toEqual([host.opened]);
          expect(calls.panels).toEqual([]);
        }
      });
    }
  }

  it('the setting is read at open time, so a change applies to the next page', async () => {
    const { d, calls } = deps();
    let setting: OpenTarget = 'system';
    d.defaultTarget = () => setting;
    await handleUrlRequested({ url: 'https://example.com/a' }, d);
    setting = 'panel';
    await handleUrlRequested({ url: 'https://example.com/b' }, d);
    expect(calls.external).toEqual(['https://example.com/a']);
    expect(calls.panels).toEqual([['d1', 'https://example.com/b']]);
  });

  it('in-app links follow the setting; a panel\'s explicit system-browser request does not', async () => {
    const { d, calls } = deps();
    d.defaultTarget = () => 'panel';
    const opener = createBrowserOpen(d);
    opener.start();
    try {
      await openPage({ url: 'http://localhost:3000/' });
      await openPage({ url: 'http://localhost:3000/after-navigation', target: 'system' });
      expect(calls.panels).toEqual([['d1', 'http://localhost:3000/']]);
      expect(calls.external).toEqual(['http://localhost:3000/after-navigation']);
    } finally {
      opener.stop();
    }
  });

  it('a sign-in redirect is forwarded but never rewritten when it opens in a panel either', async () => {
    const auth = 'https://accounts.example.com/auth?client_id=cli&redirect_uri=http%3A%2F%2Flocalhost%3A8085%2F';
    const { d, calls } = deps({ 8085: { localPort: 8085, forwarded: true } });
    d.defaultTarget = () => 'panel';
    await handleUrlRequested({ url: auth, sessionManagerId: 'sm-ssh', target: 'panel' }, d);
    expect(calls.ensured).toEqual([['sm-ssh', 8085]]);
    expect(calls.panels).toEqual([['d1', auth]]);
    expect(calls.notes[0].title).toBe('Opened in a browser panel');
  });
});

describe('a link followed on a phone (process.followUrl)', () => {
  const follow = (d: BrowserOpenDeps, url: string, followed?: boolean) => {
    let tell!: (p: UrlRequestedPayload) => void;
    d.subscribe = (h) => { tell = h; return () => {}; };
    const opener = createBrowserOpen(d);
    opener.start();
    tell({ url, target: 'default', processId: 'p1', sessionManagerId: 'sm-9', followed });
    opener.stop();
  };

  it('is not opened as this computer’s own page when the host’s port cannot be brought here', async () => {
    const { d, calls } = deps({ 5173: new Error('no route') });
    follow(d, 'http://localhost:5173/', true);
    await vi.waitFor(() => expect(calls.notes).toHaveLength(1));
    expect(calls.notes[0].severity).toBe('error');
    expect(calls.external).toEqual([]);
  });

  it('forwards the page’s port only, not what its query names', async () => {
    const { d, calls } = deps();
    follow(d, 'http://localhost:5173/?a=http://localhost:1/&b=http://localhost:2/', true);
    await vi.waitFor(() => expect(calls.external).toHaveLength(1));
    expect(calls.ensured).toEqual([['sm-9', 5173]]);
  });
});

describe('createBrowserOpen', () => {
  it('subscribes once and unsubscribes on stop', () => {
    const unsub = vi.fn();
    const { d } = deps();
    d.subscribe = vi.fn(() => unsub);
    const opener = createBrowserOpen(d);
    opener.start();
    opener.start();
    expect(d.subscribe).toHaveBeenCalledTimes(1);
    opener.stop();
    expect(unsub).toHaveBeenCalledTimes(1);
  });
});

describe('installWindowOpenGuard', () => {
  function fakeWindow() {
    const native = vi.fn(() => ({} as Window));
    return { win: { open: native } as unknown as Window, native };
  }

  it('a web address handed to window.open goes to the opener and opens no WebView window', async () => {
    const { d, calls } = deps();
    d.defaultTarget = () => 'system';
    const opener = createBrowserOpen(d);
    opener.start();
    const { win, native } = fakeWindow();
    const uninstall = installWindowOpenGuard(win);
    try {
      const result = win.open('https://accounts.example.com/auth?x=1', '_blank');
      await Promise.resolve();
      await Promise.resolve();
      expect(result).toBeNull();
      expect(native).not.toHaveBeenCalled();
      expect(calls.external).toEqual(['https://accounts.example.com/auth?x=1']);
    } finally {
      uninstall();
      opener.stop();
    }
  });

  it('the setting still decides: panel when the user chose the BeagleTerm browser', async () => {
    const { d, calls } = deps();
    d.defaultTarget = () => 'panel';
    const opener = createBrowserOpen(d);
    opener.start();
    const { win } = fakeWindow();
    const uninstall = installWindowOpenGuard(win);
    try {
      win.open('https://example.com/');
      await Promise.resolve();
      await Promise.resolve();
      expect(calls.panels).toEqual([['d1', 'https://example.com/']]);
      expect(calls.external).toEqual([]);
    } finally {
      uninstall();
      opener.stop();
    }
  });

  it('anything that is not a web address still reaches the WebView, and uninstall restores it', () => {
    const { win, native } = fakeWindow();
    const uninstall = installWindowOpenGuard(win);
    win.open('about:blank', '_blank');
    expect(native).toHaveBeenCalledWith('about:blank', '_blank', undefined);
    uninstall();
    expect(win.open).toBe(native);
  });
});

describe('sign-in pages open in the system browser', () => {
  // agy's own sign-in link, as it prints it on a host reached over SSH (the out-of-band flow: the
  // page shows a code to paste back). client_id and challenge shortened.
  const agy = 'https://accounts.google.com/o/oauth2/auth?access_type=offline&client_id=107-x.apps.googleusercontent.com'
    + '&code_challenge=abc&code_challenge_method=S256&prompt=consent'
    + '&redirect_uri=https%3A%2F%2Fantigravity.google%2Foauth-callback&response_type=code'
    + '&scope=openid&state=s';
  // The same CLI on a host with a browser path: a localhost callback.
  const loopback = 'https://accounts.google.com/o/oauth2/v2/auth?client_id=c&redirect_uri=http%3A%2F%2Flocalhost%3A43123%2Fauth%2Fcallback&state=s';

  it('recognises an OAuth authorization request, and nothing else', () => {
    expect(isSignInUrl(agy)).toBe(true);
    expect(isSignInUrl(loopback)).toBe(true);
    expect(isSignInUrl('https://github.com/login/oauth/authorize?client_id=Iv1&response_type=code')).toBe(true);
    expect(isSignInUrl('https://example.com/docs?client_id=abc')).toBe(false);
    expect(isSignInUrl('https://example.com/?redirect_uri=x')).toBe(false);
    expect(isSignInUrl('http://localhost:5173/')).toBe(false);
    expect(isSignInUrl('ftp://h/?client_id=a&response_type=code')).toBe(false);
    expect(isSignInUrl('not a url')).toBe(false);
  });

  it('a sign-in page with no target goes to the system browser even when the setting is the panel', () => {
    const panelSetting = { defaultTarget: (): OpenTarget => 'panel' };
    expect(resolveOpenTarget(undefined, panelSetting, agy)).toBe('system');
    expect(resolveOpenTarget('default', panelSetting, agy)).toBe('system');
    expect(resolveOpenTarget(undefined, panelSetting, 'https://example.com/')).toBe('panel');
    // An explicit choice is still the user's.
    expect(resolveOpenTarget('panel', panelSetting, agy)).toBe('panel');
  });

  it('a clicked sign-in link from a remote terminal opens in the system browser untouched', async () => {
    const { d, calls } = deps();
    d.defaultTarget = () => 'panel';
    await handleUrlRequested({ url: agy, sessionManagerId: 'sm-ssh', processId: 'p-on-d2' }, d);
    expect(calls.external).toEqual([agy]);
    expect(calls.panels).toEqual([]);
    expect(calls.ensured).toEqual([]);
    expect(calls.notes).toEqual([]);
  });

  it('a localhost callback sign-in is forwarded from the host and opened in the system browser', async () => {
    const { d, calls } = deps({ 43123: { localPort: 43123, forwarded: true } });
    d.defaultTarget = () => 'panel';
    await handleUrlRequested({ url: loopback, target: 'default', sessionManagerId: 'sm-ssh' }, d);
    expect(calls.ensured).toEqual([['sm-ssh', 43123]]);
    expect(calls.external).toEqual([loopback]);
    expect(calls.panels).toEqual([]);
  });
});

describe('openInSystemApp', () => {
  it('hands the address over, and shows it when nothing opened it', async () => {
    const { d, calls } = deps();
    const opener = createBrowserOpen(d);
    opener.start();
    await openInSystemApp('mailto:a@example.com');
    expect(calls.external).toEqual(['mailto:a@example.com']);
    d.openExternal = async () => { throw new Error('no app'); };
    await openInSystemApp('tel:+15550100');
    expect(JSON.stringify(calls.notes)).toContain('tel:+15550100');
    opener.stop();
  });
});

describe('reachUrl (shared with a terminal\'s open --panel)', () => {
  it('moves the page onto the forwarded port, forwards a redirect port without rewriting it, and says so', async () => {
    const { d, calls } = deps({ 5173: { localPort: 61000, forwarded: true }, 8085: { localPort: 8085, forwarded: true } });
    const r = await reachUrl('http://localhost:5173/cb?redirect_uri=http://127.0.0.1:8085/x', 'sm-1', d.ensurePort);
    expect(r.url).toBe('http://localhost:61000/cb?redirect_uri=http://127.0.0.1:8085/x');
    expect(r.forwarded).toBe(true);
    expect(r.trouble).toBe(false);
    expect(calls.ensured).toEqual([['sm-1', 5173], ['sm-1', 8085]]);
    expect(r.notes).toHaveLength(2);
  });

  it('a host sharing localhost is not forwarded; no session manager asks nothing', async () => {
    const { d, calls } = deps();
    expect(await reachUrl('http://localhost:3000/', 'sm-1', d.ensurePort)).toEqual(
      { url: 'http://localhost:3000/', forwarded: false, notes: [], trouble: false });
    expect(await reachUrl('http://localhost:3000/', null, d.ensurePort)).toMatchObject({ url: 'http://localhost:3000/', forwarded: false });
    expect(calls.ensured).toEqual([['sm-1', 3000]]);
  });

  it('a port that cannot be forwarded keeps the address and is trouble', async () => {
    const { d } = deps({ 5173: new Error('no tunnel') });
    const r = await reachUrl('http://localhost:5173/', 'sm-1', d.ensurePort);
    expect(r).toMatchObject({ url: 'http://localhost:5173/', forwarded: false, trouble: true, unreachable: true });
  });

  it('does not open this computer\'s page in place of the host\'s', async () => {
    const { d, calls } = deps({ 5173: new Error('no tunnel') });
    await expect(handleUrlRequested({ url: 'http://localhost:5173/', sessionManagerId: 'sm-1' }, d, true)).resolves.toBe(ONLY_ON_ITS_HOST);
    expect(calls.external).toEqual([]);
    expect(calls.panels).toEqual([]);
    expect(calls.notes).toEqual([expect.objectContaining({ severity: 'error', body: expect.stringContaining('http://localhost:5173/') })]);
  });
});
