import { execFileSync } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { e2eTmpdir } from './temp';

/**
 * bctl built from this checkout, for a terminal of the test to run. Never the daemon's tmux shim under another
 * name: only a Windows Debug build puts that beside the dev daemon, so on Linux `Get-Command tmux` is the
 * machine's own tmux.
 */
export function buildBctl(token: string): string {
  const bctl = join(mkdtempSync(join(e2eTmpdir(), `beagle-bctl-${token}-`)), process.platform === 'win32' ? 'bctl.exe' : 'bctl');
  execFileSync('go', ['build', '-o', bctl, '.'], { cwd: resolve(__dirname, '../../../tools/bctl'), timeout: 180_000, stdio: 'pipe' });
  return bctl;
}
