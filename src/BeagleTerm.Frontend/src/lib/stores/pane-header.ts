/**
 * What a pane's own header says when it is not a terminal tile (a console pane, an agent chat, a page or a file view):
 * the same row as a tile's (TileHeader), from the same accessors.
 *
 * A console pane (the CLI wrapper) and a live terminal started at its prompt (`claude` typed at it, an xterm block)
 * are two identities, never merged. The console pane's header names the SHELL and its machine and says no place: the
 * prompt line at the pane's foot already shows the shell's directory and branch, so a place here would only repeat it
 * — and it must never borrow the terminal's place. The terminal's own block header says ITS project, branch,
 * directory and machine. (The pane header used to show the running program's place while the block left its own out,
 * which put the program's identity on the shell's row.)
 */
import { tabHostKey, tabHostLabel, type ShellStatus } from './console.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { AgentChatSlot } from './desktop-overlay.svelte';
import { processInBackground, terminalPlace, type PlaceView } from './process-identity';
import { LOCAL_CONNECTION_KEY } from './connection.svelte';
import { processActivity } from './process-activity.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { hostTitleOf } from '$lib/utils/host-name';
import { machineLabel, paneTileState, type MachineLabel, type TileState } from '$lib/utils/tile-header';
import { agentTitleFacts, formatTileTitle, programFirst, programOf, tileTitleLabel, type TileTitle } from '$lib/utils/tile-title';
import { settingsStore } from './settings.svelte';
import { consoleLink, consoleMachine, isConsole } from './console-identity';
import { CONSOLE_NAME } from '$lib/utils/console-face';
import type { ActivityState } from '$lib/utils/activity-state';

export interface PaneHeaderFacts {
  name: string;
  state: TileState;
  glyph?: string;
  /** The desktop's console, which wears its own icon. */
  console?: { link: ShellStatus };
  /** The place, when the title shows a piece of it (the place card hangs on that piece). */
  place: PlaceView | null;
  machine: MachineLabel | null;
  /** The title, from the header's template (a console pane's, or a terminal's: Settings → Tile titles). */
  title: TileTitle;
  label: string;
}

export function paneHeaderFacts(f: {
  process: DesktopProcess;
  chat?: AgentChatSlot;
  /**
   * A live terminal started at this pane's prompt is in front: only the orb's resting kind follows it (an idle agent
   * is a ring, not a boxed prompt). Its place is never borrowed — the pane says the shell's own.
   */
  fronted?: boolean;
  state?: ActivityState;
  homeHost: string | null;
  /** The template, for a preview or a test; otherwise the setting for this kind of header. */
  template?: string;
  /** A panel of this command is shown elsewhere: the title names the program first (`programFirst`). */
  besidePanels?: boolean;
}): PaneHeaderFacts {
  const p = f.process;
  const name = isConsole(p) ? CONSOLE_NAME : p.name ?? '';
  if (isViewProcess(p)) {
    const state: TileState = { orb: 'pending', word: null, label: p.type, tone: null };
    const title = formatTileTitle('{name}', { name });
    return { name, state, glyph: p.type === 'browser' ? '◫' : '▤', place: null, machine: null, title, label: name };
  }
  const hostKey = tabHostKey(p);
  const sm = p.sessionManagerId ? sessionManagerStore.getSessionManager(p.sessionManagerId) : undefined;
  const place = terminalPlace(p, f.chat);
  // The console wrapper has its own template, whose default shows no place (its prompt line does); an agent chat or a
  // tile's pane is a terminal's own identity. Either way the pane's place is its OWN process's, never a terminal's.
  const shell = p.type === 'powershell';
  const state = paneTileState(f.state, p.type === 'agent' || !!f.fronted ? 'agent' : 'shell', processInBackground(p));
  // A console says the machine its next command runs on, which need not be its own.
  const target = isConsole(p) ? consoleMachine(p) : undefined;
  const host = target?.label ?? tabHostLabel(p, sm?.hostLabel ?? p.source?.hostname ?? null);
  // `local` stored as a remote tab's own machine is not where the tab is (console.svelte.ts `machinesOf`).
  const named = target && !(target.home && target.hostKey === LOCAL_CONNECTION_KEY) ? target.hostKey : hostKey;
  const hostTitle = !named ? host : named === hostKey ? hostTitleOf(named, sm?.hostLabel) : hostTitleOf(named);
  const machine = machineLabel({ host, hostTitle, home: f.homeHost, remote: place.remoteHost });
  const known = place.source ? place : null;
  const configured = f.template ?? (shell ? settingsStore.tileTitleShell : settingsStore.tileTitleTerminal);
  const template = f.besidePanels && !shell ? programFirst(configured) : configured;
  // A chat's label is what it was asked; a terminal's is the daemon's. A console pane never borrows what runs in it.
  const daemonId = p.daemonProcessId ?? p.id;
  const said = p.type === 'agent' ? { title: name }
    : shell ? {} : agentTitleFacts(processActivity.get(daemonId)?.agent, processActivity.nameOf(daemonId));
  const title = formatTileTitle(template, {
    name, ...said, project: place.project, branch: place.branch, host: machine, place: known, process: programOf(p.command), state
  });
  const label = tileTitleLabel(title, { name, state: state.label, cwd: shell ? null : known?.cwd });
  return { name, state, ...(isConsole(p) ? { console: { link: consoleLink(p) } } : {}), place: title.placeKey ? known : null, machine, title, label };
}

/**
 * The one name a command goes by beside its panels — its tab when no header is lent to it, the "from …" of a panel
 * peeled out of it, the lead of its header as a CLI tab: its program (`/tmp/…/ai-usage --open` → `ai-usage`), as the
 * sidebar and the dock call it; a shell or view by its own name.
 */
export function processHeaderName(process: DesktopProcess): string {
  if (isConsole(process)) return CONSOLE_NAME;
  return (process.type === 'pty' ? programOf(process.name) : null) || process.name || 'Terminal';
}
