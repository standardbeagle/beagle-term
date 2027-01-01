// A packaged BeagleTerm with a script of ours in its page: a copy of the package, in directories and an instance of its own,
// so nothing of the user's is read or written. What is started is stopped and its directory removed.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync } from 'node:child_process';

export const windows = process.platform === 'win32';
export const exe = (name) => (windows ? `${name}.exe` : name);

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
    async stop() {
      child.kill();
      const daemon = path.join(app, exe('BeagleTerm.SessionServer'));
      if (fs.existsSync(daemon)) spawnSync(daemon, ['--stop-local'], { env, timeout: 30000, stdio: 'ignore', windowsHide: true });
      await new Promise((r) => setTimeout(r, 1000));
      try { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 20, retryDelay: 500 }); }
      catch (err) { console.log(`left behind: ${dir} (${err.code})`); }
    }
  };
}
