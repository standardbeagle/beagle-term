/**
 * The CLI frame's window half (docs/features/cli.md). The desktop owner's daemon decides which row is the CLI, its
 * machines and their numbers, its target and shell, and the order of accepted commands; this store holds what it
 * said, connects the machine shells it named, and sends facts back (`desktop:{op}`). It never invents a number or
 * an order.
 *
 * A machine shell is never a tab: it is a session manager keyed on its row's id (so a reload reattaches the same
 * runspace), whose commands run as executions of the CLI and land in the CLI's list.
 */
import { SvelteMap } from 'svelte/reactivity';
import { connectOptions } from './user-open';
import { tryRequest, type RpcError } from './rpc';
import { getConnectionStatus, onConnectionChange } from './messages';
import { LINK_DOWN_CODE } from './late-delivery';
import { sessionManagerStore } from './session-manager.svelte';
import { processConnectionKey, connectionStore, LOCAL_CONNECTION_KEY, type HostSetup } from './connection.svelte';
import { notificationStore } from './notifications.svelte';
import { restoreStatus } from './restore-status.svelte';
import { isSameMachine } from '../utils/connection';
import { hostLabelOf } from '../utils/host-name';
import { endingOf } from './desktop-shared';
import type { DesktopProcess } from '../types/desktop';
import type { ConnectionKind } from '../types/session-models';
import { setupOf } from '../utils/host-setup';
import { uriHost } from '../utils/source';
import { isFirstInstall } from '../utils/first-install-text';
import {
  isShell,
  openHosts,
  type ConsoleMachine,
  type ConsoleSettings,
  type ConsoleShell
} from '../utils/console-target';

/** Where a machine shell's session is. */
export type ShellStatus = 'ready' | 'connecting' | 'failed';

interface MachineShell {
  processId: string;
  hostKey: string;
  /** The key its session was made under, when that is not its row's id (a folded shell that was attached). */
  sessionKey?: string;
  kind: ConnectionKind;
  uri: string;
  label: string;
  sessionManagerId?: string;
  status: ShellStatus;
  error?: string;
  /** The saved connection it was added from: its connect goes through the profile (auth, identity, alias). */
  profileId?: string;
  /** The user cancelled the connect: its failure is theirs, not news, and a late success is not kept. */
  cancelled?: boolean;
  /** Which connect attempt is current; an older attempt's late answer is ignored (Cancel, then Retry). */
  attempt?: number;
  /** What the host needs before it can connect, when that is why the last connect ended. */
  setup?: HostSetup;
  /** Called once when this machine's connect fails (not when cancelled): the Host box opens the connection test. */
  onFailed?: (setup?: HostSetup) => void;
  /** Called once when this machine's connect succeeds (the Host box records a typed host under Recent then). */
  onConnected?: () => void;
}

/** A machine the dialog offers outside this CLI (this computer, a WSL distro, a pinned or recent SSH host). */
export interface OtherMachine {
  kind: ConnectionKind;
  uri: string;
  label: string;
  detail: string;
  /** The backend's connection key when it knows it (a profile's, which carries the user it logs in as). */
  hostKey?: string;
  /** A saved connection: the machine shell connects through the profile. */
  profileId?: string;
  /** A session that runs there already (Attach): the machine's shell is that one, not a new one. */
  sessionKey?: string;
}

/** A machine shell's row as its daemon lists it. */
export interface ShellRow {
  id: string;
  name?: string;
  sourceKind?: string | null;
  sourceUri?: string | null;
  sessionKey?: string | null;
  connectionProfileId?: string | null;
}

/** A desktop's row as far as its console goes. */
export interface ConsoleRow extends ShellRow {
  role?: string | null;
  console?: unknown;
}

/** What an op refusal says: the owner's fixed text, and the reason word to switch on. */
export interface ConsoleRefusal {
  message: string;
  reason?: string;
}

/** What the caller of an add wants to hear about its connect. */
export interface MachineConnectHooks {
  onFailed?: (setup?: HostSetup) => void;
  onConnected?: () => void;
}

function hooksOf(h: MachineConnectHooks): MachineConnectHooks {
  return { ...(h.onFailed ? { onFailed: h.onFailed } : {}), ...(h.onConnected ? { onConnected: h.onConnected } : {}) };
}

/** The request never left this page: the owner knows nothing of it. */
export const LINK_DOWN = 'link-down';
/** The request left and no answer came back: the owner may have acted on it. */
export const NO_ANSWER = 'no-answer';
/** The console's own machine has no connection key yet, so nothing may be stored for it. */
export const STILL_CONNECTING = 'still-connecting';
/** Only a first connect tells the machine's connection key, so no console can hold it yet. */
export const KEY_UNKNOWN = 'key-unknown';

function refusalOf(error: RpcError): ConsoleRefusal {
  const payload = error.payload as { error?: string; reason?: string; code?: string } | undefined;
  // The page's own link, not the owner's word: said plainly, never as the name of a message.
  if (error.code === 'disconnected' && payload?.code === LINK_DOWN_CODE) {
    return { message: 'Not sent: BeagleTerm is reconnecting. Try again when it is back.', reason: LINK_DOWN };
  }
  if (error.code === 'disconnected' || error.code === 'timeout') {
    return { message: 'BeagleTerm did not answer, so this may or may not have been done.', reason: NO_ANSWER };
  }
  return { message: payload?.error ?? error.message, reason: payload?.reason };
}

/** The desktop's CLI: the row its daemon marked, else (an older daemon) the first shell, the same rule in memory. */
export function cliOf(desktop: { processes: DesktopProcess[] } | undefined): DesktopProcess | undefined {
  if (!desktop) return undefined;
  return desktop.processes.find((p) => p.cliRole === 'cli')
    ?? desktop.processes.find((p) => p.type === 'powershell' && p.cliRole === undefined);
}

type HostedTab = Pick<DesktopProcess, 'sessionManagerId' | 'source'>;

/**
 * The connection key of a tab's machine, or undefined while only the backend can name it: a `psremote://` or
 * `docker://` address has no key until its connect answers, and `processConnectionKey` then falls back to `local`.
 */
export function tabHostKey(tab: HostedTab): string | undefined {
  const key = processConnectionKey(tab);
  const remote = !!tab.source?.uri && tab.source.kind !== 'local';
  return remote && key === LOCAL_CONNECTION_KEY ? undefined : key;
}

/** The name of a tab's machine: its key's, else (none yet) the address it connects to. */
export function tabHostLabel(tab: HostedTab, label?: string | null): string {
  const key = tabHostKey(tab);
  return key ? hostLabelOf(key, label) : uriHost(tab.source!.uri!);
}

/** A row this window could not claim: one another window took to run, or one that ended without running. */
const ranElsewhere = (state: unknown): boolean => state === 'dispatching' || state === 'started';

function createConsoleStore() {
  /** The CLI's settings by CLI process id, as the daemon last answered or the row carried them. */
  const settings = new SvelteMap<string, ConsoleSettings>();
  /** Machine shells by their row id. */
  const shells = new SvelteMap<string, MachineShell>();
  /** CLIs whose daemon has no console ops (an older build): they have their own machine only. */
  const unsupported = new SvelteMap<string, true>();
  /** The shell chosen here for a CLI whose daemon cannot keep one. */
  const shellHere = new SvelteMap<string, ConsoleShell>();
  /**
   * Spares only this window knows, by CLI: an older daemon lists each as a console of its own and could not make it a
   * shell of the CLI ({@link adoptExtra}). Its answers never name them, so they are added to every one.
   */
  const sparesHere = new Map<string, { processId: string; hostKey: string }[]>();
  /** Spares being merged, so that several reasons to ask are one request. */
  const merging = new Set<string>();

  interface RowToWithdraw { cliId: string; reason: 'no-answer' | 'ctrl-c'; onTaken?: () => void }
  /** Rows to take back from their owner, by accept id: tried now, and again once the link is back. */
  const toWithdraw = new Map<string, RowToWithdraw>();
  let stopWatchingLink: (() => void) | null = null;

  function homeKeyOf(cli: DesktopProcess): string {
    return processConnectionKey(cli);
  }

  /**
   * The home machine to name to the daemon, which stores the first one it hears for good. Undefined while neither the
   * tab's key nor settings are known: nothing that would make the settings is sent then.
   */
  function seedKeyOf(cli: DesktopProcess): string | undefined {
    return tabHostKey(cli) ?? settings.get(cli.id)?.hosts.find((h) => !h.processId)?.hostKey;
  }

  const stillConnecting = (): ConsoleRefusal =>
    ({ message: 'This console\'s own machine is not connected yet. Try again when it is.', reason: STILL_CONNECTING });

  /** The home machine's name. `local` stored for a remote tab (an older window did) is not where the tab is. */
  function homeLabelOf(cli: DesktopProcess, hostKey: string): string {
    return hostKey === LOCAL_CONNECTION_KEY ? tabHostLabel(cli) : hostLabelOf(hostKey);
  }

  /**
   * A command whose accept or claim got no answer is the user's to run again, so the owner must not start it later
   * from its queue: the row is withdrawn if it still waits. One that did start stays started (compare-and-set).
   */
  function withdrawWhenBack(cliId: string, acceptId: string, reason: RowToWithdraw['reason'] = 'no-answer', onTaken?: () => void): void {
    toWithdraw.set(acceptId, { cliId, reason, onTaken });
    stopWatchingLink ??= onConnectionChange((change) => { if (change.status === 'connected') withdrawAll(); });
    if (getConnectionStatus() === 'connected') withdrawAll();
  }

  function withdrawAll(): void {
    for (const [acceptId, row] of [...toWithdraw]) {
      toWithdraw.delete(acceptId);
      void op('consoleClaim', row.cliId, { consoleId: row.cliId, acceptId, from: 'waiting', to: 'cancelled', reason: row.reason })
        .then((r) => {
          if (r.ok) {
            // Another window of this desktop had it first (compare-and-set): it runs there.
            if (r.value?.moved === false && ranElsewhere(r.value?.entry?.state)) row.onTaken?.();
          } else if (r.refusal.reason === LINK_DOWN || r.refusal.reason === NO_ANSWER) toWithdraw.set(acceptId, row);
        });
    }
  }

  function apply(cliId: string, next: unknown): ConsoleSettings | null {
    const s = next as ConsoleSettings | undefined;
    if (!s || !Array.isArray(s.hosts)) return null;
    const here = (sparesHere.get(cliId) ?? []).filter((x) => !s.hosts.some((h) => h.processId === x.processId));
    sparesHere.set(cliId, here);
    const last = Math.max(0, ...s.hosts.map((h) => h.number));
    const hosts = [...s.hosts, ...here.map((x, i) => ({ ...x, number: last + 1 + i, closed: true }))];
    settings.set(cliId, { hosts, target: s.target ?? null, shell: isShell(s.shell) ? s.shell : null });
    return settings.get(cliId)!;
  }

  async function op(method: string, cliId: string, payload: Record<string, unknown>, ignoreIf?: () => boolean): Promise<{ ok: true; value: any } | { ok: false; refusal: ConsoleRefusal }> {
    const outcome = await tryRequest<any>(`desktop:${method}`, payload);
    if (!outcome.ok) {
      const refusal = refusalOf(outcome.error);
      // Forgetting a spare is newer than the rest: a daemon without it still has the others.
      if (refusal.reason === 'unsupported' && method !== 'forgetSpareShell') unsupported.set(cliId, true);
      return { ok: false, refusal };
    }
    if (outcome.value?.console && !ignoreIf?.()) apply(cliId, outcome.value.console);
    return { ok: true, value: outcome.value };
  }

  /** Forgets a merged spare's row. A daemon older than that op holds it as an ordinary row, which is taken off as one. */
  async function forgetSpare(cliId: string, processId: string): Promise<boolean> {
    const forgotten = await op('forgetSpareShell', cliId, { consoleId: cliId, processId });
    if (!forgotten.ok) {
      if (forgotten.refusal.reason !== 'unsupported') return false;
      if (!(await tryRequest('desktop:removeProcess', { processId })).ok) return false;
    }
    const s = settings.get(cliId);
    const here = sparesHere.get(cliId) ?? [];
    if (s && here.some((x) => x.processId === processId)) {
      sparesHere.set(cliId, here.filter((x) => x.processId !== processId));
      settings.set(cliId, { ...s, hosts: s.hosts.filter((h) => h.processId !== processId) });
    }
    return true;
  }

  /** Connects a machine shell's session, keyed on its row id so a reload finds the same runspace. */
  function connect(shell: MachineShell, byUser = false): Promise<void> {
    const attempt = (shells.get(shell.processId)?.attempt ?? shell.attempt ?? 0) + 1;
    shells.set(shell.processId, { ...shell, status: 'connecting', error: undefined, setup: undefined, cancelled: false, attempt });
    const uri = shell.kind === 'local' ? null : shell.uri;
    const opened = sessionManagerStore.createSessionManager(shell.kind, uri, undefined, shell.sessionKey ?? shell.processId,
      ...connectOptions(shell.profileId, byUser));
    return opened
      .then((result) => {
        const current = shells.get(shell.processId);
        if (!current || current.cancelled) {
          // Closed or cancelled while connecting: nothing will address this session, so it is not kept running.
          void sessionManagerStore.disconnect(result.sessionManagerId, { processId: shell.processId, type: 'powershell' });
          return;
        }
        if (current.attempt !== attempt) return;
        shells.set(shell.processId, {
          ...current, sessionManagerId: result.sessionManagerId, status: 'ready', error: undefined,
          onConnected: undefined, onFailed: undefined
        });
        readyListeners.forEach((fn) => fn(shell.processId));
        current.onConnected?.();
      })
      .catch((err: Error) => {
        const current = shells.get(shell.processId);
        if (!current || current.attempt !== attempt || current.cancelled) return;
        const setup = setupOf(err);
        shells.set(shell.processId, { ...current, status: 'failed', error: err.message, setup, onFailed: undefined, onConnected: undefined });
        readyListeners.forEach((fn) => fn(shell.processId));
        // The connect the user asked for did not happen: said once, where every failed connect is said, and the
        // target button and its dialog row keep the ⊘ with Retry. Grouped: several dead hosts are one problem.
        // A host that waits for the user's answer has not failed: its entry in the output asks.
        if (!isFirstInstall(setup)) {
          notificationStore.showToast('Connection failed', `${current.label}: ${err.message}`, 'error',
            { demand: 'Decide', groupKey: 'connection:failed' });
        }
        current.onFailed?.(setup);
      });
  }

  /**
   * The key the CLI already holds this address under. The backend's answer to a connect, a refusal too, can teach the
   * page another key for the same address (with user and port): asked again under that one, the daemon would add the
   * machine a second time.
   */
  function heldKeyOf(cliId: string, other: OtherMachine): string | undefined {
    return openHosts(settings.get(cliId)).find((h) => {
      const shell = h.processId ? shells.get(h.processId) : undefined;
      return shell?.kind === other.kind && shell.uri === other.uri && shell.profileId === other.profileId;
    })?.hostKey;
  }

  /** A machine shell this window has no row for, connected by its machine's key. */
  function shellByKey(processId: string, hostKey: string): MachineShell {
    const kind: ConnectionKind = hostKey === LOCAL_CONNECTION_KEY ? 'local' : hostKey.includes('@') ? 'ssh' : 'wsl';
    const uri = kind === 'local' ? '' : `${kind === 'ssh' ? 'workspace' : 'wsl'}://${hostKey}`;
    return { processId, hostKey, kind, uri, label: hostLabelOf(hostKey), status: 'failed' };
  }

  const readyListeners = new Set<(processId: string) => void>();

  function markCancelled(shell: MachineShell): void {
    shells.set(shell.processId, { ...shell, status: 'failed', error: 'Cancelled', cancelled: true, onFailed: undefined, onConnected: undefined });
    readyListeners.forEach((fn) => fn(shell.processId));
  }

  return {
    /** The CLI's settings, from the daemon; null until it has any (and for an older daemon). */
    settingsOf(cliId: string | undefined): ConsoleSettings | null {
      return cliId ? settings.get(cliId) ?? null : null;
    },

    /** True once the CLI's daemon answered that it has no console ops. */
    isUnsupported(cliId: string | undefined): boolean {
      return !!cliId && unsupported.has(cliId);
    },

    /** Takes the settings a restored or listed row carried. */
    applyRow(cliId: string, console: unknown): void {
      apply(cliId, console);
    },

    /**
     * The CLI's machines with their labels, in number order. Before the daemon has settings (a fresh CLI, an older
     * daemon), the CLI's own machine as number 1.
     */
    machinesOf(cli: DesktopProcess | undefined): ConsoleMachine[] {
      if (!cli) return [];
      const home = homeKeyOf(cli);
      const s = settings.get(cli.id);
      const hosts = s ? openHosts(s) : [{ hostKey: home, number: 1 }];
      return hosts.map((h) => {
        const shell = h.processId ? shells.get(h.processId) : undefined;
        return {
          hostKey: h.hostKey,
          number: h.number,
          label: h.processId ? shell?.label ?? hostLabelOf(h.hostKey) : homeLabelOf(cli, h.hostKey),
          ...(h.processId ? { processId: h.processId } : {}),
          home: !h.processId
        };
      });
    },

    /** The machine the next command runs on: the daemon's target, else home. */
    targetOf(cli: DesktopProcess | undefined): ConsoleMachine | undefined {
      const machines = this.machinesOf(cli);
      const target = cli ? settings.get(cli.id)?.target : null;
      return machines.find((m) => m.hostKey === target) ?? machines[0];
    },

    /** The shell the CLI types in: its row's, ps-bash when none is stored. */
    shellOf(cli: DesktopProcess | undefined): ConsoleShell {
      return (cli && (settings.get(cli.id)?.shell ?? shellHere.get(cli.id))) ?? 'ps-bash';
    },

    /** A machine shell's state, for the button and the dialog. The home machine is the CLI's own process. */
    statusOf(machine: ConsoleMachine | undefined, cli: DesktopProcess | undefined): ShellStatus {
      if (!machine) return 'connecting';
      if (machine.home || !machine.processId) {
        return cli?.sessionManagerId ? 'ready' : cli && restoreStatus.connectFailure(cli.id) ? 'failed' : 'connecting';
      }
      // No shell of it here (another window added it): nothing is connecting it, so it asks for Retry.
      return shells.get(machine.processId)?.status ?? 'failed';
    },

    errorOf(machine: ConsoleMachine | undefined, cli?: DesktopProcess): string | undefined {
      if (machine?.home) return cli && restoreStatus.connectFailure(cli.id)?.message;
      if (!machine?.processId) return undefined;
      const shell = shells.get(machine.processId);
      return shell ? shell.error : 'Not connected in this window.';
    },

    /** What the machine's host needs first, when that is why its last connect ended. */
    setupOf(machine: ConsoleMachine | undefined): HostSetup | undefined {
      return machine?.processId ? shells.get(machine.processId)?.setup : undefined;
    },

    /** Whether the machine's last connect was cancelled by the user (its row then says so, not "couldn't connect"). */
    wasCancelled(machine: ConsoleMachine | undefined): boolean {
      return !!machine?.processId && !!shells.get(machine.processId)?.cancelled;
    },

    /**
     * Cancels a machine shell's connect (the dialog row's Cancel). The machine stays in the console as failed, so
     * its waiting commands fail rather than run later or elsewhere, and Retry or ✕ is the user's next act. The
     * transport is asked to stop the connect (`workspace:cancel`); the row does not wait for it to confirm.
     */
    cancelConnect(machine: ConsoleMachine | undefined): boolean {
      const shell = machine?.processId ? shells.get(machine.processId) : undefined;
      if (!shell || shell.status !== 'connecting') return false;
      if (shell.kind !== 'local') connectionStore.cancelConnect(shell.hostKey);
      markCancelled(shell);
      return true;
    },

    /**
     * A connect to `hostKey` was cancelled somewhere else (the Connection picker's Cancel on a profile): every
     * machine shell connecting there is cancelled with it, exactly as from its own row. The transport has already
     * been asked; this only settles the rows.
     */
    cancelledOn(hostKey: string): void {
      for (const shell of [...shells.values()]) {
        if (isSameMachine(shell.hostKey, hostKey) && shell.status === 'connecting') markCancelled(shell);
      }
    },

    /** Connects a failed or cancelled machine shell again, under the same row (and so the same runspace key). */
    retry(machine: ConsoleMachine | undefined): boolean {
      if (!machine?.processId) return false;
      const shell = shells.get(machine.processId) ?? shellByKey(machine.processId, machine.hostKey);
      if (shell.status !== 'failed') return false;
      void connect(shell, true);
      return true;
    },

    /** The URI a machine shell connects by (the connection test is opened on it). */
    uriOf(machine: ConsoleMachine | undefined): string | undefined {
      return machine?.processId ? shells.get(machine.processId)?.uri || undefined : undefined;
    },

    /** The session manager a command for `machine` runs in; undefined until it is up. */
    sessionManagerOf(machine: ConsoleMachine | undefined, cli: DesktopProcess | undefined): string | undefined {
      if (!machine) return undefined;
      if (machine.home || !machine.processId) return cli?.sessionManagerId;
      return shells.get(machine.processId)?.sessionManagerId;
    },

    /** The connected shells of a CLI's other machines, its spares too: whose commands its list shows beside its own. */
    machineShellsOf(cliId: string): Array<{ processId: string; sessionManagerId: string; hostKey: string }> {
      return (settings.get(cliId)?.hosts ?? []).flatMap((h) => {
        const sm = h.processId ? shells.get(h.processId)?.sessionManagerId : undefined;
        return h.processId && sm ? [{ processId: h.processId, sessionManagerId: sm, hostKey: h.hostKey }] : [];
      });
    },

    /** A machine shell's CLI, machine and session manager, by its row id. */
    shellInfo(processId: string): { cliId: string; hostKey: string; sessionManagerId?: string } | undefined {
      const shell = shells.get(processId);
      if (!shell) return undefined;
      for (const [cliId, s] of settings) {
        if (s.hosts.some((h) => h.processId === processId)) return { cliId, hostKey: shell.hostKey, sessionManagerId: shell.sessionManagerId };
      }
      return undefined;
    },

    /**
     * The other machine a line typed in `proc` runs on now, or undefined when that is `proc`'s own. Without a session
     * manager it is not connected: the line has no shell there yet, and must not go to the console's own machine.
     */
    shellAt(proc: DesktopProcess | undefined): { processId: string; hostKey: string; sessionManagerId?: string } | undefined {
      if (!proc || !settings.has(proc.id)) return undefined;
      const machine = this.targetOf(proc);
      if (!machine?.processId) return undefined;
      return { processId: machine.processId, hostKey: machine.hostKey, sessionManagerId: this.sessionManagerOf(machine, proc) };
    },

    /** A machine shell as the process it is, for what belongs to a process (an open file's owner). It is never a tab. */
    shellRow(processId: string | null | undefined): Pick<DesktopProcess, 'id' | 'name' | 'sessionManagerId' | 'source'> | undefined {
      const shell = processId ? shells.get(processId) : undefined;
      return shell && { id: shell.processId, name: shell.label, sessionManagerId: shell.sessionManagerId, source: { kind: shell.kind, uri: shell.uri } };
    },

    /** Called with a machine shell's row id when it becomes ready or fails (the waiting rows' dispatcher). */
    onShellSettled(fn: (processId: string) => void): () => void {
      readyListeners.add(fn);
      return () => readyListeners.delete(fn);
    },

    /** Makes the CLI's settings exist on its daemon, once its own machine is known. Asked again when the tab changes. */
    async ensure(cli: DesktopProcess): Promise<void> {
      if (settings.get(cli.id)?.shell || unsupported.has(cli.id)) return;
      const homeHostKey = seedKeyOf(cli);
      if (!homeHostKey) return;
      await op('ensureConsole', cli.id, { consoleId: cli.id, homeHostKey, shell: shellHere.get(cli.id) ?? 'ps-bash' });
    },

    /**
     * Merges the CLI's spares into its shells on the same machines, each once nothing runs in it: its history joins the
     * other shell's, its session ends, and the CLI forgets it. One that still has work, whose machine's shell is not up,
     * or whose daemon cannot merge stays as it is, and its work stays in the CLI's list; the next call asks again.
     */
    async mergeSpares(cli: DesktopProcess, desktopId: string): Promise<void> {
      const hosts = settings.get(cli.id)?.hosts ?? [];
      for (const { processId, hostKey } of hosts.filter((h) => h.closed && h.processId)) {
        const spare = shells.get(processId!);
        const keeper = hosts.find((h) => !h.closed && isSameMachine(h.hostKey, hostKey));
        const into = keeper && (keeper.processId ? shells.get(keeper.processId)?.sessionManagerId : cli.sessionManagerId);
        if (!spare?.sessionManagerId || spare.status !== 'ready' || !into || merging.has(spare.processId)) continue;
        merging.add(spare.processId);
        try {
          const outcome = await tryRequest<{ merged?: boolean; found?: boolean }>('sm:merge-shell', {
            sessionManagerId: spare.sessionManagerId, into,
            ending: endingOf(desktopId, { id: spare.processId, type: 'powershell', sessionKey: spare.sessionKey })
          });
          if (!outcome.ok) continue;
          if (outcome.value?.merged !== true) {
            // Its daemon restarted and does not know this session: its history is on disk, and a connect under its key brings it.
            if (outcome.value?.found === false && shells.get(spare.processId)?.sessionManagerId === spare.sessionManagerId) {
              void this.reconnect(spare.processId);
            }
            continue;
          }
          if (await forgetSpare(cli.id, spare.processId)) shells.delete(spare.processId);
        } finally {
          merging.delete(spare.processId);
        }
      }
    },

    /**
     * Sets the sticky target and/or shell. With `ifTarget` the daemon moves the target only while it is still that
     * machine (refused with `target-moved` otherwise): for a move nobody pressed, which must not undo a newer choice.
     */
    async setTarget(cli: DesktopProcess, hostKey: string | null, shell: ConsoleShell | null,
      { ifTarget, ignoreIf }: { ifTarget?: string; ignoreIf?: () => boolean } = {}): Promise<ConsoleRefusal | null> {
      const homeHostKey = seedKeyOf(cli);
      const keptHere = () => {
        if ((homeHostKey && !unsupported.has(cli.id)) || (hostKey && hostKey !== homeKeyOf(cli))) return false;
        if (shell) shellHere.set(cli.id, shell);
        return true;
      };
      if (keptHere()) return null;
      if (!homeHostKey) return stillConnecting();
      const r = await op('setConsoleTarget', cli.id, {
        consoleId: cli.id, homeHostKey,
        ...(hostKey ? { hostKey } : {}), ...(shell ? { shell } : {}), ...(ifTarget ? { ifTarget } : {})
      }, ignoreIf);
      return r.ok || keptHere() ? null : r.refusal;
    },

    /**
     * Adds a machine to the CLI and targets it. The daemon numbers it and records its shell row; the shell connects
     * in the background and the entry stays usable (commands to it wait). Answers the machine's key, or a refusal.
     */
    async addMachine(cli: DesktopProcess, other: OtherMachine, opts: MachineConnectHooks = {}):
      Promise<{ hostKey: string } | ConsoleRefusal> {
      const homeHostKey = seedKeyOf(cli);
      if (!homeHostKey) return stillConnecting();
      const hostKey = other.kind === 'local'
        ? LOCAL_CONNECTION_KEY
        : heldKeyOf(cli.id, other) ?? other.hostKey ?? tabHostKey({ source: { kind: other.kind, uri: other.uri } });
      // Asked for under `local`, the daemon would answer with this computer, and the commands would run here.
      if (!hostKey) return { message: 'Open it on a desktop of its own first: its first connect tells how to name it here.', reason: KEY_UNKNOWN };
      const processId = crypto.randomUUID();
      const r = await op('addMachineShell', cli.id, {
        consoleId: cli.id, homeHostKey, hostKey,
        process: {
          id: processId, name: other.label, sourceKind: other.kind, ...(other.kind === 'local' ? {} : { sourceUri: other.uri }),
          ...(other.sessionKey ? { sessionKey: other.sessionKey } : {})
        }
      });
      if (!r.ok) return r.refusal;
      const host = r.value?.host as { processId?: string; hostKey: string } | undefined;
      if (host?.processId && !shells.has(host.processId)) {
        void connect({
          processId: host.processId, hostKey, kind: other.kind, uri: other.uri, label: other.label, status: 'connecting',
          ...(other.sessionKey ? { sessionKey: other.sessionKey } : {}),
          ...(other.profileId ? { profileId: other.profileId } : {}), ...hooksOf(opts)
        }, true);
      } else if (host?.processId) {
        // Already a machine of this console (the daemon answered idempotently): a failed one is connected again.
        const existing = shells.get(host.processId);
        if (existing?.status === 'failed') void connect({ ...existing, ...hooksOf(opts) }, true);
      }
      return { hostKey: host?.hostKey ?? hostKey };
    },

    /** Closes a machine's shell in the CLI (the user's act): the daemon forgets it, this ends its session. */
    async closeMachine(cli: DesktopProcess, hostKey: string): Promise<ConsoleRefusal | null> {
      const r = await op('closeMachineShell', cli.id, { consoleId: cli.id, hostKey });
      if (!r.ok) return r.refusal;
      const removed = r.value?.removed as { id?: string } | undefined;
      const shell = removed?.id ? shells.get(removed.id) : undefined;
      if (removed?.id) {
        shells.delete(removed.id);
        // What still waits for this machine is told: it will not run.
        [...readyListeners].forEach((fn) => fn(removed.id!));
      }
      if (shell?.sessionManagerId) {
        void sessionManagerStore.disconnect(shell.sessionManagerId, { processId: shell.processId, type: 'powershell' });
      }
      return null;
    },

    /**
     * Another shell of the desktop, which an older daemon still lists as a console of its own, joins the CLI. That daemon
     * is asked to make it the CLI's shell on its machine; where it cannot (the CLI has one there), the shell is a spare
     * in this window only. Either way it connects under its own key and is never a second console on screen.
     */
    async adoptExtra(cli: DesktopProcess, row: ShellRow): Promise<void> {
      if (shells.has(row.id)) return;
      const hostKey = processConnectionKey({ source: { kind: (row.sourceKind ?? 'local') as ConnectionKind, uri: row.sourceUri ?? undefined } });
      const homeHostKey = seedKeyOf(cli);
      const folded = !!homeHostKey && (await op('foldIntoCli', cli.id, { processId: row.id, homeHostKey, hostKey })).ok;
      if (!folded) {
        const s = settings.get(cli.id) ?? (homeHostKey ? { hosts: [{ hostKey: homeHostKey, number: 1 }], target: null, shell: null } : undefined);
        const here = sparesHere.get(cli.id) ?? [];
        sparesHere.set(cli.id, [...here, { processId: row.id, hostKey }]);
        // Without a home yet, the spare joins the settings when they come (`apply`).
        if (s) apply(cli.id, { ...s, hosts: s.hosts.filter((h) => !here.some((x) => x.processId === h.processId)) });
      }
      this.restoreShells([row]);
    },

    /** The CLI's shell on that machine, by its row id, when it is not the CLI's own machine. */
    shellOnMachine(cliId: string, hostKey: string): string | undefined {
      return openHosts(settings.get(cliId)).find((h) => h.processId && isSameMachine(h.hostKey, hostKey))?.processId ?? undefined;
    },

    /** Whether the CLI has shells to merge ({@link mergeSpares}). */
    hasSpares(cliId: string): boolean {
      return !!settings.get(cliId)?.hosts.some((h) => h.closed && h.processId && shells.has(h.processId));
    },

    /** Whether the CLI has a shell on the machine of this address already. */
    holdsMachine(cli: DesktopProcess, other: OtherMachine): boolean {
      const key = other.hostKey ?? tabHostKey({ source: { kind: other.kind, uri: other.uri } });
      return !!key && this.machinesOf(cli).some((m) => isSameMachine(m.hostKey, key));
    },

    /** Restores the machine shells a desktop's rows named (they are never tabs). */
    restoreShells(rows: ShellRow[]): void {
      for (const row of rows) {
        if (shells.has(row.id)) continue;
        let hostKey: string | undefined;
        for (const s of settings.values()) hostKey ??= s.hosts.find((h) => h.processId === row.id)?.hostKey;
        const kind = (row.sourceKind ?? 'local') as ConnectionKind;
        void connect({
          processId: row.id, hostKey: hostKey ?? LOCAL_CONNECTION_KEY, kind,
          uri: row.sourceUri ?? '', label: row.name ?? 'shell', status: 'connecting',
          ...(row.sessionKey ? { sessionKey: row.sessionKey } : {}),
          ...(row.connectionProfileId ? { profileId: row.connectionProfileId } : {})
        });
      }
    },

    /**
     * The machine shells to connect again now that `connectionKey`'s link is back (null: this page's own link, so every
     * one). They are no tabs, so the tabs' own reconnect passes them by. `connectedSince` says whether a session was
     * made after the loss; a cancelled one stays as the user left it.
     */
    shellsToReconnect(connectionKey: string | null, connectedSince: (sessionManagerId: string) => boolean): { processId: string; hostKey: string }[] {
      return [...shells.values()].filter((s) => {
        if (s.cancelled) return false;
        if (connectionKey === null) return true;
        if (!isSameMachine(s.hostKey, connectionKey) || s.status === 'connecting') return false;
        return s.status === 'failed' || !s.sessionManagerId || !connectedSince(s.sessionManagerId);
      }).map(({ processId, hostKey }) => ({ processId, hostKey }));
    },

    /** Connects a machine shell again under its row, so its host hands back the same session. Its listeners hear when it settles. */
    reconnect(processId: string): Promise<void> | undefined {
      const shell = shells.get(processId);
      return shell && !shell.cancelled ? connect(shell) : undefined;
    },

    /**
     * Accepts a command with the CLI's owner: its place in the one cross-machine order. Null when the daemon has no
     * console ops or the CLI's own machine is not known yet (the command then runs with a window-local order); a
     * refusal otherwise.
     */
    async accept(cli: DesktopProcess, hostKey: string, command: string, place: 'inline' | 'pane-right' = 'inline'):
      Promise<{ seq: number; acceptId: string } | ConsoleRefusal | null> {
      const homeHostKey = seedKeyOf(cli);
      if (unsupported.has(cli.id) || !homeHostKey) return null;
      const acceptId = crypto.randomUUID();
      const r = await op('consoleAccept', cli.id, { consoleId: cli.id, homeHostKey, acceptId, hostKey, command, place });
      if (!r.ok && r.refusal.reason === NO_ANSWER) withdrawWhenBack(cli.id, acceptId);
      if (!r.ok) return r.refusal.reason === 'unsupported' ? null : r.refusal;
      const seq = Number(r.value?.entry?.seq);
      return Number.isFinite(seq) && seq > 0 ? { seq, acceptId } : null;
    },

    /** Claims an accepted command before running it (compare-and-set), so it runs once. */
    async claim(cli: DesktopProcess, acceptId: string, to: 'started' | 'failed' | 'cancelled', reason?: string): Promise<boolean> {
      const r = await op('consoleClaim', cli.id, { consoleId: cli.id, acceptId, from: 'waiting', to, ...(reason ? { reason } : {}) });
      return r.ok && r.value?.moved === true;
    },

    /**
     * Claims an accepted command for this window to run now. `mine` runs it, `taken` leaves it to the window that has
     * it, `gone` is a row nobody runs (its machine was closed), and a refusal says why nothing is known (the link dropped): the caller tells the user and runs nothing.
     */
    async claimToRun(cli: DesktopProcess, acceptId: string): Promise<'mine' | 'taken' | 'gone' | ConsoleRefusal> {
      const r = await op('consoleClaim', cli.id, { consoleId: cli.id, acceptId, from: 'waiting', to: 'started' });
      if (r.ok) return r.value?.moved === true ? 'mine' : ranElsewhere(r.value?.entry?.state) ? 'taken' : 'gone';
      if (r.refusal.reason !== LINK_DOWN && r.refusal.reason !== NO_ANSWER) return 'gone';
      withdrawWhenBack(cli.id, acceptId);
      return r.refusal;
    },

    /**
     * The user took an accepted command back before it ran (Ctrl+C): its owner must not start it later. `onTaken` when
     * another window had already taken it to run.
     */
    withdraw(cli: DesktopProcess, acceptId: string, onTaken?: () => void): void {
      withdrawWhenBack(cli.id, acceptId, 'ctrl-c', onTaken);
    },

    /** Test seam. What listens stays: a listener is its owner's to remove, and restore's is registered once per page. */
    _reset(): void {
      toWithdraw.clear();
      stopWatchingLink?.();
      stopWatchingLink = null;
      settings.clear();
      sparesHere.clear();
      shells.clear();
      unsupported.clear();
      shellHere.clear();
      merging.clear();
    }
  };
}

export const consoleStore = createConsoleStore();
