<script lang="ts">
  import OutputBlock from './OutputBlock.svelte';
  import ObjectTable from './ObjectTable.svelte';
  import InlinePtyTerminal from './InlinePtyTerminal.svelte';
  import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';
  import type { SpawnedLaunch } from '$lib/stores/launch';
  import type { Execution, TerminalOutput, ObjectData } from '$lib/types';
  import { stopControlFor, stopControlLabel } from '$lib/utils/execution-stop';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';
  import { titleWorthShowing } from '$lib/utils/terminal-context';

  /**
   * `key` is the group's identity for the keyed {#each}: its type plus the index of the
   * FIRST output it covers. Outputs are only ever appended, so an existing group keeps its
   * key when a later one is inserted — without a key, Svelte retyped the item in place and an
   * appended group after a PTY destroyed the InlinePtyTerminal (and its live session view).
   */
  type OutputGroup = { key: string } & (
    | { type: 'text'; block: TerminalOutput & { type: 'text' } }
    | { type: 'objects'; objects: ObjectData[] }
    | { type: 'error'; message: string }
    | { type: 'info'; message: string }
    | { type: 'pty'; command?: string; args: string[]; host?: string; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string; cwd?: string }
    | { type: 'ai-response'; output: TerminalOutput & { type: 'ai-response' } }
  );

  let copyLabel = $state('Copy');

  interface Props {
    execution: Execution;
    isFullscreen: boolean;
    refreshToken?: number;
    onToggleFullscreen?: () => void;
    onPtyFocus?: () => void;
    onPtyBlur?: () => void;
    onPtySessionCreated?: (executionId: string, sessionId: string, launch?: SpawnedLaunch) => void;
    onPtySessionExited?: (executionId: string, exitCode: number | null, sessionId?: string) => void;
    /**
     * Server-side id of this execution's inline PTY if it has already been spawned and is still
     * running — supplied by Terminal.svelte, which outlives this block. A remount (foreground tab
     * switch) then re-attaches to that session instead of spawning a second process.
     */
    liveSessionId?: string;
    /**
     * The block's Stop / Dismiss control (desktopStore.stopExecution). Shown on every block that
     * has not ended — running, queued, or waiting for a reply that may never come — so nothing can
     * sit at "Running..." with nothing to click.
     */
    onStop?: () => void;
    /**
     * Docks this block's terminal to the right rail (desktopStore.dockTerminal). Offered on a
     * terminal that is running — the taskbar's menu only reaches desktop processes, and an inline
     * terminal is not one, so this was the terminal nothing could dock.
     */
    onDock?: () => void;
    /**
     * The block is the live terminal of a pane in a desktop's pane layout: it fills the pane edge to
     * edge, as a full-screen block fills the terminal area, with no Fullscreen toggle of its own.
     */
    fillsPane?: boolean;
  }

  let {
    execution, isFullscreen, refreshToken = 0,
    onToggleFullscreen, onPtyFocus, onPtyBlur,
    onPtySessionCreated, onPtySessionExited, liveSessionId, onStop, onDock, fillsPane = false
  }: Props = $props();

  // Drawn full size: the user's Fullscreen, or a pane the block fills.
  const filled = $derived(isFullscreen || fillsPane);

  let collapsed = $state(false);

  // Read off the execution, so it survives a desktop switch (no-dom-state rule).
  const stopControl = $derived(onStop ? stopControlFor(execution) : null);

  const hasPty = $derived(execution.outputs.some(o => o.type === 'pty'));

  /**
   * Where a terminal block runs and what it is doing, for its header: the host (every kind alike —
   * "local" included, so the header reads the same on every transport), the directory (the one the
   * program last reported over OSC 7 / 9;9, else the one it was started in, home collapsed by the
   * session's own platform rules) and the program's title when it says more than the command does.
   * All read off the execution, so a dock, a remount or a desktop switch shows the same thing.
   */
  const ptyContext = $derived.by(() => {
    const pty = execution.outputs.find(o => o.type === 'pty');
    if (!pty || pty.type !== 'pty') return null;
    const sm = sessionManagerStore.getSessionManager(pty.sessionManagerId ?? execution.sessionManagerId ?? '');
    const rawCwd = execution.renderState?.cwd ?? pty.cwd;
    const cwd = rawCwd
      ? collapseHome(rawCwd, sm?.env?.home, isCaseInsensitivePlatform(sm?.env?.platform)) || rawCwd
      : undefined;
    const host = sm?.hostLabel;
    const title = titleWorthShowing(execution.renderState?.title, execution.command);
    if (!host && !cwd && !title) return null;
    return { host, cwd, rawCwd, title };
  });

  const showNoOutput = $derived(
    !!execution.endTime && execution.outputs.length === 0 && !execution.backgrounded && !execution.dismissed
  );
  // Header-only blocks (an `ls`-less `cd`, a silent command) sit tight against the next prompt.
  const hasContent = $derived(execution.outputs.length > 0 || !!execution.lostSessionId);

  // Group consecutive object outputs of the same kind into tables
  const groupCache = new WeakMap<TerminalOutput[], OutputGroup[]>();

  function groupOutputs(outputs: TerminalOutput[]): OutputGroup[] {
    const cached = groupCache.get(outputs);
    if (cached) return cached;

    const groups: OutputGroup[] = [];
    let currentObjects: ObjectData[] = [];
    let currentKind: string | null = null;
    let currentStart = 0;

    function flushObjects() {
      if (currentObjects.length > 0) {
        groups.push({ key: `objects:${currentStart}`, type: 'objects', objects: currentObjects });
        currentObjects = [];
        currentKind = null;
      }
    }

    for (let i = 0; i < outputs.length; i++) {
      const output = outputs[i];
      if (output.type === 'object') {
        const kind = output.data.kind;
        const hasColumns = !!output.data.columns?.length;
        const canGroup = hasColumns && (currentKind === null || currentKind === kind);
        if (canGroup) {
          if (currentObjects.length === 0) currentStart = i;
          currentObjects.push(output.data);
          currentKind = kind;
        } else {
          flushObjects();
          if (hasColumns) {
            currentStart = i;
            currentObjects.push(output.data);
            currentKind = kind;
          } else {
            groups.push({ key: `objects:${i}`, type: 'objects', objects: [output.data] });
          }
        }
      } else if (output.type === 'pty') {
        flushObjects();
        groups.push({
          key: `pty:${i}`,
          type: 'pty',
          command: output.command,
          args: output.args,
          host: output.host,
          psSessionId: output.psSessionId,
          attachSessionId: output.attachSessionId,
          sessionManagerId: output.sessionManagerId,
          cwd: output.cwd
        });
      } else {
        flushObjects();
        if (output.type === 'text') {
          groups.push({ key: `text:${i}`, type: 'text', block: output });
        } else if (output.type === 'error') {
          groups.push({ key: `error:${i}`, type: 'error', message: output.message });
        } else if (output.type === 'info') {
          groups.push({ key: `info:${i}`, type: 'info', message: output.message });
        } else if (output.type === 'ai-response') {
          groups.push({ key: `ai-response:${i}`, type: 'ai-response', output });
        }
      }
    }

    flushObjects();

    // Skip caching when an ai-response is still streaming — its content
    // is mutated in place and the cache would serve stale data.
    const hasStreamingAi = groups.some(g => g.type === 'ai-response' && !g.output.done);
    if (!hasStreamingAi) {
      groupCache.set(outputs, groups);
    }
    return groups;
  }
</script>

<!-- data-execution-id: a `pending-…` id means the daemon has not started the command yet. -->
<div
  class="execution-block"
  class:fullscreen={filled}
  class:fills-pane={fillsPane}
  class:recovered={!!execution.recovered}
  data-execution-id={execution.id}
  data-session-manager-id={execution.sessionManagerId || undefined}
>
  <!--
    The header is the block's keyboard handle: Terminal.svelte moves focus between headers
    (Alt+Up from the input, then arrows) and acts on the controls inside the focused one.
    data-live marks a block still doing something, so `n` / `p` can jump between those.
  -->
  <!-- svelte-ignore a11y_no_noninteractive_tabindex -->
  <div
    class="command-header"
    class:has-content={hasContent}
    tabindex="0"
    role="group"
    aria-label={`Command: ${execution.command}`}
    data-block-header
    data-live={!execution.endTime ? '' : undefined}
  >
    <button
      type="button"
      class="collapse-toggle"
      onclick={() => { collapsed = !collapsed; }}
      title={collapsed ? 'Expand' : 'Collapse'}
    >
      {collapsed ? '\u25B8' : '\u25BE'}
    </button>
    <span class="prompt">$</span>
    <span class="command">{execution.command}</span>
    {#if execution.dismissed === 'not-found'}
      <!-- The cancel was answered not-found: nothing on the server will ever complete it. -->
      <span
        class="badge dismissed"
        data-testid="execution-dismissed"
        data-reason="not-found"
        title="The session server no longer has this command (it restarted, or the session is gone)."
      >Ended — the server no longer has this command</span>
    {:else if execution.dismissed}
      <!-- Ended here by the user's Dismiss: the server never confirmed it stopped. -->
      <span
        class="badge dismissed"
        data-testid="execution-dismissed"
        data-reason="user"
        title="Dismissed here after the server did not confirm the stop. Anything it still sends is ignored."
      >Stopped — the server did not confirm</span>
    {:else if execution.abandoned}
      <!-- The daemon gave up waiting for it to honour the cancel; it is still running there. -->
      <span
        class="badge abandoned"
        data-testid="execution-abandoned"
        title="It ignored the cancel and is still running on the host. Later commands in this tab queue behind it until it ends or the session is stopped."
      >Abandoned — did not stop when cancelled; later commands queue behind it until it ends or the session is stopped</span>
    {:else if execution.cancelled}
      <span class="badge cancelled">(cancelled)</span>
    {:else if execution.backgrounded}
      <span class="badge backgrounded">(backgrounded)</span>
    {:else if execution.endTime && execution.exitCode !== undefined}
      {#if execution.exitCode === 0}
        <span class="badge success">✓</span>
      {:else}
        <span class="badge exit-code">✗ {execution.exitCode}</span>
      {/if}
    {:else if execution.endTime}
      <span class="badge exit-unknown">&#x2014;</span>
    {/if}
    {#if execution.recovered}
      <!--
        Read back from a transcript the previous session daemon persisted. Additive to the
        outcome badge: a recovered command still has its exit code, it just ran on a runspace
        that no longer exists.
      -->
      <span
        class="badge recovered"
        data-testid="recovered-execution"
        title="Recovered from the previous session daemon's transcript — this ran before the daemon restarted"
      >recovered</span>
    {/if}
    {#if ptyContext}
      <span class="pty-context" data-testid="pty-context">
        {#if ptyContext.host}
          <span class="pty-host" data-testid="pty-host" title={`Running on ${ptyContext.host}`}>{ptyContext.host}</span>
        {/if}
        {#if ptyContext.cwd}
          <span class="pty-cwd" data-testid="pty-cwd" title={ptyContext.rawCwd}><bdi>{ptyContext.cwd}</bdi></span>
        {/if}
        {#if ptyContext.title}
          <span class="pty-title" data-testid="pty-title" title={ptyContext.title}>{ptyContext.title}</span>
        {/if}
      </span>
    {/if}
    {#if showNoOutput}
      <!-- Inline in the header: an empty command costs one line, not two. -->
      <span class="no-output">no output</span>
    {/if}
    <div class="controls">
      {#if stopControl}
        <button
          type="button"
          class="ctrl-btn stop-btn"
          class:dismiss={stopControl === 'dismiss'}
          data-testid="execution-stop"
          data-state={stopControl}
          disabled={stopControl === 'stopping'}
          onclick={onStop}
          title={stopControl === 'stop'
            ? (hasPty ? 'Stop: end this terminal\'s process' : 'Stop this command')
            : stopControl === 'stopping'
              ? 'Waiting for the server to stop it'
              : 'The server did not confirm the stop — dismiss this block here'}
        >
          {stopControlLabel(stopControl)}
        </button>
      {/if}
      {#if hasPty && onDock && liveSessionId && !execution.endTime}
        <button type="button" class="ctrl-btn" data-testid="execution-dock" onclick={onDock}
          title="Dock this terminal to the right rail — it keeps running">
          Dock
        </button>
      {/if}
      {#if hasPty && !fillsPane}
        {#if isFullscreen}
          <button type="button" class="ctrl-btn" data-action="fullscreen" onclick={onToggleFullscreen} title="Standard size">
            Standard
          </button>
        {:else}
          <button type="button" class="ctrl-btn" data-action="fullscreen" onclick={onToggleFullscreen} title="Fullscreen">
            Fullscreen
          </button>
        {/if}
      {/if}
    </div>
  </div>

  <!--
    Collapse hides the content via CSS rather than unmounting it. An unmount no longer kills the
    process (InlinePtyTerminal re-attaches on remount), but keeping the xterm mounted while
    collapsed is still cheaper than a re-attach round trip and a screen repaint on expand.
    Non-PTY outputs are cheap to keep mounted while hidden.
  -->
  {#if hasPty || !collapsed}
    <div class="content" class:collapsed={collapsed} class:pty-fullscreen-content={hasPty && filled}>
      {#each groupOutputs(execution.outputs) as group (group.key)}
        {#if group.type === 'text'}
          <OutputBlock block={group.block.block} />
        {:else if group.type === 'objects'}
          <ObjectTable objects={group.objects} sessionManagerId={execution.sessionManagerId} viewKey={`${execution.id}:${group.key}`} />
        {:else if group.type === 'error'}
          <div class="error-message">{group.message}</div>
        {:else if group.type === 'info'}
          <div class="info-message">{group.message}</div>
        {:else if group.type === 'ai-response'}
          <div class="ai-response">
            <pre class="ai-response-content">{group.output.content}{#if !group.output.done}<span class="ai-cursor">|</span>{/if}</pre>
            {#if group.output.done}
              <button
                type="button"
                class="copy-btn"
                onclick={() => {
                  navigator.clipboard.writeText(group.output.content);
                  copyLabel = 'Copied!';
                  setTimeout(() => { copyLabel = 'Copy'; }, 1500);
                }}
              >{copyLabel}</button>
            {/if}
          </div>
        {:else if group.type === 'pty'}
          <InlinePtyTerminal
            command={group.command}
            args={group.args}
            host={group.host}
            psSessionId={group.psSessionId}
            attachSessionId={group.attachSessionId ?? liveSessionId}
            sessionManagerId={group.sessionManagerId}
            cwd={group.cwd}
            executionId={execution.id}
            isFullscreen={filled}
            {refreshToken}
            completed={!!execution.endTime}
            onSessionCreated={(sid, launch) => onPtySessionCreated?.(execution.id, sid, launch)}
            onSessionExited={(sid, code) => onPtySessionExited?.(execution.id, code, sid)}
            onFocus={onPtyFocus}
            onBlur={onPtyBlur}
          />
        {/if}
      {/each}
      <!--
        A tombstone for a session the daemon restart took. The error text says what was lost; this
        is the only thing that can retire the record behind it, without which the same tombstone
        is drawn again on every reload for the life of the desktop.
      -->
      {#if execution.lostSessionId}
        <PaneInterruptionMarker
          sessionId={execution.lostSessionId}
          sessionManagerId={execution.sessionManagerId}
        />
      {/if}
    </div>
  {/if}
</div>

<style>
  .execution-block {
    margin-bottom: var(--spacing-xs);
    position: relative;
  }

  .execution-block:has(.command-header.has-content) {
    margin-bottom: var(--spacing-sm);
  }

  .execution-block.fullscreen {
    position: absolute;
    inset: 0;
    z-index: 5;
    background: var(--bg-primary);
    margin: 0;
    display: flex;
    flex-direction: column;
  }

  .content.collapsed {
    display: none;
  }

  .command-header {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    border-radius: 3px;
    outline: none;
  }

  .command-header.has-content {
    margin-bottom: 2px;
  }

  /* The keyboard cursor through history: visible, but not a heavy box. */
  .command-header:focus-visible {
    background: color-mix(in srgb, var(--accent-blue) 14%, transparent);
    box-shadow: -2px 0 0 var(--accent-blue);
  }

  .fullscreen .command-header {
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
    margin-bottom: 0;
  }

  /* The header's chrome is not the command: a selection shows, and copies, "$ command" and nothing else. */
  .collapse-toggle, .badge, .pty-context, .no-output, .controls {
    user-select: none;
  }

  .collapse-toggle {
    background: none;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 0 2px;
    font-size: 0.85em;
    line-height: 1;
  }

  .collapse-toggle:hover {
    color: var(--fg-primary);
  }

  .prompt {
    color: var(--accent-green);
    font-weight: bold;
  }

  .command {
    color: var(--fg-primary);
  }

  .badge {
    font-size: 0.9em;
  }

  /* Where the terminal is: shrinks (and ellipsizes) before the command or the controls do. */
  .pty-context {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
    flex: 0 1 auto;
    overflow: hidden;
    font-size: 0.8em;
    color: var(--fg-muted);
  }

  .pty-context > span {
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }

  .pty-host {
    flex-shrink: 0;
    padding: 0 4px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
  }

  /* A long path keeps its tail — the directory you are in — and loses its head. */
  .pty-cwd {
    direction: rtl;
    text-align: left;
    color: var(--accent-cyan);
  }

  .pty-title {
    font-style: italic;
  }

  .pty-title::before {
    content: '\2014  ';
  }

  .badge.cancelled {
    color: var(--accent-yellow);
  }

  .badge.backgrounded {
    color: var(--accent-blue);
  }

  .badge.success {
    color: var(--accent-green);
  }

  .badge.exit-code {
    color: var(--stderr);
  }

  .badge.exit-unknown {
    color: var(--fg-muted);
  }

  .badge.dismissed {
    color: var(--accent-yellow);
    font-style: italic;
  }

  .badge.abandoned {
    color: var(--stderr);
    font-style: italic;
  }

  .badge.recovered {
    color: var(--fg-muted);
    font-size: 0.75em;
    padding: 0 0.4em;
    border: 1px dashed var(--fg-muted);
    border-radius: 3px;
    letter-spacing: 0.02em;
  }

  .execution-block.recovered {
    border-left: 2px dashed var(--fg-muted);
    padding-left: var(--spacing-xs, 4px);
  }

  .controls {
    margin-left: auto;
    display: flex;
    gap: var(--spacing-xs);
  }

  .ctrl-btn {
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.8em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .ctrl-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }

  .ctrl-btn:disabled {
    cursor: default;
    opacity: 0.6;
  }

  .stop-btn:hover:not(:disabled) {
    border-color: var(--stderr);
  }

  .stop-btn.dismiss {
    color: var(--accent-yellow);
    border-color: var(--accent-yellow);
  }

  .content {
    padding-left: var(--spacing-md);
  }

  .fullscreen .content {
    padding-left: 0;
  }

  .pty-fullscreen-content {
    flex: 1;
    display: flex;
    flex-direction: column;
    min-height: 0;
  }

  .error-message {
    color: var(--stderr);
    white-space: pre-wrap;
    word-break: break-word;
  }

  .info-message {
    color: var(--info);
    font-size: 0.9em;
    font-style: italic;
    padding: var(--spacing-xs) var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-blue) 10%, var(--bg-primary));
    border-left: 2px solid var(--accent-blue);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .no-output {
    color: var(--fg-muted);
    font-style: italic;
    font-size: 0.8em;
  }

  .ai-response {
    position: relative;
    padding: var(--spacing-sm);
    background-color: color-mix(in srgb, var(--accent-cyan) 8%, var(--bg-primary));
    border-left: 2px solid var(--accent-cyan);
    border-radius: 2px;
    margin: var(--spacing-xs) 0;
  }

  .ai-response-content {
    margin: 0;
    white-space: pre-wrap;
    word-break: break-word;
    font-family: var(--font-mono);
    font-size: var(--font-size);
    color: var(--fg-primary);
    line-height: 1.5;
  }

  .ai-cursor {
    animation: blink 1s step-end infinite;
    color: var(--accent-cyan);
  }

  @keyframes blink {
    50% { opacity: 0; }
  }

  .copy-btn {
    position: absolute;
    top: var(--spacing-xs);
    right: var(--spacing-xs);
    padding: 2px 8px;
    background: var(--bg-tertiary);
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-secondary);
    font-size: 0.75em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .copy-btn:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
    border-color: var(--accent-cyan);
  }
</style>
