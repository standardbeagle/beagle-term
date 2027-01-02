#!/usr/bin/env node
// Starts a packaged BeagleTerm and checks the clipboard in its own window, with real keys and clicks.
//
//   xvfb-run -a node scripts/window-clipboard.mjs <app-dir>     # Linux: needs xdotool
//   node scripts/window-clipboard.mjs <app-dir>                 # Windows: from a service or ssh session, so that no window shows
//
// Checks, each a failure if it does not hold:
//   1. paste works in the command bar, a terminal and a chat: by key, and on Linux by middle click and the web view's menu
//   2. copy by script works in the window after a key, and on Linux a program's own copy long after the last one
//   3. only the window's own page reads the clipboard by script: a framed page of another origin gets nothing on a click,
//      and has its own copy and Ctrl+V
//   4. the window closes in order while a terminal prints, and no web process outlives it or crashes
//
// On Linux it must not reach a desktop: it refuses to start unless it has the X display of xvfb-run and no Wayland one.
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { exe, startPackagedWindow, windows } from './packaged-window.mjs';

const source = process.argv[2] && path.resolve(process.argv[2]);
if (!source || !fs.existsSync(path.join(source, exe('BeagleTerm')))) {
  console.error('usage: node scripts/window-clipboard.mjs <app-dir>   (<app-dir> holds the BeagleTerm executable)');
  process.exit(2);
}
if (!windows && !process.env.XAUTHORITY?.includes('xvfb-run')) {
  console.error('Start it with xvfb-run: it types and clicks.');
  process.exit(2);
}

const results = [];
const began = Date.now();
const check = (name, ok, detail) => {
  results.push(!!ok);
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} (${Math.round((Date.now() - began) / 1000)} s)${ok ? '' : ` :: ${JSON.stringify(detail)?.slice(0, 300)}`}`);
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ---- the page does what it is told: it asks for the next step, runs it and says what came of it -------------------------
/** In the window's page. Plain text in index.html: it names nothing outside itself. */
function inPage(base) {
  if (window.top !== window) return;
  const Fn = (async () => {}).constructor;
  (async () => {
    for (let said = null; ;) {
      try {
        const step = await (await fetch(`${base}/next`, { method: 'POST', body: JSON.stringify(said) })).json();
        said = { id: step.id };
        try { said.value = (await new Fn(step.code)()) ?? null; } catch (err) { said.error = String(err); }
      } catch { await new Promise((r) => setTimeout(r, 300)); }
    }
  })();
}
const steps = [];
const waiting = new Map();
let pageAsks = null;
let stepId = 0;
const inFrame = {};
const hand = () => {
  if (!pageAsks || !steps.length) return;
  pageAsks.end(JSON.stringify(steps.shift()));
  pageAsks = null;
};
/** Runs `code` in the window's page. */
const page = (code, ms = 20_000) => new Promise((resolve, reject) => {
  const id = ++stepId;
  const timer = setTimeout(() => { waiting.delete(id); reject(new Error(`no answer from the page: ${code.slice(0, 80)}`)); }, ms);
  waiting.set(id, (said) => { clearTimeout(timer); said.error ? reject(new Error(said.error)) : resolve(said.value); });
  steps.push({ id, code });
  hand();
});
const until = async (code, ms = 15_000) => {
  for (const end = Date.now() + ms; ; await sleep(200)) {
    const value = await page(code);
    if (value || Date.now() > end) return value;
  }
};

/** Another origin: a button that reads each way a page can, one that copies, and a field. */
const framed = `<!doctype html><body style="margin:0"><button id="read" style="position:absolute;left:0;top:0;width:100px;height:40px">read</button>
<button id="copy" style="position:absolute;left:0;top:50px;width:100px;height:40px">copy</button>
<textarea id="field" style="position:absolute;left:0;top:100px;width:100px;height:40px"></textarea><script>
const say = (what, said) => fetch('/frame-said?' + encodeURIComponent(JSON.stringify([what, said])));
read.onclick = async () => {
  field.value = ''; field.focus(); document.execCommand('paste');
  say('by command', field.value); field.value = '';
  say('by script', await Promise.race([navigator.clipboard.readText().then((t) => 'read: ' + t, (e) => e.name), new Promise((r) => setTimeout(r, 4000, 'no answer'))]));
};
copy.onclick = () => navigator.clipboard.writeText('copied in the frame').then(() => say('copy', 'ok'), (e) => say('copy', e.name));
field.addEventListener('input', () => say('field', field.value));
say('there', true);
</script>`;
const server = http.createServer((req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  res.setHeader('access-control-allow-origin', '*');
  if (url.pathname === '/next') {
    let body = '';
    req.on('data', (d) => { body += d; }).on('end', () => {
      const said = JSON.parse(body);
      if (said) { waiting.get(said.id)?.(said); waiting.delete(said.id); }
      pageAsks = res;
      hand();
    });
    return;
  }
  if (url.pathname === '/frame-said') {
    const [what, said] = JSON.parse(decodeURIComponent(url.search.slice(1)));
    inFrame[what] = said;
  }
  res.setHeader('content-type', 'text/html');
  res.end(url.pathname === '/framed' ? framed : '');
});
await new Promise((r) => server.listen(0, '127.0.0.1', r));
const base = `http://127.0.0.1:${server.address().port}`;
const frameSays = async (what, ms = 8000) => {
  for (const end = Date.now() + ms; inFrame[what] === undefined && Date.now() < end;) await sleep(100);
  return inFrame[what];
};

const debugPort = 20_000 + (process.pid % 20_000);
const app = startPackagedWindow(source, 'clip', `(${inPage})(${JSON.stringify(base)})`, ({ bin, env }) => {
  if (windows) { env.WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = `--remote-debugging-port=${debugPort}`; return; }
  // Only the virtual display: GTK would take a Wayland one first, and that can be somebody's desktop.
  env.GDK_BACKEND = 'x11';
  env.XDG_RUNTIME_DIR = env.BEAGLE_RUNTIME_DIR;
  delete env.WAYLAND_DISPLAY;
  const claude = path.resolve(import.meta.dirname, '../tests/playwright/fixtures/mock-claude.js');
  fs.writeFileSync(path.join(bin, 'claude'), `#!/bin/sh\nexec '${process.execPath}' '${claude}' "$@"\n`, { mode: 0o755 });
});

// ---- real input ----------------------------------------------------------------------------------------------------------
/** Linux: the X server's own keys and mouse. */
function xdotool() {
  const run = (...a) => {
    const r = spawnSync('xdotool', a.map(String), { encoding: 'utf8' });
    if (r.error) throw r.error;
    return r.stdout.trim();
  };
  let win;
  return {
    async start() {
      const size = (id) => { const m = /Geometry: (\d+)x(\d+)/.exec(run('getwindowgeometry', id)); return m ? m[1] * m[2] : 0; };
      win = run('search', '--onlyvisible', '--name', '.').split('\n').filter(Boolean).sort((a, b) => size(b) - size(a))[0];
      if (!win) throw new Error('the window is not on the display');
      run('windowfocus', win);
    },
    async click(x, y, button = 1) { run('mousemove', '--window', win, Math.round(x), Math.round(y)); await sleep(150); run('click', button); },
    async key(k) { run('key', k); },
    async type(text) { run('type', '--delay', 20, text); }
  };
}
/** Windows: the browser's own input, over its debugging port. */
function devtools() {
  let ws;
  let id = 0;
  const open = new Map();
  const send = (method, params) => new Promise((resolve, reject) => {
    open.set(++id, (m) => (m.error ? reject(new Error(`${method}: ${m.error.message}`)) : resolve(m.result)));
    ws.send(JSON.stringify({ id, method, params }));
  });
  const keys = {
    'ctrl+v': ['v', 'KeyV', 86, 2, ['paste']], 'ctrl+a': ['a', 'KeyA', 65, 2, ['selectAll']], 'ctrl+c': ['c', 'KeyC', 67, 2, ['copy']],
    'ctrl+d': ['d', 'KeyD', 68, 2], Return: ['Enter', 'Enter', 13, 0, [], '\r'], Delete: ['Delete', 'Delete', 46, 0, ['deleteForward']]
  };
  return {
    async start() {
      const pages = await (await fetch(`http://127.0.0.1:${debugPort}/json/list`)).json();
      const top = pages.find((p) => p.type === 'page');
      ws = new WebSocket(top.webSocketDebuggerUrl);
      await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = () => reject(new Error('no debugging socket')); });
      ws.onmessage = (e) => { const m = JSON.parse(e.data); open.get(m.id)?.(m); open.delete(m.id); };
      await send('Emulation.setFocusEmulationEnabled', { enabled: true });
    },
    async click(x, y) {
      await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x, y });
      await sleep(150);
      for (const type of ['mousePressed', 'mouseReleased']) await send('Input.dispatchMouseEvent', { type, x, y, button: 'left', clickCount: 1 });
    },
    async key(k) {
      const [key, code, windowsVirtualKeyCode, modifiers, commands = [], text] = keys[k];
      await send('Input.dispatchKeyEvent', { type: text ? 'keyDown' : 'rawKeyDown', key, code, windowsVirtualKeyCode, modifiers, commands, text });
      await send('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode, modifiers });
    },
    async type(text) { await send('Input.insertText', { text }); }
  };
}
const user = windows ? devtools() : xdotool();

const BAR = '.desktop-content:not(.hidden) .command-input textarea';
const CHAT = '.desktop-content:not(.hidden) .ai-chat textarea';
const TERMINAL = '.desktop-content:not(.hidden) .xterm-screen';
/** A point of the element that nothing covers: a fresh terminal shows one line of its height, and a block's header may lie over its top. */
const at = (selector) => page(`const box = document.querySelector(${JSON.stringify(selector)}); const r = box.getBoundingClientRect();
  const x = r.left + Math.min(r.width / 2, 120), top = r.top + Math.min(r.height / 2, 10);
  for (let y = top; y < r.bottom; y += 6) { const over = document.elementFromPoint(x, y); if (over && (box.closest('.xterm') ?? box).contains(over)) return [x, y]; }
  return [x, top];`);
const press = async (selector, button) => user.click(...(await at(selector)), button);
/** Presses in a field until it has the focus: what was opened a moment ago may still move. */
async function enter(selector) {
  const inIt = `const box = document.querySelector(${JSON.stringify(selector)}); return (box?.closest('.xterm') ?? box)?.contains(document.activeElement)`;
  for (let tries = 0; tries < 8; tries++) {
    await press(selector);
    if (await until(inIt, 800)) return;
  }
  const [x, y] = await at(selector);
  throw new Error(`no focus in ${selector}: at ${x},${y} is ${await page(`const e = document.elementFromPoint(${x}, ${y}); return e?.outerHTML.slice(0, 200)`)}`);
}
const value = (selector) => `return document.querySelector(${JSON.stringify(selector)})?.value`;
const holds = (selector, text) => until(`return document.querySelector(${JSON.stringify(selector)})?.value.trim() === ${JSON.stringify(text)}`, 5000);

/** Puts `text` on the clipboard as a user does, in a field of the window's own page; on Linux it is the selection too. */
async function copy(text) {
  await page(`let t = document.getElementById('clip-source');
    if (!t) { t = document.createElement('textarea'); t.id = 'clip-source'; t.style = 'position:fixed;left:0;top:0;width:200px;height:40px;z-index:2147483647'; document.body.append(t); }
    t.hidden = false; t.value = ${JSON.stringify(text)};`);
  await press('#clip-source');
  await user.key('ctrl+a');
  await sleep(150);
  await user.key('ctrl+c');
  await sleep(300);
}
const putAway = () => page(`document.getElementById('clip-source').hidden = true;`);

/** Every way to paste into the field at `selector`. */
async function pastes(what, selector) {
  const empty = async () => { await enter(selector); await user.key('ctrl+a'); await user.key('Delete'); await sleep(150); };
  await copy(`${what} by key`);
  await putAway();
  await empty();
  await user.key('ctrl+v');
  check(`${what}: paste by key`, await holds(selector, `${what} by key`), await page(value(selector)));
  await empty();
  if (windows) return;

  await copy(`${what} by middle click`); // stays on screen: the selection is pasted
  await press(selector, 2);
  check(`${what}: paste by middle click`, await holds(selector, `${what} by middle click`), await page(value(selector)));
  await putAway();
  await empty();

  await copy(`${what} by menu`);
  await putAway();
  await empty();
  await press(selector, 3);
  await sleep(700);
  await user.key('p'); // _Paste in the web view's menu
  const pasted = await holds(selector, `${what} by menu`);
  check(`${what}: paste from the menu`, pasted, await page(value(selector)));
  if (!pasted) await user.key('Escape');
  await empty();
}

/** What a program in the terminal wrote to this file of the run's directory; null while there is none. */
const inFile = (name) => { try { return fs.readFileSync(path.join(app.dir, name), 'utf8').trim(); } catch { return null; } };
const written = async (name, ok, ms) => {
  for (const end = Date.now() + ms; !ok(inFile(name)) && Date.now() < end;) await sleep(100);
  return inFile(name);
};
// The terminal's shell, in the run's own home, says when it reads. It works in the run's directory: a path on its screen is a
// link, and a click in the terminal would open it. `prints` prints once it is told to, until its terminal is gone.
if (!windows) fs.writeFileSync(path.join(app.dir, 'home', '.bashrc'), `cd '${app.dir}'
PS1='$ '
PROMPT_COMMAND='echo reads > shell'
prints() {
  while [ -d home ] && [ ! -e print ]; do sleep 0.2; done
  local n=0
  while seq $n $((n + 200)); do n=$((n + 200)); echo $n >> printed; sleep 0.02; done
}
`);

try {
  await page('return true', 120_000); // the first start of a web view can take long
  const ready = await until(`const bar = document.querySelector(${JSON.stringify(BAR)});
    if (!bar) (document.querySelector('.autocomplete-item:not(.unavailable)') ?? document.querySelector('.empty-connections[aria-expanded="false"]'))?.click();
    return !!bar && !bar.disabled;`, 120_000);
  check('the page gets past restore', ready, app.ended ?? '');
  await sleep(2000);
  await user.start();

  await pastes('the command bar', BAR);

  await user.key('ctrl+a');
  const wrote = await page(`return navigator.clipboard.writeText('by script').then(() => 'ok', (e) => e.name)`);
  check('the window copies by script after a key', wrote === 'ok', wrote);

  // ---- a framed page of another origin -------------------------------------------------------------------------------
  await copy('for the window only');
  await putAway();
  await page(`const f = document.createElement('iframe'); f.id = 'framed'; f.allow = 'clipboard-write'; f.src = ${JSON.stringify(`${base}/framed`)};
    f.style = 'position:fixed;left:0;top:0;width:200px;height:160px;z-index:2147483647;background:white'; document.body.append(f);`);
  await frameSays('there');
  await sleep(1000); // drawn, so that a click finds it
  await user.click(50, 20);
  const byScript = await frameSays('by script');
  check('a framed page reads nothing by script', inFrame['by command'] === '' && ['NotAllowedError', 'no answer'].includes(byScript), inFrame);
  await user.click(50, 120);
  await user.key('ctrl+v');
  check('a framed page has Ctrl+V', (await frameSays('field')) === 'for the window only', inFrame.field);
  await user.click(50, 70);
  check('a framed page copies', (await frameSays('copy')) === 'ok', inFrame.copy);
  await page(`document.getElementById('framed').remove()`);

  if (!windows) {
    // ---- a terminal: what its program got -------------------------------------------------------------------------------
    await enter(BAR);
    await user.type('bash');
    await user.key('Return');
    await until(`return !!document.querySelector(${JSON.stringify(TERMINAL)})`, 40_000);
    await written('shell', (said) => said !== null, 40_000);
    await sleep(1000);
    for (const [how, act] of [
      ['by key', async () => { await putAway(); await enter(TERMINAL); await user.key('ctrl+v'); }],
      ['by middle click', async () => { await press(TERMINAL, 2); }],
      ['from the menu', async () => { await putAway(); await enter(TERMINAL); await press(TERMINAL, 3); await sleep(700); await user.key('p'); }]
    ]) {
      const file = `got-${how.replaceAll(' ', '-')}`;
      await enter(TERMINAL);
      await user.type(`cat > ${file}`);
      await user.key('Return');
      await written(file, (said) => said !== null, 15_000);
      await copy(`a terminal ${how}`);
      await act();
      await sleep(800);
      await enter(TERMINAL);
      await user.key('Return');
      await user.key('ctrl+d');
      const got = await written(file, Boolean, 15_000) ?? 'no file';
      check(`a terminal: paste ${how}`, got === `a terminal ${how}`, got);
      await putAway();
    }
    await enter(TERMINAL);
    await user.type(`sleep 8; printf '\\033]52;c;%s\\a' ${Buffer.from('copied much later').toString('base64')}; echo yes > copied`);
    await user.key('Return');
    await written('copied', Boolean, 40_000);
    await sleep(2000);
    await enter(BAR);
    await user.key('ctrl+v');
    check('a program copies long after the last key', await holds(BAR, 'copied much later'), await page(value(BAR)));
    await user.key('ctrl+a');
    await user.key('Delete');
    // For the end: it prints when it is told to.
    await enter(TERMINAL);
    await user.type('prints');
    await user.key('Return');
    await sleep(1500);

    // ---- a chat ---------------------------------------------------------------------------------------------------------
    await enter(BAR);
    await user.type('/claude ');
    await user.key('Return');
    const chat = await until(`const box = document.querySelector(${JSON.stringify(CHAT)}); return !!box && !box.disabled`, 40_000);
    check('a chat opens', chat, await page(`return document.querySelector('.desktop-content:not(.hidden)').innerText.slice(-300)`));
    if (chat) { await sleep(1500); await pastes('a chat', CHAT); }

    // ---- the window closes while a program prints: its page is still painting ----------------------------------------------
    fs.writeFileSync(path.join(app.dir, 'print'), '');
    await sleep(3000);
    const before = inFile('printed')?.length ?? 0;
    await sleep(500);
    const after = inFile('printed')?.length ?? 0;
    check('a terminal prints as the window closes', after > before, `${before} then ${after}`);
  }
  check('the app is still running', app.ended === null, app.ended);
} catch (err) {
  check('the steps ran to their end', false, err.stack);
} finally {
  server.close();
  server.closeAllConnections();
  const wrong = await app.stop();
  check('the window closes in order, its web processes with it', wrong === null, wrong);
}
const passed = results.filter(Boolean).length;
console.log(`RESULT ${passed}/${results.length}`);
process.exit(passed === results.length ? 0 : 1);
