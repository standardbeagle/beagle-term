import { expect } from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { existsSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { join, sep } from 'node:path';
import { testTempDir } from './temp';

export interface OwnPrompt {
  /** For `bctl term split --template`. */
  template: string;
  /** The terminal's own configuration folder, where PowerShell looks for the user's profile. */
  profileFolder: string;
  /** What the terminal shows until {@link release}. */
  waiting: string;
  /** Before each start: PowerShell waits for {@link release} again. */
  hold(): void;
  /** The window shows the terminal: PowerShell may start. */
  release(): void;
  dispose(): void;
}

/**
 * An agent template that starts PowerShell the way a user's own prompt starts, profile and all, but with an empty profile
 * folder of its own: what BeagleTerm adds to such a prompt can be tested without waiting for whatever profile the account on
 * the runner has. A template because it is the one way to give a single terminal an environment. Linux and macOS only: there
 * PowerShell finds the user's profile through XDG_CONFIG_HOME.
 *
 * PowerShell starts only when the spec says so ({@link OwnPrompt.release}). As it starts it asks the terminal where the cursor
 * is, and a window that attaches a moment later is given the screen, which holds no question: it goes unanswered, PowerShell
 * waits ten seconds, and PowerShell 7.7 then has characters at its prompt that nobody typed. The launcher in between is
 * named pwsh and hands on what BeagleTerm gave it, so BeagleTerm treats it as the shell it becomes.
 *
 * Throws, before anything is started, when a profile would run all the same.
 */
export function ownPrompt(): OwnPrompt {
  // The run's own data folder, never the templates of the person whose machine this is.
  const data = process.env.BEAGLE_DATA_DIR?.trim();
  if (!data) throw new Error('BEAGLE_DATA_DIR is not set, so a template would land among the user\'s own: run the spec through tman e2e1');
  const config = testTempDir('pwsh-config');
  // Its own data folder too: PSReadLine reads the command history of whoever has the account, and adds to it.
  const history = testTempDir('pwsh-data');
  const launcher = testTempDir('pwsh-launcher');
  const go = join(launcher.path, 'go');
  const waiting = 'waiting for the window';
  const dispose = () => { config.dispose(); history.dispose(); launcher.dispose(); };
  const profileFolder = config.path;
  const emptyProfileFolder = () => profileFolder;
  const text = `command "${launcher.path}/pwsh" "-NoLogo"\nenv "XDG_CONFIG_HOME" "${emptyProfileFolder()}"\nenv "XDG_DATA_HOME" "${history.path}"\n`;

  const template = `own-prompt-${randomUUID().slice(0, 8)}`;
  const file = join(data, 'templates', `${template}.kdl`);
  try {
    expectNoProfile(profileFolder);
    mkdirSync(join(data, 'templates'), { recursive: true });
    writeFileSync(file, text);
    writeFileSync(join(launcher.path, 'pwsh'), `#!/bin/sh
echo '${waiting}'
n=0
until [ -e '${go}' ]; do n=$((n+1)); [ $n -lt 600 ] || exit 9; sleep 0.1; done
exec pwsh "$@"
`, { mode: 0o755 });
  } catch (error) { dispose(); throw error; }
  return { template, profileFolder, waiting,
    hold: () => rmSync(go, { force: true }),
    release: () => writeFileSync(go, ''),
    dispose() { rmSync(file, { force: true }); dispose(); } };
}

/** The four files PowerShell reads at a start with this folder: the user's lie in it, and none of them exists. */
function expectNoProfile(profileFolder: string): void {
  const [allUsers, allUsersHost, user, userHost] = execFileSync('pwsh', ['-NoLogo', '-NoProfile', '-NonInteractive', '-Command',
    '$PROFILE.AllUsersAllHosts, $PROFILE.AllUsersCurrentHost, $PROFILE.CurrentUserAllHosts, $PROFILE.CurrentUserCurrentHost'],
  { env: { ...process.env, XDG_CONFIG_HOME: profileFolder }, timeout: 60_000, encoding: 'utf8' }).trim().split(/\r?\n/);
  for (const machineWide of [allUsers, allUsersHost])
    expect(existsSync(machineWide), `this runner has a machine-wide PowerShell profile, which every prompt here would run: ${machineWide}`).toBe(false);
  for (const own of [user, userHost]) {
    expect(own.startsWith(profileFolder + sep), `PowerShell does not look for the profile in the folder it was given: ${own}`).toBe(true);
    expect(existsSync(own), `the empty profile folder holds a profile: ${own}`).toBe(false);
  }
}
