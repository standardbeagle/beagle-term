// The yardstick: Claude Code's own interface in a plain terminal (tmux, shown by ttyd in the recording browser).
import {execFileSync, spawn} from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';

export function startTerminal({root, bin, env, port}) {
  const socket = path.join(root, 'yardstick.sock');
  // Every tmux call gets this PATH: a new pane takes PATH from the client that asked for it, not from the server.
  const clean = {...env, PATH: `${bin}:${env.PATH}`};
  const tmux = (...a) => execFileSync('tmux', ['-S', socket, '-f', '/dev/null', ...a], {env: clean, encoding: 'utf8'});
  execFileSync('tmux', ['-S', socket, '-f', '/dev/null', 'new-session', '-d', '-s', 'work', '-x', '160', '-y', '45', 'bash --noprofile --norc'], {env: clean});
  tmux('set', '-g', 'status', 'off'); tmux('set', '-g', 'mouse', 'on'); tmux('set', '-g', 'history-limit', '50000');
  tmux('set', '-g', 'default-terminal', 'tmux-256color'); tmux('set', '-g', 'escape-time', '10'); tmux('set', '-g', 'window-size', 'latest');
  tmux('set', '-g', 'default-command', 'bash --noprofile --norc');
  const ttyd = spawn(env.SUMMIT_TTYD, ['-i', '127.0.0.1', '-p', String(port), '-W', '-m', '4', '-t', 'fontSize=15', '-t', 'rendererType=dom',
    'tmux', '-S', socket, 'attach', '-t', 'work'], {env: clean, stdio: 'ignore'});
  const screen = () => tmux('capture-pane', '-p', '-t', 'work');
  return {
    url: `http://127.0.0.1:${port}/`, screen, tmux, modeFile: env.SUMMIT_MODE_FILE, mockFile: env.SUMMIT_MOCK_FILE,
    async up() {
      for (let i = 0; i < 100; i++) {
        if (await new Promise((r) => http.get(`http://127.0.0.1:${port}/`, (x) => { x.resume(); r(true); }).on('error', () => r(false)))) return;
        await new Promise((r) => setTimeout(r, 100));
      }
      throw new Error('ttyd never came up');
    },
    fresh(cwd) { tmux('respawn-pane', '-k', '-t', 'work', '-c', cwd, 'bash --noprofile --norc'); tmux('clear-history', '-t', 'work'); },
    stop() { ttyd.kill(); try { tmux('kill-server'); } catch { /* gone */ } },
  };
}

export const PROMPT = /(Do you want|Would you like to proceed|Enter to select|Ready to submit|\[ Start \]|❯ 1\. )/;
export const BUSY = /esc to interrupt|\besc to stop\b/i;

export function terminalDriver(ev, term) {
  const {page} = ev;
  const d = {
    page, screen: term.screen,
    sleep: (ms) => page.waitForTimeout(ms),
    async press(key, times = 1) {
      for (let i = 0; i < times; i++) { await page.keyboard.press(key); await d.sleep(120); }
      ev.did('keys', `pressed ${key}${times > 1 ? ` ${times} times` : ''}`, times);
    },
    async type(text) { await page.keyboard.type(text, {delay: 8}); ev.did('typed', `typed: ${text}`, text.length); },
    async say(text) { await d.type(text); await d.sleep(400); await d.press('Enter'); },
    async open(cwd, args = '') {
      term.fresh(cwd);
      fs.rmSync(term.modeFile, {force: true});
      const expected = fs.existsSync(term.mockFile) ? 'mock' : 'real';
      await d.sleep(800);
      await page.locator('.xterm').click();
      await d.say(`claude${args ? ' ' + args : ''}`);
      await d.sleep(1500);
      const mode = fs.existsSync(term.modeFile) ? fs.readFileSync(term.modeFile, 'utf8').trim() : 'not started by the wrapper';
      if (mode !== expected) { term.fresh(cwd); throw new Error(`Claude Code: expected ${expected}, got ${mode}`); }
      await d.waitFor(/trust|❯|\? for shortcuts/i, 60_000);
      await d.sleep(1500);
      if (/trust/i.test(term.screen()) && /❯ 1\. |Yes/.test(term.screen())) {
        await ev.shot('trust-question');
        if (/❯ No, exit/.test(term.screen())) await d.press('ArrowDown');
        await d.press('Enter');
      }
      await d.sleep(2500);
      // Never type a task's text into a bare shell.
      if (term.tmux('display-message', '-p', '-t', 'work', '#{pane_current_command}').trim() === 'bash') {
        throw new Error(`Claude Code did not start:\n${term.screen().trim()}`);
      }
    },
    async waitFor(re, timeout = 60_000) {
      const end = Date.now() + timeout;
      while (Date.now() < end) { if (re.test(term.screen())) return true; await d.sleep(200); }
      ev.note(`the terminal did not show ${re} in ${timeout / 1000}s`);
      return false;
    },
    async settle({onPrompt, timeout = 240_000, quiet = 3000} = {}) {
      const end = Date.now() + timeout;
      let calm = Date.now(), n = 0, last = '';
      while (Date.now() < end) {
        const s = term.screen();
        if (!BUSY.test(s) && PROMPT.test(s)) {
          if (!onPrompt) throw new Error(`unexpected prompt:\n${s}`);
          await d.sleep(600);
          await onPrompt(term.screen(), ++n);
          await d.sleep(900);
          calm = Date.now();
        } else if (BUSY.test(s) || s !== last) calm = Date.now();
        else if (Date.now() - calm > quiet) { ev.note('the turn is over'); return n; }
        last = s;
        await d.sleep(200);
      }
      ev.note(`the turn was not over after ${timeout / 1000}s`);
      return n;
    },
  };
  return d;
}
