<script lang="ts">
  import { remoteTerminalCommand } from '$lib/utils/remote-terminal-command';
  import EmptyStateTip from './assist/EmptyStateTip.svelte';
  import StartPage from './StartPage.svelte';
  import { restoreResults } from '$lib/stores/restore-results.svelte';
  import { lineFor } from '$lib/utils/start-found';
  import { assistOn, assistTips } from '$lib/stores/assist-preferences.svelte';
  import { frontKindOf } from '$lib/utils/placeholder';
  import { transferEnd } from '$lib/utils/transfer-end';
  import { centerFocus, serveCenterFocus } from '$lib/stores/center-focus.svelte';
  import type { CenterFocusSpec } from '$lib/utils/center-focus';
  import { ptyFillRequest } from '$lib/stores/pty-fill-request.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { processRingFlow } from '$lib/stores/process-identity';
  import { hasLivePty } from '$lib/stores/desktop-executions';
  import { handles, leaves, neighbor, rects, splitSizesAt, type Direction, type PaneHandle } from '$lib/utils/pane-layout';
  import { autoSizeLayout, paneModes, type PaneMode } from '$lib/utils/pane-sizing';
  import { processActivityState } from '$lib/utils/process-activity-state';
  import type { ActivityState } from '$lib/utils/activity-state';
  import { highlightsQuestion } from '$lib/utils/question-placement';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { hiddenNeedingAttention } from '$lib/utils/hidden-attention';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { processSuspension } from '$lib/stores/process-suspension.svelte';
  import { chatActivityState } from '$lib/stores/ai-chat.svelte';
  import { activityClock } from '$lib/stores/activity-clock.svelte';
  import { lastOutputLine } from '$lib/utils/live-shelf';
  import StateRing from './StateRing.svelte';
  import PaneGlance from './PaneGlance.svelte';
  import { onMount, tick, setContext, flushSync, untrack } from 'svelte';
  import { isPaneNavChord, inPaneLayout, shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { inlinePtyProcessOf } from '$lib/stores/desktop-shared';
  import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
  import { normalizeBrowserAddress } from '$lib/utils/browser-bridge-client';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { ptyStore } from '$lib/stores/pty.svelte';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { missingFileLine } from '$lib/stores/view-command';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { getHostname } from '$lib/utils/source';
  import { getDesktopLifecycle } from '$lib/utils/desktop-lifecycle';
  import CommandInput from './CommandInput.svelte';
  import ExecutionBlock from './ExecutionBlock.svelte';
  import TileMoveButton from './TileMoveButton.svelte';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { composeBlockCopy, copySourcesIn } from '$lib/utils/block-copy';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import PaneControls from './PaneControls.svelte';
  import ContextMenu, { type ContextMenuItem } from './ContextMenu.svelte';
  import { portal } from '$lib/actions/portal';
  import { endProcess, closeActFor, type CloseAct } from '$lib/stores/process-close';
  import { connectionStore, processConnectionKey } from '$lib/stores/connection.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { desktopHomeHost } from '$lib/stores/desktop-home';
  import { paneHeaderFacts, type PaneHeaderFacts } from '$lib/stores/pane-header';
  import TileHeader from './TileHeader.svelte';
  import CountMark from './marks/CountMark.svelte';
  import { processMessages } from '$lib/stores/process-messages.svelte';
  import { openMessages, terminalIdsOf } from '$lib/stores/terminal-marks';
  import { unreadWords } from '$lib/utils/unread-messages';
  import PaneCloseButton from './PaneCloseButton.svelte';
  import { closeTerminalBlockAct } from '$lib/stores/process-close';
  import { processDrag } from '$lib/stores/process-drag-live';
  import { inputMode } from '$lib/stores/input-mode.svelte';
  import { dropZoneAt } from '$lib/utils/pane-drop';
  import ConsoleDropBar, { type BarTarget } from './ConsoleDropBar.svelte';
  import PaneSplitButtons from './PaneSplitButtons.svelte';
  import EndedProcessBar from './EndedProcessBar.svelte';
  import EndedTileActions from './EndedTileActions.svelte';
  import { resumeActionFor } from '$lib/stores/process-resume-action';
  import AgentHost from './AgentHost.svelte';
  import BrowserHost from './BrowserHost.svelte';
  import ViewerHost from './ViewerHost.svelte';
  import PaneTabs from './PaneTabs.svelte';
  import PanelHost from './PanelHost.svelte';
  import { peelTab, closeCliTab, cliCanLeave, SIDE_PANEL, takeOutShown } from '$lib/stores/pane-tab-peel';
  import { panelsOfPane } from '$lib/stores/panel-views.svelte';
  import { isViewProcess } from '$lib/types/desktop';
  import { clearActionFor } from '$lib/stores/process-clear';
  import ConnectionDoctor from './ConnectionDoctor.svelte';
  import DropZone from './DropZone.svelte';
  import { parseTransferCommand } from '$lib/utils/transfer-commands';
  import { launchAsking, programOf as launchedProgram } from '$lib/stores/launch-confirm.svelte';
  import { takeCwdOption } from '$lib/utils/agent-cwd-option';
  import { resolveAgentStartDir } from '$lib/stores/agent-start-dir';
  import { parsePathArguments, parseSinglePathArgument } from '$lib/utils/path-arguments';
  import { transferStore, type TransferOutcome } from '$lib/stores/transfer.svelte';
  import { resolveHostPath } from '$lib/utils/host-path';
  import { getDropEligibilityError, uploadDropped, getDropZoneLabel } from '$lib/utils/drop-upload';
  import { droppedItems } from '$lib/utils/dropped-tree';
  import { attachToChat } from '$lib/stores/chat-attachments.svelte';
  import { droppedFiles, isClaimedDrop } from '$lib/utils/host-file-transfer';
  import { processStore } from '$lib/stores/process.svelte';
  import { terminalFiles } from '$lib/stores/terminal-files.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import ChatAttachmentList from './ai/ChatAttachmentList.svelte';
  import { appendToInput } from '$lib/utils/append-to-input';
  import { createFileIntake } from '$lib/utils/file-intake.svelte';
  import { pickLocalPaths, type PickKind } from '$lib/utils/pick-local-paths';
  import { classifyUnknownSlashCommand, slashHelpText } from '$lib/utils/ai-commands';
  import { parseCommandLine, stripShellPrefix } from '$lib/utils/command-line';
  import { parseAcpCommand, readAcpAgentMenu, type AcpAgentMenu } from '$lib/utils/acp-command';
  import { tryRequest } from '$lib/stores/rpc';
  import AcpAgentPicker from './AcpAgentPicker.svelte';
  import { launchArgv, type SpawnedLaunch } from '$lib/stores/launch';
  import { parseTileCommand, type TileArgv } from '$lib/utils/desktop-pty-tile';
  import { parseTaskCommand, type TaskCommand } from '$lib/utils/task-command';
  import { taskStore } from '$lib/stores/tasks.svelte';
  import { resolveTileTarget, ptyTiles, type TileRef } from '$lib/utils/tile-target';
import type { Execution } from '$lib/types';
  import type { EnhanceKey, ExecutionTarget, PtyRouteHandler } from '$lib/stores/execution-actions.svelte';
  import { queueStopControl } from '$lib/utils/execution-stop';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import LiveShelf from './LiveShelf.svelte';
  import PaneCorner from './PaneCorner.svelte';
  import { wayTo, type ConsoleLive, type MovedItem } from '$lib/stores/console-live-items';
  import HostSetupCard from './HostSetupCard.svelte';
  import FirstInstallCard from './FirstInstallCard.svelte';
  import { plainInstead, sendHelper } from '$lib/utils/first-install';
  import { isFirstInstall } from '$lib/utils/first-install-text';
  import ConsoleHeader from './ConsoleHeader.svelte';
  import { cleanLine } from '$lib/utils/live-shelf';
  import { consoleMoves, type MoveStub } from '$lib/stores/console-moves.svelte';
  import { consoleStore, cliOf } from '$lib/stores/console.svelte';
  import { addToActiveConsole, foldShell } from '$lib/stores/console-add';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import { consoleDispatch } from '$lib/stores/console-dispatch.svelte';
  import { planList, lastOutputLine as lastLineOf, failureTail as failureTailOf } from '$lib/utils/console-list';
  import { SvelteSet } from 'svelte/reactivity';
  import { cardSizes, focusCeilingPx } from '$lib/utils/console-cards';
  import SurfaceStrip from './surfaces/SurfaceStrip.svelte';
  import AgentCarousel from './surfaces/AgentCarousel.svelte';
  import PostMarker from './posts/PostMarker.svelte';
  import { agentDetail } from '$lib/stores/agent-detail.svelte';
  import { liveShelfVisibility, observeVisibility } from '$lib/stores/live-shelf.svelte';
  import { followsAfterResize } from '$lib/utils/live-shelf';
  import { attachStickToBottom, STICK_THRESHOLD_PX, type StickToBottom } from '$lib/utils/stick-to-bottom';
  import { endsWithNewBlock, submitTimes } from '$lib/utils/pane-follow';
  import { onRevealLatest, revealLatestAfterLayout } from '$lib/utils/reveal-latest';
  import type { DesktopOverlayState } from '$lib/stores/desktop-overlay.svelte';

  // Connection doctor state
  let doctorHost = $state<string | null>(null);

  // PTY command types for different modes
  type PtyCommandType = 'shell' | 'claude' | 'acp' | 'edit';

  interface ParsedPtyCommand {
    type: PtyCommandType;
    command?: string;
    args: string[];
    label?: string; // Display label for the PTY header
    initialPrompt?: string; // For /claude (and Ctrl+H's /acp chat)
    host?: string; // Remote host URI for /ssh, /docker, /wsl
    cwd?: string; // `--cwd <path>` for /claude and /acp, as typed (the host resolves it)
    cwdError?: string; // Why a `--cwd` could not be read
  }

  /**
   * Parse PTY-related slash commands.
   * /x           -> shell mode (default shell)
   * /x htop      -> shell mode with command
   * /claude      -> Claude CLI interactive mode
   * /claude -v   -> Claude CLI with verbose flag
   * /edit file   -> Edit file with $EDITOR or nano
   */
  function parsePtyCommand(input: string): ParsedPtyCommand | null {
    const trimmed = input.trim();

    // /x command - shell mode
    if (trimmed === '/x' || trimmed.match(/^\/x\s/)) {
      const afterCmd = trimmed.startsWith('/x ') ? trimmed.slice(3).trim() : '';
      const parts = afterCmd ? parseCommandLine(afterCmd) : [];
      return {
        type: 'shell',
        command: parts[0],
        args: parts.slice(1),
        label: parts[0] || '(shell)'
      };
    }

    // /claude command - Claude CLI interactive mode
    // Text after /claude becomes the initial prompt, not CLI args
    if (trimmed === '/claude' || trimmed.match(/^\/claude\s/)) {
      // `/claude --cwd <path> [prompt]`, or `/claude <folder> [prompt]`: the agent starts there instead of the session's
      // directory (§6.3); a relative folder is the session's, and one that does not exist is an error.
      const opt = takeCwdOption(trimmed.startsWith('/claude ') ? trimmed.slice(8) : '', { folderFirst: true });
      return {
        type: 'claude',
        command: 'claude',
        args: [], // No extra CLI args - use standard JSON streaming mode
        initialPrompt: opt.rest || undefined,
        label: 'Claude CLI',
        ...(opt.cwd ? { cwd: opt.cwd } : {}),
        ...(opt.error ? { cwdError: opt.error } : {})
      };
    }

    // /acp <name> - an Agent Client Protocol agent named on the line (acp-command.ts). The host resolves the name
    // through its agent registry (copilot -> `--acp --stdio`, cursor -> `agent acp`, …) and runs an unknown name as
    // that CLI; arguments typed after it pass through verbatim. `/acp --cwd <path> <name>` starts it there instead
    // of the session's directory (§6.3). Bare `/acp` never gets here: it asks the host first (startBareAcp) and
    // opens the picker.
    const acp = parseAcpCommand(trimmed);
    if (acp?.kind === 'named') {
      return {
        type: 'acp',
        command: acp.command,
        args: acp.args,
        label: acp.label,
        ...(acp.cwd ? { cwd: acp.cwd } : {}),
        ...(acp.cwdError ? { cwdError: acp.cwdError } : {})
      };
    }

    // /edit command - launch editor
    if (trimmed === '/edit' || trimmed.match(/^\/edit\s/)) {
      const afterCmd = trimmed.startsWith('/edit ') ? trimmed.slice(6).trim() : '';
      // Paths, not a command line: `C:\Users\me\a.txt` keeps its backslashes (path-arguments.ts).
      const read = afterCmd ? parsePathArguments(afterCmd) : null;
      const parts = read?.ok ? read.paths.filter((p) => p !== '') : [];

      if (parts.length === 0) {
        // No file specified - show error (handled in execute)
        return {
          type: 'edit',
          command: undefined,
          args: [],
          label: 'Editor'
        };
      }

      // Use $EDITOR, nano, vim, or vi (in that order)
      // The actual editor resolution happens on the backend
      return {
        type: 'edit',
        command: undefined, // Backend will resolve editor
        args: parts, // File path(s) to edit
        label: `Edit: ${parts[0]}`
      };
    }

    // /wsl and /workspace are handled in executeSessionCommand (PowerShell via workspace server)
    // Only PTY-specific commands remain here

    return null;
  }

  /**
   * Brings a PTY tile to the front: its desktop becomes the active tab and the tile its
   * foreground process. What `/attach` and `/fg` mean for a tile — it already has its own
   * terminal, so attaching a second block to the same process would take the pipe from it.
   * The confirmation lands in the tab the command was typed into, before the switch.
   */
  function bringTileForward(command: string, ref: TileRef) {
    desktopStore.addCommandInfo(command, `Foregrounded "${ref.tile.name}"`);
    desktopStore.setActiveDesktop(ref.desktopId);
    desktopStore.foregroundProcess(ref.desktopId, ref.tile.id);
  }

  /** The PTY tile in front on the active desktop, with its desktop — the "current session". */
  function activeTile(): TileRef | null {
    const desktopId = desktopStore.activeDesktopId;
    const tile = desktopStore.activePtyProcess;
    return desktopId && tile ? { desktopId, tile } : null;
  }

  /**
   * Parse and execute session management slash commands.
   * Returns true if the command was handled, false otherwise.
   */
  function executeSessionCommand(command: string): boolean {
    const trimmed = command.trim();
    const parts = trimmed.split(/\s+/);
    const cmd = parts[0]?.toLowerCase();
    const rest = parts.slice(1).join(' ').trim();

    switch (cmd) {
      case '/help': {
        const helpText = slashHelpText();
        desktopStore.addCommandInfo(command, helpText);
        return true;
      }

      case '/sessions':
      case '/ls': {
        const all = desktopStore.ptyProcesses;
        if (all.length === 0) {
          desktopStore.addCommandInfo(command, 'No sessions');
        } else {
          const lines = all.map((p, i) => {
            const active = p.id === desktopStore.activePtyProcess?.id ? ' *' : '';
            const host = getHostname(p.sessionManagerId) ? ` [${getHostname(p.sessionManagerId)}]` : '';
            return `  ${i}: ${p.name} (${p.state})${host} pid=${p.pid ?? 'N/A'}${active}`;
          });
          desktopStore.addCommandInfo(command, lines.join('\n'));
        }
        return true;
      }

      // These resolve a tile by what a current tile actually carries (utils/tile-target.ts): its
      // own id, its daemon process, its name. They resolved on the legacy `sessionId`, which a
      // tile from process:spawn or restore never has — so each one failed, and a by-name match
      // was refused with `undefined` as the reason.
      case '/detach': {
        const ref = activeTile();
        if (!ref) {
          desktopStore.addCommandError(command, 'No active PTY session to detach');
          return true;
        }
        // Detaching keeps the process running and takes it off screen. A legacy pty:* session
        // is detached in its own id-space; a tile is backgrounded, which is the same act.
        if (ref.tile.sessionId) desktopStore.detachPtySession(ref.tile.sessionId);
        else desktopStore.dockProcess(ref.desktopId, ref.tile.id);
        desktopStore.addCommandInfo(command, `Detached "${ref.tile.name}"`);
        return true;
      }

      case '/attach': {
        if (!rest) {
          desktopStore.addCommandInfo(command, 'Usage: /attach <name|id>');
          return true;
        }
        const resolved = resolveTileTarget(desktopStore.desktops, rest);
        if (!resolved.ok) {
          desktopStore.addCommandError(command, resolved.error);
          return true;
        }
        bringTileForward(command, resolved.ref);
        return true;
      }

      case '/kill': {
        if (!rest) {
          desktopStore.addCommandInfo(command, 'Usage: /kill <name|id>');
          return true;
        }
        const resolved = resolveTileTarget(desktopStore.desktops, rest);
        if (!resolved.ok) {
          desktopStore.addCommandError(command, resolved.error);
          return true;
        }
        // killProcess ends the tile's daemon process (by its session manager), releases its
        // session, and removes the tile.
        desktopStore.killProcess(resolved.ref.desktopId, resolved.ref.tile.id);
        desktopStore.addCommandInfo(command, `Killed session "${resolved.ref.tile.name}"`);
        return true;
      }

      case '/rename': {
        if (!rest) {
          desktopStore.addCommandInfo(command, 'Usage: /rename <new-name>');
          return true;
        }
        const ref = activeTile();
        if (!ref) {
          desktopStore.addCommandError(command, 'No active PTY session to rename');
          return true;
        }
        if (ref.tile.sessionId) desktopStore.renamePtySession(ref.tile.sessionId, rest);
        else desktopStore.renameProcess(ref.desktopId, ref.tile.id, rest);
        desktopStore.addCommandInfo(command, `Renamed session to "${rest}"`);
        return true;
      }

      case '/browser': {
        const desktopId = desktopStore.activeDesktopId;
        const url = normalizeBrowserAddress(rest);
        if (!desktopId || !url) {
          desktopStore.addCommandInfo(command, 'Usage: /browser <url>   e.g. /browser localhost:5173');
          return true;
        }
        browserPanelStore.open(desktopId, url).then(
          (panel) => desktopStore.addCommandInfo(command, `Opened ${panel.url}`),
          (e) => desktopStore.addCommandError(command, e instanceof Error ? e.message : 'Could not open the page')
        );
        return true;
      }

      case '/wsl': {
        const desktopId = desktopStore.activeDesktopId;
        if (!desktopId) return true;
        const distro = rest || undefined;
        const uri = distro ? `wsl://${distro}` : 'wsl://';
        // The same path the connection picker takes: a visible stub while the connect is out, a
        // toast and a retry when it fails, and a disconnect if the tab is gone by the time it
        // lands. The hand-rolled connect this replaced had none of the three — `/wsl NoSuchDistro`
        // cleared the input and did nothing.
        // One CLI per desktop (docs/features/cli.md): the machine joins the CLI and becomes its target. A daemon
        // without console ops keeps the old tab.
        if (addMachineToCli(command, { kind: 'wsl', uri, label: distro ?? 'WSL', detail: 'WSL' })) return true;
        desktopStore.createAndConnectProcess(desktopId, 'wsl', uri, distro ?? 'WSL', { byUser: true });
        return true;
      }

      case '/workspace': {
        if (!rest) {
          // /workspace with no args: show connected workspaces
          const connections = ptyStore.workspaceConnections;
          if (connections.size === 0) {
            desktopStore.addCommandInfo(command, 'No workspace connections. Usage: /workspace user@host');
          } else {
            const lines: string[] = [];
            connections.forEach((conn, host) => {
              const sessionCount = conn.sessions.length;
              lines.push(`  ${host} (${conn.status}) - ${sessionCount} session${sessionCount !== 1 ? 's' : ''}`);
            });
            desktopStore.addCommandInfo(command, lines.join('\n'));
          }
          return true;
        }
        // /workspace user@host: create PowerShell session via workspace server
        const desktopId = desktopStore.activeDesktopId;
        if (!desktopId) return true;
        // `workspace://`, not `ssh://`: only the workspace scheme has a session server behind it
        // (ssh:// is raw-PTY-only), so the ssh:// this used to send was refused by sm:connect
        // every time — and with no failure handler, silently. See the /wsl case above.
        // The address may be typed with its scheme.
        const address = rest.replace(/^(?:workspace|ssh):\/\//, '');
        if (addMachineToCli(command, { kind: 'ssh', uri: `workspace://${address}`, label: address, detail: 'SSH' })) return true;
        desktopStore.createAndConnectProcess(desktopId, 'ssh', `workspace://${address}`, address, { byUser: true });
        return true;
      }

      case '/bg': {
        desktopStore.addCommandInfo(command, 'PTY sessions are now inline. Use the collapse button to minimize a block.');
        return true;
      }

      case '/doctor': {
        if (!rest) {
          // Auto-detect host from active process
          const activeDesktop = desktopStore.activeDesktop;
          const activeProc = activeDesktop?.foregroundProcessId
            ? activeDesktop.processes.find((p) => p.id === activeDesktop.foregroundProcessId)
            : undefined;
          const autoSm = activeProc?.sessionManagerId ? sessionManagerStore.getSessionManager(activeProc.sessionManagerId) : undefined;
          const autoHost = autoSm?.connectionKind === 'wsl' ? autoSm.connectionUri ?? undefined : undefined;
          if (!autoHost) {
            desktopStore.addCommandInfo(command, 'Usage: /doctor <host>\nExample: /doctor workspace://user@host or /doctor wsl://Ubuntu');
            return true;
          }
          doctorHost = autoHost;
        } else {
          // Add scheme if missing
          let host = rest;
          if (!host.includes('://')) {
            host = `workspace://${host}`;
          }
          doctorHost = host;
        }
        desktopStore.addCommandInfo(command, `Running diagnostics for ${doctorHost}...`);
        return true;
      }

      case '/report': {
        reportDialog.show();
        return true;
      }

      case '/feedback': {
        feedbackDialog.show(trimmed.slice(cmd.length).trim());
        return true;
      }

      case '/view': {
        // The text as typed, not `rest`: that is re-joined from a whitespace split.
        const arg = parseSinglePathArgument(trimmed.slice(cmd.length), 'Usage: /view <filepath>');
        if (!arg.ok) {
          desktopStore.addCommandInfo(command, arg.error);
          return true;
        }
        // The console the command was typed in, held across the wait for the host's answer.
        const target = desktopStore.captureExecutionTarget();
        void missingFileLine(arg.path, getActiveContext().sessionManagerId).then((missing) => {
          if (missing) desktopStore.addCommandError(command, missing, target ?? undefined);
          else onViewRequest?.(arg.path, target?.processId);
          flushSync();
        });
        return true;
      }

      case '/db': {
        const arg = parseSinglePathArgument(trimmed.slice(cmd.length), 'Usage: /db <path-to-sqlite-file>');
        if (!arg.ok) {
          desktopStore.addCommandInfo(command, arg.error);
          return true;
        }
        // Routed to the foreground session — the one this prompt runs commands on — so a WSL/SSH
        // tab browses a database on ITS host. The path is made absolute here because db:connect
        // requires one (the file:* verbs behind /edit resolve on the daemon instead).
        const ctx = getActiveContext();
        const path = resolveHostPath(arg.path, sessionManagerStore.getCwd(ctx.sessionManagerId));
        if (!path) {
          desktopStore.addCommandError(command, `Cannot resolve "${arg.path}": the session's working directory is not known yet. Use an absolute path.`);
          return true;
        }
        onDatabaseRequest?.(path, ctx.sessionManagerId ?? null, ctx.process?.id ?? null);
        return true;
      }

      case '/fg': {
        if (rest) {
          const resolved = resolveTileTarget(desktopStore.desktops, rest);
          if (!resolved.ok) {
            desktopStore.addCommandError(command, resolved.error);
            return true;
          }
          bringTileForward(command, resolved.ref);
          return true;
        }
        // The first backgrounded tile. It used to do nothing at all — not even say so — for a
        // tile with no legacy session id, which is every current one.
        const first = ptyTiles(desktopStore.desktops).find((r) => r.tile.state === 'backgrounded');
        if (!first) {
          desktopStore.addCommandInfo(command, 'No backgrounded sessions');
          return true;
        }
        bringTileForward(command, first);
        return true;
      }

      case '/download':
      case '/upload':
      case '/sync': {
        // No path given: the native picker, uploading into the session's working directory.
        if ((cmd === '/upload' && !rest) || (cmd === '/sync' && /^up$/i.test(rest))) {
          void pickAndUpload(command, cmd === '/sync' ? 'folders' : 'files');
          return true;
        }
        // Captured at the keypress: the transfer finishes later, and its result belongs under the
        // command that started it, not in whichever tab is in front by then.
        const target = desktopStore.captureExecutionTarget();
        const activeProc = target ? desktopStore.resolveExecutionTarget(target) : undefined;
        const sessionId = activeProc?.sessionId ?? undefined;
        const result = parseTransferCommand(trimmed, sessionId, {
          sessionManagerId: activeProc?.sessionManagerId,
          cwd: sessionManagerStore.getCwd(activeProc?.sessionManagerId)
        });
        if (!result) return false;
        if (!result.ok) {
          desktopStore.addCommandError(command, result.error, target ?? undefined);
          return true;
        }
        const { type: msgType, ...payload } = result.payload;
        const verb = cmd === '/download' ? 'Download' : cmd === '/upload' ? 'Upload' : 'Sync';
        desktopStore.addCommandInfo(command, `${verb}ing...`, target ?? undefined);
        followTransfer(command, verb, msgType, payload, target ?? undefined);
        return true;
      }

      default:
        return false;
    }
  }

  /** `/upload` and `/sync up` with no path: choose in the native dialog, send to the session's cwd. */
  async function pickAndUpload(command: string, kind: PickKind) {
    const target = desktopStore.captureExecutionTarget() ?? undefined;
    const proc = target ? desktopStore.resolveExecutionTarget(target) : undefined;
    const smId = proc?.sessionManagerId;
    const eligibilityError = getDropEligibilityError(smId);
    if (eligibilityError) {
      desktopStore.addCommandInfo(command, eligibilityError, target);
      return;
    }
    const cwd = sessionManagerStore.getCwd(smId);
    if (!cwd) {
      desktopStore.addCommandError(command,
        "The session's working directory is not known yet. Use /upload <local-path> <remote-path>.", target);
      return;
    }
    const picked = await pickLocalPaths(kind);
    if (!picked.ok) {
      desktopStore.addCommandError(command, picked.error, target);
      return;
    }
    if (picked.paths.length === 0) {
      desktopStore.addCommandInfo(command, 'Nothing chosen', target);
      return;
    }
    desktopStore.addCommandInfo(command, `Uploading ${picked.paths.length} item${picked.paths.length > 1 ? 's' : ''} to ${cwd}...`, target);
    followTransfer(command, 'Upload', 'transfer:uploadTree',
      { localPaths: picked.paths, targetDir: cwd, sessionManagerId: smId }, target);
  }

  /**
   * Sends a transfer and reports how it ended under the command that started it. A transfer is
   * a request with an outcome; announcing "Uploading..." and never saying whether it worked left
   * a refused upload (missing file, over the size limit) indistinguishable from a slow one.
   */
  function followTransfer(
    command: string, verb: string, type: string, payload: Record<string, unknown>,
    target: ExecutionTarget | undefined
  ) {
    reportTransfer(command, verb, transferStore.run(type, payload), target);
  }

  /** Says how a transfer ended where it was started. `to` as for `transferEnd`. */
  function reportTransfer(command: string, verb: string, running: Promise<TransferOutcome>, target: ExecutionTarget | undefined, to?: string) {
    void running.then((outcome) => {
      const end = transferEnd(verb, outcome, to);
      if (end.failed) desktopStore.addSystemError(command, end.text, target);
      else desktopStore.addSystemInfo(command, end.text, target);
    });
  }

  /**
   * Launch a PTY session. Automatically injects the current session's host URI
   * for remote sessions (WSL/workspace) unless the caller already set one.
   */
  function launchPty(params: {
    type: PtyCommandType;
    command?: string;
    args: string[];
    label?: string;
    initialPrompt?: string;
    host?: string;
  }, target: ExecutionTarget | null = desktopStore.captureExecutionTarget()): void {
    const ctx = getContextFor(target);
    dispatchPtyRequest({
      type: params.type,
      command: params.command,
      args: params.args,
      label: params.label,
      initialPrompt: params.initialPrompt,
      host: params.host ?? ctx.host,
      psSessionId: ctx.process?.sessionId ?? undefined,
      sessionManagerId: ctx.sessionManagerId
    });
  }

  /**
   * {@link launchPty} for `--cwd <path>`: the host of the tab the command was typed in resolves the path (captured at
   * the keypress — the tab may change during the await), and the agent is started there.
   */
  async function launchPtyAt(params: ParsedPtyCommand, typedCwd: string, line: string): Promise<void> {
    const target = desktopStore.captureExecutionTarget();
    const ctx = getContextFor(target);
    const dir = await resolveAgentStartDir(ctx.sessionManagerId, typedCwd);
    if (!dir.ok) {
      // In the transcript, under the line that asked: a folder that is not there starts nothing, and says so where the
      // user is looking (a blocking alert took the keyboard from the bar).
      desktopStore.addCommandError(line, dir.error, target ?? undefined);
      return;
    }
    // The line named the folder, so nothing is asked; it is still the session's latest launch.
    void launchAsking(ctx.sessionManagerId, programNamed(params.command, 'an agent'), () => dispatchPtyRequest({
      type: params.type,
      command: params.command,
      args: params.args,
      label: params.label,
      initialPrompt: params.initialPrompt,
      host: params.host ?? ctx.host,
      psSessionId: ctx.process?.sessionId ?? undefined,
      sessionManagerId: ctx.sessionManagerId,
      cwd: dir.cwd
    }), { confirmed: true });
  }

  /**
   * Get the active foreground process and its remote host URI (if any).
   * Centralizes the host-resolution logic used by both launchPty and createInlinePtyExecution.
   */
  function getActiveContext(): { process: typeof desktopStore.ptyProcesses[0] | undefined; host: string | undefined; sessionManagerId: string | undefined } {
    return getContextFor(desktopStore.captureExecutionTarget());
  }

  /**
   * {@link getActiveContext} for a captured target. Anything that runs AFTER an await must use
   * this with the target taken at the keypress: by then "active" may be another tab, on another
   * host, and a command resolved against it would run there.
   */
  function getContextFor(target: ExecutionTarget | null): { process: typeof desktopStore.ptyProcesses[0] | undefined; host: string | undefined; sessionManagerId: string | undefined } {
    const activeProc = target ? desktopStore.resolveExecutionTarget(target) : undefined;

    const smId = target?.shell?.sessionManagerId ?? activeProc?.sessionManagerId;
    const ctxSm = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    const host = ctxSm?.connectionKind === 'wsl' ? ctxSm.connectionUri ?? undefined : undefined;

    // A CLI command for another machine (target.shell) spawns its terminal there too.
    return { process: activeProc, host, sessionManagerId: smId };
  }

  /**
   * Create an inline PTY execution block in the current process's execution list.
   * The InlinePtyTerminal component will handle creating the actual PTY session.
   *
   * All PTY sessions start inline at a reasonable size. Users click the Fullscreen
   * button in the execution header if they want to expand. This is uniform across
   * all connection types (local, WSL, SSH workspace).
   */
  function createInlinePtyExecution(
    command: string,
    params: { command?: string; args: string[]; psSessionId?: string; attachSessionId?: string; cwd?: string },
    // Defaulted for the synchronous callers (slash commands run inside the keypress). A caller
    // that awaited anything must pass the target it captured before the await.
    target: ExecutionTarget | null = desktopStore.captureExecutionTarget(),
  ): string | null {
    if (!target) return null;
    const ctx = getContextFor(target);
    return desktopStore.createPtyExecutionOn(target, command, {
      ...params,
      psSessionId: params.psSessionId ?? ctx.process?.sessionId ?? undefined,
      sessionManagerId: ctx.sessionManagerId
    });
  }

  /**
   * How a command the backend routed to a PTY (`sm:exec:routed`) is opened: as an inline terminal
   * on the tab it was typed into. The routing itself is the backend's (single-source-of-truth
   * rule), decided inside the `sm:exec` request — it used to be a separate `pty:resolveCommand`
   * round trip awaited before every submit, which cost a PowerShell command a trip that decided
   * nothing.
   */
  function ptyRouteFor(command: string, target: ExecutionTarget): PtyRouteHandler {
    return (resolvedCommand, argv) => {
      // The route can be decided behind a running command (up to 30s). Everything below acts on
      // the tab the command was typed into — never on whichever is in front now. If that tab
      // closed in the meantime the command is dropped, visibly (createPtyExecutionOn reports it),
      // rather than run somewhere else.
      //
      // Spawn what the command RESOLVES to. An alias or wrapper function only exists inside the
      // PowerShell runspace; a PTY execs the binary directly with no shell to expand it, so
      // spawning the typed token would fail with "could not start terminal process". The label
      // keeps the user's own text — they typed `cdsp`, not the expansion. `argv` is the host's
      // expansion of it (`~`, `$VAR`, globs too); the line's own words only for a daemon too old
      // to send one, or a line that needs a shell.
      const [executable, ...args] = argv && argv.length > 0 ? argv : parseCommandLine(resolvedCommand ?? command);
      return createInlinePtyExecution(command, { command: executable, args }, target);
    };
  }

  /**
   * What `line`, typed in `target`'s tab, starts on that tab's host (launch.ts). The tab connects again when its
   * session has ended; a command for another machine (`target.shell`) has no tab of its own to connect.
   */
  function launchFrom(target: ExecutionTarget | null, line: string, cwd?: string) {
    return launchArgv(line, {
      sessionManagerId: getContextFor(target).sessionManagerId,
      ...(cwd ? { cwd } : {}),
      ...(target && !target.shell ? { reconnect: () => desktopStore.rebindProcess(target.processId) } : {})
    });
  }

  /**
   * `/tile <command> [args...]`: opens the command as a desktop-level PTY tile — its own process
   * tab on this desktop, which survives a reload and is ended by shutting the desktop down.
   *
   * The tile lands on the host the current tab is connected to: a WSL or SSH tab's session
   * manager supplies the connection, so `/tile htop` from a WSL tab runs htop on that distro.
   */
  async function openPtyTile(command: string, tile: TileArgv, target: ExecutionTarget | null): Promise<void> {
    const desktopId = target?.desktopId ?? desktopStore.activeDesktopId;
    if (!desktopId) {
      desktopStore.addCommandError(command, 'No desktop to open the tile on');
      return;
    }
    const { sessionManagerId } = getContextFor(target);
    const sm = sessionManagerId ? sessionManagerStore.getSessionManager(sessionManagerId) : undefined;
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri
      ? { kind: sm.connectionKind, uri: sm.connectionUri }
      : undefined;
    // The host this tile runs on expands the line (launch.ts); a bare `/tile` is its shell.
    const run = tile.command
      ? await launchFrom(target, command.trim().slice('/tile'.length).trim())
      : tile;
    if ('error' in run) {
      desktopStore.addCommandError(command, run.error, target ?? undefined);
      return;
    }
    desktopStore.createPtyProcess(desktopId, run.command, run.args, undefined, {
      byUser: true,
      ...(source ? { source } : {}),
      ...(target?.submittedAt !== undefined ? { submittedAt: target.submittedAt } : {})
    });
  }

  /**
   * `/task`: cut a branch into its own worktree and open the worker there. The worktree is made
   * first — the terminal opens only if it exists — and the terminal's cwd is the worktree, so the
   * agent in it cannot write into the checkout the user is standing in.
   */
  async function startTaskFromCommand(command: string, task: TaskCommand | string, target: ExecutionTarget | null): Promise<void> {
    if (typeof task === 'string') {
      desktopStore.addCommandError(command, task);
      return;
    }
    // Everything after the awaits uses what was captured at the keypress, not whatever is in front.
    const desktopId = desktopStore.activeDesktopId;
    const { sessionManagerId } = getContextFor(target);
    const cwd = sessionManagerStore.getCwd(sessionManagerId);
    if (!target || !desktopId || !sessionManagerId || !cwd) {
      desktopStore.addCommandError(command, 'No session to start a task in');
      return;
    }
    // The process it was typed in owns the task: its durable binding to the host (tasks.svelte.ts).
    const started = await taskStore.startFromCwd(desktopId, sessionManagerId, cwd, task.title, task.base, target.processId);
    if ('error' in started) {
      desktopStore.addCommandError(command, started.error, target);
      return;
    }
    // Expanded where it will run: the worktree is the directory a glob in it means.
    const run = await launchFrom(target, task.line, started.task.worktreePath);
    if ('error' in run) {
      // The worktree exists by now: running /task again would cut a second one.
      desktopStore.addCommandError(command,
        `The task's worktree is ready at ${started.task.worktreePath}, but its command was not started: the session this was typed in has ended, so BeagleTerm could not check what the command runs.`, target);
      return;
    }
    const executionId = createInlinePtyExecution(
      command,
      { command: run.command ?? task.command, args: run.command ? run.args : task.args, cwd: started.task.worktreePath },
      target
    );
    // The block id is this page's only; the durable worker key is its daemon process, written here
    // if the spawn already answered and otherwise when it does (`taskStore.workerBound`).
    if (executionId) {
      taskStore.setWorker(started.task.id, executionId, desktopStore.getLiveInlinePtySession(executionId));
    }
  }

  /**
   * Handle explicit PTY slash commands (/x, /claude, /edit, /ssh, /docker).
   * Returns true if the command was handled.
   */
  function handlePtySlashCommand(command: string, target: ExecutionTarget | null): boolean {
    const task = parseTaskCommand(command);
    if (task !== null) {
      void startTaskFromCommand(command, task, target);
      return true;
    }

    // `target` is the tab the line was typed in: the daemon may be asked first (launchAsking), and the launch must land
    // there even when another tab is in front by then.
    const ask = (program: string, start: () => void) => void launchAsking(getContextFor(target).sessionManagerId, program, start);

    const tile = parseTileCommand(command);
    if (tile) {
      ask(programNamed(tile.command, 'a shell'), () => void openPtyTile(command, tile, target));
      return true;
    }

    const bareAcp = parseAcpCommand(command);
    if (bareAcp?.kind === 'bare') {
      if (bareAcp.cwdError) alert(`${bareAcp.cwdError}\nUsage: /acp --cwd <directory> [agent]`);
      else if (bareAcp.cwd) void startBareAcp(target, bareAcp.cwd);
      else ask('an agent', () => void startBareAcp(target));
      return true;
    }

    // The ssh and docker clients, on this tab's host: the argv names the far end, so it cannot be lost.
    const remote = remoteTerminalCommand(command);
    if (remote) {
      if ('error' in remote) desktopStore.addCommandError(command, remote.error);
      else createInlinePtyExecution(command, { command: remote.command, args: remote.args }, target);
      return true;
    }

    const parsed = parsePtyCommand(command);
    if (parsed === null) {
      return false;
    }

    if (parsed.type === 'edit' && parsed.args.length === 0) {
      alert('Usage: /edit <filename>\nOpens the specified file in an editor (uses $EDITOR, nano, vim, or vi)');
      return true;
    }

    // Claude, ACP, and editor use the overlay PTY dispatch
    if (parsed.type === 'claude' || parsed.type === 'acp' || parsed.type === 'edit') {
      if (parsed.cwdError) {
        alert(`${parsed.cwdError}\nUsage: /${parsed.type} --cwd <directory> ${parsed.type === 'acp' ? '[agent]' : '[prompt]'}`);
        return true;
      }
      if (parsed.cwd) {
        void launchPtyAt(parsed, parsed.cwd, command);
        return true;
      }
      if (parsed.type === 'edit') launchPty(parsed);
      else ask(programNamed(parsed.command, 'an agent'), () => launchPty(parsed, target));
      return true;
    }

    // `/x <command>` runs on this tab's host, which expands it; a bare `/x` is the shell.
    if (parsed.type === 'shell' && parsed.command) {
      ask(programNamed(parsed.command, 'a shell'), () => void startShellCommand(command, parsed, target));
      return true;
    }

    // A bare /x: the tab's default shell, inline.
    ask('a shell', () => { createInlinePtyExecution(command, parsed, target); });
    return true;
  }

  /** What the bar's question calls the program: its name, else a plain word for it. */
  const programNamed = (command: string | undefined, otherwise: string) => (command?.trim() ? launchedProgram(command) : otherwise);

  /** The open `/acp` agent picker, and the tab it was asked from (D10). */
  let acpPicker = $state<{ menu: AcpAgentMenu; target: ExecutionTarget | null; cwd?: string } | null>(null);

  /**
   * Bare `/acp`: ask the session's host what it means here (`acp:agents`). With `BEAGLE_ACP_COMMAND` set the host
   * starts that, no picker; otherwise the picker opens with this project's last agent preselected. The tab is
   * captured before asking, so the chat opens where `/acp` was typed. A host that cannot answer gets a bare create,
   * which it resolves the same way (env, else last agent, else its default).
   */
  async function startBareAcp(target: ExecutionTarget | null, typedCwd?: string): Promise<void> {
    const { sessionManagerId } = getContextFor(target);
    // `/acp --cwd <path>`: the host resolves the path first; it is where the agent starts AND the project whose last
    // agent the picker preselects.
    let cwd: string | undefined;
    if (typedCwd) {
      const dir = await resolveAgentStartDir(sessionManagerId, typedCwd);
      if (!dir.ok) {
        alert(dir.error);
        return;
      }
      cwd = dir.cwd;
    }
    const outcome = await tryRequest('acp:agents', { sessionManagerId, ...(cwd ? { cwd } : {}) }, { timeoutMs: 15_000 });
    const menu = outcome.ok ? readAcpAgentMenu(outcome.value) : null;
    if (!menu || menu.useEnvCommand || menu.agents.length === 0) {
      launchAcpAt(target, undefined, cwd);
      return;
    }
    flushSync(() => { acpPicker = { menu, target, cwd }; });
  }

  /**
   * Opens an `/acp` chat on the captured tab's session: `agentId` from the picker, or none (the host's choice), in
   * `cwd` when `--cwd` named one (already resolved by the host).
   */
  function launchAcpAt(target: ExecutionTarget | null, agentId: string | undefined, cwd?: string): void {
    const ctx = getContextFor(target);
    dispatchPtyRequest({
      type: 'acp',
      command: agentId,
      args: [],
      label: agentId ? `ACP: ${agentId}` : 'ACP Agent',
      host: ctx.host,
      psSessionId: ctx.process?.sessionId ?? undefined,
      sessionManagerId: ctx.sessionManagerId,
      ...(cwd ? { cwd } : {})
    });
  }

  /**
   * The picker's choice: start it on the tab `/acp` was typed in. The target is read BEFORE the picker is cleared —
   * a `{@const}` in the markup is a derived of `acpPicker`, so a handler that cleared it and then read the const got
   * null and threw, and Enter closed the picker without starting anything.
   */
  function pickAcpAgent(agentId: string): void {
    const open = acpPicker;
    if (!open) return;
    acpPicker = null;
    launchAcpAt(open.target, agentId, open.cwd);
  }

  function closeAcpPicker(): void {
    acpPicker = null;
    commandInputRef?.focus();
  }

  /**
   * `/x <command>`: the terminal starts what the line means on its host — an alias's expansion,
   * `~`, `$VAR`, globs (launch.ts) — not the browser's split of the text. The tab is captured
   * before asking, so the answer lands where the command was typed.
   */
  async function startShellCommand(command: string, parsed: ParsedPtyCommand, target: ExecutionTarget | null): Promise<void> {
    const run = await launchFrom(target, stripShellPrefix(command));
    if ('error' in run) {
      desktopStore.addCommandError(command, run.error, target ?? undefined);
      return;
    }
    createInlinePtyExecution(command, { ...parsed, command: run.command, args: run.args }, target);
  }

  /**
   * Main command handler. Dispatches through a clear pipeline:
   * 1. PTY slash commands (/x, /claude, /edit, /ssh, /docker)
   * 2. Session management (/sessions, /attach, /detach, /kill, /rename, /bg, /fg, /wsl, /workspace, etc.)
   * 3. Unknown slash commands (/foo) — report a clear error, don't leak to PowerShell
   * 4. Everything else goes to the caller's `sm:exec`, which asks the backend to route it
   *    (`routePty`, with {@link ptyRouteFor} spawning a command that needs a terminal)
   *
   * `target` is the tab the command was typed into, captured by the caller at the keypress.
   */
  async function handleCommandExecute(
    command: string,
    target: ExecutionTarget | null = desktopStore.captureExecutionTarget()
  ): Promise<boolean> {
    if (handlePtySlashCommand(command, target)) return true;

    if (executeSessionCommand(command)) return true;

    // A slash-shaped token (/ai) that no dispatcher claimed is a mistyped
    // command, not a shell command. Report it clearly instead of forwarding
    // "/ai" to PowerShell, which produces a confusing "not recognized" error.
    const unknown = classifyUnknownSlashCommand(command);
    if (unknown) {
      const hint = unknown.suggestions.length
        ? `Did you mean ${unknown.suggestions.join(', ')}?`
        : 'Type / to see available commands.';
      desktopStore.addCommandError(command, `Unknown command: ${unknown.name}. ${hint}`);
      return true;
    }

    return false;
  }

  // Props using Svelte 5 $props rune
  interface PtyRequestEvent {
    type: PtyCommandType;
    command?: string;
    args: string[];
    label?: string;
    initialPrompt?: string;
    host?: string;
    psSessionId?: string;
    sessionManagerId?: string;
    /** A directory on the session's host the agent starts in (`--cwd`, resolved by the host). */
    cwd?: string;
  }

  interface Props {
    /**
     * The desktop this Terminal belongs to. When set, the execution list is
     * scoped to THIS desktop's foreground process (desktopStore.executionsForDesktop),
     * so switching to another desktop does not swap this Terminal's keyed
     * {#each} list and destroy its live PTY blocks. Falls back to the global
     * active-desktop executions when omitted.
     */
    desktopId?: string;
    /** Callback when a PTY command (/x, /claude, /edit) requests PTY mode */
    onPtyRequest?: (event: PtyRequestEvent) => void;
    /** Opens the file viewer for /view. `ownerProcessId`: the process it was typed in; absent, the one in front. */
    onViewRequest?: (filePath: string, ownerProcessId?: string) => void;
    /**
     * Callback when /db opens the database browser: an absolute host path, its session, and the
     * desktop process holding that session (the binding that survives a reconnect).
     */
    onDatabaseRequest?: (path: string, sessionManagerId: string | null, ownerProcessId: string | null) => void;
    /** This desktop's overlay: the live shelf lists its agent chats that are busy out of sight. */
    overlay?: DesktopOverlayState;
    /** True while an editor, viewer or chat covers this terminal (its layer is `visibility: hidden`). */
    layerHidden?: boolean;
  }

  let { desktopId, onPtyRequest, onViewRequest, onDatabaseRequest, overlay, layerHidden = false }: Props = $props();

  // Execution list scoped to this Terminal's own desktop (stable across other
  // desktops' switches). See desktopStore.executionsForDesktop for why this
  // prevents live PTYs being killed/respawned on tab switch.
  const scopedExecutions = $derived(
    desktopId ? desktopStore.executionsForDesktop(desktopId) : desktopStore.executions
  );

  /**
   * The start page (docs/features/start-page.md): this desktop's terminal on this computer is ready and nothing has been
   * run in it. Not after a `clear`, which asks for an empty screen, and not for another computer's: what is found is here.
   */
  let startPageRef = $state<{ enter: () => boolean }>();
  const startPageShown = $derived.by(() => {
    if (!desktopId || desktopStore.clearedCommandsForDesktop(desktopId).length > 0) return false;
    const front = desktopStore.desktops.find((d) => d.id === desktopId);
    const process = front?.processes.find((p) => p.id === front.foregroundProcessId);
    if (process && restoreResults.isReading(process.id)) return false;
    const smId = process && cliOf(front)?.id === process.id ? consoleStore.sessionManagerOf(consoleStore.targetOf(process), process) : process?.sessionManagerId;
    const session = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    return session?.state === 'connected' && session.connectionKind === 'local';
  });

  // What is mounted: the foreground process's blocks, plus the LIVE terminals of the desktop's other
  // processes, parked (display:none). A tab switch then toggles CSS instead of tearing a running
  // TUI down and repainting it from a snapshot. See desktop-executions.ts.
  const renderedExecutions = $derived(
    desktopId
      ? desktopStore.renderableExecutionsForDesktop(desktopId)
      : scopedExecutions.map((execution) => ({ execution, parked: false, pane: 'main' as const, processId: '' }))
  );

  // A pane layout shows several processes at once, each in its own box (desktop-panes.ts,
  // pane-layout.ts); the clicked one becomes the foreground (and so the target of the command
  // input). Null when the desktop shows one process.
  const paneLayout = $derived(desktopId ? desktopStore.visiblePaneLayout(desktopId) : null);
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
  const desktopForSplit = $derived(desktopId ? desktopStore.desktops.find((d) => d.id === desktopId) : undefined);
  const foregroundId = $derived(desktopForSplit?.foregroundProcessId ?? null);

  /** The console in front, whose command input takes files. A terminal tile takes its own (InlinePtyTerminal). */
  const consoleFiles = $derived(foregroundId && desktopStore.commandBoxOf(foregroundId) ? foregroundId : null);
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
    const cli = id ? processById.get(id) : undefined;
    const hostKey = cli && cliRow?.id === cli.id ? consoleStore.targetOf(cli)?.hostKey : undefined;
    if (!hostKey) return () => (id ? desktopStore.sessionManagerOfSource(id) : undefined);
    return () => {
      const now = processById.get(cli!.id);
      return consoleStore.sessionManagerOf(consoleStore.machinesOf(now).find((m) => m.hostKey === hostKey), now);
    };
  }
  const consoleIntake = createFileIntake({
    takes: () => consoleFiles !== null,
    attach: (files, folders) => terminalFiles.attach(consoleFiles, managerOf(consoleFiles), files, folders),
    offer: (files) => terminalFiles.offer(consoleFiles, managerOf(consoleFiles), files)
  });

  // The CLI's list (docs/features/cli.md, Decision 2): when the desktop's CLI is in front, its rows are one feed
  // across its machines in the daemon's order, finished rows fold away, and with the entry at the top the list is
  // mirrored (newest first, anchored at the top).
  const cliRow = $derived(cliOf(desktopForSplit));
  const cliInFront = $derived(!!cliRow && foregroundId === cliRow.id);
  const listAtTop = $derived(cliInFront && settingsStore.inputPosition === 'top');
  const cliMachinesShown = $derived(cliInFront ? consoleStore.machinesOf(cliRow) : []);
  const userOpenedRows = new SvelteSet<string>();
  let earlierOpen = $state(false);
  // `All │ Live`: Live hides finished rows and the fold, so the list becomes the running list.
  let liveOnly = $state(false);
  // What the console started that moved out of it and still runs, with where it is NOW: it may have moved again since the
  // record was made. One this window can place nowhere it should be has ended or come back: only running work is listed.
  const cliMoved = $derived.by((): MovedItem[] => {
    if (!cliInFront || !cliRow) return [];
    const out: MovedItem[] = [];
    for (const stub of consoleMoves.of(cliRow.id)) {
      const at = desktopStore.locateDaemonProcessPane(stub.daemonProcessId);
      if (at) {
        if (at.processId === cliRow.id) continue;
        const desktop = desktopStore.desktops.find((d) => d.id === at.desktopId);
        if (desktop?.processes.find((p) => p.id === at.processId)?.state === 'exited') continue;
        const here = at.desktopId === desktopId;
        out.push({ stub, here, place: !here ? { kind: 'desktop', desktopId: at.desktopId, desktopName: desktop?.name }
          : { kind: dockStore.isDocked(at.desktopId, at.processId) ? 'dock' : 'pane' } });
      } else if (stub.place.kind === 'desktop' && !desktopStore.desktops.some((d) => d.id === stub.place.desktopId)) {
        // Its desktop is not a tab here (detached, or another window's): where the record says, for as long as it runs.
        out.push({ stub, here: false, place: stub.place });
      }
    }
    return out;
  });
  const cliLive = $derived(cliInFront ? renderedExecutions.filter((r) => !r.parked && !r.execution.endTime).map((r) => r.execution) : []);
  let consoleHeader = $state<{ focusNeedsYou: () => boolean } | undefined>(undefined);
  let paneCorner = $state<{ focusCorner: () => boolean; openLiveList: () => void; focusLiveList: () => boolean } | undefined>(undefined);
  const cliPlan = $derived(cliInFront
    ? planList(renderedExecutions.filter((r) => !r.parked && (!liveOnly || !r.execution.endTime)), {
        userOpened: userOpenedRows,
        entryAtTop: listAtTop,
        earlierOpen,
        machineOf: (e) => e.hostKey ?? cliMachinesShown.find((m) => m.home)?.hostKey
      })
    : null);
  const cliRowsShown = $derived(cliPlan
    ? [...cliPlan.rows, ...renderedExecutions.filter((r) => r.parked)]
    : renderedExecutions);
  function machineLabelFor(execution: Execution): string | null {
    if (!cliPlan?.machineColumn) return null;
    const key = execution.hostKey ?? cliMachinesShown.find((m) => m.home)?.hostKey;
    return cliMachinesShown.find((m) => m.hostKey === key)?.label ?? key ?? null;
  }
  const waitingRows = $derived(cliInFront && cliRow ? consoleUi.waitingOf(cliRow.id) : []);

  // Card sizes (docs/features/cli.md, Decision 2): the only live item fills, the focused card is 60 % of the list's
  // view, the other cards a 3-line glance. Each is a window onto a terminal that keeps its rows (InlinePtyTerminal
  // `cardSize`), so focusing another card never resizes a running program.
  let listViewHeight = $state(0);
  /** The card the user last focused; it stays the focused size until another card is focused. */
  let lastFocusedCard = $state<string | null>(null);
  /** Cards the user sized (dragged their edge, or `⋯ → Fill the console`): left at that size. */
  const userSizedCards = new SvelteSet<string>();
  const cliCards = $derived(cliInFront && !splitActive
    ? cliLive.filter((e) => e.outputs.some((o) => o.type === 'pty') && !!desktopStore.getLiveInlinePtySession(e.id))
    : []);
  // A terminal just started comes in front: the focus the user gave an older card does not hold the new one back.
  let newestCard: string | null = null;
  $effect(() => {
    const newest = cliCards.length > 0 ? cliCards[cliCards.length - 1].id : null;
    if (newest && newest !== newestCard && newestCard !== null) lastFocusedCard = null;
    newestCard = newest;
  });
  const cardSizeMap = $derived(cardSizes(
    cliCards.map((e) => ({ id: e.id, needsYou: processActivity.get(liveSessionOf(e.id))?.state === 'needs-input' })),
    cliLive.length, lastFocusedCard, userSizedCards));
  function cardSizeOf(executionId: string): { size: 'focus' | 'glance'; focusPx: number } | null {
    const size = cardSizeMap.get(executionId);
    return size === 'focus' || size === 'glance' ? { size, focusPx: focusCeilingPx(listViewHeight) } : null;
  }

  // An extra shell (a console from before one-console-per-desktop) in front: a notice naming the console, Fold into
  // the console (refused, with the reason, when the console already has a shell on its machine), and Close.
  const extraShell = $derived(foregroundId ? desktopForSplit?.processes.find((p) => p.id === foregroundId && p.cliRole === 'extra-shell') : undefined);
  const foldBlocked = $derived(!!extraShell && !!cliRow && consoleStore.holdsMachineOf(cliRow, extraShell));
  let foldError = $state<string | null>(null);
  async function foldExtraShell() {
    if (!extraShell || !cliRow || !desktopId) return;
    const refused = await foldShell(desktopId, cliRow, extraShell);
    if (refused) foldError = refused;
  }

  // Move to (docs/features/cli.md, Decision 4): `m` on a focused block, Ctrl+Alt+M from anywhere. One menu with keys.
  let moveMenu = $state<{ executionId: string; x: number; y: number } | null>(null);
  const moveItems = $derived.by((): ContextMenuItem[] => {
    const m = moveMenu;
    if (!m || !desktopId) return [];
    const id = m.executionId;
    const others = desktopStore.desktops.filter((d) => d.id !== desktopId);
    return [
      { label: 'New pane right (r)', testId: 'move-pane-right', action: () => { const pid = liftBlock(id); if (pid) tileBeside(pid, 'h'); } },
      { label: 'New pane below (b)', testId: 'move-pane-below', action: () => { const pid = liftBlock(id); if (pid) tileBeside(pid, 'v'); } },
      { label: 'Dock (d)', testId: 'move-dock', action: () => dockBlock(id) },
      ...others.slice(0, 9).map((d, i) => ({ label: `Desktop "${d.name}" (${i + 1})`, testId: 'move-desktop', action: () => moveBlock(id, d.id) })),
      { label: 'New desktop (n)', testId: 'move-new-desktop', action: () => moveBlock(id, desktopStore.createDesktop()) }
    ];
  });
  function onMoveMenuKey(e: KeyboardEvent) {
    if (!moveMenu) return;
    const keys: Record<string, string> = { r: 'move-pane-right', b: 'move-pane-below', d: 'move-dock', n: 'move-new-desktop' };
    let item = keys[e.key] ? moveItems.find((x) => x.testId === keys[e.key]) : undefined;
    if (!item && /^[1-9]$/.test(e.key)) item = moveItems.filter((x) => x.testId === 'move-desktop')[Number(e.key) - 1];
    if (!item) return;
    e.preventDefault();
    e.stopPropagation();
    moveMenu = null;
    item.action();
  }
  $effect(() => {
    if (!moveMenu) return;
    window.addEventListener('keydown', onMoveMenuKey, true);
    return () => window.removeEventListener('keydown', onMoveMenuKey, true);
  });
  /** Ctrl+Alt+M: the move menu for the focused inline terminal, else the CLI's newest live one. */
  export function openMoveMenu(executionId?: string): boolean {
    if (!cliInFront) return false;
    const id = executionId ?? focusedPtyExecutionId ?? [...cliLive].reverse().find((e) => liveSessionOf(e.id))?.id;
    if (!id || !liveSessionOf(id)) return false;
    const el = outputContainer?.querySelector(`[data-execution-id="${CSS.escape(id)}"]`)?.getBoundingClientRect();
    moveMenu = { executionId: id, x: el?.left ?? 100, y: (el?.top ?? 100) + 24 };
    return true;
  }
  // The CLI's daemon-held rows come back into this window once (a reload, a second window): waiting rows run when
  // their machine is up, old ones ask, and the move stubs return (console-dispatch.svelte.ts).
  $effect(() => {
    const c = cliRow;
    if (!c || !desktopId || !consoleStore.settingsOf(c.id)) return;
    const d = desktopId;
    untrack(() => void consoleDispatch.resume(c, d, (target, command, bash) =>
      desktopStore.executeOn(target, command, bash, undefined, ptyRouteFor(command, target)), overlay?.bashMode ?? true));
  });
  $effect(() => consoleDispatch.trackExits());
  // Entry at the top: while the reader is at the top, the list stays anchored there through every height change
  // (a new row, a streaming tail, Show all, an auto-collapse); scrolled away, the browser's scroll anchoring keeps
  // their place. Only with the CLI in front (docs/features/cli.md, Decision 5).
  $effect(() => {
    const el = outputContainer;
    if (!listAtTop || !el || typeof ResizeObserver !== 'function') return;
    let atTop = el.scrollTop <= 2;
    const onScroll = () => { atTop = el.scrollTop <= 2; };
    const ro = new ResizeObserver(() => { if (atTop) el.scrollTop = 0; });
    for (const child of Array.from(el.children)) ro.observe(child);
    const mo = new MutationObserver(() => { for (const child of Array.from(el.children)) ro.observe(child); if (atTop) el.scrollTop = 0; });
    mo.observe(el, { childList: true });
    el.addEventListener('scroll', onScroll, { passive: true });
    return () => { ro.disconnect(); mo.disconnect(); el.removeEventListener('scroll', onScroll); };
  });
  $effect(() => {
    // Entry at the top: the newest row is at the top, so the view starts there (and the browser's scroll anchoring
    // keeps a scrolled-away reader's place as rows are inserted above).
    if (listAtTop && outputContainer) outputContainer.scrollTop = 0;
  });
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

  // --- Sizes follow focus and state (pane-sizing.ts) ------------------------------------------
  // The stored tree says where each pane is; what it is drawn at is decided here, each render, from
  // the focused pane and every pane's activity state. A split the user dragged is pinned in the
  // tree (persisted with the layout) and keeps its sizes. The panes area's size is a measurement,
  // not state: it is re-read on every mount.
  let panesWidth = $state(0);
  let panesHeight = $state(0);
  const paneArea = $derived(panesWidth > 0 && panesHeight > 0 ? { w: panesWidth, h: panesHeight } : null);

  /** A pane's newest live terminal, if it has one. */
  /**
   * The daemon process ids whose surfaces a pane draws: the tile's own terminal, and every live
   * terminal running inside it (a console's `/tile pwsh`, claude started from its prompt). Each is a
   * program that may post (`surfaces.forProcess`); the layout id is none of them.
   */
  /**
   * A tile's × when its pane holds panels: the same act as its CLI tab's × (pane-tab-peel closeCliTab) — the
   * panels stay on screen in its place, the command keeps running on the dock. One ×, one meaning.
   */
  function tileCloseAct(tile: string): CloseAct | undefined {
    if (!desktopId || !cliCanLeave(tile)) return undefined;
    const base = closeActFor(desktopId, tile);
    if (!base) return undefined;
    const keys = panelsOfPane(desktopId, tile, surfaceOwnersOf(tile, splitActive ? tile : 'main'), desktopStore.desktops)
      .map((v) => v.key);
    if (keys.length === 0) return undefined;
    const d = desktopId;
    return { ...base, title: `${base.title}. Its panels stay here.`, run: () => { closeCliTab(d, tile, keys); } };
  }

  function surfaceOwnersOf(processId: string | null, pane: string): string[] {
    if (!processId) return [];
    const owners = [processById.get(processId)?.daemonProcessId];
    for (const r of renderedExecutions) {
      if (r.pane === pane && hasLivePty(r.execution)) owners.push(liveSessionOf(r.execution.id));
    }
    return owners.filter((x): x is string => !!x);
  }

  /** A pane's own header (not a tile's): the same row, from the same accessors (pane-header.ts). */
  function paneHeaderOf(processId: string): PaneHeaderFacts | null {
    const p = processById.get(processId);
    if (!p) return null;
    const live = p.type !== 'pty' && !isViewProcess(p) ? newestLivePty(processId) : undefined;
    return paneHeaderFacts({
      process: p,
      chat: p.type === 'agent' ? overlay?.chatForProcess(processId) : undefined,
      fronted: !!live && !!liveSessionOf(live.id),
      state: paneStateOf(processId),
      homeHost,
      besidePanels: desktopStore.desktops.some((d) => d.processes.some((x) => x.type === 'panel' && x.panelHostProcessId === processId))
    });
  }


  const newestLivePty = (processId: string) => (paneLists.get(processId) ?? []).filter((e) => hasLivePty(e)).at(-1);

  /**
   * A pane's state: the dock card's rule (process-activity-state.ts). A console running a live
   * terminal (claude or htop from the prompt) is what that terminal is doing, as the daemon reads
   * its screen; unknown to the daemon, it is busy.
   */
  function paneStateOf(processId: string): ActivityState | undefined {
    const p = processById.get(processId);
    // A web page has no activity of its own: no ring, and never shrunk to a strip as "ready" — a
    // page drawn as a 200px strip showed only its title and address, its own bar parked with it.
    if (!p || p.type === 'browser' || p.type === 'viewer' || p.type === 'panel') return undefined;
    let daemon = processActivity.get(p.daemonProcessId ?? p.id)?.state;
    let executing = desktopStore.isProcessExecuting(processId);
    if (p.type !== 'pty' && !isViewProcess(p)) {
      const live = newestLivePty(processId);
      if (live) {
        daemon = processActivity.get(liveSessionOf(live.id))?.state;
        executing = !daemon || daemon === 'unknown';
      }
    }
    const slot = p.type === 'agent' ? overlay?.chatForProcess(processId) : undefined;
    return processActivityState({
      isAgent: p.type === 'agent',
      chat: slot ? chatActivityState(slot.session, activityClock.now) : null,
      exited: p.state === 'exited',
      interruption: interruptions.forOwner(processId),
      daemon,
      suspended: p.state !== 'exited' && processSuspension.isSuspended(p.daemonProcessId),
      executing
    });
  }

  /**
   * The pane holding focus. A pane whose program asks a question lights its ring only while the
   * user is elsewhere (question-placement.ts): nothing moves them, and once there the alarm is off.
   */
  let paneWithFocus = $state<string | null>(null);
  const paneStates = $derived.by(() => {
    const out = new Map<string, ActivityState>();
    for (const id of paneIds) {
      const state = paneStateOf(id);
      if (state) out.set(id, state);
    }
    return out;
  });
  /** The layout as drawn: unpinned splits sized from focus and states. */
  /** Pages: a glance parks a page and shows only its address, so they keep a live size (pane-sizing). */
  const livePanes = $derived(new Set(paneIds.filter((id) => isBrowser(id))));
  /** Commands beside a panel peeled out of them (pane-tabs): they keep their output, not a strip's "Idle". */
  const besidePanels = $derived(new Set(desktopStore.desktops.flatMap((d) => d.processes)
    .flatMap((p) => (p.type === 'panel' && p.panelHostProcessId ? [p.panelHostProcessId] : []))));
  /**
   * The focus the layout reads. A press focuses its pane at once (onpointerdown), but the pane sizes and the command
   * bar keep what the press began under until it is released: moved under the pointer, the press and its release land
   * on different elements and the click never happens — "Back to chat" in an unfocused chat moved 44px (the bar hid
   * as the chat came to the front) between them and did nothing.
   */
  let pressFocus = $state<{ focus: string | null; inputHidden: boolean } | null>(null);
  const sizingFocus = $derived(pressFocus ? pressFocus.focus : foregroundId);
  // Released after the input's whole sequence (pointerup, mouseup, click) has been dispatched: a resize between them
  // would move the click's target just the same.
  const releasePress = () => { pressFocus = null; };
  const drawnLayout = $derived(autoSizeLayout(paneLayout, { focus: sizingFocus, states: paneStates, area: paneArea, live: livePanes, keep: besidePanels }));
  const paneBoxes = $derived(new Map(rects(drawnLayout).map((r) => [r.id, r])));
  const paneHandles = $derived(handles(drawnLayout));
  /** Live xterm, the daemon's screen as text, or a strip — by the size each pane is drawn at. */
  const paneModeOf = $derived(paneModes(drawnLayout, paneArea, sizingFocus));
  const modeOf = (processId: string): PaneMode => paneModeOf.get(processId) ?? 'live';

  /** What a glance shows: a terminal's daemon screen, else the transcript's or the chat's last line. */
  function glanceOf(processId: string): { screenId?: string; sessionManagerId?: string; fallback: string } {
    const p = processById.get(processId);
    if (!p) return { fallback: '' };
    if (p.type === 'agent') return { fallback: overlay?.chatForProcess(processId)?.session.lastResponse ?? '' };
    if (p.type === 'browser' || p.type === 'viewer') return { fallback: p.command };
    if (p.type === 'panel') return { fallback: p.name };
    if (p.type === 'pty') return { screenId: p.daemonProcessId, sessionManagerId: p.sessionManagerId, fallback: '' };
    const live = newestLivePty(processId);
    if (live) return { screenId: liveSessionOf(live.id), sessionManagerId: p.sessionManagerId, fallback: live.command };
    const last = (paneLists.get(processId) ?? []).at(-1);
    return { fallback: last ? lastOutputLine(last.outputs) || last.command : '' };
  }

  // --- Drops from a pane drag (process-drag.svelte.ts) -----------------------------------------
  // This desktop's panes as drawn, measured at the moment of the drag (never stored): each layout
  // pane's column, or the whole output for a process shown alone. Covered by an overlay, none.
  $effect(() => {
    const id = desktopId;
    if (!id) return;
    return processDrag.registerPanes({
      desktopId: id,
      isPane: (processId) => paneIds.includes(processId),
      paneAt: (x, y) => {
        if (layerHidden) return null;
        const inside = (r: DOMRect) => r.width > 0 && r.height > 0 && x >= r.left && x < r.right && y >= r.top && y < r.bottom;
        const boxOf = (r: DOMRect) => ({ left: r.left, top: r.top, width: r.width, height: r.height });
        if (splitActive) {
          for (const el of panesEl?.querySelectorAll<HTMLElement>(':scope > [data-testid="layout-pane"]') ?? []) {
            const r = el.getBoundingClientRect();
            if (inside(r) && el.dataset.processId) return { processId: el.dataset.processId, box: boxOf(r), inLayout: true };
          }
          return null;
        }
        const r = outputContainer?.getBoundingClientRect();
        return r && foregroundId && inside(r) ? { processId: foregroundId, box: boxOf(r), inLayout: false } : null;
      }
    });
  });

  /** A border drag is under way: boxes follow the pointer without animating. */
  let draggingBorder = $state(false);

  /** A drag begins: pin the split at what is on screen, so the drag starts from there. */
  function pinForDrag(id: string, handle: PaneHandle) {
    if (!drawnLayout) return;
    const sizes = splitSizesAt(drawnLayout, handle.path);
    if (sizes) desktopStore.pinPaneSplit(id, handle.path, sizes);
  }

  /** A drag on a pane border: live while it moves, saved once on release. */
  function startBorderDrag(event: PointerEvent, handle: PaneHandle) {
    if (!desktopId || !panesEl) return;
    event.preventDefault();
    const id = desktopId;
    const box = panesEl.getBoundingClientRect();
    // Pointer capture keeps the gesture on the handle, so the listeners live and die with it: a
    // cancelled gesture or a desktop switch mid-drag (which destroys the handle) cannot leave
    // window-level listeners resizing the pane on every later mouse move.
    const el = event.currentTarget as HTMLElement;
    el.setPointerCapture?.(event.pointerId);
    pinForDrag(id, handle);
    draggingBorder = true;
    let last = -1;
    const move = (e: PointerEvent) => {
      last = handle.dir === 'h'
        ? ((e.clientX - box.left) / box.width - handle.parent.x) / handle.parent.w
        : ((e.clientY - box.top) / box.height - handle.parent.y) / handle.parent.h;
      desktopStore.dragPaneBorder(id, handle.path, handle.index, last, false);
    };
    const end = () => {
      el.removeEventListener('pointermove', move);
      el.removeEventListener('pointerup', end);
      el.removeEventListener('pointercancel', end);
      el.removeEventListener('lostpointercapture', end);
      draggingBorder = false;
      if (last >= 0) desktopStore.dragPaneBorder(id, handle.path, handle.index, last, true); // persist once
    };
    el.addEventListener('pointermove', move);
    el.addEventListener('pointerup', end);
    el.addEventListener('pointercancel', end);
    el.addEventListener('lostpointercapture', end);
  }

  /** The border's position inside its split, for the keyboard and aria-valuenow. */
  const borderAt = (h: PaneHandle) => (h.dir === 'h' ? (h.x - h.parent.x) / h.parent.w : (h.y - h.parent.y) / h.parent.h);

  function nudgeBorder(e: KeyboardEvent, h: PaneHandle) {
    if (!desktopId) return;
    const back = h.dir === 'h' ? 'ArrowLeft' : 'ArrowUp';
    const forward = h.dir === 'h' ? 'ArrowRight' : 'ArrowDown';
    if (e.key !== back && e.key !== forward) return;
    e.preventDefault();
    pinForDrag(desktopId, h);
    desktopStore.dragPaneBorder(desktopId, h.path, h.index, borderAt(h) + (e.key === back ? -0.05 : 0.05), true);
  }

  /** Double-click on a border: the split follows focus and activity again. */
  function unpinBorder(h: PaneHandle) {
    if (desktopId) desktopStore.unpinPaneSplit(desktopId, h.path);
  }

  function focusPane(processId: string | null) {
    if (desktopId && processId && processId !== foregroundId) desktopStore.focusSplitPane(desktopId, processId);
  }

  /** A pane drawn as a glance was clicked: focus it, and once it is live, put the keyboard in it. */
  function focusGlance(processId: string) {
    focusPane(processId);
    centerFocus.request(desktopId ?? desktopStore.activeDesktopId);
  }

  const ARROW_DIRECTION: Record<string, Direction> = { ArrowLeft: 'L', ArrowRight: 'R', ArrowUp: 'U', ArrowDown: 'D' };

  /**
   * Alt+Arrow: the keyboard moves to the pane beside the focused one, by the geometry on screen
   * (the drawn sizes, wrapping at the edges as tmux select-pane does), and lands in that pane's
   * input through the one focus owner (center-focus.svelte.ts). True when it handled the key.
   */
  function movePaneFocus(event: KeyboardEvent): boolean {
    return movePaneFocusToward(event.key);
  }

  /**
   * The same move by arrow key name (`ArrowLeft`…), for the leader's arrows (App.svelte).
   * True when there was a pane that way.
   */
  export function movePaneFocusToward(arrowKey: string): boolean {
    if (!desktopId || !drawnLayout || !foregroundId || drawnLayout.zoomed) return false;
    const direction = ARROW_DIRECTION[arrowKey];
    const next = direction ? neighbor(drawnLayout, foregroundId, direction) : null;
    if (!next || next === foregroundId) return false;
    focusPane(next);
    centerFocus.request(desktopId);
    return true;
  }

  /** The test id a pane has: the first two keep the two-way split's names. */
  const paneTestId = (i: number) => (i === 0 ? 'pane-main' : i === 1 ? 'pane-split' : `pane-${i}`);

  /**
   * The foreground process of THIS terminal's desktop, when its pty-space session has been
   * frozen by `pty:unverified` — a re-attach the daemon refused, or an exhausted reconnect.
   *
   * The pane simply stopped producing output and nothing on screen said why; the marker is
   * where the user finds that out and where Retry lives. It renders nothing unless the
   * interruption store has actually marked this session, so the happy path is untouched.
   */
  const unverifiedProcess = $derived.by(() => {
    const desktop = desktopId
      ? desktopStore.desktops.find((d) => d.id === desktopId)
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
    const desktop = desktopId
      ? desktopStore.desktops.find((d) => d.id === desktopId)
      : desktopStore.activeDesktop;
    const fg = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
    if (!desktop || !fg) return null;
    const action = clearActionFor(desktop.id, fg.id);
    return action?.removesProcess ? { process: fg, action, resume: resumeActionFor(desktop.id, fg.id) } : null;
  });

  function dispatchPtyRequest(event: PtyRequestEvent) {
    if (onPtyRequest) {
      onPtyRequest(event);
    }
    // Also emit a custom DOM event for flexibility
    const customEvent = new CustomEvent('pty-request', { detail: event, bubbles: true });
    document.dispatchEvent(customEvent);
  }

  // Expose focusInput method for external callers (e.g., when closing overlays)
  export function focusInput() {
    commandInputRef?.focus();
  }

  // --- The center's keyboard (center-focus.svelte.ts) -----------------------------------------
  let terminalEl: HTMLDivElement | undefined = $state();

  /**
   * What takes the keyboard when someone comes back to this desktop: the foreground's own input.
   * A chat's composer; a terminal process's live xterm; for a console, a terminal that is filling
   * the view or is still running as the newest block (a TUI started from the prompt), else the
   * command input.
   */
  const centerSpec = $derived.by((): CenterFocusSpec => {
    const fg = desktopForSplit?.processes.find((p) => p.id === foregroundId) ?? null;
    const front = frontKindOf(fg);
    if (!fg || front === 'none' || front === 'page') return { kind: 'none' };
    if (front === 'chat') return { kind: 'chat', processId: fg.id };
    const mine = renderedExecutions.filter((r) => r.processId === fg.id && !r.parked);
    const full = fullscreenExecutionId !== null
      ? mine.find((r) => r.execution.id === fullscreenExecutionId && hasLivePty(r.execution))
      : undefined;
    if (full) return { kind: 'xterm', executionId: full.execution.id };
    const newest = mine[mine.length - 1];
    if (front === 'terminal') {
      const live = mine.filter((r) => hasLivePty(r.execution));
      return {
        kind: 'xterm', executionId: live[live.length - 1]?.execution.id ?? null,
        connecting: live.length === 0 && fg.state !== 'exited' && !fg.sessionManagerId && !restoreStatus.connectFailure(fg.id)
      };
    }
    if (newest && hasLivePty(newest.execution)) return { kind: 'xterm', executionId: newest.execution.id };
    return { kind: 'input', connecting: !fg.sessionId && !restoreStatus.connectFailure(fg.id) };
  });

  /** The live terminal block in front (its execution), or null: the prompt, a chat or a page is. */
  export function frontTerminal(): string | null {
    return centerSpec.kind === 'xterm' ? centerSpec.executionId : null;
  }

  serveCenterFocus({
    desktopId: () => desktopId ?? desktopStore.activeDesktopId,
    isActive: () => (!desktopId || desktopId === desktopStore.activeDesktopId) && !layerHidden,
    root: () => terminalEl,
    spec: () => centerSpec
  });

  /**
   * Put the keyboard in this desktop's foreground process — whatever kind it is — once it is
   * mounted and on screen. The way back to the work from anywhere (rail, dock, an overlay closing).
   */
  export function focusForeground() {
    centerFocus.request(desktopId ?? desktopStore.activeDesktopId);
  }

  /** The keyboard goes back from the header or the corner: to the entry, or to what covers it (a full-screen terminal). */
  function leaveToWork() {
    if (inputHiddenNow) focusForeground();
    else focusInput();
  }

  // --- Keyboard navigation through the history blocks ---------------------------------------
  // Focus is the cursor (a DOM fact that is meaningless across a desktop switch, so it is not
  // kept in a store); each block's header is the focus target. See KEYMAP.blocks.

  let blockCursorActive = $state(false);

  function blockHeaders(): HTMLElement[] {
    return outputContainer
      ? Array.from(outputContainer.querySelectorAll<HTMLElement>('.exec-slot:not(.parked) [data-block-header]'))
      : [];
  }

  function focusBlockAt(headers: HTMLElement[], index: number) {
    const el = headers[Math.max(0, Math.min(headers.length - 1, index))];
    if (!el) return;
    // preventScroll: focus() would scroll every ancestor, sideways included; the block is brought
    // into view vertically, within its own scroller, by the line below.
    el.focus({ preventScroll: true });
    el.scrollIntoView({ block: 'nearest' });
  }

  /** Enter the history: the newest block that has something to say (else the last one). */
  export function focusLastBlock(): boolean {
    const headers = blockHeaders();
    if (headers.length === 0) return false;
    focusBlockAt(headers, headers.length - 1);
    return true;
  }

  function clickInBlock(header: HTMLElement, selector: string) {
    header.querySelector<HTMLElement>(selector)?.click();
  }

  function handleBlockKeyDown(event: KeyboardEvent) {
    const header = event.target as HTMLElement;
    // Only while a header itself has focus: keys typed into a block's terminal or a table
    // inside it belong to that element.
    if (!header?.matches?.('[data-block-header]')) return;
    if (event.ctrlKey || event.metaKey || event.altKey) return;
    if (event.key === 'm') {
      const id = header.closest<HTMLElement>('.execution-block')?.dataset.executionId;
      if (id && openMoveMenu(id)) { event.preventDefault(); event.stopPropagation(); return; }
    }

    const action = keybindingsStore.matchBlockAction(event);
    if (!action) return;
    event.preventDefault();
    event.stopPropagation();

    const headers = blockHeaders();
    const i = headers.indexOf(header);
    const liveIndexes = headers.flatMap((h, idx) => (h.hasAttribute('data-live') ? [idx] : []));

    switch (action) {
      case 'block:prev': focusBlockAt(headers, i - 1); break;
      case 'block:next':
        if (i >= headers.length - 1) commandInputRef?.focus();
        else focusBlockAt(headers, i + 1);
        break;
      case 'block:first': focusBlockAt(headers, 0); break;
      case 'block:last': focusBlockAt(headers, headers.length - 1); break;
      case 'block:prev-live': {
        const t = [...liveIndexes].reverse().find((n) => n < i);
        if (t !== undefined) focusBlockAt(headers, t);
        break;
      }
      case 'block:next-live': {
        const t = liveIndexes.find((n) => n > i);
        if (t !== undefined) focusBlockAt(headers, t);
        break;
      }
      case 'block:toggle': clickInBlock(header, '.collapse-toggle'); break;
      case 'block:stop':
        clickInBlock(header, '[data-testid="execution-stop"], [data-testid="execution-clear"]');
        // A cleared block is gone from the list: on to the one that took its place, else the input.
        if (!header.isConnected) {
          const left = blockHeaders();
          if (left.length > 0) focusBlockAt(left, i);
          else commandInputRef?.focus();
        }
        break;
      case 'block:dock': clickInBlock(header, '[data-testid="execution-dock"]'); break;
      case 'block:fullscreen': clickInBlock(header, '[data-action="fullscreen"]'); break;
      case 'block:exit': commandInputRef?.focus(); break;
      case 'block:help': window.dispatchEvent(new CustomEvent('beagle:open-help')); break;
    }
  }

  // Focus input when clicking empty space in the terminal
  function handleTerminalClick(event: MouseEvent) {
    const target = event.target as HTMLElement;
    // Don't steal focus from interactive elements, xterm terminals, text
    // selections, or anything explicitly focusable (e.g. object-navigator tree
    // rows carry a tabindex so keyboard navigation can keep focus on them).
    // A chat's pane is the chat's own: a click in it is never a click on empty terminal space.
    if (target.closest('button, a, input, textarea, select, [contenteditable], [tabindex], .inline-pty, .agent-host')) return;
    if (window.getSelection()?.toString()) return;
    commandInputRef?.focus();
  }

  // Export the execute handler via context so CommandInput can use it
  setContext('terminal-execute-handler', handleCommandExecute);
  setContext('terminal-pty-route', ptyRouteFor);

  let outputContainer: HTMLDivElement;
  let commandInputRef: { focus: () => void; runLine: (line: string, enhance: EnhanceKey | null) => void } | undefined;

  /**
   * A finished (or cut-off) block's Rerun: its line goes through the command bar as if typed and submitted, so it is routed,
   * recorded in history and run exactly as Enter would. A CLI row from another machine names that machine (`@host`).
   * It runs what the block ran: its enhanced view again, or the standard command, whatever Enter does by now.
   */
  function rerunBlock(execution: Execution, enhance: EnhanceKey | null = execution.enhanced ? 'enhanced' : null) {
    const home = cliMachinesShown.find((m) => m.home)?.hostKey;
    const other = cliPlan && execution.hostKey && execution.hostKey !== home
      ? cliMachinesShown.find((m) => m.hostKey === execution.hostKey)?.label ?? null
      : null;
    const machine = other ? (/\s/.test(other) ? `"${other}"` : other) : null;
    commandInputRef?.runLine(machine ? `@${machine} ${execution.command}` : execution.command, enhance);
  }

  /**
   * The queue line's Stop all / Dismiss all, for the process the spinner speaks for (the active
   * desktop's foreground — the same one `isExecuting` reads). Stop asks the server for every
   * running and queued command; whatever it does not settle in time becomes dismissable here.
   */
  const queueControl = $derived.by(() => {
    const fg = desktopStore.activeForegroundProcess;
    if (!fg) return null;
    const { executions, orphanIds } = desktopStore.queuedExecutions(fg.id);
    return queueStopControl(executions, orphanIds.length);
  });

  function stopQueue() {
    const fg = desktopStore.activeForegroundProcess;
    if (fg) desktopStore.stopAllExecutions(fg.id);
  }

  // Handle backgrounding the current execution
  function backgroundCurrentExecution() {
    const current = desktopStore.currentExecution;
    if (!current) return;
    desktopStore.markBackgrounded(current.id);
  }

  // Inline PTY focus and fullscreen tracking
  let focusedPtyExecutionId = $state<string | null>(null);
  let fullscreenExecutionId = $state<string | null>(null);
  let ptyRefreshToken = $state(0);

  // Bump refresh token when desktop becomes visible so inline PTY terminals
  // refit their dimensions and repaint after being in a display:none container.
  const desktopLifecycle = getDesktopLifecycle();
  $effect(() => desktopLifecycle?.onShow(() => {
    ptyRefreshToken++;
  }) ?? undefined);

  // A parked terminal was laid out at zero size; when its process comes back to the foreground,
  // refit it (the same nudge a desktop switch gives).
  let lastForeground: string | null | undefined;
  $effect(() => {
    const fg = desktopId
      ? (desktopStore.desktops.find((d) => d.id === desktopId)?.foregroundProcessId ?? null)
      : desktopStore.activeForegroundProcess?.id ?? null;
    if (lastForeground !== undefined && fg !== lastForeground) {
      tick().then(() => { ptyRefreshToken++; });
    }
    lastForeground = fg;
  });

  // Full screen is a view of a block on screen. When its process leaves the front the block is
  // parked (display:none), and a full-screen id left behind kept the command bar hidden over a
  // transcript that had no terminal in it.
  $effect(() => {
    const id = fullscreenExecutionId;
    if (id === null) return;
    if (!renderedExecutions.some((r) => r.execution.id === id && !r.parked)) {
      untrack(() => { fullscreenExecutionId = null; });
    }
  });

  // A split coming up ends full screen. A docked terminal in front fills by itself; when a split
  // brings it out of the dock beside a new pane (a tmux split-window, its own Split), staying full
  // screen covered the new pane — and a terminal that fills its pane has no Standard button to leave.
  let lastSplitActive: boolean | undefined;
  $effect(() => {
    const active = splitActive;
    if (active && lastSplitActive === false && untrack(() => fullscreenExecutionId) !== null) {
      untrack(() => { fullscreenExecutionId = null; ptyRefreshToken++; });
    }
    lastSplitActive = active;
  });

  // A terminal process brought up from the dock fills the area (pty-fill-request.svelte.ts): its
  // live terminal goes full screen once it is mounted in front.
  //
  // "Not mounted yet" is not "has no terminal". After a reload a docked terminal's block arrives
  // only once its session is re-attached, which can be seconds after the card is clicked; the
  // request used to be dropped on the first look, so the terminal came up as a 300px inline block
  // and filled only on a second activation. So the request waits while its process stays in
  // front, and is dropped when the process leaves the front or after FILL_WAIT_MS — a process
  // with no live terminal (it exited) must not go full screen later out of nowhere.
  const FILL_WAIT_MS = 30_000;
  /** The request whose process has been in front at least once (plain: compared, never rendered). */
  let fillSeenInFront: typeof ptyFillRequest.current = null;
  $effect(() => {
    const req = ptyFillRequest.current;
    if (!req || !desktopId || req.desktopId !== desktopId) return;
    const live = renderedExecutions.filter(
      (r) => r.processId === req.processId && !r.parked && hasLivePty(r.execution));
    if (live.length === 0) {
      // The foreground switch lands in the same flush as the request, so look once it has.
      if (foregroundId !== req.processId) {
        if (fillSeenInFront === req) untrack(() => ptyFillRequest.settle(req));
        return;
      }
      fillSeenInFront = req;
      const timer = setTimeout(() => ptyFillRequest.settle(req), FILL_WAIT_MS);
      return () => clearTimeout(timer);
    }
    const target = live[live.length - 1].execution.id;
    untrack(() => {
      ptyFillRequest.settle(req);
      if (fullscreenExecutionId !== target) {
        fullscreenExecutionId = target;
        ptyRefreshToken++;
      }
    });
  });

  // A docked terminal in front fills, whatever put it there. Bringing a docked process to the
  // front undocks it now (foregroundProcess), so this is what is left: a desktop whose only
  // process is docked keeps it in front, and a restore can come up with a docked front — either
  // was a 300px inline block until the user clicked its card. Asked once per arrival in front —
  // leaving full screen by hand is not undone — and again whenever the dock list lands later (it
  // is a persisted preference, loaded after the layout).
  let fillAskedFor: string | null = null;
  $effect(() => {
    const fg = foregroundId;
    if (!desktopId || !fg) { fillAskedFor = null; return; }
    if (fillAskedFor !== null && fillAskedFor !== fg) fillAskedFor = null;
    const proc = desktopForSplit?.processes.find((p) => p.id === fg);
    if (proc?.type !== 'pty' || splitActive || !dockStore.isDocked(desktopId, fg)) return;
    if (fillAskedFor === fg) return;
    fillAskedFor = fg;
    const pending = untrack(() => ptyFillRequest.current);
    if (pending?.desktopId !== desktopId || pending.processId !== fg) {
      untrack(() => ptyFillRequest.request(desktopId!, fg));
    }
  });

  function handlePtyFocus(executionId: string) {
    focusedPtyExecutionId = executionId;
    lastFocusedCard = executionId;
  }

  /**
   * Focus has left an inline terminal (InlinePtyTerminal reports real focusout). It does not
   * refocus the command input: that was right only while Escape was the way out of a terminal,
   * and Escape now belongs to the program. Focus is already wherever the user moved it.
   */
  function handlePtyBlur() {
    focusedPtyExecutionId = null;
  }

  /*
   * The command bar goes away while an xterm owns the whole view — a fullscreen inline terminal,
   * or a PTY tile in front (whose keys all belong to the program; the bar could only sit there
   * disabled, saying "a terminal is in front"). It stays MOUNTED: its subscriptions, focus target
   * and per-desktop state survive, and it is back the moment the view is not single-terminal.
   */
  const inputHiddenNow = $derived.by(() => {
    if (fullscreenExecutionId !== null) return true;
    const desktop = desktopId
      ? desktopStore.desktops.find((d) => d.id === desktopId)
      : desktopStore.desktops.find((d) => d.id === desktopStore.activeDesktopId);
    const fg = desktop?.foregroundProcessId ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId) : null;
    // A tile, a chat and a page each take their own keys (a chat has its own composer, a page its
    // address bar).
    const front = frontKindOf(fg);
    return front === 'terminal' || front === 'chat' || front === 'page';
  });
  /** Held for a press like the pane sizes (`pressFocus`): pressing a chat's pane hid the bar under the pointer. */
  const inputHidden = $derived(pressFocus ? pressFocus.inputHidden : inputHiddenNow);
  // The terminal gains (or gives back) the bar's height: refit it.
  let lastInputHidden: boolean | undefined;
  $effect(() => {
    const hidden = inputHidden;
    if (lastInputHidden !== undefined && hidden !== lastInputHidden) {
      tick().then(() => { ptyRefreshToken++; });
    }
    lastInputHidden = hidden;
  });

  /**
   * The leader's Zoom, tmux's prefix z: with panes on screen the focused pane fills the view (again
   * to restore); otherwise the live terminal block in front goes fullscreen, or back. False when
   * there is nothing to zoom.
   */
  export function toggleZoom(): boolean {
    if (desktopId && foregroundId && splitActive) {
      desktopStore.togglePaneZoom(desktopId, foregroundId);
      return true;
    }
    if (fullscreenExecutionId !== null) {
      toggleFullscreen(fullscreenExecutionId);
      return true;
    }
    const spec = centerSpec;
    if (spec.kind === 'xterm' && spec.executionId) {
      toggleFullscreen(spec.executionId);
      return true;
    }
    return false;
  }

  // A terminal block's placement acts (inline-pty-dock.ts); a refusal says why rather than nothing.
  /** `/wsl`, `/workspace`: adds the machine to the desktop's CLI and targets it. False when the CLI cannot (an older daemon). */
  function addMachineToCli(command: string, other: { kind: 'wsl' | 'ssh'; uri: string; label: string; detail: string }): boolean {
    const added = addToActiveConsole(other);
    if (!added) return false;
    void added.then((r) => {
      if ('message' in r) desktopStore.addCommandError(command, r.message);
      else desktopStore.addCommandInfo(command, `Connecting to ${other.label} in the background. A command you run now waits for it.`);
    });
    return true;
  }

  /**
   * What a move out of the CLI leaves behind (docs/features/cli.md, Decision 4): its record, which keeps it in the
   * console's live list while it runs, and Undo for 10 s. Nothing in the output. Captured BEFORE the move, which takes the block out of the list.
   */
  function stubFor(executionId: string, place: MoveStub['place']): MoveStub | null {
    if (!cliInFront || !cliRow) return null;
    const row = renderedExecutions.find((r) => r.execution.id === executionId && r.processId === cliRow.id);
    const daemonProcessId = liveSessionOf(executionId);
    if (!row || !daemonProcessId) return null;
    return {
      daemonProcessId, consoleId: cliRow.id, executionId, name: cleanLine(row.execution.command, 40) || 'terminal',
      ...(row.execution.hostKey ? { hostKey: row.execution.hostKey } : {}),
      ...(row.execution.consoleSeq ? { seq: row.execution.consoleSeq } : {}),
      place
    };
  }
  function bringBack(stub: MoveStub): void {
    const at = desktopStore.locateDaemonProcessPane(stub.daemonProcessId);
    if (!at || !desktopId || at.desktopId !== desktopId || at.processId === cliRow?.id) {
      desktopStore.addSystemError('bring back', 'Bring back works while the terminal is on this desktop. Show it, then move it here first.');
      return;
    }
    const outcome = desktopStore.mergeTerminal(desktopId, at.processId);
    if (outcome.ok) consoleMoves.forget(stub.daemonProcessId);
    else desktopStore.addSystemError('bring back', outcome.reason);
  }
  // Its desktop was closed and is opening again: the terminal comes to the front once it is there, unless the user has
  // gone to another desktop by then.
  let showWhenOpen = $state<string | null>(null);
  $effect(() => {
    const at = showWhenOpen ? desktopStore.locateDaemonProcessPane(showWhenOpen) : undefined;
    if (!at) return;
    showWhenOpen = null;
    if (untrack(() => desktopStore.activeDesktopId) === at.desktopId) desktopStore.goToTerminal(at.desktopId, at.processId);
  });
  function showMoved(target: { daemonProcessId?: string; executionId?: string }): void {
    showWhenOpen = null;
    if (target.executionId) {
      if (desktopId) desktopStore.setActiveDesktop(desktopId); // the user stays here: a desktop still reopening does not come forward
      // As the shelf's jump did: the block comes into view and its header takes the keyboard (block keys, then on).
      const block = outputContainer?.querySelector<HTMLElement>(`[data-execution-id="${CSS.escape(target.executionId)}"]`);
      block?.scrollIntoView({ block: 'nearest' });
      block?.querySelector<HTMLElement>('[data-block-header]')?.focus({ preventScroll: true });
      return;
    }
    const id = target.daemonProcessId;
    if (!id) return;
    const way = wayTo(desktopStore.locateDaemonProcessPane(id), cliMoved.find((m) => m.stub.daemonProcessId === id)?.place, desktopStore.detachedDesktops);
    if (way.to === 'pane') {
      desktopStore.goToTerminal(way.desktopId, way.processId);
    } else if (way.to === 'reopen') {
      showWhenOpen = id;
      desktopStore.reattachDesktop(way.desktopId);
    } else {
      desktopStore.addSystemError('go to', `It is on ${way.name}, which is not open in this window.`);
    }
  }
  /** Docks a console's block and records the move: by Dock and by its × alike, it stays in the console's live list. */
  function dockRecorded(executionId: string) {
    const stub = stubFor(executionId, { kind: 'dock' });
    const outcome = desktopStore.dockTerminal(executionId);
    if (outcome.ok && stub) consoleMoves.record(stub, () => bringBack(stub));
    return outcome;
  }
  function dockBlock(executionId: string) {
    const outcome = dockRecorded(executionId);
    if (!outcome.ok) desktopStore.addSystemError('dock', outcome.reason);
  }
  function moveBlock(executionId: string, toDesktopId: string) {
    const name = desktopStore.desktops.find((d) => d.id === toDesktopId)?.name;
    const stub = stubFor(executionId, { kind: 'desktop', desktopId: toDesktopId, ...(name ? { desktopName: name } : {}) });
    const outcome = desktopStore.moveTerminal(executionId, toDesktopId);
    if (!outcome.ok) desktopStore.addSystemError('move', outcome.reason);
    else if (stub) consoleMoves.record(stub, () => bringBack(stub));
  }
  /** A block carried by its grip becomes a tile at the release; the drop places it. */
  function liftBlock(executionId: string): string | null {
    const stub = stubFor(executionId, { kind: 'pane' });
    const outcome = desktopStore.liftTerminal(executionId);
    if (outcome.ok) {
      if (stub) consoleMoves.record(stub, () => bringBack(stub));
      return outcome.processId;
    }
    desktopStore.addSystemError('move', outcome.reason);
    return null;
  }
  /**
   * A terminal placed beside the console: a real split of the console's pane, to its right (`h`) or under it (`v`)
   * — desktop-panes `movePane`, tmux join-pane. Where the console cannot be split (no CLI row), the ordinary tiling.
   */
  function tileBeside(processId: string, dir: 'h' | 'v'): void {
    if (!desktopId) return;
    if (cliRow && cliRow.id !== processId && desktopStore.dropProcessOnPane(desktopId, processId, desktopId, cliRow.id, { dir })) return;
    desktopStore.tileProcess(desktopId, processId);
  }

  // ── Drag drop zones (docs/features/cli.md, Decision 4) ──────────────────────
  // While something is carried out of this console (a terminal block by its grip) or a tile of this desktop is
  // dragged, the four big targets appear (ConsoleDropBar), and the console's list takes back a tile it started
  // (the ghost says `back into this console`) — and says why it refuses any other.
  const STAND_IN = 'block:';
  const dragHere = $derived.by(() => {
    const d = processDrag.current;
    if (!d || !desktopId || !cliRow || d.desktopId !== desktopId || d.processId === cliRow.id) return null;
    // The console is on screen: in front, or one of the panes of a split.
    if (!cliInFront && !(splitActive && paneIds.includes(cliRow.id))) return null;
    return d;
  });
  /** The block carried out of this console's list, while it is still inline. */
  const liftingExecution = $derived(dragHere?.processId.startsWith(STAND_IN) ? dragHere.processId.slice(STAND_IN.length) : null);
  /** Where the console is on screen, for the bar on its edge (read when the drag starts). */
  let consoleRect = $state<{ left: number; top: number; width: number; height: number } | null>(null);
  $effect(() => {
    if (!dragHere) { consoleRect = null; return; }
    if (consoleRect) return;
    const el = consoleBoxEl();
    const r = el?.getBoundingClientRect();
    consoleRect = r ? { left: r.left, top: r.top, width: r.width, height: r.height } : null;
  });
  /** The console's box on screen: its whole pane in a split (header included; a pane that is not focused is short), else the list. */
  function consoleBoxEl(): HTMLElement | undefined {
    if (splitActive && cliRow) return paneEls[cliRow.id]?.closest<HTMLElement>('[data-testid="layout-pane"]') ?? paneEls[cliRow.id];
    return outputContainer;
  }
  const barApplies = (d: { desktopId: string; processId: string }) => !!cliRow && d.processId !== cliRow.id
    && (!d.processId.startsWith(STAND_IN) || renderedExecutions.some((r) => r.execution.id === d.processId.slice(STAND_IN.length)));
  function dropOnBar(target: BarTarget, carried: string): boolean {
    // The window's side panel is a process only once it is let go somewhere.
    const processId = carried === SIDE_PANEL ? takeOutShown() : carried;
    if (!desktopId || !processId) return false;
    // A pane's tab carried out (PaneTabs): the panel becomes a panel process at the target.
    if (processId.startsWith('tab:')) {
      const [host, key] = processId.slice('tab:'.length).split('\u001f');
      return !!(host && key && peelTab(desktopId, host, key, target));
    }
    if (processId.startsWith(STAND_IN)) {
      const executionId = processId.slice(STAND_IN.length);
      if (target === 'dock') { dockBlock(executionId); return true; }
      if (target === 'new-desktop') { moveBlock(executionId, desktopStore.createDesktop()); return true; }
      const pid = liftBlock(executionId);
      if (!pid) return false;
      tileBeside(pid, target === 'pane-below' ? 'v' : 'h');
      return true;
    }
    if (target === 'dock') { desktopStore.dockProcess(desktopId, processId); return true; }
    if (target === 'new-desktop') return desktopStore.moveProcess(processId, desktopStore.createDesktop());
    tileBeside(processId, target === 'pane-below' ? 'v' : 'h');
    return true;
  }
  /** The live stub a tile left in this console, if it is one this console started. */
  function stubOfTile(processId: string): MoveStub | undefined {
    return (cliRow ? consoleMoves.of(cliRow.id) : []).find((st) => desktopStore.locateDaemonProcessPane(st.daemonProcessId)?.processId === processId);
  }
  const REFUSE_BACK = 'Started by another shell: it can go to a pane, the dock or a desktop';
  $effect(() => {
    if (!dragHere || !desktopId) return;
    const id = desktopId;
    return processDrag.registerZone({
      id: 'console-list',
      priority: 1,
      result: 'console',
      // The list's middle: its edge bands stay the pane drop's (split the console's pane on that side).
      contains: (x, y) => {
        const el = consoleBoxEl();
        const r = el?.getBoundingClientRect();
        return !!r && dropZoneAt({ left: r.left, top: r.top, width: r.width, height: r.height }, x, y) === 'center';
      },
      // A block still inline is not coming back: over its own list a release is a cancel (its slot says so). In a
      // split, a tile this console did not start keeps the middle's swap; only the console alone says why it refuses.
      applies: (d) => d.desktopId === id && !d.processId.startsWith(STAND_IN) && d.processId !== cliRow?.id
        && (!splitActive || !!stubOfTile(d.processId)),
      refusal: (d) => (stubOfTile(d.processId) ? null : REFUSE_BACK),
      drop: (_d, processId) => {
        const stub = stubOfTile(processId);
        if (!stub) return false;
        bringBack(stub);
        return true;
      }
    });
  });
  const backOffer = $derived(dragHere?.zone?.id === 'console-list' ? dragHere.zone : null);
  const backStub = $derived(backOffer && !backOffer.refused && dragHere ? stubOfTile(dragHere.processId) : undefined);

  function mergeTile(processId: string) {
    if (!desktopId) return;
    const outcome = desktopStore.mergeTerminal(desktopId, processId);
    if (outcome.ok) centerFocus.giveToAttach(desktopId, outcome.daemonProcessId);
    else desktopStore.addSystemError('merge', outcome.reason);
  }

  function toggleFullscreen(executionId: string) {
    if (fullscreenExecutionId === executionId) {
      fullscreenExecutionId = null;
    } else {
      fullscreenExecutionId = executionId;
    }
    ptyRefreshToken++;
  }

  /*
   * Live inline PTY sessions are the STORE's (desktopStore.getLiveInlinePtySession), not this
   * component's. This Terminal outlives its ExecutionBlocks — switching the foreground
   * PowerShell tab swaps `scopedExecutions` and unmounts every block of the old tab — and on
   * remount ExecutionBlock gets the recorded id back as `attachSessionId`, so InlinePtyTerminal
   * re-attaches instead of spawning a second process. An unmount never kills. Killing happens
   * where executions are REMOVED (execution-actions.removeExecutions: closing a block, retention —
   * never a clear, which takes finished output and ends nothing),
   * which is why the registry cannot live here: those paths run in the store and used to wipe
   * blocks this component had no chance to end first.
   */
  function handlePtySessionCreated(executionId: string, sessionId: string, launch?: SpawnedLaunch) {
    // InlinePtyTerminal owns the session lifecycle, so the store deliberately does
    // NOT create a DesktopProcess here. Record the desktop→session link anyway:
    // the session server outlives this page, so a reload must be able to find and
    // reattach this terminal instead of dropping it.
    desktopStore.recordInlinePtySession(executionId, sessionId, launch);
  }

  function handlePtySessionExited(executionId: string, exitCode: number | null, _sessionId?: string) {
    // Read from the store, not the terminal's own id: a `process:exited` is settled by the store
    // first (it outlives this component, and must end a block whose terminal is unmounted), and a
    // session it already forgot is not forgotten a second time.
    const live = desktopStore.getLiveInlinePtySession(executionId);
    desktopStore.completePtyExecution(executionId, exitCode);
    // The session is gone, so drop its restore record — otherwise the next reload
    // resurrects a tile for a dead process.
    if (live) desktopStore.forgetInlinePtySession(live);
    if (fullscreenExecutionId === executionId) {
      fullscreenExecutionId = null;
    }
    // The keyboard goes back to the command input through the focus owner, which the block asked
    // as it exited (center-focus handBack) — only if it still had it. Focusing here directly took
    // it from wherever the user had gone since, on any desktop.
    if (focusedPtyExecutionId === executionId) focusedPtyExecutionId = null;
  }

  // Debounced spinner: only show after 300ms to avoid flashing for fast commands
  let showSpinner = $state(false);
  let spinnerTimer: ReturnType<typeof setTimeout> | null = null;
  $effect(() => {
    const executing = desktopStore.isExecuting;
    if (executing) {
      spinnerTimer = setTimeout(() => { flushSync(() => { showSpinner = true; }); }, 300);
    } else {
      if (spinnerTimer) { clearTimeout(spinnerTimer); spinnerTimer = null; }
      showSpinner = false;
    }
    return () => { if (spinnerTimer) { clearTimeout(spinnerTimer); spinnerTimer = null; } };
  });

  // --- Following the end of each scroller (stick-to-bottom.ts, the agent chats' rule) ---------------
  // A pane follows its newest output until the user scrolls up, stays where they put it while output
  // arrives, and follows again when they return to the end or a command is run in it. The rule watches
  // SIZES: an inline terminal grows long after its block was added, with no change to the execution,
  // and a pin made once per command left it running on under the pane's bottom edge.
  const MAIN = 'main';
  const sticks = new Map<HTMLElement, StickToBottom>();
  const scrollerOf = (pane: string): HTMLElement | undefined => (pane === MAIN ? outputContainer : paneEls[pane]);

  function followEnd(node: HTMLElement, pane: string) {
    const stick = attachStickToBottom(node, ({ following }) => { if (following) settleShelf(pane); }, { watchChildren: false });
    sticks.set(node, stick);
    stick.jumpToEnd();
    const measure = () => {
      const id = coveringTerminal(node);
      if (covering[pane] !== id) covering[pane] = id;
    };
    const sizes = typeof ResizeObserver === 'function' ? new ResizeObserver(measure) : null;
    sizes?.observe(node);
    coverSizes.set(node, sizes);
    node.addEventListener('scroll', measure, { passive: true });
    node.addEventListener('scroll', noteScroll, { passive: true });
    return {
      destroy() {
        stick.dispose();
        sticks.delete(node);
        sizes?.disconnect();
        coverSizes.delete(node);
        node.removeEventListener('scroll', measure);
        node.removeEventListener('scroll', noteScroll);
      }
    };
  }

  // A running terminal of the standard size can still be taller than a small pane: at the end of the
  // transcript it is then all the user can see, and a wheel or finger over it is its program's. Its header
  // sticks to the top of the pane (ExecutionBlock) and offers "Earlier output", as a stretched one's does.
  const covering: Record<string, string | null> = $state({});
  const coverSizes = new Map<HTMLElement, ResizeObserver | null>();
  function coveringTerminal(view: HTMLElement): string | null {
    if (view.scrollTop <= 0 || view.clientHeight === 0) return null;
    const v = view.getBoundingClientRect();
    for (const block of view.querySelectorAll<HTMLElement>('.exec-slot:not(.parked) > .execution-block:not(.fullscreen)')) {
      const b = block.getBoundingClientRect();
      if (b.top < v.top && b.bottom >= v.bottom - STICK_THRESHOLD_PX)
        return block.querySelector('.inline-pty:not(.exited)') ? block.dataset.executionId ?? null : null;
    }
    return null;
  }

  /**
   * The block whose content the reader last opened, folded or worked in, and where they pressed: a size it changes
   * to is then theirs. Any other press or key ends it. Not the header's other controls (stop, full screen), nor a
   * running terminal's own keys and clicks: its output is followed as ever. `size`: the block's height when `top` was read.
   */
  let pressed: { slot: Element; element: Element; top: number; size: number } | null = null;
  const blockSize = (slot: Element) => slot.firstElementChild?.getBoundingClientRect().height ?? 0;
  function notePress(e: Event) {
    pressed = null;
    const target = e.target instanceof Element ? e.target : null;
    const slot = target?.closest('.exec-slot');
    if (!target || !slot) return;
    const fold = target.closest('.collapse-toggle');
    if (!fold && (target.closest('.command-header') || slot.querySelector('.inline-pty:not(.exited)'))) return;
    const element = fold ?? target.closest('button, summary, a, [role="button"]') ?? target;
    pressed = { slot, element, top: element.getBoundingClientRect().top, size: blockSize(slot) };
  }
  /**
   * The place to keep moves with every scroll, the reader's or a pin's, except the one the block's own new size
   * caused: the browser's scroll anchoring moves the view before anyone hears of the size.
   */
  function noteScroll() {
    if (pressed?.element.isConnected && blockSize(pressed.slot) === pressed.size) pressed.top = pressed.element.getBoundingClientRect().top;
  }
  $effect(() => {
    window.addEventListener('click', notePress, true);
    window.addEventListener('keydown', notePress, true);
    return () => {
      window.removeEventListener('click', notePress, true);
      window.removeEventListener('keydown', notePress, true);
    };
  });

  /**
   * On an `.exec-slot` (no box of its own): its block's size counts for the pane while the block is shown, running
   * or not. Who changed it decides where the view goes, never how long ago the block ended (it was once followed for
   * a second, so a slow machine left the latest output below the pane):
   * - the reader opened or folded the last block at the end: they stay at the end, with its latest output;
   * - they did so in an older block, or away from the end: what they pressed stays where it is on the screen;
   * - anything else (late rows, a view that loads late): the end is kept for a reader who is there, and nobody else.
   * With the entry at the top the end is the oldest row, so nothing is pinned to it.
   */
  function followBlock(node: HTMLElement, watch: { shown: boolean; pin: boolean }) {
    let release: (() => void) | undefined;
    const start = () => {
      const host = node.closest<HTMLElement>('.pane, .output-container');
      const block = node.firstElementChild;
      if (release || !watch.shown || !host || !block) return;
      const stick = sticks.get(host);
      const held = () => {
        if (pressed?.slot !== node) return null;
        // Whatever is decided below, the size is known from here on: left stale, noteScroll took every later scroll for
        // this one, and the block's next growth put a reader who had gone up back where they had pressed.
        pressed.size = blockSize(node);
        const shown = host.querySelectorAll('.exec-slot:not(.parked)');
        if (watch.pin && stick?.following && shown[shown.length - 1] === node) return null;
        const { element, top } = pressed;
        // Scrolled out of view since: the size is no answer to what they are reading now.
        const view = host.getBoundingClientRect();
        return top >= view.top && top < view.bottom ? { element, top } : null;
      };
      const unwatch = stick?.watch(block, { held, pin: watch.pin });
      const sizes = coverSizes.get(host);
      sizes?.observe(block);
      release = () => { unwatch?.(); sizes?.unobserve(block); };
    };
    const stop = () => { release?.(); release = undefined; };
    // A microtask later: the scroller's own action runs after its children's. Not tick(), which flushes: that
    // mounted a block's next state early, and a starting terminal then took the keyboard at another moment.
    let gone = false;
    queueMicrotask(() => { if (!gone) start(); });
    return {
      update(next: { shown: boolean; pin: boolean }) {
        if (next.shown === watch.shown && next.pin === watch.pin) return;
        watch = next;
        stop();
        start();
      },
      destroy() { gone = true; stop(); }
    };
  }

  // A command run in a pane takes that pane, and no other, back to its end. "New" is a last block the
  // pane did not hold before (pane-follow.ts), never a longer list: at the history's cap a new block
  // evicts the oldest and the count stays the same. Showing another process in the one scroller
  // starts at its end too.
  let seenBlocks = new Map<string, ReadonlySet<number>>();
  let shownInMain: string | null = null;
  $effect(() => {
    const lists: [string, readonly Execution[]][] = splitActive
      ? paneIds.map((id) => [id, paneLists.get(id) ?? []])
      : [[MAIN, scopedExecutions]];
    const resumed: string[] = [];
    const next = new Map<string, ReadonlySet<number>>();
    for (const [pane, list] of lists) {
      const times = submitTimes(list);
      if (endsWithNewBlock(seenBlocks.get(pane), list)) resumed.push(pane);
      next.set(pane, times);
    }
    if (!splitActive && shownInMain !== foregroundId && !resumed.includes(MAIN)) resumed.push(MAIN);
    shownInMain = foregroundId;
    seenBlocks = next;
    if (resumed.length === 0) return;
    tick().then(() => { for (const pane of resumed) stickOf(pane)?.jumpToEnd(); });
  });
  function stickOf(pane: string): StickToBottom | undefined {
    const el = scrollerOf(pane);
    return el && sticks.get(el);
  }

  // A rail click on one of this desktop's CLIs shows its latest output: its scroller (its pane's,
  // in a pane layout) to the bottom, and the inline xterms in it to theirs — once layout has
  // settled, and only for that click (reveal-latest.ts). It resumes following there.
  $effect(() => {
    let cancel: (() => void) | null = null;
    const off = onRevealLatest(({ desktopId: target, processId, executionId }) => {
      if (target !== (desktopId ?? desktopStore.activeDesktopId)) return;
      cancel?.();
      cancel = revealLatestAfterLayout(
        () => (splitActive ? paneEls[processId] : null) ?? outputContainer,
        (el) => sticks.get(el)?.jumpToEnd(), undefined, undefined, executionId);
    });
    return () => { off(); cancel?.(); };
  });

  // --- Live shelf: what is still running but out of view (LiveShelf.svelte) ---
  // A shelf takes its height from the scroller under it. One that follows the end is re-pinned by its
  // own size change; a scroller the user had left that the resize put back at the end follows again: a
  // shrinking shelf grows the scroller without a scroll event (followsAfterResize).
  //
  // The stretched agent terminal is as tall as its scroller, and scrolling changes the shelf: the
  // terminal itself gets a stub once it is out of view. That must not resize the program, so while the
  // pane shows something else (the user scrolled up, or a later command's output is followed) the block
  // is drawn taller by what the shelf took since the terminal was the view (`--shelf-took`).
  const shelfHeight: Record<string, number> = {};
  const shelfTook: Record<string, number> = $state({});
  const shelfAtEnd: Record<string, number> = {};
  /** The pane's end is its agent terminal, or it has none: the shelf as it is now is the one to size by. */
  function settleShelf(pane: string) {
    if (agentBlocks.get(pane)?.hasLater) return;
    shelfAtEnd[pane] = shelfHeight[pane] ?? 0;
    if (shelfTook[pane]) shelfTook[pane] = 0;
  }
  function shelfChanged(pane: string, height: number) {
    shelfHeight[pane] = height;
    if (stickOf(pane)?.following === false || agentBlocks.get(pane)?.hasLater) shelfTook[pane] = height - (shelfAtEnd[pane] ?? 0);
    else settleShelf(pane);
    tick().then(() => {
      const el = scrollerOf(pane);
      const stick = el && sticks.get(el);
      if (stick && followsAfterResize(el, stick.following, STICK_THRESHOLD_PX)) stick.jumpToEnd();
    });
  }
  // With the console in front its header, live list and the pane's corner replace the main pane's shelf (docs/features/cli.md). The
  // shelf is unmounted then without telling its last height, and what it took would stay in `--shelf-took`: the
  // full-pane agent card was drawn that much taller than its pane, so no scroll could bring its bottom into view.
  // Its height is forgotten when the console takes over (the corner floats, so it takes nothing).
  $effect(() => {
    if (!cliInFront || splitActive) return;
    untrack(() => {
      shelfHeight[MAIN] = 0;
      shelfAtEnd[MAIN] = 0;
      if (shelfTook[MAIN]) shelfTook[MAIN] = 0;
    });
  });

  // The shelf runs only while this terminal is on screen. A background desktop is mounted with
  // `display: none` and a covered terminal is `visibility: hidden`: listing their blocks would poll
  // previews and hold the clock for stubs nobody can see, and Ctrl+Alt+L would scroll a terminal
  // the user cannot see and call that a success.
  const shelfActive = $derived((!desktopId || desktopId === desktopStore.activeDesktopId) && !layerHidden);
  // What the observer recorded while this terminal was hidden is stale, and a block still out of
  // view would not be reported again (an observer reports changes): ask afresh on reveal.
  $effect(() => {
    if (shelfActive) untrack(() => liveShelfVisibility.rescan());
  });
  let mainShelf: { jumpFirst: () => boolean } | undefined = $state();
  const paneShelves: Record<string, { jumpFirst: () => boolean }> = $state({});
  const liveSessionOf = (executionId: string) => desktopStore.getLiveInlinePtySession(executionId) ?? undefined;
  /** What the console in front runs: its header's needs-you buttons and its live list read it. */
  const consoleLive = $derived<ConsoleLive | null>(cliInFront && !splitActive ? {
    live: cliLive, moved: cliMoved, waiting: waitingRows, machines: cliMachinesShown, liveSessionOf, onGoTo: showMoved,
    onBringBack: bringBack,
    onStop: (executionId) => desktopStore.stopExecution(executionId)
  } : null);

  // --- The agent detail view ---------------------------------------------------------------------
  // A pane whose newest live terminal is an agent (the daemon's `agent` on its activity: claude, agy,
  // codex, copilot, ...) shows that terminal stretched to every edge of what is left of the pane, under a
  // top carousel of what the agent posted for the user (AgentCarousel). The terminal is as tall as the pane's
  // scroller but stays IN the transcript: what ran before it is above it and what ran after is below, always
  // a scroll away (it used to be laid over the pane with scrolling off, so that output could not be reached).
  // It is the pane's default view, the
  // same for every host (the rule is the program, never the transport). Nothing else is rearranged: a
  // split keeps its boxes, Fullscreen still covers the whole view, and a terminal the user put back to the
  // standard size stays there (agent-detail.svelte.ts, kept by the desktop's daemon).
  //
  // At most one block per pane is full size: the newest live terminal, when it is an agent's. The other
  // terminals keep the standard size above it. It does not follow the focus: that would resize two programs
  // on every click between them.
  interface AgentBlock { executionId: string; daemonProcessId: string; stretched: boolean; hasEarlier: boolean; hasLater: boolean }
  function agentBlockOf(pane: string): AgentBlock | null {
    const shown = renderedExecutions.filter((r) => r.pane === pane && !r.parked);
    const last = shown.findLast((r) => hasLivePty(r.execution));
    if (!last) return null;
    const owner = processById.get(last.processId);
    const daemonProcessId = liveSessionOf(last.execution.id) ?? (owner?.type === 'pty' ? owner.daemonProcessId : undefined);
    if (!daemonProcessId || !processActivity.get(daemonProcessId)?.agent) return null;
    return { executionId: last.execution.id, daemonProcessId, stretched: agentDetail.stretched(desktopId, daemonProcessId), hasEarlier: shown[0] !== last,
      hasLater: shown.at(-1) !== last };
  }
  /** Each pane's agent terminal, by pane (`main` when the desktop shows one process). */
  const agentBlocks = $derived.by(() => {
    const out = new Map<string, AgentBlock>();
    if (!desktopId) return out;
    for (const pane of splitActive ? paneIds : ['main']) {
      const b = agentBlockOf(pane);
      if (b) out.set(pane, b);
    }
    return out;
  });
  const agentBlockByExecution = $derived(new Map([...agentBlocks.values()].map((b) => [b.executionId, b])));
  /** The pane holds its agent terminal stretched (and Fullscreen is not covering everything instead). */
  const paneStretched = (pane: string) => {
    const b = agentBlocks.get(pane);
    return !!b && b.stretched && fullscreenExecutionId === null;
  };
  function toggleStretch(executionId: string) {
    const b = agentBlockByExecution.get(executionId);
    if (!b || !desktopId) return;
    agentDetail.setStretched(desktopId, b.daemonProcessId, !b.stretched);
    ptyRefreshToken++;
    // Stretched from part-way up the transcript: show all of it. The block is exactly one view tall.
    if (!b.stretched) tick().then(() => blockElement(executionId)?.scrollIntoView({ block: 'nearest' }));
  }
  const blockElement = (executionId: string) =>
    outputContainer?.querySelector<HTMLElement>(`[data-execution-id="${CSS.escape(executionId)}"]`);

  /**
   * "Earlier output" on a terminal: a wheel or a finger over a terminal belongs to its program, so a
   * terminal that covers the pane needs a way up that is not a scroll over it. Goes up most of a view,
   * keeping the terminal's top edge in sight, and gives the keyboard to the block above: PageUp and the
   * arrows carry on from there.
   */
  function showEarlier(executionId: string) {
    const block = blockElement(executionId);
    const view = block?.closest<HTMLElement>('.pane, .output-container');
    if (!block || !view) return;
    const top = block.getBoundingClientRect().top - view.getBoundingClientRect().top;
    view.scrollTop += top - view.clientHeight * 0.85;
    const headers = blockHeaders().filter((h) => view.contains(h));
    const at = headers.findIndex((h) => block.contains(h));
    headers[at - 1]?.focus({ preventScroll: true });
  }
  // Blocks the full-screen terminal covers that need the user (hidden-attention.ts): its header
  // says so and leaves full screen, so a failed reattach is never hidden behind a docked terminal.
  const hiddenAttention = $derived(hiddenNeedingAttention(
    renderedExecutions, fullscreenExecutionId, (sid) => !!interruptions.reasonFor(sid), liveSessionOf));

  /** The console's running work, by where it is (the header count's list). False without a console, or with nothing running. */
  export function openLiveList(): boolean {
    return cliInFront && !splitActive ? paneCorner?.focusLiveList() ?? false : false;
  }

  /** Jump to the first stub of the focused pane's shelf (Ctrl+Alt+L). False when it is empty. */
  export function jumpToLive(): boolean {
    // With the CLI in front, Ctrl+Alt+L focuses the pane's corner (it carries what the live strip did that has no
    // other home: needs-you items, the undo offer, the live list).
    if (cliInFront && !splitActive) {
      const went = consoleHeader?.focusNeedsYou() || (paneCorner?.focusCorner() ?? false);
      // Both lie under a full-screen terminal, and so does what they go to.
      if (went && fullscreenExecutionId !== null) toggleFullscreen(fullscreenExecutionId);
      return went;
    }
    if (!shelfActive) return false;
    const shelf = splitActive && foregroundId ? paneShelves[foregroundId] : mainShelf;
    return shelf?.jumpFirst() ?? false;
  }

  function handleKeyDown(event: KeyboardEvent) {
    // Every mounted desktop's Terminal shares this window-level keydown listener (desktops are
    // CSS-hidden, not unmounted). Only the active desktop's terminal must react — otherwise
    // Ctrl+H/Ctrl+L/Ctrl+C fire once per open desktop (e.g. 3 desktops → 3 agent chats).
    if (desktopId && desktopId !== desktopStore.activeDesktopId) return;

    // Alt+Arrow walks the live panes: from inside one (a terminal included — terminal-focus.ts
    // gives it up there), from the command input, or with nothing focused. It takes the place of
    // Alt+Up's step into the history while a pane layout is shown.
    if (splitActive && isPaneNavChord(event)) {
      const t = event.target as HTMLElement | null;
      const fromInput = !t || t === document.body || t.classList?.contains('input');
      if ((fromInput || inPaneLayout(event)) && movePaneFocus(event)) {
        event.preventDefault();
        return;
      }
    }

    // Ctrl+C, Ctrl+L and Ctrl+H below are the three a terminal needs most — interrupt, clear, and
    // a plain control code. While a terminal has focus they are its input, not app shortcuts.
    if (shouldYieldToTerminal(event)) return;

    // Alt+Up: step out of the input and into the history. Only from the command input (or
    // with nothing focused) — a focused table or editor owns Alt+Up for itself.
    if (event.altKey && !event.ctrlKey && !event.shiftKey && !event.metaKey && event.key === 'ArrowUp') {
      const t = event.target as HTMLElement | null;
      const fromInput = !t || t === document.body || t.classList?.contains('input');
      if (fromInput && focusLastBlock()) event.preventDefault();
    }

    // Ctrl+C to cancel current execution
    if (event.ctrlKey && event.key === 'c' && desktopStore.cancel()) {
      event.preventDefault();
    }

    // Ctrl+L to clear terminal output
    // Not with Alt: Ctrl+Alt+L is the live shelf's jump, which must never clear the history.
    if (event.ctrlKey && !event.altKey && event.key === 'l') {
      event.preventDefault();
      // clear() removes finished output for good and ends nothing: a running command stays, a live inline terminal
      // goes to the dock, and the commands stay in the history (utils/console-clear.ts). The same path `cls` takes.
      desktopStore.clear();
    }

    // Ctrl+H - Quick agent help (an /acp chat naming no agent: the host starts BEAGLE_ACP_COMMAND, else this
    // project's last agent, else its default) with current command input as context
    if (event.ctrlKey && event.key === 'h') {
      event.preventDefault();
      const currentInput = desktopStore.inputBuffer;
      const prompt = currentInput.trim()
        ? `Help me with this PowerShell command: ${currentInput}`
        : undefined;
      launchPty({ type: 'acp', args: [], initialPrompt: prompt, label: 'Agent Help' });
    }
  }

  onMount(() => {
    window.addEventListener('keydown', handleKeyDown);
    document.addEventListener('selectionchange', markSelectedTerminals);
    return () => {
      window.removeEventListener('keydown', handleKeyDown);
      document.removeEventListener('selectionchange', markSelectedTerminals);
    };
  });

  /** The output area's selection as one range, or null when it has none here. */
  function outputSelection(): Range | null {
    const sel = document.getSelection();
    if (!sel || sel.rangeCount === 0 || sel.isCollapsed || !outputContainer) return null;
    const range = sel.getRangeAt(0);
    return range.intersectsNode(outputContainer) ? range : null;
  }

  // A drag across blocks copies each command with its output, as it reads (block-copy.ts).
  function handleOutputCopy(event: ClipboardEvent) {
    const range = outputSelection();
    if (!range || !outputContainer || !event.clipboardData) return;
    const text = composeBlockCopy(range, outputContainer);
    if (text === null) return;
    event.preventDefault();
    event.clipboardData.setData('text/plain', text);
  }

  // A terminal is a canvas the selection highlight cannot reach, so the ones it covers are tinted instead.
  // Transient, like the selection it mirrors.
  function markSelectedTerminals() {
    if (!outputContainer) return;
    const range = outputSelection();
    const covered = new Set(range ? copySourcesIn(range, outputContainer) : []);
    for (const el of outputContainer.querySelectorAll('.inline-pty')) {
      el.classList.toggle('copy-selected', covered.has(el));
    }
  }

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
    const shown = fullscreenExecutionId !== null && proc.id === foregroundId ? fullscreenExecutionId
      : modeOf(proc.id) !== 'live' ? newestLivePty(proc.id)?.id : undefined;
    return shown && liveSessionOf(shown);
  }
  /** A console's program can run on another machine than the console. */
  const managerOfProgram = (program: string) => {
    const ranOn = renderedExecutions.find((r) => liveSessionOf(r.execution.id) === program)?.execution.sessionManagerId;
    return () => processStore.getProcess(program)?.sessionManagerId ?? ranOn ?? desktopStore.sessionManagerOfSource(program);
  };
  const processOfDrag = (pane: string | null) => (pane ? processById.get(pane) : undefined) ?? desktopStore.activeForegroundProcess;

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
      if (splitActive && pane && pane !== foregroundId && (event.target as Element).closest('.inline-pty')) focusGlance(pane);
      return;
    }

    if (!event.dataTransfer) return;

    const proc = processOfDrag(pane);
    const nothingTakesIt = () =>
      notificationStore.showToast('Nothing here takes files', 'Drop them on a terminal, a chat or a command input.', 'error');
    const toFront = (id: string) => { if (splitActive && id !== foregroundId) focusGlance(id); };
    // A chat's small pane shows its last line only, so its own drop is not under the pointer.
    if (isViewProcess(proc)) {
      const chat = proc?.type === 'agent' ? overlay?.chatForProcess(proc.id)?.session : undefined;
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
      if (splitActive && proc.id !== foregroundId) focusGlance(proc.id);
      else if (proc.type !== 'pty' && !shown) commandInputRef?.focus();
      return;
    }

    // In front first: the copy is reported where it was let go.
    if (splitActive && proc) focusPane(proc.id);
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

  // groupOutputs moved to ExecutionBlock.svelte
</script>

<svelte:window
  onpointerdowncapture={() => { pressFocus = { focus: foregroundId, inputHidden: inputHiddenNow }; }}
  onpointerupcapture={() => setTimeout(releasePress)}
  onpointercancelcapture={releasePress}
  onblur={releasePress}
/>

    <!-- A pane's header, herdr desktop's way: its name, and on hover or focus its layout buttons.
         It is the pane's handle: dragged, it goes onto another pane, the dock or a desktop
         (process-drag.svelte.ts) — never the body, where a drag selects text. A shell pane's blocks
         carry no placement controls of their own (a tile's, a chat's and a page's headers do), so
         its splits are here; `lone` is the header of a shell shown alone, which has no zoom. -->
    <!-- At the end of a pane's title: what its programs ask (opens it in the window's panel), and the messages its agents
         have not read (every view's mark: CountMark). -->
    {#snippet mailMark(processId: string)}
      {@const process = processById.get(processId)}
      {@const owners = process ? terminalIdsOf(process) : []}
      {@const unread = processMessages.unread(owners)}
      <PostMarker {owners} inTitle />
      <CountMark kind="message" size="small" count={unread} label={unreadWords(unread)}
        onopen={(el) => openMessages(owners, process?.name ?? 'this terminal', el)} />
    {/snippet}
    {#snippet paneHeader(processId: string, focused: boolean, lone: boolean)}
      {@const h = paneHeaderOf(processId)}
      {@const paneProcess = processById.get(processId)}
      <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
      <div class="pane-title tile-row pane-reveal-host" class:focused class:lone class:needs={h?.state.tone === 'needs'}
        data-testid={lone ? 'lone-pane-title' : 'pane-title'}
        data-process-id={processId}
        role="group" tabindex="-1" aria-label={h?.label ?? ''}
        onpointerdown={(e) => { if (desktopId) processDrag.press(e, desktopId, processId, { el: e.currentTarget as HTMLElement }); }}
        >{#if h}<TileHeader title={h.title} nameTitle={`${h.name} · drag to a pane, the dock or another desktop`} headerState={h.state}
          glyph={h.glyph} place={h.place} machine={h.machine} {desktopId} ownerProcessId={processId}
          cwdTestId="pane-cwd" mail={paneMail} hover={paneHover} trailing={paneTrailing} keepButtons
          flow={paneProcess ? processRingFlow(paneProcess, h.state.orb === 'working' ? 'working' : 'ready') : undefined} />{/if}</div>
      {#snippet paneMail()}{@render mailMark(processId)}{/snippet}
      {#snippet paneHover()}
        {#if desktopId && splitsFromTitle(processId)}
          <PaneSplitButtons {desktopId} {processId} testIdPrefix="pane-title"
            zoom={lone ? undefined : { zoomed: paneLayout?.zoomed === processId, toggle: () => desktopStore.togglePaneZoom(desktopId!, processId) }} />
        {/if}
      {/snippet}
      {#snippet paneTrailing()}
        <!-- A page drawn small is a glance (its page parked): its own bar, with the ✕, is not on
             screen, so the title carries the one Close (process-close.ts). -->
        {#if desktopId && !lone && (isBrowser(processId) || isViewer(processId)) && modeOf(processId) !== 'live'}
          <PaneCloseButton {desktopId} {processId} />
        {/if}
      {/snippet}
    {/snippet}

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div
  class="terminal"
  bind:this={terminalEl}
  data-center-root={desktopId ?? ''}
  class:input-top={settingsStore.inputPosition === 'top'}
  onclick={handleTerminalClick}
  ondragenter={handleDragEnter}
  ondragover={handleDragOver}
  ondragleave={handleDragLeave}
  ondrop={handleDrop}
>
  {#if !splitActive && desktopId && foregroundId && splitsFromTitle(foregroundId) && !agentInFront && !browserInFront && !viewerInFront && !panelInFront}
    {@render paneHeader(foregroundId, true, true)}
  {/if}
  {#if !splitActive}
    {#if agentBlocks.has('main')}
      <AgentCarousel owners={surfaceOwnersOf(foregroundId, 'main')} {desktopId} />
    {:else}
      <SurfaceStrip processId={foregroundId} owners={surfaceOwnersOf(foregroundId, 'main')} panels={false} />
    {/if}
  {/if}
  <!-- The pane as a tab group (model pane-tabs): its CLI, everything from here to the end of the output, and the
       panels its program opened. Split, each pane is its own group (below) and this one only draws its CLI. -->
  <PaneTabs {desktopId} {overlay} hostId={splitActive || panelInFront ? null : foregroundId} owners={surfaceOwnersOf(foregroundId, 'main')}
    enabled={!splitActive && !panelInFront}>
  {#if !splitActive}
    {#if !cliInFront}
    <LiveShelf bind:this={mainShelf} rendered={renderedExecutions} pane="main" paneProcessId={foregroundId}
      foregroundProcessId={foregroundId} scroller={() => outputContainer} {liveSessionOf} {overlay}
      active={shelfActive} onHeightChange={(h) => shelfChanged(MAIN, h)} focusFallback={focusInput} />
    {/if}
  {/if}
  {#if consoleLive && cliRow}
    <ConsoleHeader bind:this={consoleHeader} machines={cliMachinesShown} target={consoleStore.targetOf(cliRow)} cli={consoleLive} onLeave={leaveToWork}
      {liveOnly} finishedHidden={renderedExecutions.filter((r) => !r.parked && r.execution.endTime).length}
      olderDaemon={consoleStore.isUnsupported(cliRow.id)}
      onToggleFilter={() => (liveOnly = !liveOnly)} onOpenLiveList={() => paneCorner?.openLiveList()}
      onStopAll={() => { if (foregroundId && confirm('Stop everything running in this console?')) desktopStore.stopAllExecutions(foregroundId); }} />
  {/if}
  {#if extraShell && cliRow}
    <div class="extra-shell-notice" data-testid="extra-shell-notice">
      <span>This desktop's console is "{cliRow.name}". This shell keeps its history and running work.</span>
      <button type="button" data-testid="fold-into-cli" disabled={foldBlocked}
        title={foldBlocked ? `The console already has a ${hostLabelOf(processConnectionKey(extraShell))} shell.` : 'Make this the console\'s shell for its machine; nothing restarts'}
        onclick={foldExtraShell}>Fold into the console</button>
      {#if foldBlocked}<span class="why">The console already has a shell on this machine.</span>{/if}
      <button type="button" data-testid="close-extra-shell" onclick={() => { if (desktopId && extraShell) endProcess(desktopId, extraShell.id); }}>Close this shell…</button>
      {#if foldError}<span class="why" role="alert">{foldError}</span>{/if}
    </div>
  {/if}
  {#if moveMenu}
    <div use:portal data-testid="move-menu">
      <ContextMenu items={moveItems} x={moveMenu.x} y={moveMenu.y} label="Move to" onClose={() => (moveMenu = null)} />
    </div>
  {/if}
  {#if endedForeground}
    <EndedProcessBar process={endedForeground.process} action={endedForeground.action} resume={endedForeground.resume} />
  {/if}
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <div
    class="output-container"
    class:split={splitActive}
    class:agent={agentInFront || browserInFront || viewerInFront || panelInFront}
    class:stretched={!splitActive && paneStretched('main')}
    style:--shelf-took="{shelfTook[MAIN] ?? 0}px"
    bind:this={outputContainer}
    bind:clientHeight={listViewHeight}
    use:followEnd={MAIN}
    oncopy={handleOutputCopy}
    onkeydown={handleBlockKeyDown}
    onfocusin={(e) => { blockCursorActive = !!(e.target as HTMLElement).matches?.('[data-block-header]'); }}
    onfocusout={() => { blockCursorActive = false; }}
  >
    <!-- Floating, never a row: the output's last line sits directly on the command bar (PaneCorner). -->
    <PaneCorner bind:this={paneCorner} entryAtTop={settingsStore.inputPosition === 'top'} viewHeight={listViewHeight}
      scroller={() => outputContainer} onLeave={leaveToWork}
      cli={consoleLive} />
    <!-- What stands in for the pane's content, at the list's far end from the entry: never between the output and the bar. -->
    {#snippet paneNotices()}
      {#if sendingTo}
        <FirstInstallCard host={sendingTo.label} progress={connectionStore.getConnectionState(sendingTo.key)?.stageMessage}
          onPlain={connectionStore.canStopInstall(sendingTo.key) ? () => void plainInstead(sendingTo.key, sendingTo.label) : undefined} />
      {:else if setupFailure?.setup && isFirstInstall(setupFailure.setup)}
        {@const p = processById.get(setupFailure.processId)}
        {@const key = p ? processConnectionKey(p) : undefined}
        <FirstInstallCard host={key ? hostLabelOf(key) : (setupFailure.host ?? 'The host')} setup={setupFailure.setup}
          onSend={() => key && void sendHelper(key, hostLabelOf(key), () => restoreStatus.retryConnect(setupFailure.processId, true))}
          onPlain={() => key && void plainInstead(key, hostLabelOf(key))} />
      {:else if setupFailure?.setup}
        <!-- A host that needs setup before it connects: the pane's content until it does (the bar is tinted meanwhile). -->
        <HostSetupCard
          setup={setupFailure.setup}
          host={setupFailure.host ?? processById.get(setupFailure.processId)?.name ?? 'The host'}
          onRetry={() => restoreStatus.retryConnect(setupFailure.processId, true)}
        />
      {/if}
      {#if unverifiedProcess?.sessionId}
        <PaneInterruptionMarker
          sessionId={unverifiedProcess.sessionId}
          sessionManagerId={unverifiedProcess.sessionManagerId}
        />
      {/if}
    {/snippet}
    {#if !listAtTop}{@render paneNotices()}{/if}
    {#snippet earlierFold(count: number)}
      <button type="button" class="earlier-fold" data-testid="earlier-fold" onclick={() => (earlierOpen = true)}>
        ▸ {count} earlier command{count === 1 ? '' : 's'}
      </button>
    {/snippet}
    {#snippet execSlot(execution: Execution, parked: boolean, fillsPane = false, ownerId = '')}
      {@const tile = desktopId && processById.get(ownerId)?.type === 'pty' ? ownerId : null}
      <!-- An inline terminal (started at a shell's prompt) gets the same controls, done to the block:
           it is the terminal the user is looking at, whatever process's transcript holds it. -->
      {@const inline = !tile && desktopId && ownerId && execution.outputs.some((o) => o.type === 'pty')
        && desktopStore.getLiveInlinePtySession(execution.id) ? ownerId : null}
      <!-- Its × also when the page holds no live binding yet (a restored block not on screen since):
           the block still runs its terminal, and the × is how it is ended (inlinePtyProcessOf). -->
      {@const closeable = inline ?? (!tile && desktopId && ownerId && inlinePtyProcessOf(desktopStore, execution) ? ownerId : null)}
      <div class="exec-slot" class:parked class:lifting={liftingExecution === execution.id} use:observeVisibility={{ id: execution.id, parked }} use:followBlock={{ shown: !parked, pin: !listAtTop }}>
      {#if liftingExecution === execution.id}
        <div class="lift-label" data-testid="lift-label">Release here or press Esc to leave it</div>
        {#if inputMode.touch && desktopId}
          <ConsoleDropBar {desktopId} applies={barApplies} onDrop={dropOnBar} placement="inline" />
        {/if}
      {/if}
      <ExecutionBlock
        {execution}
        {fillsPane}
        stretched={!fillsPane && !parked && fullscreenExecutionId === null && agentBlockByExecution.get(execution.id)?.stretched === true}
        onToggleStretch={!fillsPane && agentBlockByExecution.has(execution.id) ? () => toggleStretch(execution.id) : undefined}
        onShowEarlier={agentBlockByExecution.get(execution.id)?.hasEarlier || Object.values(covering).includes(execution.id) ? () => showEarlier(execution.id) : undefined}
        isFullscreen={fullscreenExecutionId === execution.id}
        hiddenAttention={fullscreenExecutionId === execution.id ? hiddenAttention : 0}
        refreshToken={ptyRefreshToken}
        onToggleFullscreen={() => toggleFullscreen(execution.id)}
        onPtyFocus={() => handlePtyFocus(execution.id)}
        onPtyBlur={handlePtyBlur}
        onPtySessionCreated={handlePtySessionCreated}
        onPtySessionExited={handlePtySessionExited}
        liveSessionId={desktopStore.getLiveInlinePtySession(execution.id)}
        onStop={() => desktopStore.stopExecution(execution.id)}
        onRerun={!tile && (execution.endTime || execution.cutOff) && execution.command.trim() && !execution.id.startsWith('system-') ? () => rerunBlock(execution) : undefined}
        onRunStandard={!tile && execution.enhanced && execution.endTime ? () => rerunBlock(execution, null) : undefined}
        onClear={!tile && ownerId && execution.endTime ? () => desktopStore.clearFinishedOutput(ownerId, execution.id) : undefined}
        onDock={() => dockBlock(execution.id)}
        placementControls={tile ? tileControls : inline ? inlineControls : undefined}
        closeControl={tile ? tileClose : closeable ? inlineClose : undefined}
        headerHost={tile ?? null}
        besidePanels={!!tile && besidePanels.has(tile)}
        endedControls={tile ? tileEnded : undefined}
        onHeaderDrag={tile && !execution.endTime ? (e, el) => processDrag.press(e, desktopId!, tile, { el }) : undefined}
        focused={!!tile && !parked && (splitActive ? ownerId === foregroundId : true)}
        {homeHost}
        inShell={!tile}
        headerTestId={tile && splitActive && !parked ? 'pane-title' : undefined}
        mail={tile ? tileMail : undefined}
        {desktopId}
        ownerProcessId={ownerId || null}
        autoCollapsed={!parked && !!cliPlan?.collapsed.has(execution.id)}
        onUserToggle={cliPlan ? (open) => { if (open) userOpenedRows.add(execution.id); else userOpenedRows.delete(execution.id); } : undefined}
        rowMachine={cliPlan && !parked ? machineLabelFor(execution) : null}
        lastLine={cliPlan && execution.endTime ? lastLineOf(execution) : ''}
        failureTail={cliPlan ? failureTailOf(execution) : []}
        capLines={cliPlan && !parked && cliLive.length > 1 ? (listAtTop ? 6 : 12) : 0}
        needsYou={!!cliPlan && processActivity.get(liveSessionOf(execution.id))?.state === 'needs-input'}
        cardSize={!parked && cliPlan ? cardSizeOf(execution.id) : null}
        onCardUserSized={() => userSizedCards.add(execution.id)}
      />
      {#snippet tileMail()}{@render mailMark(tile!)}{/snippet}
      {#snippet tileEnded()}
        <!-- An exited tile's header: Resume its conversation, or Dismiss it — nothing to drag. -->
        <EndedTileActions desktopId={desktopId!} processId={tile!} />
      {/snippet}
      {#snippet tileControls(extra: ContextMenuItem[])}
        <!-- A terminal tile is a desktop process like a chat or a browser panel: the same Move /
             Dock controls (pane-actions.ts), docked or not — a docked terminal's view had none, so
             it could neither be moved nor put back from where it was. Split right / down open a new
             terminal in the new half; there is no "Show beside what is in front" (noSplit): a
             terminal's place is the main panel, and "Into the main panel" is the way back there when
             a shell on its session can hold it (inline-pty-dock.ts mergeTile). -->
        <!-- Its header is the pane's one header: the messages mark is after its name (mail), and its own acts are
             first in this ⋯ (extra), so the header has one ⋯. -->
        <PaneControls desktopId={desktopId!} processId={tile!} noSplit recede extraItems={extra}
          merge={desktopStore.canMergeTerminal(desktopId!, tile!) ? () => mergeTile(tile!) : undefined} />
      {/snippet}
      {#snippet tileClose()}
        <!-- The tile's ×: the rail's Close, the same act (process-close.ts). -->
        <!-- Beside its peeled panel the command moves as the panel does: Move, then ×. -->
        {#if besidePanels.has(tile!)}<TileMoveButton processId={tile!} />{/if}
        <PaneCloseButton desktopId={desktopId!} processId={tile!} close={tileCloseAct(tile!)} />
      {/snippet}
      {#snippet inlineClose()}
        <!-- A running block's ×: docks its terminal, still running (process-close.ts). -->
        <PaneCloseButton desktopId={desktopId!} processId={closeable!}
          close={closeTerminalBlockAct(execution.id, execution.command, undefined, dockRecorded)} />
      {/snippet}
      {#snippet inlineControls(extra: ContextMenuItem[])}
        <PaneControls desktopId={desktopId!} processId={inline!} recede
          extraItems={cardSizeOf(execution.id)
            ? [{ label: 'Fill the console', testId: 'card-fill', action: () => userSizedCards.add(execution.id) }, ...extra]
            : extra}
          inline={{
          dock: () => dockBlock(execution.id),
          move: (to) => moveBlock(execution.id, to),
          drag: { id: `block:${execution.id}`, label: execution.command, lift: () => liftBlock(execution.id) }
        }} />
      {/snippet}
      </div>
    {/snippet}
    {#if splitActive}
      <div class="panes" class:dragging={draggingBorder} data-testid="split-panes" data-pane-count={paneIds.length}
        data-pane-nav=""
        bind:this={panesEl} bind:clientWidth={panesWidth} bind:clientHeight={panesHeight}>
        <!-- One box per pane, absolutely placed from the layout, keyed by process: a split, a
             select-layout or a drag moves boxes and never remounts a running terminal. -->
        {#each paneIds as processId, i (processId)}
          {@const box = paneBoxes.get(processId)}
          {@const list = paneLists.get(processId) ?? []}
          {@const fills = list.length === 1 && fillsPane(processId, list[0])}
          {@const mode = modeOf(processId)}
          {@const paneState = paneStates.get(processId)}
          <!-- The column takes the pointer, so a click on this pane's header or shelf focuses it too. -->
          <!-- svelte-ignore a11y_no_static_element_interactions -->
          <div class="pane-col" class:zoomed-out={!box} class:glance={mode !== 'live'} data-testid="layout-pane"
            data-process-id={processId} data-pane-mode={mode} data-pane-state={paneState ?? 'unknown'}
            style:left="{(box?.x ?? 0) * 100}%" style:top="{(box?.y ?? 0) * 100}%"
            style:width="{(box?.w ?? 0) * 100}%" style:height="{(box?.h ?? 0) * 100}%"
            onpointerdown={() => (mode === 'live' ? focusPane(processId) : focusGlance(processId))}
            onfocusin={() => (paneWithFocus = processId)}
            onfocusout={(e) => { if (paneWithFocus === processId && !(e.relatedTarget instanceof Node && (e.currentTarget as HTMLElement).contains(e.relatedTarget))) paneWithFocus = null; }}
            data-asking={highlightsQuestion(paneState, paneWithFocus === processId) ? '' : undefined}>
            {#if paneState}<StateRing state={paneState} still announce={false} seen={!highlightsQuestion(paneState, paneWithFocus === processId)} />{/if}
            <!-- A terminal tile's block header IS the pane's header (one row, Decision 2): no title strip above it.
                 A live panel's bar (PanelHost) is too: its title, where it came from, Back, ×, and the drag. -->
            {#if !(mode === 'live' && ((list.length === 1 && processById.get(processId)?.type === 'pty') || isPanel(processId)))}{@render paneHeader(processId, processId === foregroundId, false)}{/if}
            {#if mode === 'live'}
              {#if agentBlocks.has(processId)}
                <AgentCarousel owners={surfaceOwnersOf(processId, processId)} {desktopId} />
              {:else}
                <SurfaceStrip {processId} owners={surfaceOwnersOf(processId, processId)} panels={false} />
              {/if}
            {/if}
            <!-- This pane's tab group (model pane-tabs): its CLI below, and the panels its program opened. -->
            <PaneTabs {desktopId} {overlay} hostId={processId} owners={surfaceOwnersOf(processId, processId)}
              enabled={mode === 'live' && !isPanel(processId)}>
            <LiveShelf bind:this={paneShelves[processId]} rendered={renderedExecutions} pane={processId} paneProcessId={processId}
              foregroundProcessId={foregroundId} scroller={() => paneEls[processId]} {liveSessionOf} {overlay}
              active={shelfActive && mode === 'live'} onHeightChange={(h) => shelfChanged(processId, h)} focusFallback={focusInput} />
            <!-- A glance keeps the pane's blocks MOUNTED, hidden like a parked terminal: growing or
                 focusing it shows its terminal again with no re-attach, and while hidden its WebGL
                 context goes back to the page's budget (gpu-renderer.ts). -->
            {#if mode !== 'live'}
              {@const g = glanceOf(processId)}
              <PaneGlance {mode} state={paneState} screenId={g.screenId} sessionManagerId={g.sessionManagerId} fallback={g.fallback} />
            {/if}
            <!-- svelte-ignore a11y_no_static_element_interactions -->
            <div class="pane" class:focused={processId === foregroundId} class:fill={fills} class:glanced={mode !== 'live'}
              class:stretched={!fills && paneStretched(processId)}
              data-testid={paneTestId(i)} style:--shelf-took="{shelfTook[processId] ?? 0}px"
              bind:this={paneEls[processId]} use:followEnd={processId}>
              {#if isAgent(processId)}<AgentHost {processId} {desktopId} {overlay} />{/if}
              {#if isBrowser(processId)}<BrowserHost {processId} {desktopId} />{/if}
              {#if isViewer(processId)}<ViewerHost {processId} />{/if}
              {#if isPanel(processId)}<PanelHost {processId} />{/if}
              {#each list as execution (execution.id)}{@render execSlot(execution, false, fills, processId)}{/each}
            </div>
            </PaneTabs>
          </div>
        {/each}
        <!-- A focusable separator is the ARIA window-splitter pattern. -->
        {#each paneHandles as h (h.path.join('.') + ':' + h.index)}
          <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
          <div class="split-handle" class:horizontal={h.dir === 'v'} data-testid="split-handle" role="separator"
            aria-orientation={h.dir === 'h' ? 'vertical' : 'horizontal'}
            tabindex="0" aria-valuenow={Math.round(borderAt(h) * 100)}
            style:left="{h.x * 100}%" style:top="{h.y * 100}%"
            style:width={h.dir === 'h' ? null : `${h.w * 100}%`} style:height={h.dir === 'h' ? `${h.h * 100}%` : null}
            title="Drag to size · double-click to let it follow focus again"
            onpointerdown={(e) => startBorderDrag(e, h)}
            ondblclick={() => unpinBorder(h)}
            onkeydown={(e) => nudgeBorder(e, h)}></div>
        {/each}
        {#each parkedList as { execution, processId } (execution.id)}{@render execSlot(execution, true, false, processId)}{/each}
      </div>
    {:else}
      {#if agentInFront}<AgentHost processId={foregroundId!} {desktopId} {overlay} />{/if}
      {#if browserInFront}<BrowserHost processId={foregroundId!} {desktopId} />{/if}
      {#if viewerInFront}<ViewerHost processId={foregroundId!} />{/if}
      {#if panelInFront}<PanelHost processId={foregroundId!} />{/if}
      {#if cliPlan && cliPlan.earlier.length > 0 && !listAtTop}{@render earlierFold(cliPlan.earlierCommands)}{/if}
      <!-- A terminal tile with panels beside it has the pane, as in a split: its tab is not a card in a transcript. -->
      {#each cliRowsShown as { execution, parked, processId } (execution.id)}{@render execSlot(execution, parked,
        !parked && cliRowsShown.length === 1 && !!desktopId && paneTabs.hasTabs(desktopId, processId) && fillsPane(processId, execution), processId)}{/each}
      {#if cliPlan && cliPlan.earlier.length > 0 && listAtTop}{@render earlierFold(cliPlan.earlierCommands)}{/if}
      {#if listAtTop}{@render paneNotices()}{/if}
      {#if !agentInFront && !browserInFront && !viewerInFront && !panelInFront && renderedExecutions.length === 0}
        {#if startPageShown}
          <StartPage bind:this={startPageRef} onTake={(entry) => commandInputRef?.runLine(lineFor(entry), null)} onLeave={() => commandInputRef?.focus()} />
        {/if}
        {#if assistOn(assistTips)}<EmptyStateTip />{/if}
      {/if}
    {/if}


  </div>
  </PaneTabs>

  <!-- Floating key hints while the history cursor is active; it vanishes when focus leaves. -->
  {#if blockCursorActive}
    <div class="block-hints" aria-hidden="true">
      <span><kbd>↑</kbd><kbd>↓</kbd> move</span>
      <span><kbd>Enter</kbd> fold</span>
      <span><kbd>n</kbd><kbd>p</kbd> running</span>
      <span><kbd>x</kbd> stop</span>
      <span><kbd>d</kbd> dock</span>
      <span><kbd>Esc</kbd> input</span>
      <span><kbd>?</kbd> help</span>
    </div>
  {/if}

  {#if acpPicker}
    {@const picking = acpPicker}
    <AcpAgentPicker
      menu={picking.menu}
      onPick={pickAcpAgent}
      onCancel={closeAcpPicker}
    />
  {/if}

  {#if doctorHost}
    <ConnectionDoctor host={doctorHost} onClose={() => { doctorHost = null; }} />
  {/if}

  {#if showDropZone}
    <DropZone label={dropZoneLabel} />
  {/if}

  {#if dragHere && desktopId && !(inputMode.touch && liftingExecution)}
    <ConsoleDropBar {desktopId} applies={barApplies} onDrop={dropOnBar} placement={listAtTop ? 'bottom' : 'top'} rect={consoleRect} />
  {/if}
  {#if backStub}
    <div class="drop-back-line" role="status" data-testid="drop-back-line">Back into this console</div>
  {/if}
  {#if backOffer?.refused}
    <div class="drop-refused" role="status" data-testid="drop-refused">{backOffer.refused}</div>
  {/if}

  <div class="command-input-slot" class:input-hidden={inputHidden} data-input-hidden={inputHidden || undefined}
    onpaste={consoleIntake.on.onpaste}>
    {#if consoleFiles}<ChatAttachmentList attachments={terminalFiles.of(consoleFiles)} />{/if}
    <CommandInput bind:this={commandInputRef} {desktopId} onEmptyTab={() => startPageRef?.enter() ?? false}
      busy={showSpinner ? { control: queueControl, onBackground: backgroundCurrentExecution, onStopQueue: stopQueue } : null} />
  </div>
</div>

<style>
  .extra-shell-notice {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 4px var(--spacing-md, 12px);
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    border-bottom: 1px solid var(--border-color, #3c4043);
  }

  .extra-shell-notice button {
    background: transparent;
    border: 1px solid var(--border-color, #3c4043);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
  }

  .extra-shell-notice .why {
    color: var(--fg-faint, #6f7378);
  }

  .earlier-fold {
    display: block;
    width: 100%;
    text-align: left;
    height: 24px;
    padding: 0 var(--spacing-md, 12px);
    background: transparent;
    border: 0;
    color: var(--fg-muted, #9aa0a6);
    font-size: 12px;
    cursor: pointer;
  }

  .waiting-act {
    margin-left: 6px;
    background: transparent;
    border: 1px solid var(--border-color, #3c4043);
    border-radius: 3px;
    color: inherit;
    cursor: pointer;
    font-size: 12px;
  }

  .waiting-row {
    height: 24px;
    line-height: 24px;
    padding: 0 var(--spacing-md, 12px);
    font-size: 13px;
    font-family: var(--font-mono, monospace);
    color: var(--fg-muted, #9aa0a6);
  }

  .terminal {
    position: relative;
    height: 100%;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-primary);
    min-height: 0;
    overflow: hidden;
  }

/* One block per slot. Transparent to layout; a parked one (a live terminal of a background tab) is kept mounted but unseen. */
  .exec-slot { display: contents; }
  .exec-slot.parked { display: none; }

  .output-container.split { display: flex; flex-direction: column; overflow: hidden; }
  /* A chat in front fills the area and scrolls itself; parked blocks beside it take no room. */
  .output-container.agent { display: flex; flex-direction: column; overflow: hidden; }
  .pane:has(> :global(.agent-host)), .pane:has(> :global(.browser-host)), .pane:has(> :global(.viewer-host)) { display: flex; flex-direction: column; overflow: hidden; }
  /* The layout's boxes are placed absolutely from pane-layout.ts's rects; each pane column is a
     flex column (title, strip, shelf, scroller) whose scroller takes the rest down to the box's
     bottom edge exactly. */
  .panes { flex: 1; position: relative; min-height: 0; }
  .pane-col { position: absolute; box-sizing: border-box; padding: 3px; display: flex; flex-direction: column; min-width: 0; min-height: 0; }
  .pane-col.zoomed-out { display: none; }
  /* Sizes follow focus and state: a box glides to its new size, except under the pointer. */
  .pane-col, .split-handle { transition: left 0.22s ease, top 0.22s ease, width 0.22s ease, height 0.22s ease; }
  .panes.dragging .pane-col, .panes.dragging .split-handle { transition: none; }
  @media (prefers-reduced-motion: reduce) {
    .pane-col, .split-handle { transition: none; }
  }
  .pane-col.glance { cursor: pointer; }
  /* Hidden, never unmounted: the pane's terminal stays attached while its glance is shown. */
  .pane.glanced { display: none; }
  /* A pane's own header is a tile row (global.css `.tile-row`, TileHeader inside): the pane's drag handle. */
  .pane-title { flex: 0 0 auto; cursor: grab; touch-action: none; }
  .pane-title.lone { border-bottom: 1px solid var(--border-color); }
  .split-handle { position: absolute; z-index: 2; width: 6px; margin-left: -3px; cursor: col-resize; background: var(--border-color, #444); border-radius: 3px; opacity: 0; }
  .split-handle.horizontal { width: auto; height: 6px; margin-left: 0; margin-top: -3px; cursor: row-resize; }
  .split-handle:hover, .split-handle:focus-visible { opacity: 0.8; }
  /* scrollbar-gutter: the scroller's width must not change when its scrollbar appears. A block sizes
     its terminal to the width it sees; when the output then grew past the pane the scrollbar took
     that width back, and every finished block stuck out sideways (nested scrollbars on a long git pull). */
  .pane { flex: 1 1 0; min-width: 0; min-height: 0; overflow-y: auto; scrollbar-gutter: stable; border: 1px solid transparent; border-radius: 4px; padding: 0 var(--view-pad); --view-pad: var(--spacing-xs); }
  /* Focus is not state (Decision 2): a neutral border, never the accent green or the needs-you amber. */
  .pane.focused { border-color: var(--border-focus); box-shadow: 0 0 0 0.5px var(--border-focus); }
  /* A terminal tile's pane: its block is drawn full size inside it (ExecutionBlock fillsPane). */
  .pane.fill { position: relative; overflow: hidden; padding: 0; }
  /* The agent detail view: the pane's agent terminal is drawn to every edge of what the carousel leaves
     (ExecutionBlock stretched: in the flow, exactly one view tall). The pane keeps scrolling: the rest of the
     transcript is above and below the terminal, never under it. */
  .output-container.stretched::before { display: none; }
  /* No padding-top on the scroller: a sticky element sticks to the scroller's padding edge, not its
     top, so a listing's or table's sticky header (file-listing.css, ObjectTable) stuck 16px down,
     with the rows it had scrolled past showing above it. The gap is a spacer that scrolls away. */
  .output-container {
    flex: 1;
    overflow-y: auto;
    scrollbar-gutter: stable;
    --view-pad: var(--spacing-md);
    padding: 0 var(--view-pad);
    min-height: 0;
  }
  .output-container::before {
    content: '';
    display: block;
    flex: none;
    height: var(--spacing-md);
  }

  .command-input-slot {
    display: contents;
  }

  .terminal .command-input-slot.input-hidden {
    display: none;
  }

  .block-hints {
    position: absolute;
    left: var(--spacing-md);
    right: var(--spacing-md);
    bottom: 56px;
    z-index: 4;
    display: flex;
    flex-wrap: wrap;
    gap: 4px 14px;
    padding: 4px 10px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: color-mix(in srgb, var(--bg-tertiary) 94%, transparent);
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.75em;
    pointer-events: none;
  }

  .block-hints kbd {
    padding: 0 5px;
    margin-right: 2px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: var(--bg-secondary);
    color: var(--fg-secondary);
  }

  /* Input at the top: the command input sits directly on the scrolling output, as it does at the bottom — the pane's
     headers (title, shelf, console header, notices) stay above it, never between the entry and the list. The output
     is ordered last, so the entry (the last in-flow item in the markup) lands just above it. */
  .terminal.input-top .command-input-slot {
    display: block;
  }
  .terminal.input-top .output-container {
    order: 1;
  }
  /* The list's head is what meets the entry here: no spacer above the newest output. */
  .terminal.input-top .output-container::before {
    height: 0;
  }
  /* A pane that is a tab group keeps its output inside the group, so the group is what goes last. */
  .terminal.input-top > :global(.pane-tabs.tabbed) {
    order: 1;
  }

  .exec-slot.lifting { opacity: 0.45; }
  .lift-label {
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
    padding: 2px var(--spacing-md, 12px);
  }
  .drop-refused,
  .drop-back-line {
    position: fixed;
    left: 50%;
    bottom: 64px;
    transform: translateX(-50%);
    z-index: 60;
    padding: 6px 12px;
    border-radius: 6px;
    background: var(--bg-elevated, #202124);
    border: 1px solid var(--border, #3c4043);
    color: var(--fg-secondary, #c4c7c5);
    font-size: 12px;
    pointer-events: none;
  }
  /* The shell's own header stays on top: the entry is inset INSIDE the frame, under its header, never above it. */
  .terminal.input-top > .pane-title.lone {
    order: -3;
  }


</style>
