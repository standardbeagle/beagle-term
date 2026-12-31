/**
 * A `/claude` chat's session controls: which model, effort and permission mode its CLI runs, what it offers, and the
 * requests that change them.
 */
import { flagsToPassOn } from './claude-conversations';
import type { ClaudeChatContext, ClaudeChatParts } from './claude-process-link.svelte';
import {
  detectPermissionMode, buildInitializeRequest, buildGetSettingsRequest, buildSetModelRequest,
  buildSetPermissionModeRequest, buildSetEffortRequest, parseInitializeResponse, parseEffortSetting,
  currentModelChoice, autoModeForCliMode, CLAUDE_PERMISSION_MODES
} from '$lib/utils/claude-messages';
import type { ClaudePermissionMode, ClaudeControlResponseMessage, ClaudeSessionControls } from '$lib/utils/claude-messages';
import { CLAUDE_INPUT_EOL } from '$lib/utils/claude-pty';

/** The value of `--name value` or `--name=value`, the last one given. */
function argValue(args: string[], name: string): string | undefined {
  const at = args.findLastIndex((a) => a === name || a.startsWith(`${name}=`));
  if (at < 0) return undefined;
  return (args[at] === name ? args[at + 1] : args[at].slice(name.length + 1)) || undefined;
}

export type ClaudeControls = ReturnType<typeof createClaudeControls>;

/** Call while the chat's component is created. */
export function createClaudeControls(chat: ClaudeChatContext, parts: Pick<ClaudeChatParts, 'link' | 'recovery'>) {
  const { session } = chat;

  // --- session controls: model, effort, permission mode, slash commands -----------------------
  // All of it is asked of the CLI over its own stream (claude-messages.ts § session controls):
  // what it offers is what the pickers show, and what it reports is what they say.

  /** `initialize`'s answer: the commands and models this CLI offers. Null until it answers. */
  let offered = $state<ClaudeSessionControls | null>(null);
  /** The model id the CLI runs, from `init` or a `set_model` answer. */
  let runningModel = $state<string | undefined>(undefined);
  /** The model that answered last, by name, when it is not the one the chat runs. */
  let answering = $state<string | null>(null);
  /** The entry the user picked — `default` and `opus` can resolve to the same model. */
  let chosenModel = $state<string | null>(null);
  /** The session's effort level; null is the CLI's default. */
  let effort = $state<string | null>(null);
  /** The user chose it here: from then on it is not the one the chat was started with. */
  let effortChosen = false;
  let cliPermissionMode = $state<string | null>(null);
  /** The process the controls were last asked of: once per bound CLI. Plain: nothing renders it. */
  let controlsRequestedFor: string | null = null;
  /** This chat's control requests awaiting an answer, by request id. A replayed answer matches none. */
  const pendingControls = new Map<string, (answer: ClaudeControlResponseMessage) => void>();
  const MAX_PENDING_CONTROLS = 16;

  /** The model the chat was started with (`--model`), which holds until the CLI says what it runs. */
  const startModel = $derived(argValue(chat.args, '--model'));
  const modelChoice = $derived.by(() => {
    if (!offered) return null;
    const known = currentModelChoice(offered.models, runningModel ?? startModel, chosenModel ?? startModel ?? null);
    // Nobody chose one: the CLI's default, which it names first.
    return known ?? (runningModel ?? startModel ? null : offered.models[0] ?? null);
  });
  const permissionModes = $derived(CLAUDE_PERMISSION_MODES.filter(
    (m) => !m.needsAutoMode || modelChoice?.supportsAutoMode || m.value === cliPermissionMode));
  const controlsEnabled = $derived(offered !== null && !chat.recovered && !parts.recovery.rest);

  /**
   * What this chat answers on its own. From the args until the CLI reports its mode (on
   * `initialize`, `init` and every `status`) — from then on the CLI's, which the picker can change
   * under a running chat, and which a reload reads back from the replayed status records.
   */
  let cliAutoMode = $state<ClaudePermissionMode | null>(null);
  const permissionMode = $derived(cliAutoMode ?? detectPermissionMode(chat.args));

  /** Sends a control request and remembers who takes its answer. False when nothing was sent. */
  function sendControl(build: (id: string) => string, onAnswer: (answer: ClaudeControlResponseMessage) => void): boolean {
    const id = crypto.randomUUID();
    if (!parts.link.send(build(id) + CLAUDE_INPUT_EOL)) return false;
    pendingControls.set(id, onAnswer);
    // An answer that never comes (the CLI exited) must not hold its entry forever.
    if (pendingControls.size > MAX_PENDING_CONTROLS) pendingControls.delete(pendingControls.keys().next().value!);
    return true;
  }

  /** Asks the bound CLI what it offers and how it is set. Once per process. */
  function requestControls() {
    if (!parts.link.processId || chat.recovered || parts.recovery.rest || controlsRequestedFor === parts.link.processId) return;
    controlsRequestedFor = parts.link.processId;
    sendControl(buildInitializeRequest, (answer) => {
      // The CLI sends its init only once it has a prompt, so this answer is what says a new chat can take one.
      // One that refused its `--resume` never answers: it exits.
      // Not `isConnected` alone: any first byte of output sets that, this answer's included.
      parts.link.initialized();
      const parsed = answer.ok ? parseInitializeResponse(answer.response) : null;
      if (!parsed) return;
      offered = parsed;
      if (parsed.permissionMode) applyCliPermissionMode(parsed.permissionMode);
    });
    sendControl(buildGetSettingsRequest, (answer) => {
      if (answer.ok) effort = parseEffortSetting(answer.response);
    });
  }

  function applyCliPermissionMode(mode: string) {
    cliPermissionMode = mode;
    cliAutoMode = autoModeForCliMode(mode);
  }

  /** A setting the CLI refused: said in the transcript, in the CLI's words. */
  function noteControlRefused(what: string, error: string | undefined) {
    session.messages = [...session.messages, {
      id: crypto.randomUUID(),
      role: 'system',
      content: `Claude did not change the ${what}${error ? `: ${error}` : '.'}`,
      timestamp: new Date()
    }];
  }

  function chooseModel(value: string) {
    if (!value || value === modelChoice?.value) return;
    const previous = chosenModel;
    chosenModel = value;
    const sent = sendControl((id) => buildSetModelRequest(id, value), (answer) => {
      if (!answer.ok) { chosenModel = previous; noteControlRefused('model', answer.error); return; }
      const model = answer.response?.model;
      if (typeof model === 'string' && model) runningModel = model;
    });
    if (!sent) chosenModel = previous;
  }

  function chooseEffort(value: string) {
    const next = value || null;
    if (next === effort) return;
    const previous = effort;
    const chosenBefore = effortChosen;
    effort = next;
    effortChosen = true;
    const sent = sendControl((id) => buildSetEffortRequest(id, next), (answer) => {
      if (!answer.ok) { effort = previous; effortChosen = chosenBefore; noteControlRefused('effort level', answer.error); }
    });
    if (!sent) { effort = previous; effortChosen = chosenBefore; }
  }

  function choosePermissionMode(value: string) {
    if (!value || value === cliPermissionMode) return;
    const previous = cliPermissionMode;
    cliPermissionMode = value;
    const sent = sendControl((id) => buildSetPermissionModeRequest(id, value), (answer) => {
      if (answer.ok) { applyCliPermissionMode(value); return; }
      cliPermissionMode = previous;
      noteControlRefused('permission mode', answer.error);
    });
    if (!sent) cliPermissionMode = previous;
  }

  /** The CLI's answer to one of this chat's requests. Any other (an interrupt's, a replayed one) is nobody's here. */
  function answered(msg: ClaudeControlResponseMessage) {
    const onAnswer = pendingControls.get(msg.requestId);
    if (onAnswer) { pendingControls.delete(msg.requestId); onAnswer(msg); }
  }

  /** A new process runs this chat: it is asked again, and nothing the old one was asked is waited for. */
  function reset() {
    controlsRequestedFor = null;
    pendingControls.clear();
  }

  const argsNow = () => flagsToPassOn(chat.args, {
    model: runningModel ?? chosenModel, permissionMode: cliPermissionMode, effort: effortChosen ? effort : undefined
  });

  return {
    /** What the CLI offers; null until it answers. */
    get offered() { return offered; },
    /** The pickers can be used: the CLI answered, and there is one to ask. */
    get enabled() { return controlsEnabled; },
    get runningModel() { return runningModel; },
    /** The model by name where the CLI's list has none for it. */
    get modelLabel() { return runningModel ?? startModel ?? 'unknown'; },
    get modelChoice() { return modelChoice; },
    get effort() { return effort; },
    /** The CLI's own mode, as it reports it. */
    get cliPermissionMode() { return cliPermissionMode; },
    get permissionModes() { return permissionModes; },
    /** What this chat answers on its own. */
    get permissionMode() { return permissionMode; },
    /** The flags that start another CLI set up as this one is now. */
    argsNow,
    /**
     * The same for a thread. The daemon starts it with the flags it knows of this chat, so an effort set back to the default
     * is said: left out, it would keep the one the chat was started with.
     */
    argsForThread: () => [...argsNow(), ...(effortChosen && effort === null ? ['--effort', 'default'] : [])],
    requestControls,
    answered,
    reset,
    chooseModel,
    chooseEffort,
    choosePermissionMode,
    applyCliPermissionMode,
    /** The model the CLI says it runs. */
    noteModel(model: string) { runningModel = model; answering = null; },
    get answering() { return answering; },
    noteAnswering(model: string | null) { answering = model; }
  };
}
