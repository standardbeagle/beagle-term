import { existsSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { test } from '@playwright/test';

/** Where setup.sh installed the programs: the same directory it writes to. */
export const PROGRAMS_DIR = process.env.BEAGLE_CLI_APPS_DIR
  ? resolve(process.env.BEAGLE_CLI_APPS_DIR)
  : resolve(__dirname, '.programs');

/** A Neovim plugin's directory. */
export const pluginDir = (plugin: string): string => join(PROGRAMS_DIR, 'apps', plugin);

/** Why `command` cannot run here, or null. `from` is the setup.sh name that brings it, when that is another one. */
function whyMissing(command: string, from: string): string | null {
  if (process.platform !== 'linux') return 'the cli-apps suite runs on Linux only';
  if (existsSync(join(PROGRAMS_DIR, 'bin', command)) || existsSync(pluginDir(command))) return null;
  const failed = join(PROGRAMS_DIR, 'failed', `${from}.txt`);
  const why = existsSync(failed) ? readFileSync(failed, 'utf8').trim() : 'not installed';
  return `${command}: ${why} (cli-apps/setup.sh ${from})`;
}

/** Skips the test, saying why, unless every command it needs is installed. `mpv:media` = mpv, which `setup.sh media` brings. */
export function needs(...commands: string[]): void {
  const missing = commands
    .map((c) => c.split(':'))
    .map(([command, from]) => whyMissing(command, from ?? command))
    .filter((why): why is string => why !== null);
  test.skip(missing.length > 0, missing.join('; '));
}
