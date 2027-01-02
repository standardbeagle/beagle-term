// A packaged BeagleTerm with a script of ours in its page: a copy of the package, in directories and an instance of its own,
// so nothing of the user's is read or written. What is started is closed in order, and its directory removed: a window ended
// hard takes the connection away from a web process that is still working, and that process then crashed now and then.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';

export const windows = process.platform === 'win32';
export const exe = (name) => (windows ? `${name}.exe` : name);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

/** The processes that draw a window's page. On macOS the system starts them, not the app, so they are not found there. */
const webProcessName = windows ? /^msedgewebview2\.exe$/i : /^WebKit\w+Process$/;

/** Every running process, where `started` tells two with the same id apart; none on macOS. */
function processes() {
  if (windows) {
    const query = 'Get-CimInstance Win32_Process | ForEach-Object { "$($_.ProcessId) $($_.ParentProcessId) $($_.CreationDate.Ticks) $($_.Name)" }';
    const r = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', query], { encoding: 'utf8', timeout: 30000, windowsHide: true });
    if (r.status !== 0) throw new Error(`no list of processes: ${r.error?.message ?? r.stderr}`);
    return r.stdout.split(/\r?\n/).map((l) => /^(\d+) (\d+) (\d*) (.+)$/.exec(l)).filter(Boolean)
      .map(([, pid, parent, started, name]) => ({ pid: +pid, parent: +parent, started, name }));
  }
  if (process.platform !== 'linux') return [];
  return fs.readdirSync('/proc').filter((f) => /^\d+$/.test(f)).flatMap((pid) => {
    try {
      const stat = fs.readFileSync(`/proc/${pid}/stat`, 'utf8');
      const [state, parent, ...rest] = stat.slice(stat.lastIndexOf(')') + 2).split(' ');
      if (state === 'Z') return []; // it has ended; nobody has asked how yet
      const name = path.basename(fs.readFileSync(`/proc/${pid}/cmdline`, 'utf8').split('\0')[0]);
      return [{ pid: +pid, parent: +parent, started: rest[17], name }];
    } catch { return []; } // ended while listed
  });
}

/**
 * Linux says so while a crashed process's memory is written down, which takes seconds; elsewhere a crash is not seen. A
 * "corrupted double-linked list" here, now and then on a busy machine, is WebKitGTK's own: its GPU painting threads end while
 * the process is in exit() (https://bugs.webkit.org/show_bug.cgi?id=303336). The app ends that process before it gets there
 * (WebKitPageProcess), so here it is a fault.
 */
function isCrashing(pid) {
  try { return /^CoreDumping:\s*1/m.test(fs.readFileSync(`/proc/${pid}/status`, 'utf8')); } catch { return false; }
}

/** The web processes below the process `root`. */
function webProcessesOf(root) {
  const all = processes();
  const below = (pid) => all.filter((p) => p.parent === pid && p.pid !== pid).flatMap((p) => [p, ...below(p.pid)]);
  return below(root).filter((p) => webProcessName.test(p.name));
}

/**
 * @param {string} source the package: the directory with the BeagleTerm executable
 * @param {string} instance the name of its instance
 * @param {string} script runs first in the window's page; plain text, so it may name nothing outside itself
 * @param {(at: { dir: string, bin: string, env: NodeJS.ProcessEnv }) => void} [prepare] before the start; `bin` is first on PATH
 */
export function startPackagedWindow(source, instance, script, prepare) {
  // Short: a socket path under it has a hard limit, and macOS's own temp directory is already long.
  const dir = fs.mkdtempSync(path.join(windows ? os.tmpdir() : '/tmp', 'bts-'));
  const app = path.join(dir, 'app');
  const sub = (name) => { const p = path.join(dir, name); fs.mkdirSync(p, { recursive: true, mode: 0o700 }); return p; };
  fs.cpSync(source, app, { recursive: true, verbatimSymlinks: true });
  const index = path.join(app, 'wwwroot', 'index.html');
  const html = fs.readFileSync(index, 'utf8');
  if (!html.includes('<head>')) throw new Error(`${index} has no <head>`);
  fs.writeFileSync(index, html.replace('<head>', () => `<head><script>${script}</script>`));

  const bin = sub('bin');
  const env = {
    ...process.env,
    BEAGLETERM_INSTANCE: instance,
    BEAGLE_PATHS_FILE: path.join(dir, 'none'),
    BEAGLE_RUNTIME_DIR: sub('r'), BEAGLE_DATA_DIR: sub('data'), BEAGLE_STATE_DIR: sub('state'), BEAGLE_LOG_DIR: sub('log'),
    BEAGLE_CRASH_DIR: sub('crash'), BEAGLE_PLUGINS_DIR: sub('plugins'), BEAGLE_TRANSCRIPT_DIR: 'off',
    BEAGLE_HISTORY_FILE: path.join(dir, 'history'), BEAGLE_DEBUG_LOG_DIR: sub('debug'),
    BEAGLE_UPDATE: 'off', BEAGLE_AGENT_PLUGIN: 'off',
    PATH: bin + path.delimiter + process.env.PATH
  };
  if (windows) {
    for (const key of Object.keys(env)) if (key !== 'PATH' && key.toUpperCase() === 'PATH') delete env[key];
  } else {
    env.HOME = sub('home');
  }
  prepare?.({ dir, bin, env });

  const printed = path.join(dir, 'app.txt');
  const out = fs.openSync(printed, 'w');
  const child = spawn(path.join(app, exe('BeagleTerm')), [], { env, cwd: dir, stdio: ['ignore', out, out], windowsHide: true });
  let ended = null;
  child.on('error', (err) => { ended = err.message; });
  child.on('exit', (code, signal) => { ended ??= `exit ${code ?? signal}`; });

  return {
    dir,
    /** Why the app is gone; null while it runs. */
    get ended() { return ended; },
    printed: () => fs.readFileSync(printed, 'utf8'),
    debugLog: () => fs.readdirSync(env.BEAGLE_DEBUG_LOG_DIR, { recursive: true, withFileTypes: true })
      .filter((f) => f.isFile() && f.name.endsWith('.log'))
      .map((f) => fs.readFileSync(path.join(f.parentPath ?? f.path, f.name), 'utf8')).join('\n'),
    /**
     * Closes the window in order, waits up to `within` ms for it and its web processes to end, ends what is left, and logs all
     * of that with what they wrote. A web process that crashes at the end is noticed where the system writes core dumps.
     * @returns {Promise<string | null>} what was not in order: a failure of the test
     */
    async stop(within = 20000) {
      const at = new Date();
      const wrong = [];
      let web = [];
      const crashed = new Set();
      if (ended !== null) wrong.push(`the app had ended before: ${ended}`);
      else {
        try {
          web = webProcessesOf(child.pid);
          if (windows) spawnSync(path.join(app, exe('BeagleTerm')), ['--exit'], { env, timeout: within, stdio: 'ignore', windowsHide: true });
          else child.kill('SIGTERM');
          const left = () => { const now = processes(); return web.filter((p) => now.some((n) => n.pid === p.pid && n.started === p.started)); };
          let outlived = left();
          for (const end = at.getTime() + within; (ended === null || outlived.length) && Date.now() < end; outlived = left()) {
            for (const p of outlived) if (isCrashing(p.pid)) crashed.add(`${p.name} ${p.pid}`);
            await sleep(50);
          }
          if (ended === null) wrong.push(`the window did not close within ${within} ms`);
          else if (ended !== 'exit 0') wrong.push(`the app did not close in order: ${ended}`);
          if (crashed.size) wrong.push(`web process crashed at the end: ${[...crashed].join(', ')}`);
          if (outlived.length) wrong.push(`web process outlived the window: ${outlived.map((p) => `${p.name} ${p.pid}`).join(', ')}`);
          for (const p of outlived) try { process.kill(p.pid, 'SIGKILL'); } catch { /* it has gone by now */ }
        } catch (err) { wrong.push(`its end could not be followed: ${err.message}`); }
        if (ended === null) child.kill('SIGKILL');
      }
      // The ids and the directory are what a crash record of the system names (coredumpctl).
      console.log(`${path.basename(process.argv[1])} ended its window at ${at.toISOString()}: app ${child.pid}, web processes ${web.map((p) => p.pid).join(' ') || 'not known'}, in ${dir}; `
        + (wrong.join('; ') || `all gone after ${Date.now() - at.getTime()} ms`));
      console.log(`--- what the app and its web processes wrote:\n${fs.readFileSync(printed, 'utf8').slice(-4000)}\n---`);
      const daemon = path.join(app, exe('BeagleTerm.SessionServer'));
      if (fs.existsSync(daemon)) spawnSync(daemon, ['--stop-local'], { env, timeout: 30000, stdio: 'ignore', windowsHide: true });
      await sleep(1000);
      try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 20, retryDelay: 500 }); }
      catch (err) { console.log(`left behind: ${dir} (${err.code})`); }
      return wrong.join('; ') || null;
    }
  };
}
