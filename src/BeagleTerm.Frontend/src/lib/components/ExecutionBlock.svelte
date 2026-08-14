<script lang="ts">
  import OutputBlock from './OutputBlock.svelte';
  import ObjectTable from './ObjectTable.svelte';
  import InlinePtyTerminal from './InlinePtyTerminal.svelte';
  import type { Execution, TerminalOutput, ObjectData } from '$lib/types';

  type OutputGroup =
    | { type: 'text'; block: TerminalOutput & { type: 'text' } }
    | { type: 'objects'; objects: ObjectData[] }
    | { type: 'error'; message: string }
    | { type: 'info'; message: string }
    | { type: 'pty'; command?: string; args: string[]; host?: string; psSessionId?: string; attachSessionId?: string; sessionManagerId?: string }
    | { type: 'ai-response'; output: TerminalOutput & { type: 'ai-response' } };

  let copyLabel = $state('Copy');

  interface Props {
    execution: Execution;
    isFullscreen: boolean;
    refreshToken?: number;
    onToggleFullscreen?: () => void;
    onPtyFocus?: () => void;
    onPtyBlur?: () => void;
    onPtySessionCreated?: (executionId: string, sessionId: string) => void;
    onPtySessionExited?: (executionId: string, exitCode: number | null, sessionId?: string) => void;
  }

  let {
    execution, isFullscreen, refreshToken = 0,
    onToggleFullscreen, onPtyFocus, onPtyBlur,
    onPtySessionCreated, onPtySessionExited
  }: Props = $props();

  let collapsed = $state(false);

  const hasPty = $derived(execution.outputs.some(o => o.type === 'pty'));

  // Group consecutive object outputs of the same kind into tables
  const groupCache = new WeakMap<TerminalOutput[], OutputGroup[]>();

  function groupOutputs(outputs: TerminalOutput[]): OutputGroup[] {
    const cached = groupCache.get(outputs);
    if (cached) return cached;

    const groups: OutputGroup[] = [];
    let currentObjects: ObjectData[] = [];
    let currentKind: string | null = null;

    for (const output of outputs) {
      if (output.type === 'object') {
        const kind = output.data.kind;
        const hasColumns = !!output.data.columns?.length;
        const canGroup = hasColumns && (currentKind === null || currentKind === kind);
        if (canGroup) {
          currentObjects.push(output.data);
          currentKind = kind;
        } else {
          if (currentObjects.length > 0) {
            groups.push({ type: 'objects', objects: currentObjects });
            currentObjects = [];
            currentKind = null;
          }
          if (hasColumns) {
            currentObjects.push(output.data);
            currentKind = kind;
          } else {
            groups.push({ type: 'objects', objects: [output.data] });
          }
        }
      } else if (output.type === 'pty') {
        if (currentObjects.length > 0) {
          groups.push({ type: 'objects', objects: currentObjects });
          currentObjects = [];
          currentKind = null;
        }
        groups.push({
          type: 'pty',
          command: output.command,
          args: output.args,
          host: output.host,
          psSessionId: output.psSessionId,
          attachSessionId: output.attachSessionId,
          sessionManagerId: output.sessionManagerId
        });
      } else {
        if (currentObjects.length > 0) {
          groups.push({ type: 'objects', objects: currentObjects });
          currentObjects = [];
          currentKind = null;
        }
        if (output.type === 'text') {
          groups.push({ type: 'text', block: output });
        } else if (output.type === 'error') {
          groups.push({ type: 'error', message: output.message });
        } else if (output.type === 'info') {
          groups.push({ type: 'info', message: output.message });
        } else if (output.type === 'ai-response') {
          groups.push({ type: 'ai-response', output });
        }
      }
    }

    if (currentObjects.length > 0) {
      groups.push({ type: 'objects', objects: currentObjects });
    }

    // Skip caching when an ai-response is still streaming — its content
    // is mutated in place and the cache would serve stale data.
    const hasStreamingAi = groups.some(g => g.type === 'ai-response' && !g.output.done);
    if (!hasStreamingAi) {
      groupCache.set(outputs, groups);
    }
    return groups;
  }
</script>

<div class="execution-block" class:fullscreen={isFullscreen}>
  <div class="command-header">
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
    {#if execution.cancelled}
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
    <div class="controls">
      {#if hasPty}
        {#if isFullscreen}
          <button type="button" class="ctrl-btn" onclick={onToggleFullscreen} title="Standard size">
            Standard
          </button>
        {:else}
          <button type="button" class="ctrl-btn" onclick={onToggleFullscreen} title="Fullscreen">
            Fullscreen
          </button>
        {/if}
      {/if}
    </div>
  </div>

  <!--
    Collapse hides the content via CSS rather than unmounting it. Unmounting tears down
    InlinePtyTerminal, whose cleanup kills a still-running process (claude/vim) — collapsing a
    live inline PTY must not destroy it. Non-PTY outputs are cheap to keep mounted while hidden.
  -->
  {#if hasPty || !collapsed}
    <div class="content" class:collapsed={collapsed} class:pty-fullscreen-content={hasPty && isFullscreen}>
      {#each groupOutputs(execution.outputs) as group}
        {#if group.type === 'text'}
          <OutputBlock block={group.block.block} />
        {:else if group.type === 'objects'}
          <ObjectTable objects={group.objects} sessionManagerId={execution.sessionManagerId} />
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
            attachSessionId={group.attachSessionId}
            sessionManagerId={group.sessionManagerId}
            executionId={execution.id}
            isFullscreen={isFullscreen}
            {refreshToken}
            completed={!!execution.endTime}
            onSessionCreated={(sid) => onPtySessionCreated?.(execution.id, sid)}
            onSessionExited={(sid, code) => onPtySessionExited?.(execution.id, code, sid)}
            onFocus={onPtyFocus}
            onBlur={onPtyBlur}
          />
        {/if}
      {/each}
      {#if execution.endTime && execution.outputs.length === 0 && !execution.backgrounded}
        <div class="no-output">(no output)</div>
      {/if}
    </div>
  {/if}
</div>

<style>
  .execution-block {
    margin-bottom: var(--spacing-md);
    position: relative;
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
    margin-bottom: var(--spacing-xs);
  }

  .fullscreen .command-header {
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
    flex-shrink: 0;
    margin-bottom: 0;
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
    font-size: 0.9em;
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
