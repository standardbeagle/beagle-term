/**
 * One `/ai`-style slash command (`/explain`, `/summarize`, ...): a Copilot session created for a
 * single prompt, its streamed answer, and its close.
 *
 * Moved out of Terminal.svelte, where the matching was hand-rolled and wrong in three ways:
 *
 *   - Before `copilot:created`, the error listener accepted ANY `copilot:error` — another chat's
 *     failed input, restore's `copilot:list` — ending this block with someone else's error and
 *     cleaning up with no session id to close. Our own `copilot:created` then landed unheard and
 *     the agent ran on, detached, for the life of the daemon.
 *   - Nothing listened for `copilot:bridgeFailed`, and nothing had a deadline: a bridge failure
 *     left the block "running" with five live listeners for the page's life.
 *   - A `copilot:created` that arrived after the block had ended was never closed.
 *
 * Now: until the session is named, a reply is ours only if it echoes OUR correlation id
 * (`matchesCorrelation` — never null === null); after, it is ours by session id. The create is
 * budgeted on silence (`silenceDeadline`, restarted by the backend's `rpc:progress`), and a
 * session that is created after the run ended — by error, deadline or the user's Stop — is closed
 * as soon as it is named, for a bounded grace period.
 */
import { send, on } from '$lib/stores/messages';
import { matchesCorrelation, silenceDeadline } from '$lib/stores/rpc';

/**
 * Silence budget for `copilot:create`. A remote create connects a bridge and starts the agent,
 * so it is generous — but it is a budget on silence: `rpc:progress` restarts it.
 */
export const AI_CREATE_SILENCE_MS = 45_000;

/**
 * Silence budget for the answer once the session is named. A stalled agent used to leave the block
 * streaming for as long as the page lived, with Stop as the only way out; now silence this long ends
 * it with what arrived so far, and closes the session. Generous: a model can think quietly.
 */
export const AI_STREAM_SILENCE_MS = 120_000;

/** How long a run that ended before its session was named keeps listening, to close it. */
export const AI_LATE_CREATED_GRACE_MS = 120_000;

export interface AiCommandRun {
  /** The user's Stop: ends the run now and closes its session (or the one created later). */
  stop(): void;
}

export interface AiCommandOptions {
  /** The whole prompt (system prompt and user message): `copilot:create` takes one prompt. */
  prompt: string;
  /** The session manager whose host runs the agent — the tab the command was typed into. */
  sessionManagerId?: string;
  /** The block's content so far, and whether the run has ended. Called from bus callbacks. */
  onUpdate(content: string, done: boolean): void;
  createSilenceMs?: number;
  streamSilenceMs?: number;
  lateCreatedGraceMs?: number;
}

interface CopilotPayload {
  sessionId?: string;
  correlationId?: string;
  content?: string;
  error?: string;
  reason?: string;
}

export function runAiCommand(options: AiCommandOptions): AiCommandRun {
  const correlationId = crypto.randomUUID();
  const createSilenceMs = options.createSilenceMs ?? AI_CREATE_SILENCE_MS;
  const graceMs = options.lateCreatedGraceMs ?? AI_LATE_CREATED_GRACE_MS;
  const streamSilenceMs = options.streamSilenceMs ?? AI_STREAM_SILENCE_MS;

  let sessionId: string | null = null;
  let content = '';
  let ended = false;
  let graceTimer: ReturnType<typeof setTimeout> | undefined;
  let streamTimer: ReturnType<typeof setTimeout> | undefined;

  /** (Re)starts the answer's silence budget; any output restarts it. */
  function armStream() {
    clearTimeout(streamTimer);
    streamTimer = setTimeout(() => {
      const note = `No output for ${Math.round(streamSilenceMs / 1000)}s — stopped`;
      finish(content ? `${content}\n\n[${note}]` : `Error: ${note}`, true);
    }, streamSilenceMs);
  }

  /** Ours: before the session is named, only by correlation; after, by session id too. */
  const isOurs = (p: CopilotPayload) =>
    matchesCorrelation(p, correlationId) || (sessionId !== null && p.sessionId === sessionId);

  const unsubCreated = on<CopilotPayload>('copilot:created', (p) => {
    if (sessionId !== null || !matchesCorrelation(p, correlationId) || !p.sessionId) return;
    sessionId = p.sessionId;
    stopDeadline();
    if (!ended) armStream();
    if (ended) {
      // The run ended before the agent was named — an error, the deadline or the user's Stop.
      // Nothing will ever read this session, so it is closed rather than left running detached.
      send('copilot:close', { sessionId });
      releaseCreated();
    }
  });

  const streamUnsubs = [
    on<CopilotPayload>('copilot:delta', (p) => {
      if (ended || sessionId === null || p.sessionId !== sessionId) return;
      content += p.content ?? '';
      armStream();
      options.onUpdate(content, false);
    }),
    on<CopilotPayload>('copilot:idle', (p) => {
      if (sessionId === null || p.sessionId !== sessionId) return;
      finish(content, true);
    }),
    on<CopilotPayload>('copilot:error', (p) => {
      if (!isOurs(p)) return;
      const message = p.error ?? 'Copilot failed';
      finish(content ? `${content}\n\n[Error: ${message}]` : `Error: ${message}`, true);
    }),
    on<CopilotPayload>('copilot:bridgeFailed', (p) => {
      if (!matchesCorrelation(p, correlationId)) return;
      finish(`Error: could not reach the agent's host: ${p.reason ?? 'bridge failed'}`, true);
    }),
    on<CopilotPayload>('copilot:exited', (p) => {
      if (sessionId === null || p.sessionId !== sessionId) return;
      // Exited: nothing left to close.
      finish(content || '(no response)', false);
    })
  ];

  let stopDeadline: () => void = silenceDeadline(correlationId, createSilenceMs, () => {
    finish(
      content || `Error: Copilot did not answer for ${Math.round(createSilenceMs / 1000)}s — ` +
        'the backend or its session bridge may be disconnected',
      true
    );
  });

  function releaseCreated() {
    clearTimeout(graceTimer);
    graceTimer = undefined;
    unsubCreated();
  }

  function finish(text: string, close: boolean) {
    if (ended) return;
    ended = true;
    clearTimeout(streamTimer);
    streamTimer = undefined;
    stopDeadline();
    stopDeadline = () => {};
    for (const unsub of streamUnsubs.splice(0)) unsub();
    if (sessionId !== null) {
      releaseCreated();
      if (close) send('copilot:close', { sessionId });
    } else {
      // Not named yet: keep listening for our `copilot:created` long enough to close it.
      graceTimer = setTimeout(releaseCreated, graceMs);
    }
    options.onUpdate(text, true);
  }

  send('copilot:create', {
    initialPrompt: options.prompt,
    correlationId,
    sessionManagerId: options.sessionManagerId,
    // One prompt, one answer, nothing records or restores it: when this page goes away the daemon
    // kills the session instead of detaching it. A chat panel's session (not ephemeral) survives.
    ephemeral: true
  });

  return {
    stop() {
      finish(content ? `${content}\n\n[Stopped]` : '[Stopped]', true);
    }
  };
}
