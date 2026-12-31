/**
 * Adding a machine to the CURRENT desktop's console (docs/features/cli.md, Decision 7): the Connection picker, `/wsl`,
 * `/workspace` and the target dialog's *Other machines* all take this path. The machine's shell joins the desktop's
 * CLI, becomes its target, and connects in the background; its connecting / failed / cancelled states live on the
 * target button and the dialog's row, never on a tab.
 *
 * A page opened for a host (`?auto-session`) gets that host's desktop: {@link openPageOnHost}. The other paths that
 * name a new desktop on a host (`bctl desktop new --host`, a host row's "New desktop on …") make it themselves.
 */
import { connectionStore, processConnectionKey, type HostSetup } from './connection.svelte';
import { desktopStore } from './desktop.svelte';
import { notificationStore } from './notifications.svelte';
import { cliOf, consoleStore, KEY_UNKNOWN, type ConsoleRefusal, type MachineConnectHooks, type OtherMachine } from './console.svelte';
import type { ConsoleMachine } from '../utils/console-target';
import type { DesktopProcess } from '../types/desktop';
import type { ConnectionKind } from '../types/session-models';
import type { ConnectFailed } from '../types/terminal';
import { isFirstInstall, TEXT } from '../utils/first-install-text';
import { plainInstead, sendHelper } from '../utils/first-install';

/** The active desktop's CLI, unless its daemon is known to have no console ops (an older build). */
export function activeConsoleCli(): DesktopProcess | undefined {
  const desktop = desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId);
  const cli = cliOf(desktop);
  return cli && !consoleStore.isUnsupported(cli.id) ? cli : undefined;
}

/**
 * Adds `other` to the active desktop's console and targets it. Null when there is no console that can take it: the
 * caller opens it as a process, which makes the console of a desktop without one, or a desktop of its own
 * ({@link openInConsole}). Otherwise the daemon's answer — the machine's key, or its refusal.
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
    onFailed: (setup) => {
      // A question to the user, not a failure to look into.
      if (!isFirstInstall(setup)) opts.onFailed?.(setup);
      void added.then((r) => ('hostKey' in r ? connectFailed(cli.id, r.hostKey, other, before) : undefined));
    }
  });
  return added;
}

/**
 * A shell asked for on a desktop that has its console: a machine of that console, which comes to the front. The desktop
 * store sends every such request here, so no path can open a second console. A console whose daemon is an older build
 * takes no machines, and none takes one whose key is not known yet: the shell then opens on a desktop of its own.
 */
export async function openInConsole(desktopId: string, cli: DesktopProcess, other: OtherMachine, opts: MachineConnectHooks = {}): Promise<void> {
  const elsewhere = () => {
    if (other.kind === 'local') desktopStore.createPowerShellProcess(desktopStore.createDesktop());
    else {
      desktopStore.createAndConnectProcess(desktopStore.createDesktop(), other.kind, other.uri, other.label,
        { ...opts, ...(other.profileId ? { profileId: other.profileId } : {}), byUser: true });
    }
  };
  if (consoleStore.holdsMachine(cli, other) && consoleStore.isUnsupported(cli.id)) return desktopStore.foregroundProcess(desktopId, cli.id);
  if (consoleStore.isUnsupported(cli.id)) return elsewhere();
  desktopStore.foregroundProcess(desktopId, cli.id);
  const r = await addMachineTo(cli, other, opts);
  if (!('message' in r)) return;
  if (consoleStore.isUnsupported(cli.id) || r.reason === KEY_UNKNOWN) return elsewhere();
  notificationStore.showToast('Could not add the machine', `${other.label}: ${r.message}`, 'error',
    { demand: 'Decide', groupKey: 'connection:failed' });
}

/**
 * The desktop of a page opened for the host at `uri`, brought to the front on that host: the open one whose console is
 * already there (a reload of the page finds it again), else the active one while it has no console, else a new one.
 * The host never becomes a machine of another computer's console here: the page is about the host. A new desktop whose
 * connect fails goes again; the toast says why.
 */
export function openPageOnHost(activeId: string, kind: ConnectionKind, uri: string): void {
  const key = processConnectionKey({ source: { kind, uri } });
  for (const d of desktopStore.desktops) {
    const cli = cliOf(d);
    if (!cli?.source?.uri || processConnectionKey({ source: cli.source }) !== key) continue;
    desktopStore.setActiveDesktop(d.id);
    desktopStore.foregroundProcess(d.id, cli.id);
    if (!cli.sessionManagerId) void desktopStore.rebindProcess(cli.id);
    return;
  }
  const taken = kind !== 'mosh' && cliOf(desktopStore.desktops.find((d) => d.id === activeId)) !== undefined;
  const desktopId = taken ? desktopStore.createDesktop() : activeId;
  desktopStore.createAndConnectProcess(desktopId, kind, uri, '', {
    removeOnFailure: true,
    failureTitle: 'Could not open session',
    ...(taken ? {
      // After the failed stub is gone, and only while nothing else was opened there meanwhile.
      onFailed: () => queueMicrotask(() => {
        if (desktopStore.desktops.find((d) => d.id === desktopId)?.processes.length === 0) void desktopStore.shutdownDesktop(desktopId);
      })
    } : {})
  });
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
  const setup = consoleStore.setupOf(failed);
  const asks = isFirstInstall(setup);
  const reason = asks ? `Not connected: ${TEXT.phrase}` : consoleStore.errorOf(failed) ?? 'The connection failed.';
  const back = machineToReturnTo(cli, failedKey, before);
  const returned = back !== undefined && await returnLine(cli, failedKey, back.hostKey);
  const target = consoleStore.targetOf(cli);
  const now = returned || target?.hostKey !== failedKey
    ? `The next command runs on ${target?.label}.`
    : `The command line still points at ${failed.label}${back ? ', because something is typed on it' : ''}.`;
  desktopStore.addConnectFailed(cliId, `Connect to ${other.label}`, `${/[.!?]$/.test(reason) ? reason : `${reason}.`} ${now}`, { cliId, hostKey: failedKey, other, ...(asks ? { setup } : {}) });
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

/** The key the backend knows a machine by, which it said with the connect: the one it was added under may lack user or port. */
const backendKeyOf = (f: ConnectFailed): string =>
  f.other.hostKey ?? processConnectionKey({ source: { kind: f.other.kind, uri: f.other.uri } });

export type FirstInstallNow = { asks: HostSetup } | { sending: string | null; canSwitch: boolean };

/**
 * Where the first install on a machine's host stands: the question, or the helper on its way there. Null once it is
 * settled, and while the machine's last connect ended for another reason (that has its own entry).
 */
export function firstInstallNow(f: ConnectFailed): FirstInstallNow | null {
  const cli = f.setup && cliById(f.cliId);
  const machine = cli && consoleStore.machinesOf(cli).find((m) => m.hostKey === f.hostKey);
  if (!f.setup || !cli || !machine) return null;
  const status = consoleStore.statusOf(machine, cli);
  const key = backendKeyOf(f);
  if (status === 'connecting' && connectionStore.isInstalling(key)) {
    return { sending: connectionStore.getConnectionState(key)?.stageMessage ?? null, canSwitch: connectionStore.canStopInstall(key) };
  }
  const waits = status === 'failed' && (consoleStore.wasCancelled(machine) || isFirstInstall(consoleStore.setupOf(machine)));
  return waits ? { asks: f.setup } : null;
}

/** The two answers, for a machine of a console. */
export const sendHelperTo = (f: ConnectFailed): Promise<void> => sendHelper(backendKeyOf(f), f.other.label, () => void retryConnect(f, {
  onConnected: () => desktopStore.settleInstallAsked(f.cliId, f.hostKey, TEXT.connected(f.other.label))
}));

export function plainInsteadOf(f: ConnectFailed): Promise<void> {
  // The connect this ends is the user's to end: not a failure to report.
  consoleStore.cancelledOn(f.hostKey);
  return plainInstead(backendKeyOf(f), f.other.label);
}

/** The slash command that connects to a machine named by address; null for a saved connection, which Settings edits. */
export function connectLineOf(other: OtherMachine): string | null {
  if (other.profileId || (other.kind !== 'wsl' && other.kind !== 'ssh')) return null;
  const address = other.uri.replace(/^[a-z]+:\/\//, '');
  return other.kind === 'wsl' ? `/wsl ${address}`.trim() : `/workspace ${address}`;
}

/** Connects again: the same act that added it, so the line points at it again while it connects. */
export async function retryConnect(f: ConnectFailed, opts: MachineConnectHooks = {}): Promise<ConsoleRefusal | null> {
  const cli = cliById(f.cliId);
  if (!cli) return { message: 'This console is closed.' };
  const r = await addMachineTo(cli, f.other, opts);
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
