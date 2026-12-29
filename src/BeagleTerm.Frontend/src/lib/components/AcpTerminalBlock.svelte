<script lang="ts">
  /**
   * One of an ACP agent's terminals, live in the chat (ACP client terminals).
   *
   * The command runs as a daemon PTY process on the chat's host; this block ATTACHES to it with the
   * inline-PTY renderer (InlinePtyTerminal, `attachSessionId`), so the user watches, scrolls and types
   * into the real terminal, and a reload reattaches it — the daemon repaints its current screen. The
   * block never spawns and its unmount never kills: the agent owns the terminal's lifetime (it kills
   * and releases it), and Stop here is the spec's `terminal/kill`, so the agent still reads the output
   * and the exit it is waiting for.
   *
   * A terminal that had already ended when the block mounted has no process to attach to: it shows the
   * last screen the daemon sent with the exit. One that ends while shown keeps its terminal on screen.
   */
  import { untrack } from 'svelte';
  import InlinePtyTerminal from './InlinePtyTerminal.svelte';
  import { linkedText } from '$lib/utils/agent-path-links';
  import { tryRequest } from '$lib/stores/rpc';
  import { describeExit, type AcpTerminalState } from '$lib/stores/acp-terminals.svelte';

  interface Props {
    terminal: AcpTerminalState;
    /** The chat's own session id: Stop is addressed to the chat that owns the terminal. */
    chatSessionId: string | null;
    /** The chat's session manager, when the daemon named none for the terminal (routes the attach). */
    sessionManagerId?: string;
  }
  let { terminal, chatSessionId, sessionManagerId }: Props = $props();

  // Decided once: a terminal that was running when the block mounted is attached and stays on screen
  // after it ends; one already over shows its recorded screen.
  const attachedLive = untrack(() => terminal.state === 'running');
  const running = $derived(terminal.state === 'running');
  const route = $derived(terminal.sessionManagerId ?? sessionManagerId);

  let stopping = $state(false);
  let stopError = $state<string | null>(null);

  async function stop() {
    if (!chatSessionId || stopping) return;
    stopping = true;
    stopError = null;
    const outcome = await tryRequest('acp:terminalKill', { sessionId: chatSessionId, terminalId: terminal.terminalId });
    stopping = false;
    if (!outcome.ok) stopError = outcome.error.message;
  }
</script>

<div class="acp-terminal" class:running data-testid="acp-terminal" data-terminal-id={terminal.terminalId} data-state={terminal.state}>
  <div class="acp-terminal-head">
    <span class="acp-terminal-cmd" title={terminal.cwd ? `${terminal.command ?? ''}\n${terminal.cwd}` : terminal.command}>
      <span class="prompt">$</span> {terminal.command ?? 'terminal'}
    </span>
    <span class="acp-terminal-status" data-testid="acp-terminal-status">
      {#if running}{stopping ? 'stopping…' : 'running'}{:else}{describeExit(terminal)}{/if}
    </span>
    {#if running}
      <button
        type="button"
        class="acp-terminal-stop"
        data-testid="acp-terminal-stop"
        disabled={stopping || !chatSessionId}
        title="Stop this command (the agent is told it was stopped)"
        onclick={stop}
      >Stop</button>
    {/if}
  </div>
  {#if stopError}<div class="acp-terminal-error" role="alert">{stopError}</div>{/if}

  {#if attachedLive && route}
    <div class="acp-terminal-body">
      {#key terminal.terminalId}
        <InlinePtyTerminal
          attachSessionId={terminal.terminalId}
          sessionManagerId={route}
          executionId={'acp-terminal:' + terminal.terminalId}
        />
      {/key}
    </div>
  {:else if terminal.screen}
    <!-- Its links are the host's it ran on, and its relative paths the folder's it ran in. -->
    <pre class="acp-terminal-screen" data-testid="acp-terminal-screen" data-session-manager-id={route} data-cwd={terminal.cwd}
      {@attach linkedText(terminal.screen)}></pre>
  {:else if !running}
    <div class="acp-terminal-empty">No output was recorded.</div>
  {/if}
</div>

<style>
  .acp-terminal {
    margin: 0.25rem 0 0.35rem;
    border: 1px solid var(--border, #3a3a3a);
    border-radius: 4px;
    overflow: hidden;
    background: var(--surface-raised, #1e1e1e);
  }
  .acp-terminal.running { border-color: var(--accent, #4a9eff); }
  .acp-terminal-head {
    display: flex;
    align-items: center;
    gap: 0.5rem;
    padding: 0.2rem 0.45rem;
    font-size: 0.74rem;
    border-bottom: 1px solid var(--border, #3a3a3a);
  }
  .acp-terminal-cmd {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--font-mono, monospace);
  }
  .prompt { opacity: 0.55; }
  .acp-terminal-status { opacity: 0.7; font-variant-numeric: tabular-nums; white-space: nowrap; }
  .acp-terminal-stop {
    padding: 0.05rem 0.5rem;
    font: inherit;
    font-size: 0.72rem;
    border: 1px solid var(--intent-error, #e05561);
    border-radius: 3px;
    background: transparent;
    color: var(--intent-error, #e05561);
    cursor: pointer;
  }
  .acp-terminal-stop:disabled { opacity: 0.5; cursor: default; }
  .acp-terminal-error { padding: 0.2rem 0.45rem; font-size: 0.72rem; color: var(--intent-error, #e05561); }
  /* A terminal needs room to be a terminal; the user can make it taller. */
  .acp-terminal-body { height: 16rem; min-height: 6rem; resize: vertical; overflow: hidden; display: flex; flex-direction: column; }
  .acp-terminal-screen {
    margin: 0;
    padding: 0.3rem 0.45rem;
    max-height: 16rem;
    overflow: auto;
    font-family: var(--font-mono, monospace);
    font-size: 0.72rem;
    /* The daemon sends each line whole, not as the terminal's width broke it. */
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }
  .acp-terminal-empty { padding: 0.3rem 0.45rem; font-size: 0.72rem; opacity: 0.6; }
</style>
