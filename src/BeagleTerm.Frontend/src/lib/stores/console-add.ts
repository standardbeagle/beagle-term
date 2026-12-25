/**
 * Adding a machine to the CURRENT desktop's console (docs/features/cli.md, Decision 7): the Connection picker, `/wsl`,
 * `/workspace` and the target dialog's *Other machines* all take this path. The machine's shell joins the desktop's
 * CLI, becomes its target, and connects in the background; its connecting / failed / cancelled states live on the
 * target button and the dialog's row, never on a tab.
 *
 * Programmatic paths that NAME a new desktop on a host (`?auto-session`, `bctl desktop new --host`, a host
 * row's "New desktop on …") keep making that desktop; they do not come here.
 */
import { processConnectionKey } from './connection.svelte';
import { desktopStore } from './desktop.svelte';
import { cliOf, consoleStore, type ConsoleRefusal, type MachineConnectHooks, type OtherMachine } from './console.svelte';
import type { ConsoleMachine } from '../utils/console-target';
import type { DesktopProcess } from '../types/desktop';
import type { ConnectFailed } from '../types/terminal';

/** The active desktop's CLI, when it can take machines (its daemon has console ops and has answered). */
export function activeConsoleCli(): DesktopProcess | undefined {
  const desktop = desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId);
  const cli = cliOf(desktop);
  if (!cli || consoleStore.isUnsupported(cli.id) || !consoleStore.settingsOf(cli.id)) return undefined;
  return cli;
}

/**
 * Adds `other` to the active desktop's console and targets it. Null when there is no console that can take it (no
 * desktop, or an older daemon): the caller keeps its old path (a connected tab). Otherwise the daemon's answer —
 * the machine's key, or its refusal.
 */
export function addToActiveConsole(
  other: OtherMachine,
  opts: MachineConnectHooks = {}
): Promise<{ hostKey: string } | ConsoleRefusal> | null {
  const cli = activeConsoleCli();
  if (!cli) return null;
  return addMachineTo(cli, other, opts);
}

/**
 * Adds `other` to `cli` and targets it. When its connect then fails, the command line goes back to the machine it was
 * on and the console says why, with Edit, Retry and Back ({@link ConnectFailed}). Every path that adds a machine
 * comes through here.
 */
export function addMachineTo(cli: DesktopProcess, other: OtherMachine, opts: MachineConnectHooks = {}):
  Promise<{ hostKey: string } | ConsoleRefusal> {
  const before = consoleStore.targetOf(cli)?.hostKey;
  const added = consoleStore.addMachine(cli, other, {
    ...opts,
    onFailed: () => {
      opts.onFailed?.();
      void added.then((r) => ('hostKey' in r ? connectFailed(cli.id, r.hostKey, other, before) : undefined));
    }
  });
  return added;
}

/**
 * Folds an extra shell into its desktop's console: on the host first, then here. The shell is the one the caller names,
 * never the one in front when the host has answered. Null, or why the console refused.
 */
export async function foldShell(desktopId: string, cli: DesktopProcess, shell: DesktopProcess): Promise<string | null> {
  const refused = await consoleStore.foldIntoCli(cli, shell);
  if (refused) return refused.message;
  desktopStore.foldShellIntoCli(desktopId, shell.id, cli.id, processConnectionKey(shell));
  return null;
}

const cliById = (cliId: string): DesktopProcess | undefined =>
  desktopStore.desktops.flatMap((d) => d.processes).find((p) => p.id === cliId);

/** The connected machine the line goes back to: the one it was on, else the console's own. */
function machineToReturnTo(cli: DesktopProcess, failedKey: string, before?: string): ConsoleMachine | undefined {
  const up = consoleStore.machinesOf(cli)
    .filter((m) => m.hostKey !== failedKey && consoleStore.statusOf(m, cli) === 'ready');
  return up.find((m) => m.hostKey === before) ?? up.find((m) => m.home);
}

async function connectFailed(cliId: string, failedKey: string, other: OtherMachine, before?: string): Promise<void> {
  const cli = cliById(cliId);
  const failed = cli && consoleStore.machinesOf(cli).find((m) => m.hostKey === failedKey);
  if (!cli || !failed) return;
  const reason = consoleStore.errorOf(failed) ?? 'The connection failed.';
  const back = machineToReturnTo(cli, failedKey, before);
  const returned = back !== undefined && await returnLine(cli, failedKey, back.hostKey);
  const target = consoleStore.targetOf(cli);
  const now = returned || target?.hostKey !== failedKey
    ? `The next command runs on ${target?.label}.`
    : `The command line still points at ${failed.label}${back ? ', because something is typed on it' : ''}.`;
  desktopStore.addConnectFailed(cliId, `Connect to ${other.label}`, `${/[.!?]$/.test(reason) ? reason : `${reason}.`} ${now}`, { cliId, hostKey: failedKey, other });
}

/**
 * Points the line back at `backKey`, only while it still points at the machine that failed and nothing is typed on
 * it: a line written for one machine never runs on another. What is typed while the daemon answers counts too: this
 * window then keeps the machine it shows, and the daemon is told so.
 */
async function returnLine(cli: DesktopProcess, failedKey: string, backKey: string): Promise<boolean> {
  const typed = () => desktopStore.inputOf(cli.id).trim() !== '';
  if (typed() || consoleStore.targetOf(cli)?.hostKey !== failedKey) return false;
  let kept = false;
  const refused = await consoleStore.setTarget(cli, backKey, null, { ifTarget: failedKey, ignoreIf: () => (kept = typed()) });
  if (refused) return false;
  if (kept) await consoleStore.setTarget(cli, failedKey, null, { ifTarget: backKey });
  return !kept;
}

/** What the failed-connect entry can offer now; null once the machine is connecting, connected or closed. */
export function connectFailedActs(f: ConnectFailed): { back: ConsoleMachine | null; edit: string | null } | null {
  const cli = cliById(f.cliId);
  const machine = cli && consoleStore.machinesOf(cli).find((m) => m.hostKey === f.hostKey);
  if (!cli || !machine || consoleStore.statusOf(machine, cli) !== 'failed') return null;
  const aimed = consoleStore.targetOf(cli)?.hostKey === f.hostKey;
  return { back: aimed ? machineToReturnTo(cli, f.hostKey) ?? null : null, edit: connectLineOf(f.other) };
}

/** The slash command that connects to a machine named by address; null for a saved connection, which Settings edits. */
export function connectLineOf(other: OtherMachine): string | null {
  if (other.profileId || (other.kind !== 'wsl' && other.kind !== 'ssh')) return null;
  const address = other.uri.replace(/^[a-z]+:\/\//, '');
  return other.kind === 'wsl' ? `/wsl ${address}`.trim() : `/workspace ${address}`;
}

/** Connects again: the same act that added it, so the line points at it again while it connects. */
export async function retryConnect(f: ConnectFailed): Promise<ConsoleRefusal | null> {
  const cli = cliById(f.cliId);
  if (!cli) return { message: 'This console is closed.' };
  const r = await addMachineTo(cli, f.other);
  return 'message' in r ? r : null;
}

/** The user's own press: the line moves with whatever is typed on it. */
export async function backToMachine(f: ConnectFailed, hostKey: string): Promise<ConsoleRefusal | null> {
  const cli = cliById(f.cliId);
  return cli ? consoleStore.setTarget(cli, hostKey, null) : { message: 'This console is closed.' };
}

/** Closes the machine that never connected and puts its connect command on the line, to correct the address. */
export async function editConnect(f: ConnectFailed): Promise<ConsoleRefusal | null> {
  const cli = cliById(f.cliId);
  const line = connectLineOf(f.other);
  if (!cli || !line) return { message: 'This console is closed.' };
  if (desktopStore.inputOf(cli.id).trim()) return { message: 'Something is typed on the command line. Clear it, then press Edit again.' };
  const refused = await consoleStore.closeMachine(cli, f.hostKey);
  if (refused) return refused;
  desktopStore.setInputOf(cli.id, line);
  return null;
}
