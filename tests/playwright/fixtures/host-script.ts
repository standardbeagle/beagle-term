import { execFileSync } from 'node:child_process';

/**
 * Runs a POSIX script on a test host with the script on STDIN, so no shell on the way reads it.
 *
 * As an argument (`execSync('wsl -d X -- sh -c "…"')`) a script passes through cmd.exe, which ends the
 * command at an `&&` it takes to be outside quotes (it does not know `\"`), and through the distro's
 * default shell, which `wsl --` starts and which expands `$L` and `$(…)` before `sh` sees them. Only a
 * script with no `"` and no `$` survives both.
 *
 * Throws, with what the host said, when the script fails: a fixture that could not be made is not a
 * fault of the app under test. Commands in the script must not read stdin (they would eat the rest of it).
 */
function runScript(file: string, args: string[], script: string): string {
  try {
    return execFileSync(file, args, {
      input: `set -e\n${script}\n`, encoding: 'utf8', stdio: 'pipe', timeout: 60_000, windowsHide: true
    }).trim();
  } catch (err) {
    const said = String((err as { stderr?: unknown }).stderr ?? '').trim();
    throw new Error(`host script failed (${file} ${args.join(' ')}): ${said || (err as Error).message}\n${script}`);
  }
}

/** `text` as one word of a POSIX script, whatever it holds. */
export function shellWord(text: string): string {
  return `'${text.replace(/'/g, `'\\''`)}'`;
}

/** Runs `script` in a WSL distro. */
export function wslScript(distro: string, script: string): string {
  return runScript('wsl.exe', ['-d', distro, '--', 'sh', '-s'], script);
}

/** Runs `script` in a fixture container as `user`; on Windows docker is the default WSL distro's. */
export function containerScript(container: string, user: string, script: string): string {
  const docker = ['exec', '-i', '-u', user, container, 'sh', '-s'];
  return process.platform === 'win32'
    ? runScript('wsl.exe', ['docker', ...docker], script)
    : runScript('docker', docker, script);
}

/** Runs `script` on this computer. */
export function localScript(script: string): string {
  return runScript('sh', ['-s'], script);
}
