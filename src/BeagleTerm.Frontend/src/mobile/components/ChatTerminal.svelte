<script lang="ts">
  /**
   * One command an agent runs as a BeagleTerm terminal, in the phone's chat: the command, the end of its output as
   * text, and Stop. A phone-sized view of the block the desktop chat shows live (AcpTerminalBlock): it READS the
   * screen every second while the block is open and the command runs, and never attaches the terminal, so the
   * desktop's block keeps its size and its hold. Typing into it stays on the computer.
   *
   * Stop is the spec's terminal/kill: the command ends, and the agent reads its output and how it ended.
   */
  import { describeExit, type AcpTerminalState } from '$lib/utils/acp-terminal';

  interface Props {
    terminal: AcpTerminalState;
    /** The chat's history is read back: a "running" before that may be long over, so it is not read yet. */
    live: boolean;
    /** Reads the terminal's screen into the chat; false when reading again will not help. */
    onread: (terminalId: string) => Promise<boolean>;
    /** Stops the command; resolves to what went wrong, or null. */
    onstop: (terminalId: string) => Promise<string | null>;
  }
  let { terminal, live, onread, onstop }: Props = $props();

  const READ_EVERY_MS = 1000;

  const running = $derived(terminal.state === 'running');
  /** It ran while this block showed it: its end then leaves it open, where the user was reading. */
  let watched = $state(false);
  /** The user's own choice, once made; until then a running command is open and one that ended before is folded. */
  let chosen = $state<boolean | null>(null);
  const open = $derived(chosen ?? (running || watched));
  const id = $derived(terminal.terminalId);
  const reading = $derived(live && open && running);

  let stopping = $state(false);
  let stopError = $state<string | null>(null);
  let outEl = $state<HTMLElement | null>(null);

  $effect(() => {
    if (!reading) return;
    watched = true;
    const of = id;
    let done = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    // One read at a time: the next is asked for only after the last was answered.
    const next = async () => {
      const again = document.visibilityState === 'hidden' || (await onread(of));
      if (!done && again) timer = setTimeout(() => void next(), READ_EVERY_MS);
    };
    void next();
    return () => {
      done = true;
      clearTimeout(timer);
    };
  });

  $effect(() => {
    void terminal.screen;
    if (outEl) outEl.scrollTop = outEl.scrollHeight;
  });

  async function stop() {
    if (stopping) return;
    stopping = true;
    stopError = await onstop(id);
    stopping = false;
  }
</script>

<div class="term" data-testid="chat-terminal" data-terminal-id={id} data-state={terminal.state}>
  <div class="head">
    <button type="button" class="toggle" aria-expanded={open} onclick={() => (chosen = !open)} data-testid="chat-terminal-toggle">
      <span class="chev" aria-hidden="true">{open ? '⌄' : '›'}</span>
      <span class="cmd">$ {terminal.command ?? 'terminal'}</span>
      <span class="state" data-testid="chat-terminal-status">{running ? (stopping ? 'stopping…' : 'running') : describeExit(terminal)}</span>
    </button>
    {#if running}
      <button type="button" class="stop" disabled={stopping} onclick={() => void stop()} data-testid="chat-terminal-stop"
        aria-label="Stop this command">Stop</button>
    {/if}
  </div>
  {#if stopError && running}<p class="error" role="alert">{stopError}</p>{/if}
  {#if open}
    <!-- svelte-ignore a11y_no_noninteractive_tabindex (a scrollable region must be reachable by keyboard) -->
    <pre bind:this={outEl} tabindex="0" aria-label="Output" aria-live="off" data-testid="chat-terminal-output">{terminal.screen ||
        (running ? 'No output yet.' : 'No output was kept.')}</pre>
  {/if}
</div>

<style>
  .term {
    align-self: stretch;
    flex: none;
    border-radius: 12px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    overflow: hidden;
  }

  .head {
    display: flex;
    align-items: center;
    gap: 6px;
    padding-right: 6px;
  }

  .toggle {
    flex: 1;
    min-width: 0;
    min-height: 44px;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 0 4px 0 10px;
    border: none;
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    text-align: left;
  }

  .chev {
    flex: none;
    width: 14px;
    color: var(--text-muted);
  }

  .cmd {
    flex: 1;
    min-width: 0;
    font-family: var(--font-mono, monospace);
    font-size: 13px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .state {
    flex: none;
    font-size: 13px;
    color: var(--text-muted);
  }

  .stop {
    flex: none;
    min-width: 60px;
    min-height: 36px;
    border: none;
    border-radius: 10px;
    background: color-mix(in srgb, var(--intent-error) 80%, transparent);
    color: #fff;
    font: inherit;
    font-weight: 600;
  }

  .stop:disabled {
    opacity: 0.5;
  }

  pre {
    margin: 0;
    padding: 8px 10px;
    max-height: 34vh;
    overflow: auto;
    border-top: 1px solid var(--border);
    background: var(--surface-base);
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: 12px;
    line-height: 1.35;
    white-space: pre;
  }

  .error {
    margin: 0;
    padding: 0 10px 8px;
    color: var(--intent-error);
    font-size: 13px;
  }
</style>
