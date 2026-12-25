#!/usr/bin/env node
// Starts a packaged BeagleTerm and checks, from inside its own window, what only the real web view can show.
//
//   node scripts/window-smoke.mjs <app-dir> [--seconds 240]     # publish/osx-arm64, publish/win-x64, ...
//
// One script for Linux, macOS and Windows (WebKitGTK, WKWebView, WebView2). It needs Node and curl, and a session
// the app can open its window in: a macOS runner has one, on Linux wrap it in `xvfb-run -a`, on Windows start it from
// a service or ssh session (session 0) to have no window on anybody's desktop.
//
// Checks, each a failure if it does not hold:
//   1. the page gets past restore: the command bar of a local session is there
//   2. a link to a web page goes to the system's opener, and so does a mail address where the web view does not hand it over itself
//   3. a link without a scheme, [x](//host/y), goes there too and does not move the window
//   4. a message without the page's key, and what a page in a frame posts, is refused; a frame cannot read the key
//   5. the page survives a reload: it connects again and its links still work
//
// How: a copy of the package gets one script in its index.html, which acts in the page and reports by clicking links
// to http://smoke.invalid/...; the system's opener is replaced by curl, whose proxy is this process. So every report
// has itself gone page -> backend -> system opener. No browser is started, nothing of the user's is read or written
// (own instance, own directories), and what was started is stopped.
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';

const args = process.argv.slice(2);
const at = args.indexOf('--seconds');
const limitMs = (at < 0 ? 240 : Number(args.splice(at, 2)[1])) * 1000;
const windows = process.platform === 'win32';
const exe = (name) => (windows ? `${name}.exe` : name);
const source = args[0] && path.resolve(args[0]);
if (!source || !(limitMs > 0) || !fs.existsSync(path.join(source, exe('BeagleTerm')))) {
  console.error('usage: node scripts/window-smoke.mjs <app-dir> [--seconds 240]   (<app-dir> holds the BeagleTerm executable)');
  process.exit(2);
}

const results = [];
const check = (name, ok, detail = '') => {
  results.push(!!ok);
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${detail ? ` :: ${String(detail).slice(0, 300)}` : ''}`);
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const until = async (f, ms) => {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(250)) if (f()) return true;
  return !!f();
};

/** Runs in the window's top page. Plain text in index.html, so nothing here may name anything outside it. */
function inPage(base) {
  if (window.top !== window) return;
  const again = window.name === 'smoke-reloaded';
  const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
  const trace = (what) => { fetch(`${base}/trace?${encodeURIComponent(what)}`, { mode: 'no-cors' }).catch(() => {}); };
  const follow = (href) => {
    const a = document.createElement('a');
    a.setAttribute('href', href);
    document.body.append(a);
    a.click();
    a.remove();
  };
  const say = (step) => { trace(step); follow(`http://smoke.invalid/${step}`); };
  const forged = (who) => JSON.stringify({ type: 'browser:openExternal', payload: { url: `http://smoke.invalid/forged-${who}` } });
  // Photino names its handler Photinointerop on Linux and photinointerop on macOS.
  const bare = `for (const post of [() => window.external.sendMessage(m), () => window.webkit.messageHandlers.Photinointerop.postMessage(m), () => window.webkit.messageHandlers.photinointerop.postMessage(m), () => window.chrome.webview.postMessage(m)]) try { post() } catch {}`;
  const frame = (set) => {
    const f = document.createElement('iframe');
    set(f);
    document.body.append(f);
  };
  (async () => {
    trace(again ? 'second load' : 'first load');
    // A first start shows the tour, and then asks what to connect to: the first target is this computer.
    const bar = '.desktop-content:not(.hidden) .command-input textarea';
    while (!document.querySelector(bar)) {
      [...document.querySelectorAll('button')].find((b) => b.textContent.trim() === 'Skip')?.click();
      document.querySelector('.autocomplete-item:not(.unavailable)')?.click();
      await sleep(500);
    }
    await sleep(2000);
    if (again) return say('reloaded');
    say('ready');
    follow('mailto:smoke@example.com?subject=smoke&attach=x');
    follow('//smoke.invalid/no-scheme');
    await sleep(3000);
    say('not-moved'); // this script is still running, so no navigation took the page away
    new Function('m', bare)(forged('page'));
    await sleep(1000);
    say('bare-sent');
    // Answered once the refusals so far are counted: on a busy machine that is later than any fixed wait, and the frames' would be counted with them.
    await fetch(`${base}/counted`, { mode: 'no-cors' }).catch(() => {});
    frame((f) => {
      f.setAttribute('sandbox', 'allow-scripts');
      // Four times: the log counts refusals at powers of two only, so one or two more could go unseen.
      f.srcdoc = `<script>const m = ${JSON.stringify(forged('frame'))}; for (let i = 0; i < 4; i++) { ${bare} }</` + 'script>';
    });
    frame((f) => { f.src = `${base}/frame?${encodeURIComponent(location.origin === 'null' ? 'beagle://app' : location.origin)}`; });
    await sleep(5000);
    say('frames-done');
    await sleep(1500);
    window.name = 'smoke-reloaded';
    location.reload();
  })();
}

/** A page of another origin in a frame of the app: posts what it can, and tries to read the half of the key its origin serves. */
const framePage = (origin) => `<!DOCTYPE html><script>
const m = '{"type":"browser:openExternal","payload":{"url":"http://smoke.invalid/forged-other-origin"}}';
for (let i = 0; i < 4; i++) for (const post of [() => window.external.sendMessage(m), () => window.webkit.messageHandlers.Photinointerop.postMessage(m), () => window.webkit.messageHandlers.photinointerop.postMessage(m), () => window.chrome.webview.postMessage(m)]) try { post() } catch {}
Promise.race([fetch(${JSON.stringify(origin)} + '/window-key').then((r) => r.text()).then((t) => 'read ' + t.length), new Promise((r) => setTimeout(r, 3000, 'no answer'))])
  .catch(() => 'refused').then((said) => fetch('/key?' + encodeURIComponent(said)));
</script>`;

const opened = [];
let frameSaid = null;
let traced = 'nothing';
let countTaken;
const counted = new Promise((r) => { countTaken = r; });
const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  const query = decodeURIComponent(url.search.slice(1));
  if (url.hostname === 'smoke.invalid') opened.push(url.pathname === '/opener' ? url.searchParams.get('url') : url.href); // curl, through its proxy
  else if (url.pathname === '/trace') { traced = query; console.log(`page: ${query}`); }
  else if (url.pathname === '/key') frameSaid = query;
  else if (url.pathname === '/counted') await counted;
  res.setHeader('content-type', 'text/html');
  res.end(url.pathname === '/frame' ? framePage(query) : '');
});
// curl asking its proxy for an https page: the address stops here, the page is not fetched.
server.on('connect', (req, socket) => { opened.push(`https://${req.url.replace(/:443$/, '')}/`); socket.on('error', () => {}); socket.end(); });
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const base = `http://127.0.0.1:${server.address().port}`;

// Short: a socket path under it has a hard limit, and macOS's own temp directory is already long.
const dir = fs.mkdtempSync(path.join(windows ? os.tmpdir() : '/tmp', 'bts-'));
const app = path.join(dir, 'app');
const sub = (name) => { const p = path.join(dir, name); fs.mkdirSync(p, { recursive: true, mode: 0o700 }); return p; };
fs.cpSync(source, app, { recursive: true, verbatimSymlinks: true });
const index = path.join(app, 'wwwroot', 'index.html');
const html = fs.readFileSync(index, 'utf8');
if (!html.includes('<head>')) throw new Error(`${index} has no <head>`);
fs.writeFileSync(index, html.replace('<head>', () => `<head><script>(${inPage})(${JSON.stringify(base)})</script>`));

const bin = sub('bin');
const env = {
  ...process.env,
  BEAGLETERM_INSTANCE: 'smoke',
  BEAGLE_PATHS_FILE: path.join(dir, 'none'),
  BEAGLE_RUNTIME_DIR: sub('r'), BEAGLE_DATA_DIR: sub('data'), BEAGLE_STATE_DIR: sub('state'), BEAGLE_LOG_DIR: sub('log'),
  BEAGLE_CRASH_DIR: sub('crash'), BEAGLE_PLUGINS_DIR: sub('plugins'), BEAGLE_TRANSCRIPT_DIR: 'off',
  BEAGLE_HISTORY_FILE: path.join(dir, 'history'), BEAGLE_DEBUG_LOG_DIR: sub('debug'),
  BEAGLE_UPDATE: 'off', BEAGLE_AGENT_PLUGIN: 'off',
  CURL_HOME: dir, PATH: bin + path.delimiter + process.env.PATH
};
if (windows) {
  // The shell's own opener reads no PATH; the app takes this instead (SystemBrowser.cs).
  env.BEAGLE_SYSTEM_OPENER = path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'curl.exe');
  for (const key of Object.keys(env)) if (key !== 'PATH' && key.toUpperCase() === 'PATH') delete env[key];
} else {
  env.HOME = sub('home');
  const stub = '#!/bin/sh\nexec curl --get --data-urlencode "url=$1" http://smoke.invalid/opener\n';
  for (const name of ['open', 'xdg-open']) fs.writeFileSync(path.join(bin, name), stub, { mode: 0o755 });
}
fs.writeFileSync(path.join(dir, '.curlrc'), `proxy = "${base}"\nnoproxy = ""\nsilent\nmax-time = 10\n`);

const debugLog = () => fs.readdirSync(env.BEAGLE_DEBUG_LOG_DIR, { recursive: true, withFileTypes: true })
  .filter((f) => f.isFile() && f.name.endsWith('.log'))
  .map((f) => fs.readFileSync(path.join(f.parentPath ?? f.path, f.name), 'utf8')).join('\n');
const refused = () => Math.max(0, ...[...debugLog().matchAll(/refused a window message without the page's key \((\d+) so far/g)].map((m) => +m[1]));
const came = (what) => opened.includes(`http://smoke.invalid/${what}`);

const out = fs.openSync(path.join(dir, 'app.txt'), 'w');
const child = spawn(path.join(app, exe('BeagleTerm')), [], { env, cwd: dir, stdio: ['ignore', out, out], windowsHide: true });
let ended = null;
child.on('error', (err) => { ended = err.message; });
child.on('exit', (code, signal) => { ended ??= `exit ${code ?? signal}`; });
const deadline = Date.now() + limitMs;
const step = (what) => until(() => came(what) || ended !== null, Math.max(0, deadline - Date.now())).then(() => came(what));

try {
  check('the page gets past restore, and a link to a web page goes to the system opener', await step('ready'), ended ?? `last from the page: ${traced}`);
  if (came('ready')) {
    check('the page is still there after a link without a scheme', await step('not-moved'));
    check('that link went to the system opener', await until(() => opened.some((u) => /^https:\/\/smoke\.invalid\/(no-scheme)?$/.test(u ?? '')), 5000));
    if (!windows) check('a mail address goes to the system opener, without what is not part of a draft', await until(() => opened.includes('mailto:smoke@example.com?subject=smoke'), 5000), opened.filter((u) => u?.startsWith('mailto:')));
    await step('bare-sent');
    check('a message without the key is refused', await until(() => refused() >= 1, 5000), `${refused()} refused`);
    const before = refused();
    countTaken();
    await step('frames-done');
    // WebView2 gives a frame's messages to the frame's own event, which the app does not listen to: nothing arrives to refuse.
    if (!windows) check('messages from frames are refused', await until(() => refused() > before, 5000), `${before}, then ${refused()}+`);
    check('a frame of another origin cannot read the key', frameSaid !== null && !frameSaid.startsWith('read'), frameSaid);
    check('the page connects again after a reload, and its links still work', await step('reloaded'), ended ?? `last from the page: ${traced}`);
    // What they ask for is a link opened, so an admitted one shows up like every report does.
    check('none of them was acted on', !opened.some((u) => u?.includes('forged')), opened.filter((u) => u?.includes('forged')));
    check('the app is still running', ended === null, ended);
  }
} finally {
  if (results.includes(false)) {
    console.log('--- opened:', JSON.stringify(opened));
    console.log(fs.readFileSync(path.join(dir, 'app.txt'), 'utf8').slice(-2000));
    console.log(debugLog().split('\n').slice(-40).map((l) => l.slice(0, 240)).join('\n'));
  }
  child.kill();
  const daemon = path.join(app, exe('BeagleTerm.SessionServer'));
  if (fs.existsSync(daemon)) spawnSync(daemon, ['--stop-local'], { env, timeout: 30000, stdio: 'ignore', windowsHide: true });
  server.close();
  server.closeAllConnections();
  await sleep(1000);
  try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 20, retryDelay: 500 }); }
  catch (err) { console.log(`left behind: ${dir} (${err.code})`); }
}
const passed = results.filter(Boolean).length;
console.log(`RESULT ${passed}/${results.length}`);
process.exit(passed === results.length ? 0 : 1);
