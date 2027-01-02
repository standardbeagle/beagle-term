/**
 * What a typed line starts: a terminal, a chat, an editor, a tile or a task's worker, on the machine its prompt is on.
 * The tab is captured at the keypress and passed along, so an answer that comes late lands where the line was typed.
 */
import { flushSync } from 'svelte';
import { resolveAgentStartDir, resolveClaudeStart } from '$lib/stores/agent-start-dir';
import { desktopStore } from '$lib/stores/desktop.svelte';
import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
import { launchArgv } from '$lib/stores/launch';
import { launchAsking, programOf as launchedProgram } from '$lib/stores/launch-confirm.svelte';
import { placeNotReady, promptPlace, type PromptPlace } from '$lib/stores/prompt-place';
import { openInlineTerminal } from '$lib/stores/pty-route';
import { tryRequest } from '$lib/stores/rpc';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { taskStore, type Task } from '$lib/stores/tasks.svelte';
import { parseAcpCommand, readAcpAgentMenu, type AcpAgentMenu } from '$lib/utils/acp-command';
import type { ClaudeStart, ResumeWanted } from '$lib/utils/claude-command';
import { stripShellPrefix } from '$lib/utils/command-line';
import { parseTileCommand, type TileArgv } from '$lib/utils/desktop-pty-tile';
import { remoteTerminalCommand } from '$lib/utils/remote-terminal-command';
import { parseTaskCommand, type TaskCommand } from '$lib/utils/task-command';
import { parsePtyCommand, type ParsedPtyCommand, type PtyCommandType, type PtyRequestEvent } from './pty-command';

export interface CommandLaunchDeps {
  /** Opens a chat or an editor. */
  onPtyRequest(event: PtyRequestEvent): void;
  focusInput(): void;
}

export function createCommandLaunch(deps: CommandLaunchDeps) {
  function dispatchPtyRequest(event: PtyRequestEvent) {
    deps.onPtyRequest(event);
    // Also emit a custom DOM event for flexibility
    const customEvent = new CustomEvent('pty-request', { detail: event, bubbles: true });
    document.dispatchEvent(customEvent);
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
    resume?: ResumeWanted;
  }, target: ExecutionTarget | null = desktopStore.captureExecutionTarget()): void {
    const notReady = placeNotReady(target);
    if (notReady) {
      desktopStore.addCommandError(params.label ?? params.type, notReady, target ?? undefined);
      return;
    }
    const place = promptPlace(target);
    dispatchPtyRequest({
      type: params.type,
      command: params.command,
      args: params.args,
      label: params.label,
      initialPrompt: params.initialPrompt,
      host: params.host ?? place.host,
      psSessionId: place.sessionId,
      sessionManagerId: place.sessionManagerId,
      ...ownerOf(params.type, place),
      ...(params.resume ? { resume: params.resume } : {})
    });
  }

  /**
   * {@link launchPty} for `--cwd <path>` and `--add-dir <path>`: the host of the tab the command was typed in resolves the path (captured at
   * the keypress — the tab may change during the await), and the agent is started there.
   */
  async function launchPtyAt(params: ParsedPtyCommand, line: string, target: ExecutionTarget | null): Promise<void> {
    const ctx = promptPlace(target);
    const dir = await resolveClaudeStart(ctx.sessionManagerId, params);
    if (!dir.ok) {
      // In the transcript, under the line that asked: a folder that is not there starts nothing, and says so where the
      // user is looking (a blocking alert took the keyboard from the bar).
      desktopStore.addCommandError(line, dir.error, target ?? undefined);
      return;
    }
    // A line that named the folder asks nothing; it is still the session's latest launch.
    void launchAsking(ctx.sessionManagerId, programNamed(params.command, 'an agent'), () => dispatchPtyRequest({
      type: params.type,
      command: params.command,
      args: dir.args,
      label: params.label,
      initialPrompt: params.initialPrompt,
      host: params.host ?? ctx.host,
      psSessionId: ctx.sessionId,
      sessionManagerId: ctx.sessionManagerId,
      ...ownerOf(params.type, ctx),
      ...(dir.cwd ? { cwd: dir.cwd } : {}),
      ...(params.resume ? { resume: params.resume } : {})
    }), { confirmed: !!dir.cwd });
  }

  /** `/claude --resume` and `--continue`: the resume list on the project of the tab the line was typed in, or of `--cwd`. */
  async function openEarlier(resume: ResumeWanted, start: ClaudeStart, line: string, target: ExecutionTarget | null): Promise<void> {
    const refuse = (why: string) => { desktopStore.addCommandError(line, why, target ?? undefined); };
    const notReady = placeNotReady(target);
    if (notReady) return refuse(notReady);
    const place = promptPlace(target);
    const here = sessionManagerStore.getCwd(place.sessionManagerId);
    const at = await resolveClaudeStart(place.sessionManagerId, start);
    if (!at.ok) return refuse(at.error);
    const cwd = at.cwd ?? here;
    if (!cwd) return refuse('The folder of this terminal is not known yet, so its conversations cannot be listed. Try again in a moment.');
    dispatchPtyRequest({ type: 'claude', args: at.args, resume, cwd, sessionManagerId: place.sessionManagerId, ...ownerOf('claude', place) });
  }

  /** Whose it is: an edited file belongs to the shell whose machine it is on, a chat to the tab it was asked for in. */
  function ownerOf(type: PtyCommandType, place: PromptPlace): { ownerProcessId?: string } {
    const id = type === 'edit' ? place.ownerProcessId : place.process?.id;
    return id ? { ownerProcessId: id } : {};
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
    return target ? openInlineTerminal(command, params, target) : null;
  }

  /**
   * What `line`, typed in `target`'s tab, starts on that tab's host (launch.ts). The tab connects again when its
   * session has ended; a command for another machine (`target.shell`) has no tab of its own to connect.
   */
  function launchFrom(target: ExecutionTarget | null, line: string, cwd?: string) {
    return launchArgv(line, {
      sessionManagerId: promptPlace(target).sessionManagerId,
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
    const { sessionManagerId } = promptPlace(target);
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
    const { sessionManagerId, cwd, ownerProcessId } = promptPlace(target);
    if (!target || !desktopId || !sessionManagerId || !cwd || !ownerProcessId) {
      desktopStore.addCommandError(command, 'No session to start a task in');
      return;
    }
    // The shell it runs in owns the task: its durable binding to the host (tasks.svelte.ts). In a console that is the
    // targeted machine's shell, not the console it was typed in, whose own host is another one.
    const started = await taskStore.startFromCwd(desktopId, sessionManagerId, cwd, task.title, task.base, ownerProcessId);
    if ('error' in started) {
      desktopStore.addCommandError(command, started.error, target);
      return;
    }
    await taskStore.launchWorker(started.task.id, () => startWorker(command, task, target, started.task));
  }

  async function startWorker(command: string, task: TaskCommand, target: ExecutionTarget, started: Task): Promise<void> {
    // Expanded where it will run: the worktree is the directory a glob in it means.
    const run = await launchFrom(target, task.line, started.worktreePath);
    if ('error' in run) {
      // The worktree exists by now: running /task again would cut a second one.
      desktopStore.addCommandError(command,
        `The task's worktree is ready at ${started.worktreePath}, but its command was not started: the session this was typed in has ended, so BeagleTerm could not check what the command runs.`, target);
      return;
    }
    const executionId = createInlinePtyExecution(
      command,
      { command: run.command ?? task.command, args: run.command ? run.args : task.args, cwd: started.worktreePath },
      target
    );
    // The block id is this page's only; the durable worker key is its daemon process, written here
    // if the spawn already answered and otherwise when it does (`taskStore.workerBound`).
    if (executionId) {
      taskStore.setWorker(started.id, executionId, desktopStore.getLiveInlinePtySession(executionId));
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
    const ask = (program: string, start: () => void) => void launchAsking(promptPlace(target).sessionManagerId, program, start);

    const tile = parseTileCommand(command);
    if (tile) {
      ask(programNamed(tile.command, 'a shell'), () => void openPtyTile(command, tile, target));
      return true;
    }

    const bareAcp = parseAcpCommand(command);
    if (bareAcp?.kind === 'bare') {
      if (bareAcp.cwdError) alert(`${bareAcp.cwdError}\nUsage: /acp --cwd <directory> [agent]`);
      else if (bareAcp.cwd) void startBareAcp(target, bareAcp.cwd, bareAcp.resume);
      else ask('an agent', () => void startBareAcp(target, undefined, bareAcp.resume));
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

    if (parsed.refused) {
      desktopStore.addCommandError(command, parsed.refused, target ?? undefined);
      return true;
    }
    if (parsed.resume && parsed.type === 'claude') {
      void openEarlier(parsed.resume, parsed, command, target);
      return true;
    }

    // Claude, ACP, and editor use the overlay PTY dispatch
    if (parsed.type === 'claude' || parsed.type === 'acp' || parsed.type === 'edit') {
      if (parsed.cwdError) {
        alert(`${parsed.cwdError}\nUsage: /${parsed.type} --cwd <directory> ${parsed.type === 'acp' ? '[agent]' : '[prompt]'}`);
        return true;
      }
      if (parsed.cwd || parsed.addDirs) {
        void launchPtyAt(parsed, command, target);
        return true;
      }
      if (parsed.type === 'edit') launchPty(parsed, target);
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
  let acpPicker = $state<{ menu: AcpAgentMenu; target: ExecutionTarget | null; cwd?: string; resume?: boolean } | null>(null);

  /**
   * Bare `/acp`: ask the session's host what it means here (`acp:agents`). With `BEAGLE_ACP_COMMAND` set the host
   * starts that, no picker; otherwise the picker opens with this project's last agent preselected. The tab is
   * captured before asking, so the chat opens where `/acp` was typed. A host that cannot answer gets a bare create,
   * which it resolves the same way (env, else last agent, else its default).
   */
  async function startBareAcp(target: ExecutionTarget | null, typedCwd?: string, resume?: boolean): Promise<void> {
    const { sessionManagerId } = promptPlace(target);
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
      launchAcpAt(target, undefined, cwd, resume);
      return;
    }
    flushSync(() => { acpPicker = { menu, target, cwd, resume }; });
  }

  /**
   * Opens an `/acp` chat on the captured tab's session: `agentId` from the picker, or none (the host's choice), in
   * `cwd` when `--cwd` named one (already resolved by the host).
   */
  function launchAcpAt(target: ExecutionTarget | null, agentId: string | undefined, cwd?: string, resume?: boolean): void {
    const ctx = promptPlace(target);
    dispatchPtyRequest({
      type: 'acp',
      command: agentId,
      args: [],
      label: agentId ? `ACP: ${agentId}` : 'ACP Agent',
      host: ctx.host,
      psSessionId: ctx.sessionId,
      sessionManagerId: ctx.sessionManagerId,
      ...ownerOf('acp', ctx),
      ...(cwd ? { cwd } : {}),
      ...(resume ? { resume: {} } : {})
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
    launchAcpAt(open.target, agentId, open.cwd, open.resume);
  }

  function closeAcpPicker(): void {
    acpPicker = null;
    deps.focusInput();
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

  return {
    /** The open agent picker, or null. */
    get acpPicker() { return acpPicker; },
    pickAcpAgent,
    closeAcpPicker,
    launchPty,
    handlePtySlashCommand
  };
}
