<script lang="ts">
  import type { XtermSnapshot } from '$lib/types/desktop';
  import AnsiToHtml from 'ansi-to-html';
  import { themeStore } from '$lib/theme/theme.svelte';

  interface Props {
    snapshot: XtermSnapshot;
  }
  let { snapshot }: Props = $props();

  let expanded = $state(false);

  // Convert the ANSI snapshot using the ACTIVE theme's terminal palette so the
  // render stays legible in both light and dark mode (rebuilds on theme change).
  const ansiHtml = $derived.by(() => {
    const t = themeStore.current.tokens;
    const converter = new AnsiToHtml({
      fg: t['term-fg'],
      bg: t['term-bg'],
      newline: true,
      escapeXML: true,
      stream: false,
      colors: [
        t['ansi-black'], t['ansi-red'], t['ansi-green'], t['ansi-yellow'],
        t['ansi-blue'], t['ansi-magenta'], t['ansi-cyan'], t['ansi-white'],
        t['ansi-bright-black'], t['ansi-bright-red'], t['ansi-bright-green'], t['ansi-bright-yellow'],
        t['ansi-bright-blue'], t['ansi-bright-magenta'], t['ansi-bright-cyan'], t['ansi-bright-white'],
      ],
    });
    return converter.toHtml(snapshot.ansiBuffer);
  });

  function formatDuration(ms: number): string {
    const seconds = Math.floor(ms / 1000);
    if (seconds < 60) return `${seconds}s`;
    const minutes = Math.floor(seconds / 60);
    const remainingSeconds = seconds % 60;
    return `${minutes}m ${remainingSeconds}s`;
  }

  function formatExitCode(code: number | null): { icon: string; color: string; label: string } {
    if (code === null) return { icon: '?', color: 'var(--intent-warning)', label: 'unknown' };
    if (code === 0) return { icon: '✓', color: 'var(--intent-success)', label: '0' };
    return { icon: '✗', color: 'var(--intent-error)', label: String(code) };
  }
</script>

<div class="xterm-snapshot">
  <button class="snapshot-header" onclick={() => { expanded = !expanded; }}>
    <span class="snapshot-command">{snapshot.command}</span>
    <span class="snapshot-duration">{formatDuration(snapshot.duration)}</span>
    <span class="snapshot-exit" style="color: {formatExitCode(snapshot.exitCode).color}">
      {formatExitCode(snapshot.exitCode).icon} {formatExitCode(snapshot.exitCode).label}
    </span>
    <span class="snapshot-toggle">{expanded ? '▼' : '▶'}</span>
  </button>

  {#if expanded}
    <div class="snapshot-content">
      {@html ansiHtml}
    </div>
  {/if}
</div>

<style>
  .xterm-snapshot {
    margin: 8px 0;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    overflow: hidden;
    background-color: var(--bg-secondary);
  }

  .snapshot-header {
    display: flex;
    align-items: center;
    gap: 12px;
    width: 100%;
    padding: 8px 12px;
    background: none;
    border: none;
    cursor: pointer;
    font-family: var(--font-mono);
    font-size: 13px;
    color: var(--text-muted);
    text-align: left;
    transition: background-color 0.15s;
  }

  .snapshot-header:hover {
    background-color: var(--bg-tertiary);
  }

  .snapshot-command {
    flex: 1;
    font-weight: 500;
    color: var(--text-primary);
  }

  .snapshot-duration {
    color: var(--text-subtle);
    font-size: 12px;
  }

  .snapshot-exit {
    font-weight: 600;
    font-size: 12px;
  }

  .snapshot-toggle {
    color: var(--text-subtle);
    font-size: 10px;
  }

  .snapshot-content {
    padding: 12px;
    max-height: 300px;
    overflow-y: auto;
    background-color: var(--term-bg);
    font-family: var(--font-mono);
    font-size: 12px;
    line-height: 1.4;
  }

  /* ansi-to-html generates spans with inline styles, which will handle colors */
  .snapshot-content :global(pre) {
    margin: 0;
    white-space: pre-wrap;
    word-break: break-word;
  }
</style>
