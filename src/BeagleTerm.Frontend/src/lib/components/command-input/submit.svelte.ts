/**
 * What happens to a submitted line: where it runs is decided at the keypress, a line that cannot be sent stays in the
 * entry, and a console's line is accepted and claimed with the desktop's daemon before its machine is asked to run it.
 */
import { getContext } from 'svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { connectionStore } from '$lib/stores/connection.svelte';
import { addMachineTo } from '$lib/stores/console-add';
import { consoleUi } from '$lib/stores/console-ui.svelte';
import { consoleStore, LINK_DOWN, NO_ANSWER, type ConsoleRefusal } from '$lib/stores/console.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { fetchEnhancedPreview, type EnhancedPreview } from '$lib/stores/enhanced-commands';
import type { EnhanceKey, ExecutionTarget, PtyRouteHandler } from '$lib/stores/execution-actions.svelte';
import { splitOptionsFor } from '$lib/stores/pane-actions';
import { paneTabs } from '$lib/stores/pane-tabs.svelte';
import { tellNotSent } from '$lib/stores/send-refusals';
import { sessionManagerStore, sessionManagerStore as smStore } from '$lib/stores/session-manager.svelte';
import { sessionStore } from '$lib/stores/session.svelte';
import { onSmartCdJump, cdLineFor, retargetForJump, type SmartCdJump } from '$lib/stores/smart-cd-jumps';
import { unsentLines, type UnsentLine } from '$lib/stores/unsent-lines';
import type { DesktopProcess } from '$lib/types/desktop';
import { queryBashModeStatus } from '$lib/utils/bash-mode-status';
import { parseCommandLine } from '$lib/utils/command-line';
import { matchMachine, parseOneShot, type ConsoleMachine } from '$lib/utils/console-target';
import { CLI_TAB } from '$lib/utils/pane-tabs';
import { typingAheadVerdict, type TypingAhead } from '$lib/utils/typing-ahead';
import type { PromptTarget } from './prompt-target.svelte';
import type { Recall } from './recall.svelte';
import type { EnhancedPreviews } from './enhanced-preview.svelte';

export interface SubmitDeps {
  clearCompletions(): void;
}

export function createSubmit(prompt: PromptTarget, recall: Recall, preview: EnhancedPreviews, deps: SubmitDeps) {
  // Get the execute handler from Terminal context (for /x command interception)
  const executeHandler = getContext<
    ((command: string, target: ExecutionTarget | null) => Promise<boolean>) | undefined
  >('terminal-execute-handler');
  // How a command the backend routes to a PTY is opened. Present (inside a Terminal), it makes the
  // submit ask the backend to route in the same request; absent, the command runs in PowerShell.
  const ptyRouteFor = getContext<
    ((command: string, target: ExecutionTarget) => PtyRouteHandler) | undefined
  >('terminal-pty-route');

  /** The page's own link to the backend. Down, a command cannot run anywhere, so none is taken. */
  const linkDown = $derived(connectionStore.bridgeStatus !== 'connected');
  /** The line that was submitted while the link was down. It stays in the entry; only the user runs it. */
  let heldLine = $state<string | null>(null);
  const heldShown = $derived(heldLine !== null && heldLine === desktopStore.inputBuffer);
  /**
   * The bar says something about the link, on a line of its own, and no hint shows beside it. While the link is down it
   * stays, line or no line: coming with the first key, it made the bar higher under the typing.
   */
  const linkNoteShown = $derived(heldShown || (linkDown && desktopStore.isSessionReady));

  /**
   * Puts a line that did not run back where it was typed, unless something else is being typed there. By tab: another
   * one may be in front by the time the answer is known.
   */
  function keepLine(typed: string, processId: string | undefined): void {
    if (processId && !desktopStore.inputOf(processId)) desktopStore.setInputOf(processId, typed);
  }

  /** True when the link is down: nothing is sent, and the line stays where it was typed. */
  function holdWhileLinkDown(typed: string, processId = desktopStore.captureExecutionTarget()?.processId): boolean {
    if (!linkDown) { heldLine = null; return false; }
    if (!typed.trim()) return true;
    keepLine(typed, processId);
    if (desktopStore.inputBuffer === typed) heldLine = typed;
    else tellNotSent();
    return true;
  }

  /**
   * An accept or a claim that did not go through. A line that never left the page goes back to the entry; one that got
   * no answer may have run, so it is said, and running it again is left to the user. `typed` is the whole line,
   * its `@machine` included: without it a second try would run somewhere else.
   */
  function commandNotTaken(typed: string, processId: string | undefined, refusal: ConsoleRefusal): void {
    // Said where it was typed, whatever is in front by now.
    const at = prompt.desktopId && processId ? { desktopId: prompt.desktopId, processId } : undefined;
    if (refusal.reason === LINK_DOWN) {
      keepLine(typed, processId);
      heldLine = typed;
      return;
    }
    if (refusal.reason === NO_ANSWER) {
      keepLine(typed, processId);
      desktopStore.addCommandError(typed, 'BeagleTerm lost its link while sending this, so it may or may not have run. Check before you run it again.', at);
      return;
    }
    desktopStore.addCommandError(typed, refusal.message, at);
  }

  /**
   * Where a line submitted now runs, with the submit on record. Called at the keypress: a later submit is later.
   * `draft`: a line was already in the entry (a Rerun), so what is there is not typed ahead for this one.
   */
  function submitTarget(draft = false): ExecutionTarget | null {
    const target = desktopStore.captureExecutionTarget();
    // If this turns into a terminal (vim, htop, ssh), that terminal takes the keyboard when it
    // binds — unless the user has moved on by then (center-focus claimSpawn).
    // What is typed after this submit lives in THIS process's buffer, wherever the foreground goes.
    const submitter = target?.processId ?? null;
    typingAhead = submitter && target?.desktopId
      ? { processId: submitter, desktopId: target.desktopId, at: Date.now(), asked: centerFocus.userAskedSeq }
      : null;
    centerFocus.noteSubmit(target?.desktopId, submitter ? {
      read: () => draft ? '' : desktopStore.inputOf(submitter),
      clear: () => desktopStore.setInputOf(submitter, '')
    } : null);
    return target ? { ...target, submittedAt: Date.now() } : null;
  }

  /** `@machine /claude`: the slash command itself, and the target on that machine. Null for any other line. */
  function slashAt(line: string, target: ExecutionTarget): { command: string; target: ExecutionTarget } | null {
    const token = parseOneShot(line);
    if (token.kind !== 'token' || !token.rest.trimStart().startsWith('/')) return null;
    const hit = matchMachine(token, consoleStore.machinesOf(prompt.cli));
    return hit.kind === 'one' ? { command: token.rest, target: { ...target, shell: shellOn(hit.machine, prompt.cli) } } : null;
  }

  /** The machine's shell as a target names it; undefined for the console's own. */
  function shellOn(machine: ConsoleMachine, cliRow: DesktopProcess | undefined): ExecutionTarget['shell'] {
    if (machine.home) return undefined;
    return { sessionManagerId: consoleStore.sessionManagerOf(machine, cliRow), hostKey: machine.hostKey, processId: machine.processId };
  }

  /**
   * Handle command execution with /x interception.
   * If the command is a /x command and the handler is available, it will be
   * handled by the Terminal component. Otherwise, normal execution proceeds.
   *
   * `enhance` is the key that sent the line, for its host to pick between the enhanced view and the standard
   * command (docs/features/enhanced-commands.md); null always runs the standard command.
   * `from` is a target captured at an earlier keypress, whose line is already out of the input; `onMachine` is the
   * CLI's machine at that keypress.
   */
  async function handleExecute(command: string, enhance: EnhanceKey | null = 'enter', from?: ExecutionTarget | null,
    onMachine: ConsoleMachine | undefined = consoleStore.targetOf(prompt.cli)) {
    if (holdWhileLinkDown(command, from?.processId)) return;
    // WHERE this command runs is decided now, at the keypress, and carried through the await
    // below and into the PTY route. The backend's routing can wait up to 30s behind a running
    // command; reading the active tab after it sent the command to whatever the user had switched
    // to in the meantime — possibly a different host.
    const target = from ?? submitTarget();
    // The keypress is when the user submitted, and what fe.cmd.* measure from.
    const submittedAt = performance.now();
    // The console's shell, read at the same moment for the same reason.
    const bashMode = consoleStore.shellOf(prompt.cli) === 'ps-bash';

    // Clear input immediately for instant feedback — don't wait for async resolution
    if (!from) desktopStore.setInput('');
    recall.historyKeys.reset();
    recall.targetHistoryIndex = -1;

    // Check if there's an execute handler that wants to intercept this command
    if (executeHandler) {
      const at = target && prompt.cli && target.processId === prompt.cli.id ? slashAt(command, target) : null;
      const handled = await executeHandler(at?.command ?? command, at?.target ?? target);
      if (handled) {
        // Command was handled (e.g., /x command for PTY mode)
        return;
      }
    }

    // A panel in front of this pane (the view the last line opened) would hide what this line prints.
    if (target) paneTabs.select(target.desktopId, target.processId, CLI_TAB);

    // The CLI: the command runs on its target machine (or the line's `@machine`), in that machine's shell, in
    // the order the desktop's daemon hands out.
    if (target && prompt.cli && target.processId === prompt.cli.id && !consoleStore.isUnsupported(prompt.cli.id) && consoleStore.settingsOf(prompt.cli.id)) {
      await runOnCliMachine(target, command, submittedAt, enhance, onMachine);
      return;
    }

    // Normal execution, on the captured tab. executeOn drops the command with a notice if that
    // tab closed while the handler was out; it never reroutes it.
    if (target) {
      desktopStore.executeOn(target, command, bashMode, submittedAt, ptyRouteFor?.(command, target), enhance ?? undefined);
    }
  }

  /**
   * The other key (`command:alternate`, Ctrl+Enter). A line with an enhanced view runs what Enter would not, in place;
   * any other line keeps the CLI's Ctrl+Enter, a new pane. Its host says which, so a line sent before the answer to
   * the hint's question arrived waits for one.
   */
  async function runAlternate(line: string) {
    // Before the entry is emptied: a line that cannot be sent stays in it.
    if (holdWhileLinkDown(line)) return;
    const cliRow = prompt.isCli ? prompt.cli : undefined;
    const onMachine = consoleStore.targetOf(cliRow);
    const known = preview.previewed?.line === line ? preview.previewed.match : undefined;
    const ask = preview.enhanceQuestion(line);
    const hostKey = prompt.effectiveMachine && !prompt.effectiveMachine.home ? prompt.effectiveMachine.hostKey : undefined;
    deps.clearCompletions();
    desktopStore.setInput('');
    if (!line.trim()) return;
    const target = submitTarget();
    // Elsewhere than the CLI, Ctrl+Enter without a rule is Enter: the host needs no asking.
    let match: EnhancedPreview | true | null | undefined = !cliRow ? true : known;
    if (match === undefined) {
      // The entry is empty already, so Ctrl+C takes the line back while its host is asked, too.
      const unsent = target ? unsentLines.open(target.processId, () => desktopStore.addWithdrawn(target, ask.command, hostKey, line)) : null;
      try {
        match = await fetchEnhancedPreview(ask.sessionManagerId, ask.command, ask.bashMode, { timeoutMs: 2_000 });
      } finally {
        unsent?.close();
      }
      if (unsent?.withdrawn) return;
    }
    if (match && target) await handleExecute(line, 'other', target, onMachine);
    else if (cliRow) await runInPane(line, cliRow, target?.submittedAt, onMachine);
  }

  /** The CLI's Ctrl+Shift+Enter (`command:new-pane`): always a new pane, so its host is not asked for an enhanced view. */
  function runInNewPane(line: string) {
    // Before the entry is emptied: a line that cannot be sent stays in it.
    if (!prompt.cli || !line.trim() || holdWhileLinkDown(line)) return;
    const onMachine = consoleStore.targetOf(prompt.cli);
    deps.clearCompletions();
    desktopStore.setInput('');
    void runInPane(line, prompt.cli, submitTarget()?.submittedAt, onMachine);
  }

  /**
   * The CLI's Ctrl+Enter and Ctrl+Shift+Enter: the line runs as a terminal in a new pane to the right, on the effective target (the force-PTY path
   * with a pane placement), accepted in the CLI's order like any command.
   */
  async function runInPane(line: string, cliRow: NonNullable<PromptTarget['cli']>, submittedAt: number | undefined, onMachine: ConsoleMachine | undefined) {
    if (!line.trim() || !prompt.desktopId) return;
    if (holdWhileLinkDown(line, cliRow.id)) return;
    const token = parseOneShot(line);
    const hit = token.kind === 'token' ? matchMachine(token, consoleStore.machinesOf(cliRow)) : null;
    const machine = hit?.kind === 'one' ? hit.machine : onMachine;
    const command = hit?.kind === 'one' && token.kind === 'token' ? token.rest : line;
    if (!machine) return;
    const target: ExecutionTarget = { desktopId: prompt.desktopId, processId: cliRow.id, submittedAt };
    const unsent = unsentLines.open(cliRow.id, () =>
      desktopStore.addWithdrawn(target, command, machine.home ? undefined : machine.hostKey, line));
    try {
      const accepted = await consoleStore.accept(cliRow, machine.hostKey, command, 'pane-right');
      if (accepted && 'message' in accepted) { if (!unsent.withdrawn) commandNotTaken(line, cliRow.id, accepted); return; }
      if (accepted ? !(await claimed(cliRow, accepted.acceptId, line, target, unsent)) : unsent.withdrawn) return;
    } finally {
      unsent.close();
    }
    const smId = consoleStore.sessionManagerOf(machine, cliRow);
    const sm = smId ? smStore.getSessionManager(smId) : undefined;
    const source = sm && sm.connectionKind !== 'local' && sm.connectionUri ? { kind: sm.connectionKind, uri: sm.connectionUri } : undefined;
    const [executable, ...args] = parseCommandLine(command);
    // Where Enter would run it: the folder the prompt shows, not the host's home.
    const cwd = sessionManagerStore.getCwd(smId);
    desktopStore.createPtyProcess(prompt.desktopId, executable, args, undefined, {
      ...(cwd ? { cwd } : {}), name: command, byUser: true, ...(submittedAt !== undefined ? { submittedAt } : {}), ...(source ? { source } : {}), beside: cliRow.id, split: splitOptionsFor('right')
    });
  }

  /**
   * The smart cd decided a place on another host (smart-cd-jumps.ts): this console retargets to that host — adding it,
   * through its saved connection when there is one, and connecting it in the background when it is not one of the
   * console's machines — and runs the cd there. A command for a machine still connecting waits for it (dispatch).
   */
  async function performSmartCdJump(processId: string, jump: SmartCdJump) {
    const cliRow = prompt.cli;
    if (!cliRow || (consoleStore.shellInfo(processId)?.cliId ?? processId) !== cliRow.id) return;
    const line = cdLineFor(jump.path);
    const outcome = await retargetForJump(cliRow, jump, {
      machinesOf: (c) => consoleStore.machinesOf(c),
      setTarget: (c, hostKey) => consoleStore.setTarget(c, hostKey, null),
      addMachine: (c, other) => addMachineTo(c, other),
      profileIdFor: (hostKey) => sessionStore.profiles.find((p) => p.connectionKey === hostKey)?.id
    });
    if (!prompt.desktopId) return;
    // On the console that asked: adding a machine takes a moment, and the user may be on another desktop by now.
    const target: ExecutionTarget = { desktopId: prompt.desktopId, processId: cliRow.id };
    if ('message' in outcome) { desktopStore.addCommandError(line, outcome.message, target); return; }
    await dispatch(target, outcome.machine, line, performance.now(), null);
  }
  $effect(() => onSmartCdJump((processId, jump) => { void performSmartCdJump(processId, jump); }));

  /** What the entry asks before sending anything (an unknown `@word`, a disconnected target). Never silent. */
  let entryQuestion = $state<{ text: string; actions: { label: string; run: () => void }[] } | null>(null);

  async function runOnCliMachine(target: ExecutionTarget, line: string, submittedAt: number, enhance: EnhanceKey | null, onMachine: ConsoleMachine | undefined) {
    const cliRow = prompt.cli!;
    const token = parseOneShot(line);
    let machine = onMachine;
    let command = line;
    if (token.kind === 'token') {
      const hit = matchMachine(token, consoleStore.machinesOf(cliRow));
      if (hit.kind === 'one') {
        machine = hit.machine;
        command = token.rest;
      } else {
        const home = onMachine;
        entryQuestion = {
          text: hit.kind === 'ambiguous' ? `More than one machine is named ${token.name}. Pick it from the machine list.`
            : `No machine named ${token.name}.`,
          actions: [
            { label: `Run it as typed on ${home?.label ?? 'this machine'}`, run: () => { entryQuestion = null; void dispatch(target, home, line, submittedAt, enhance); } },
            { label: 'Cancel', run: () => { entryQuestion = null; keepLine(line, target.processId); } }
          ]
        };
        return;
      }
    }
    if (!command.trim()) return;
    await dispatch(target, machine, command, submittedAt, enhance, false, line);
  }

  const TOO_LATE = 'Ctrl+C came too late: another window of this desktop had already taken it.';

  /** The daemon's row of a line Ctrl+C took back. Another window can have started it by then: that is said. */
  function giveBack(cliRow: DesktopProcess, acceptId: string, typed: string, target: ExecutionTarget, message = TOO_LATE): void {
    consoleStore.withdraw(cliRow, acceptId, () => desktopStore.addCommandError(typed, message, target));
  }

  /**
   * Whether this window runs the accepted command. A claim that got no answer is said, never taken for a yes. A line
   * Ctrl+C took back is not claimed, and one taken back while the claim was out is not run.
   */
  async function claimed(cliRow: DesktopProcess, acceptId: string, typed: string, target: ExecutionTarget, unsent: UnsentLine): Promise<boolean> {
    if (unsent.withdrawn) { giveBack(cliRow, acceptId, typed, target); return false; }
    const claim = await consoleStore.claimToRun(cliRow, acceptId);
    if (unsent.withdrawn) {
      if (claim === 'taken') desktopStore.addCommandError(typed, TOO_LATE, target);
      // No answer: this window runs nothing, and whose claim went through is not known.
      else if (typeof claim === 'object') giveBack(cliRow, acceptId, typed, target, 'BeagleTerm lost its link during Ctrl+C. Another window of this desktop may have run it.');
      return false;
    }
    if (claim === 'mine') return true;
    // The owner has the row, so another window may have started it: never "has not run".
    if (typeof claim === 'object') commandNotTaken(typed, target.processId, { ...claim, reason: NO_ANSWER });
    return false;
  }

  async function dispatch(target: ExecutionTarget, machine: ConsoleMachine | undefined, command: string, submittedAt: number, enhance: EnhanceKey | null, asPwsh = false, typed = command) {
    const cliRow = prompt.cli;
    if (!cliRow || !machine) return;
    const bash = consoleStore.shellOf(cliRow) === 'ps-bash';
    const status = consoleStore.statusOf(machine, cliRow);
    if (status === 'failed') {
      // Runs nothing, and never re-routes it: the user picks.
      entryQuestion = {
        text: `${machine.label} is disconnected.`,
        actions: [
          { label: 'Pick another machine', run: () => { entryQuestion = null; keepLine(command, target.processId); consoleUi.openTarget(); } },
          { label: 'Dismiss', run: () => { entryQuestion = null; keepLine(command, target.processId); } }
        ]
      };
      return;
    }
    // From here until a host is asked to run it, Ctrl+C takes the line back.
    let stopWaiting: (() => void) | null = null;
    let waits = false;
    const unsent = unsentLines.open(target.processId, () => {
      stopWaiting?.();
      desktopStore.addWithdrawn(target, command, machine.home ? undefined : machine.hostKey, typed);
    });
    try {
      // ps-bash where PsBash did not load on that machine: nothing runs under the other syntax silently.
      if (bash && !machine.home && !asPwsh) {
        const smId = consoleStore.sessionManagerOf(machine, cliRow);
        const st = smId ? await queryBashModeStatus(smId) : null;
        if (unsent.withdrawn) return;
        if (st && !st.loaded) {
          entryQuestion = {
            text: `PsBash didn't load on ${machine.label}.`,
            actions: [
              { label: 'Run this as pwsh', run: () => { entryQuestion = null; void dispatch(target, machine, command, submittedAt, enhance, true, typed); } },
              { label: 'Cancel', run: () => { entryQuestion = null; keepLine(command, target.processId); } }
            ]
          };
          return;
        }
      }
      const accepted = await consoleStore.accept(cliRow, machine.hostKey, command);
      if (accepted && 'message' in accepted) {
        if (!unsent.withdrawn) commandNotTaken(typed, target.processId, accepted);
        return;
      }
      const shellBash = !asPwsh && bash;
      const run = async (sessionManagerId: string | undefined) => {
        // Claimed before it runs, so a second window dispatching the same row runs it once.
        if (accepted ? !(await claimed(cliRow, accepted.acceptId, typed, target, unsent)) : unsent.withdrawn) return;
        const routed: ExecutionTarget = {
          ...target,
          // The machine this line was dispatched to, which an `@machine` or a jump makes another than the prompt's.
          shell: machine.home ? undefined : { ...shellOn(machine, cliRow), sessionManagerId, hostKey: machine.hostKey },
          ...(accepted ? { consoleSeq: accepted.seq, acceptId: accepted.acceptId } : {})
        };
        desktopStore.executeOn(routed, command, shellBash, submittedAt, ptyRouteFor?.(command, routed), enhance ?? undefined);
      };
      const sm = consoleStore.sessionManagerOf(machine, cliRow);
      // Taken back while it was accepted: `run` gives the row back, and nothing waits for a machine.
      if (sm || machine.home || unsent.withdrawn) {
        await run(sm);
        return;
      }
      const neverConnected = () => {
        if (accepted) void consoleStore.claim(cliRow, accepted.acceptId, 'failed', 'never-connected');
        desktopStore.addCommandError(command, `failed · ${machine.label} never connected`, target);
      };
      // It failed, or was closed, while the line was accepted: no news of it will come any more.
      if (consoleStore.statusOf(machine, cliRow) === 'failed' || (machine.processId && !consoleStore.shellInfo(machine.processId))) {
        neverConnected();
        return;
      }
      // Still connecting: the accepted row waits with the daemon and starts by itself when the shell is up, in ~.
      waits = true;
      const clearWaiting = consoleUi.noteWaiting(cliRow.id, machine.label, command);
      const off = consoleStore.onShellSettled((processId) => {
        if (processId !== machine.processId) return;
        off();
        stopWaiting = null;
        clearWaiting();
        const ready = consoleStore.sessionManagerOf(machine, cliRow);
        if (!ready) {
          unsent.close();
          neverConnected();
          return;
        }
        void run(ready).finally(() => unsent.close());
      });
      stopWaiting = () => {
        off();
        clearWaiting();
        if (accepted) giveBack(cliRow, accepted.acceptId, typed, target);
      };
    } finally {
      if (!waits) unsent.close();
    }
  }

  /**
   * The submit whose program may be coming to the front. The field shows the FOREGROUND's text, and once the new
   * program is the foreground a key typed into the field (still on screen until its tile takes the place) was written
   * to the program's own empty buffer, which nothing reads: the hand-over takes the submitter's (center-focus
   * takeSubmitted). One key of every tile start was lost there. Such a key goes to the submitter's text instead.
   */
  let typingAhead: TypingAhead | null = null;

  /** Whether `value` is typing ahead into a program that just came to the front; if so it is kept for it. */
  function keptForNewProgram(target: HTMLTextAreaElement, value: string): boolean {
    const ahead = typingAhead;
    const front = desktopStore.activeForegroundProcess?.id;
    const verdict = typingAheadVerdict(ahead, {
      front, frontType: desktopStore.activeForegroundProcess?.type, frontInput: front ? desktopStore.inputOf(front) : '', desktopId: prompt.desktopId, now: Date.now(), asked: centerFocus.userAskedSeq
    });
    if (verdict === 'spent') typingAhead = null;
    if (verdict !== 'submitter' || !ahead) return false;
    desktopStore.setInputOf(ahead.processId, desktopStore.inputOf(ahead.processId) + value);
    target.value = '';
    return true;
  }

  return {
    get heldLine() { return heldLine; },
    get linkDown() { return linkDown; },
    get heldShown() { return heldShown; },
    get linkNoteShown() { return linkNoteShown; },
    get entryQuestion() { return entryQuestion; },
    holdWhileLinkDown, submitTarget, handleExecute, runAlternate, runInNewPane, keptForNewProgram
  };
}

export type Submit = ReturnType<typeof createSubmit>;
