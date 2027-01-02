/** Files pasted into or let go on the terminal view: to the program, chat or prompt under them, or copied into the session's directory. */
import { untrack } from 'svelte';
import { attachToChat } from '$lib/stores/chat-attachments.svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { terminalFiles } from '$lib/stores/terminal-files.svelte';
import { isViewProcess } from '$lib/types/desktop';
import { appendToInput } from '$lib/utils/append-to-input';
import { getDropEligibilityError, uploadDropped, getDropZoneLabel } from '$lib/utils/drop-upload';
import { droppedItems } from '$lib/utils/dropped-tree';
import { createFileIntake } from '$lib/utils/file-intake.svelte';
import { droppedFiles, isClaimedDrop } from '$lib/utils/host-file-transfer';
import { getHostname } from '$lib/utils/source';
import type { TerminalView } from './terminal-view.svelte';
import type { FullScreen } from './full-screen.svelte';
import type { PaneSizes } from './pane-sizes.svelte';
import { reportTransfer } from './typed-transfers';

export function createFileDrop(term: TerminalView, panes: PaneSizes, screen: FullScreen, focusInput: () => void) {
  /** The console in front, whose command input takes files. A terminal tile takes its own (InlinePtyTerminal). */
  const consoleFiles = $derived(term.foregroundId && desktopStore.commandBoxOf(term.foregroundId) ? term.foregroundId : null);
  $effect(() => {
    const id = consoleFiles;
    if (!id) return;
    return untrack(() => terminalFiles.shown(id, (text) => desktopStore.setInputOf(id, appendToInput(desktopStore.inputOf(id), text))));
  });
  /**
   * The way to a process's host, wherever the process is by then. For the desktop's console: the machine its prompt runs on now
   * (console-target.ts), also when the prompt is put on another one while the files are on their way.
   */
  function managerOf(id: string | null): () => string | undefined {
    const cli = id ? term.processById.get(id) : undefined;
    const hostKey = cli && term.cliRow?.id === cli.id ? consoleStore.targetOf(cli)?.hostKey : undefined;
    if (!hostKey) return () => (id ? desktopStore.sessionManagerOfSource(id) : undefined);
    return () => {
      const now = term.processById.get(cli!.id);
      return consoleStore.sessionManagerOf(consoleStore.machinesOf(now).find((m) => m.hostKey === hostKey), now);
    };
  }
  const consoleIntake = createFileIntake({
    takes: () => consoleFiles !== null,
    attach: (files, folders) => terminalFiles.attach(consoleFiles, managerOf(consoleFiles), files, folders),
    offer: (files) => terminalFiles.offer(consoleFiles, managerOf(consoleFiles), files)
  });

  // --- Drag-and-drop file upload ---

  let dragOverCount = $state(0);
  let showDropZone = $derived(dragOverCount > 0);

  /** The pane files are dragged over, by its process. */
  let dragPane = $state<string | null>(null);
  /** Whose files they are: in a split each pane takes what is let go on it, also one that is not in front. */
  function paneUnder(event: DragEvent): string | null {
    return (event.target as Element | null)?.closest?.<HTMLElement>('[data-testid="layout-pane"]')?.dataset.processId ?? null;
  }
  /** The program shown in place of its console, whose prompt is then not on screen: in a small pane, or full screen. */
  function programShown(proc: { id: string; type: string }): string | undefined {
    if (proc.type === 'pty') return undefined;
    const shown = screen.fullscreenExecutionId !== null && proc.id === term.foregroundId ? screen.fullscreenExecutionId
      : panes.modeOf(proc.id) !== 'live' ? term.newestLivePty(proc.id)?.id : undefined;
    return shown && term.liveSessionOf(shown);
  }
  /** A console's program can run on another machine than the console. */
  const managerOfProgram = (program: string) => {
    const ranOn = term.renderedExecutions.find((r) => term.liveSessionOf(r.execution.id) === program)?.execution.sessionManagerId;
    return () => processStore.getProcess(program)?.sessionManagerId ?? ranOn ?? desktopStore.sessionManagerOfSource(program);
  };
  const processOfDrag = (pane: string | null) => (pane ? term.processById.get(pane) : undefined) ?? desktopStore.activeForegroundProcess;

  const dropZoneLabel = $derived.by(() => {
    const proc = processOfDrag(dragPane);
    const env = environmentStore.getInfo(proc?.sessionId);
    const program = proc && programShown(proc);
    const manager = proc ? (program ? managerOfProgram(program) : managerOf(proc.id))() : undefined;
    const hostname = getHostname(manager) ?? env?.hostname;
    // Only a console takes a folder.
    const cwd = proc?.type === 'pty' || program ? undefined : sessionManagerStore.getCwd(manager);
    return getDropZoneLabel(hostname, cwd);
  });

  /** A drop on a chat's pane is the chat's (or nothing): files never upload to the shell from it. */
  function inAgentHost(event: Event): boolean {
    return !!(event.target as HTMLElement | null)?.closest?.('.agent-host');
  }

  function handleDragEnter(event: DragEvent) {
    if (inAgentHost(event)) return;
    if (!event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    dragOverCount++;
  }

  function handleDragOver(event: DragEvent) {
    if (inAgentHost(event)) return;
    if (!event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = 'copy';
    dragPane = paneUnder(event);
  }

  function handleDragLeave(event: DragEvent) {
    if (inAgentHost(event)) return;
    dragOverCount = Math.max(0, dragOverCount - 1);
  }

  function handleDrop(event: DragEvent) {
    if (inAgentHost(event)) return;
    event.preventDefault();
    dragOverCount = 0;
    // A terminal block under the pointer took it: its program gets the path (pty-setup.ts).
    const pane = paneUnder(event);
    if (isClaimedDrop(event)) {
      // The keyboard goes with the file, as it does for one let go beside the block.
      if (term.splitActive && pane && pane !== term.foregroundId && (event.target as Element).closest('.inline-pty')) term.focusGlance(pane);
      return;
    }

    if (!event.dataTransfer) return;

    const proc = processOfDrag(pane);
    const nothingTakesIt = () =>
      notificationStore.showToast('Nothing here takes files', 'Drop them on a terminal, a chat or a command input.', 'error');
    const toFront = (id: string) => { if (term.splitActive && id !== term.foregroundId) term.focusGlance(id); };
    // A chat's small pane shows its last line only, so its own drop is not under the pointer.
    if (isViewProcess(proc)) {
      const chat = proc?.type === 'agent' ? term.overlay?.chatForProcess(proc.id)?.session : undefined;
      if (!chat) return nothingTakesIt();
      const { files, folders } = droppedFiles(event.dataTransfer);
      attachToChat(chat, files, folders);
      return toFront(proc!.id);
    }
    // Files (no folder among them) are ATTACHED, as a paste is: put on the session's host, and their paths go at the
    // prompt — the same as a drop on a terminal and the phone's attach button (host-file-transfer.ts). On a console, a drop
    // that holds a folder is copied whole into the session's directory; a terminal's program takes no folder, and the user is told.
    const dropped = droppedFiles(event.dataTransfer);
    const shown = proc && programShown(proc);
    const manager = proc ? (shown ? managerOfProgram(shown) : managerOf(proc.id)) : () => undefined;
    if (proc && (proc.type === 'pty' || shown || (dropped.files.length && !dropped.folders))) {
      // Beside a terminal tile, on its pane: the tile's program gets them, under the id its terminal draws them by.
      const tileOver = proc.state === 'exited' || (!!proc.daemonProcessId && interruptions.reasonFor(proc.daemonProcessId) === 'daemon-restarted');
      const taker = proc.type === 'pty' ? (tileOver ? null : proc.daemonProcessId) : shown ?? (desktopStore.commandBoxOf(proc.id) ? proc.id : null);
      if (taker === null) return nothingTakesIt();
      terminalFiles.attach(taker, manager, dropped.files, dropped.folders);
      if (term.splitActive && proc.id !== term.foregroundId) term.focusGlance(proc.id);
      else if (proc.type !== 'pty' && !shown) focusInput();
      return;
    }

    // In front first: the copy is reported where it was let go.
    if (term.splitActive && proc) term.focusPane(proc.id);
    const smId = manager();
    const eligibilityError = getDropEligibilityError(smId);
    if (eligibilityError || !smId) {
      desktopStore.addSystemInfo('(file drop)', eligibilityError ?? 'No active session');
      return;
    }

    // Files and folders alike go into the session's current directory, as one upload.
    const targetDir = sessionManagerStore.getCwd(smId);
    if (!targetDir) {
      desktopStore.addSystemInfo('(file drop)', 'The session has no known working directory yet');
      return;
    }
    const items = droppedItems(event.dataTransfer);
    reportTransfer('(file drop)', 'Upload', uploadDropped(items, targetDir, manager), desktopStore.captureExecutionTarget() ?? undefined, targetDir);
    desktopStore.addSystemInfo(
      '(file drop)',
      `Uploading ${items.names.length} item${items.names.length > 1 ? 's' : ''} to ${targetDir}: ${items.labels.join(', ')}`
    );
  }

  return {
    get consoleFiles() { return consoleFiles; },
    get showDropZone() { return showDropZone; },
    get dropZoneLabel() { return dropZoneLabel; },
    consoleIntake, handleDragEnter, handleDragOver, handleDragLeave, handleDrop
  };
}
