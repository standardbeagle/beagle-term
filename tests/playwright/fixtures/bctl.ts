import { execFileSync } from 'node:child_process';
import { resolve } from 'node:path';
import { testTempDir } from './temp';

let built: string | undefined;

/**
 * bctl built from this checkout, for a terminal of the test to run: once per worker, removed when the worker ends.
 * Never the daemon's tmux shim under another name: only a Windows Debug build puts that beside the dev daemon, so on
 * Linux `Get-Command tmux` is the machine's own tmux.
 */
export function buildBctl(): string {
  if (built) return built;
  const dir = testTempDir('bctl');
  process.once('exit', () => dir.dispose());
  const bctl = dir.file(process.platform === 'win32' ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
  return (built = bctl);
}
