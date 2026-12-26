import { describe, it, expect, vi } from 'vitest';
import { createServedHtml, isHtmlPath, selfContained, servedPageUrl, type ServedHtmlDeps } from './served-html';
import { createServedPageLinks, SERVED_PAGE_KIND, type ServedPageLink } from './served-page-links.svelte';
import type { ServeDetection, ServeEntry } from './serve.svelte';

describe('selfContained', () => {
  const page = (inner: string) => `<!doctype html><title>t</title>${inner}`;

  it('takes a page with everything in it', () => {
    for (const inner of [
      '<style>:root{color-scheme:light dark} .a{background:url(data:image/png;base64,AAAA)} .b{fill:url(#g)}</style><p>x</p>',
      '<img src="data:image/png;base64,AAAA/fetch(+BB=="><img src=data:image/gif;base64,AA==>',
      '<a href="https://example.com">a link is not loaded</a> <a href="#part">nor this</a>',
      '<script>document.querySelector("p").onclick = () => prefetch(1)</script><p>we import (and fetch) goods</p>',
      '<link rel="icon" href="data:,">', '<a href="mailto:a@example.com">write</a>', '<button onclick="this.hidden = true">hide</button>'
    ]) expect(selfContained(page(inner)), inner).toBe(true);
  });

  it('leaves to the server whatever loads, stores or goes somewhere', () => {
    for (const inner of [
      '<img src="shot.png">', '<img src=shot.png>', "<img srcset='a.png 1x, b.png 2x'>", '<video poster="p.jpg"></video>',
      '<script src="app.js"></script>', '<script src="https://cdn.example.com/a.js"></script>', '<link rel="stylesheet" href="a.css">', '<link rel=stylesheet href=a.css>',
      '<style>@import "a.css";</style>', '<style>.a{background:url(bg.png)}</style>', '<style>.a{background:url("bg.png")}</style>',
      '<base href="/x/">', '<iframe src="other.html"></iframe>', '<form action="/go"></form>',
      '<script>fetch("data.json")</script>', '<script type="module">import a from "./a.js"</script>', '<script>localStorage.setItem("a", "b")</script>',
      '<script>new Worker("w.js")</script>', '<svg><image xlink:href="a.png"/></svg>',
      '<a href="other.html">next</a>', '<a class=x href=../index.html>up</a>', '<meta http-equiv=refresh content="0;url=b.html">',
      '<script>location.href = "b.html"</script>', '<button onclick="location=1">go</button>', '<script>new Image().src = u</script>',
      '<script>img.setAttribute("src", u)</script>', '<script>navigator.sendBeacon("/x")</script>', '<script>eval(code)</script>',
      '<button onclick="window.print()">Print</button>', '<script>alert(1)</script>', '<script>document.cookie = "a=1"</script>'
    ]) expect(selfContained(page(inner)), inner).toBe(false);
  });
});

const STATIC: ServeEntry = {
  id: 'static', label: 'Static files', command: 'python3', args: ['-m', 'http.server', '35831', '--bind', '127.0.0.1'],
  display: 'python3 -m http.server 35831 --bind 127.0.0.1', title: 'Serve gallery', port: 35831, url: 'http://127.0.0.1:35831/'
};

function detection(entry: ServeEntry | null = STATIC): ServeDetection {
  return { path: '/home/u/gallery/index.html', directory: '/home/u/gallery', isDirectory: false, static: entry, commands: [], notes: [] };
}

function harness(over: Partial<ServedHtmlDeps> = {}, det: ServeDetection = detection()) {
  const recorded: ServedPageLink[] = [];
  const forgotten: string[] = [];
  const links = createServedPageLinks({ record: (l) => recorded.push(l), forget: (id) => forgotten.push(id) });
  const killed: string[] = [];
  const sourced: ServedPageLink[] = [];
  links.configure({ killTile: (_d, tile) => killed.push(tile), viewSource: (l) => sourced.push(l) });
  const opened: { url: string; beside: string | null }[] = [];
  let panels = 0;
  const deps: ServedHtmlDeps = {
    detect: vi.fn(async () => ({ ok: true as const, detection: det })),
    startServer: vi.fn(() => 'server-tile'),
    waitListening: vi.fn(async () => ({ listening: true, ports: [35831], processId: 'daemon-7' })),
    openPanel: vi.fn(async (_d: string, url: string, _sm: string, beside: string | null) => {
      opened.push({ url, beside });
      panels += 1;
      return `panel-${panels}`;
    }),
    killTile: vi.fn((_d: string, tile: string) => { killed.push(tile); }),
    ...over
  };
  const served = createServedHtml(deps, links);
  const req = { desktopId: 'd1', sessionManagerId: 'sm-ssh', path: '/home/u/gallery/index.html', owner: 'term-1', beside: 'viewer-1' };
  return { served, links, deps, recorded, forgotten, killed, sourced, opened, req };
}

describe('isHtmlPath / servedPageUrl', () => {
  it('routes every html page, and nothing else', () => {
    expect(isHtmlPath('/x/index.html')).toBe(true);
    expect(isHtmlPath('/x/PAGE.HTM')).toBe(true);
    expect(isHtmlPath('/x/a.xhtml')).toBe(true);
    expect(isHtmlPath('/x/readme.md')).toBe(false);
    expect(isHtmlPath('/x/clip.webm')).toBe(false);
  });

  it("is the page's own name on the folder's server", () => {
    expect(servedPageUrl(35831, detection())).toBe('http://127.0.0.1:35831/index.html');
    expect(servedPageUrl(8000, { path: '/srv/my page.html', isDirectory: false })).toBe('http://127.0.0.1:8000/my%20page.html');
  });
});

describe('served HTML pages', () => {
  it('starts a static server in the folder and opens the page from it in a browser panel', async () => {
    const h = harness();
    const out = await h.served.open(h.req);

    expect(out).toEqual({ ok: true, url: 'http://127.0.0.1:35831/index.html', panelId: 'panel-1', reused: false });
    expect(h.deps.startServer).toHaveBeenCalledWith('d1', 'sm-ssh', expect.objectContaining({ directory: '/home/u/gallery' }), STATIC);
    expect(h.opened).toEqual([{ url: 'http://127.0.0.1:35831/index.html', beside: 'viewer-1' }]);
    expect(h.recorded).toEqual([expect.objectContaining({
      panelId: 'panel-1', desktopId: 'd1', path: '/home/u/gallery/index.html', owner: 'term-1',
      serverTileId: 'server-tile', serverDaemonId: 'daemon-7', owned: true
    })]);
  });

  it('stops the server it started when the panel closes', async () => {
    const h = harness();
    await h.served.open(h.req);

    h.links.panelClosed('panel-1');

    expect(h.killed).toEqual(['server-tile']);
    expect(h.forgotten).toEqual(['panel-1']);
  });

  it('reuses a static server already running in the folder, and never stops one it did not start', async () => {
    const running = { ...STATIC, running: { processId: 'users-server', ports: [41000] } };
    const h = harness({}, detection(running));
    const out = await h.served.open(h.req);

    expect(out).toEqual(expect.objectContaining({ ok: true, url: 'http://127.0.0.1:41000/index.html', reused: true }));
    expect(h.deps.startServer).not.toHaveBeenCalled();
    h.links.panelClosed('panel-1');
    expect(h.killed).toEqual([]);
  });

  it('shares a server it started between two pages of one folder, ending it with the last', async () => {
    const h = harness();
    await h.served.open(h.req);
    // The second View finds the server running (the detector marks it) and that a served panel owns it.
    const running = { ...STATIC, running: { processId: 'daemon-7', ports: [35831] } };
    h.deps.detect = vi.fn(async () => ({ ok: true as const, detection: detection(running) }));
    const second = await h.served.open({ ...h.req, path: '/home/u/gallery/other.html' });
    expect(second).toEqual(expect.objectContaining({ ok: true, reused: true }));

    h.links.panelClosed('panel-1');
    expect(h.killed).toEqual([]);
    h.links.panelClosed('panel-2');
    expect(h.killed).toEqual(['server-tile']);
  });

  it('says why when the host has nothing to serve with, and starts nothing', async () => {
    const h = harness({}, detection({ ...STATIC, command: null, reason: 'Install python3 to serve static files' }));
    expect(await h.served.open(h.req)).toEqual({ ok: false, reason: 'Install python3 to serve static files' });
    expect(h.deps.startServer).not.toHaveBeenCalled();
    expect(h.deps.openPanel).not.toHaveBeenCalled();
  });

  it('ends a server that never listened, and opens no panel', async () => {
    const h = harness({ waitListening: vi.fn(async () => ({ listening: false, ports: [], reason: 'exited' })) });
    const out = await h.served.open(h.req);
    expect(out).toEqual({ ok: false, reason: 'The static server did not start listening (exited)' });
    expect(h.killed).toEqual(['server-tile']);
    expect(h.deps.openPanel).not.toHaveBeenCalled();
  });

  it('ends the server it started when the panel cannot open', async () => {
    const h = harness({ openPanel: vi.fn(async () => { throw new Error('Browser panels are not ready yet'); }) });
    expect(await h.served.open(h.req)).toEqual({ ok: false, reason: 'Browser panels are not ready yet' });
    expect(h.killed).toEqual(['server-tile']);
    expect(h.recorded).toEqual([]);
  });

  it("offers the page's source from the panel", async () => {
    const h = harness();
    await h.served.open(h.req);
    expect(h.links.viewSource('panel-1')).toBe(true);
    expect(h.sourced).toEqual([expect.objectContaining({ path: '/home/u/gallery/index.html', owner: 'term-1' })]);
    expect(h.links.viewSource('not-served')).toBe(false);
  });

  it('opens two pages of one folder one after the other, so they share one server', async () => {
    const h = harness();
    let started = 0;
    h.deps.startServer = vi.fn(() => { started += 1; return 'server-tile'; });
    const running = { ...STATIC, running: { processId: 'daemon-7', ports: [35831] } };
    h.deps.detect = vi.fn(async () => ({ ok: true as const, detection: detection(started > 0 ? running : STATIC) }));

    const [a, b] = await Promise.all([h.served.open(h.req), h.served.open({ ...h.req, path: '/home/u/gallery/b.html' })]);

    expect(a.ok && b.ok).toBe(true);
    expect(started).toBe(1);
  });
});

describe('served page links across a reload', () => {
  const payload = { panel: 'panel-9', path: '/home/u/gallery/index.html', owner: 'term-1', serverTile: 'tile-9', serverDaemon: 'd-9', owned: true };

  it('keeps the link of a panel that came back, so closing it still ends its server', () => {
    const h = harness();
    h.links.restore('d1', [{ kind: SERVED_PAGE_KIND, payload }], [{ id: 'panel-9', type: 'browser' }, { id: 'tile-9', type: 'pty' }]);
    expect(h.links.get('panel-9')).toEqual(expect.objectContaining({ serverTileId: 'tile-9', owned: true }));
    h.links.panelClosed('panel-9');
    expect(h.killed).toEqual(['tile-9']);
  });

  it('ends the server of a panel that did not come back, and forgets the link', () => {
    const h = harness();
    h.links.restore('d1', [{ kind: SERVED_PAGE_KIND, payload }], [{ id: 'tile-9', type: 'pty' }]);
    expect(h.killed).toEqual(['tile-9']);
    expect(h.forgotten).toEqual(['panel-9']);
    expect(h.links.get('panel-9')).toBeUndefined();
  });
});
