/** What one desktop's terminal view shows: its processes, its panes, what is in front, and the elements they are drawn in. */
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
import { cliOf } from '$lib/stores/console.svelte';
import { hasLivePty } from '$lib/stores/desktop-executions';
import { desktopHomeHost } from '$lib/stores/desktop-home';
import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { clearActionFor } from '$lib/stores/process-clear';
import { resumeActionFor } from '$lib/stores/process-resume-action';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import type { Execution } from '$lib/types';
import { isViewProcess } from '$lib/types/desktop';
import { hostLabelOf } from '$lib/utils/host-name';
import { leaves } from '$lib/utils/pane-layout';

export interface TerminalViewProps {
  readonly desktopId: string | undefined;
  readonly overlay: DesktopOverlayState | undefined;
  readonly layerHidden: boolean;
}

export function createTerminalView(props: TerminalViewProps) {
  // The output area: read when something happens, never rendered from.
  let outputContainer: HTMLDivElement | undefined;
  let terminalEl: HTMLDivElement | undefined = $state();

  // Execution list scoped to this Terminal's own desktop (stable across other
  // desktops' switches). See desktopStore.executionsForDesktop for why this
  // prevents live PTYs being killed/respawned on tab switch.
  const scopedExecutions = $derived(
    props.desktopId ? desktopStore.executionsForDesktop(props.desktopId) : desktopStore.executions
  );

  // What is mounted: the foreground process's blocks, plus the LIVE terminals of the desktop's other
  // processes, parked (display:none). A tab switch then toggles CSS instead of tearing a running
  // TUI down and repainting it from a snapshot. See desktop-executions.ts.
  const renderedExecutions = $derived(
    props.desktopId
      ? desktopStore.renderableExecutionsForDesktop(props.desktopId)
      : scopedExecutions.map((execution) => ({ execution, parked: false, pane: 'main' as const, processId: '' }))
  );

  // A pane layout shows several processes at once, each in its own box (desktop-panes.ts,
  // pane-layout.ts); the clicked one becomes the foreground (and so the target of the command
  // input). Null when the desktop shows one process.
  const paneLayout = $derived(props.desktopId ? desktopStore.visiblePaneLayout(props.desktopId) : null);
  const splitActive = $derived(paneLayout !== null);
  // Every pane of the layout, zoomed or not: a pane hidden by a zoom stays mounted (its terminal
  // keeps running and is not repainted from a snapshot when the zoom ends).
  const paneIds = $derived(leaves(paneLayout?.root));
  const paneLists = $derived.by(() => {
    const lists = new Map<string, Execution[]>();
    for (const r of renderedExecutions) {
      if (r.pane === 'main' || r.pane === 'parked') continue;
      const list = lists.get(r.pane);
      if (list) list.push(r.execution);
      else lists.set(r.pane, [r.execution]);
    }
    return lists;
  });
  const parkedList = $derived(renderedExecutions.filter((r) => r.pane === 'parked'));
  const desktopForSplit = $derived(props.desktopId ? desktopStore.desktops.find((d) => d.id === props.desktopId) : undefined);
  const foregroundId = $derived(desktopForSplit?.foregroundProcessId ?? null);

  /** The desktop's console (docs/features/cli.md), and whether it is what is in front. */
  const cliRow = $derived(cliOf(desktopForSplit));
  const cliInFront = $derived(!!cliRow && foregroundId === cliRow.id);

  /** The desktop's home machine (Decision 3): tiles name it in plain text, any other machine as a chip. */
  const homeHost = $derived(desktopHomeHost(desktopForSplit));
  const processById = $derived(new Map((desktopForSplit?.processes ?? []).map((p) => [p.id, p])));
  // An agent process (a chat) has no executions: its pane is the chat itself (AgentHost).
  const agentIds = $derived(new Set(
    (desktopForSplit?.processes ?? []).filter((p) => p.type === 'agent').map((p) => p.id)));
  const isAgent = (processId: string | null) => !!processId && agentIds.has(processId);
  const agentInFront = $derived(!splitActive && isAgent(foregroundId));
  // A browser panel process likewise: its pane is the page (BrowserHost), mounted in OverlayStack.
  const browserIds = $derived(new Set(
    (desktopForSplit?.processes ?? []).filter((p) => p.type === 'browser').map((p) => p.id)));
  const isBrowser = (processId: string | null) => !!processId && browserIds.has(processId);
  const browserInFront = $derived(!splitActive && isBrowser(foregroundId));
  // A viewer panel process likewise: its pane is the file or folder (ViewerHost), mounted in OverlayStack.
  const viewerIds = $derived(new Set(
    (desktopForSplit?.processes ?? []).filter((p) => p.type === 'viewer').map((p) => p.id)));
  const isViewer = (processId: string | null) => !!processId && viewerIds.has(processId);
  const viewerInFront = $derived(!splitActive && isViewer(foregroundId));
  // A peeled-out panel likewise: its pane is the panel (PanelHost), with Put back (model `pane-tabs`).
  const panelIds = $derived(new Set(
    (desktopForSplit?.processes ?? []).filter((p) => p.type === 'panel').map((p) => p.id)));
  const isPanel = (processId: string | null) => !!processId && panelIds.has(processId);
  /** A layout's terminal that waits for the user's Start: its pane is WaitingTile. */
  const waitingProcess = (processId: string | null) => { const p = processId ? processById.get(processId) : undefined; return p?.waiting ? p : undefined; };
  const waitingInFront = $derived(splitActive ? undefined : waitingProcess(foregroundId));
  const panelInFront = $derived(!splitActive && isPanel(foregroundId));
  /**
   * A shell (console) pane splits from the layout's pane title; a terminal tile, a chat and a page
   * split from their own header's PaneControls, so the title does not repeat them.
   */
  const splitsFromTitle = (processId: string) => {
    const p = processById.get(processId);
    return !!p && p.type !== 'pty' && !isViewProcess(p);
  };

  /**
   * A pane whose process is a terminal tile: its live terminal fills the pane to every edge. Only as the
   * pane's one block — it is laid over the pane, so a second one would be drawn on top of the first.
   */
  const fillsPane = (processId: string, execution: Execution) =>
    processById.get(processId)?.type === 'pty' && hasLivePty(execution);
  let panesEl: HTMLDivElement | undefined = $state();
  // The pane scrollers, by process: follow-the-bottom and the live shelf address them.
  const paneEls: Record<string, HTMLDivElement> = $state({});

  /**
   * The focus the layout reads. A press focuses its pane at once (onpointerdown), but the pane sizes and the command
   * bar keep what the press began under until it is released: moved under the pointer, the press and its release land
   * on different elements and the click never happens — "Back to chat" in an unfocused chat moved 44px (the bar hid
   * as the chat came to the front) between them and did nothing.
   */
  let pressFocus = $state<{ focus: string | null; inputHidden: boolean } | null>(null);

  /**
   * The foreground process of THIS terminal's desktop, when it has a session: a failed reconnect
   * is reported under that id (process-session.ts `failPendingConnect`).
   *
   * The marker is where the user finds out why the pane stopped, and where Retry lives. It renders
   * nothing unless the interruption store has marked this session.
   */
  const frontSessionProcess = $derived.by(() => {
    const desktop = props.desktopId
      ? desktopStore.desktops.find((d) => d.id === props.desktopId)
      : desktopStore.activeDesktop;
    if (!desktop) return undefined;
    const fg = (desktop.foregroundProcessId
      ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
      : undefined) ?? desktop.processes[0];
    return fg?.sessionId ? fg : undefined;
  });

  /** The front process's failed connect when its host needs setup first (HostSetupCard): shown in the output area. */
  const setupFailure = $derived(foregroundId ? restoreStatus.connectFailure(foregroundId) : undefined);

  /** The front process's host, while the helper the user agreed to is on its way there (FirstInstallCard). */
  const sendingTo = $derived.by(() => {
    const p = foregroundId ? processById.get(foregroundId) : undefined;
    const key = p ? processConnectionKey(p) : undefined;
    return p && key && connectionStore.isInstalling(key) ? { key, label: hostLabelOf(key) } : undefined;
  });

  /** The front process when it is already gone, with its Close (process-clear.ts). */
  const endedForeground = $derived.by(() => {
    const desktop = props.desktopId
      ? desktopStore.desktops.find((d) => d.id === props.desktopId)
      : desktopStore.activeDesktop;
    const fg = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
    if (!desktop || !fg) return null;
    const action = clearActionFor(desktop.id, fg.id);
    return action?.removesProcess ? { process: fg, action, resume: resumeActionFor(desktop.id, fg.id) } : null;
  });

  // The shelf runs only while this terminal is on screen. A background desktop is mounted with
  // `display: none` and a covered terminal is `visibility: hidden`: listing their blocks would poll
  // previews and hold the clock for stubs nobody can see, and Ctrl+Alt+L would scroll a terminal
  // the user cannot see and call that a success.
  const shelfActive = $derived((!props.desktopId || props.desktopId === desktopStore.activeDesktopId) && !props.layerHidden);

  const liveSessionOf = (executionId: string) => desktopStore.getLiveInlinePtySession(executionId) ?? undefined;

  const blockElement = (executionId: string) =>
    outputContainer?.querySelector<HTMLElement>(`[data-execution-id="${CSS.escape(executionId)}"]`);

  /** A pane's newest live terminal, if it has one. */
  const newestLivePty = (processId: string) => (paneLists.get(processId) ?? []).filter((e) => hasLivePty(e)).at(-1);

  /**
   * The daemon process ids whose surfaces a pane draws: the tile's own terminal, and every live
   * terminal running inside it (a console's `/tile pwsh`, claude started from its prompt). Each is a
   * program that may post (`surfaces.forProcess`); the layout id is none of them.
   */
  function surfaceOwnersOf(processId: string | null, pane: string): string[] {
    if (!processId) return [];
    const owners = [processById.get(processId)?.daemonProcessId];
    for (const r of renderedExecutions) {
      if (r.pane === pane && hasLivePty(r.execution)) owners.push(liveSessionOf(r.execution.id));
    }
    return owners.filter((x): x is string => !!x);
  }

  function focusPane(processId: string | null) {
    if (props.desktopId && processId && processId !== foregroundId) desktopStore.focusSplitPane(props.desktopId, processId);
  }

  /** A pane drawn as a glance was clicked: focus it, and once it is live, put the keyboard in it. */
  function focusGlance(processId: string) {
    focusPane(processId);
    centerFocus.request(props.desktopId ?? desktopStore.activeDesktopId);
  }

  return {
    get desktopId() { return props.desktopId; },
    get overlay() { return props.overlay; },
    get layerHidden() { return props.layerHidden; },
    get scopedExecutions() { return scopedExecutions; },
    get renderedExecutions() { return renderedExecutions; },
    get paneLayout() { return paneLayout; },
    get splitActive() { return splitActive; },
    get paneIds() { return paneIds; },
    get paneLists() { return paneLists; },
    get parkedList() { return parkedList; },
    get desktopForSplit() { return desktopForSplit; },
    get foregroundId() { return foregroundId; },
    get cliRow() { return cliRow; },
    get cliInFront() { return cliInFront; },
    get homeHost() { return homeHost; },
    get processById() { return processById; },
    get agentInFront() { return agentInFront; },
    get browserInFront() { return browserInFront; },
    get viewerInFront() { return viewerInFront; },
    get waitingInFront() { return waitingInFront; },
    get panelInFront() { return panelInFront; },
    get frontSessionProcess() { return frontSessionProcess; },
    get setupFailure() { return setupFailure; },
    get sendingTo() { return sendingTo; },
    get endedForeground() { return endedForeground; },
    get shelfActive() { return shelfActive; },
    get paneEls() { return paneEls; },
    get outputContainer() { return outputContainer; },
    set outputContainer(value: HTMLDivElement | undefined) { outputContainer = value; },
    get panesEl() { return panesEl; },
    set panesEl(value: HTMLDivElement | undefined) { panesEl = value; },
    get terminalEl() { return terminalEl; },
    set terminalEl(value: HTMLDivElement | undefined) { terminalEl = value; },
    get pressFocus() { return pressFocus; },
    set pressFocus(value: { focus: string | null; inputHidden: boolean } | null) { pressFocus = value; },
    isAgent, isBrowser, isViewer, isPanel, waitingProcess, splitsFromTitle, fillsPane,
    liveSessionOf, blockElement, newestLivePty, surfaceOwnersOf,
    focusPane, focusGlance
  };
}

export type TerminalView = ReturnType<typeof createTerminalView>;
