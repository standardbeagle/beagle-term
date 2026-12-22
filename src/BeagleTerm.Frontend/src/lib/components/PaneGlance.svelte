<script lang="ts">
  /**
   * A small live pane drawn as text, not as a terminal (pane-sizing.ts `paneMode`).
   *
   * `text`: the daemon's screen of the pane's terminal, as the dock card's preview reads it
   * (`processPreview`, pulled while this is mounted, released when it goes) — plain text, so a
   * desktop of many panes holds no WebGL context for the ones nobody is looking at. `strip`: just
   * the last line. The pane's real terminal stays mounted (hidden) beside this, so growing or
   * focusing the pane shows it again without a re-attach.
   *
   * A pane with no daemon screen (a console between commands, an agent chat) shows `fallback`:
   * its last line of transcript, or the chat's latest words.
   */
  import { processPreview } from '$lib/stores/process-preview.svelte';
  import { previewColor, runStyle, usableRuns } from '$lib/utils/preview-style';
  import { cleanLine, lastLineOf } from '$lib/utils/live-shelf';
  import { ACTIVITY_STATE_LABEL, type ActivityState } from '$lib/utils/activity-state';

  interface Props {
    mode: 'text' | 'strip';
    state: ActivityState | undefined;
    /** The daemon process id whose screen to show, when the pane has a terminal. */
    screenId?: string;
    sessionManagerId?: string;
    /** What to show without a screen. */
    fallback?: string;
  }

  let { mode, state, screenId, sessionManagerId, fallback = '' }: Props = $props();

  $effect(() => {
    if (!screenId) return;
    return processPreview.watch(screenId, sessionManagerId);
  });

  const preview = $derived(processPreview.get(screenId));

  /** The screen's rows down to the last that is not blank: a shell's empty rows below its prompt go. */
  const rows = $derived.by(() => {
    const s = preview?.screen;
    if (!s || !(s.rows > 0) || s.lines.length !== s.rows) return null;
    let last = s.lines.length - 1;
    while (last > 0 && s.lines[last].trim() === '') last--;
    const runs = usableRuns(s.runs, s.rows);
    const fg = previewColor(s.fg);
    const bg = previewColor(s.bg);
    return {
      lines: s.lines.slice(0, last + 1),
      runs: runs ? runs.slice(0, last + 1) : null,
      fg,
      bg,
      defaults: { fg: fg ?? 'currentColor', bg: bg ?? 'var(--term-bg, #000)' }
    };
  });

  const line = $derived(
    lastLineOf(preview?.lines.join('\n')) || lastLineOf(fallback) || cleanLine(fallback)
      || (state ? ACTIVITY_STATE_LABEL[state] : '')
  );
</script>

{#if mode === 'strip'}
  <div class="glance-strip" data-testid="pane-glance" data-mode="strip" data-screen-id={screenId} title={line}>{line}</div>
{:else}
  <div class="glance-text" data-testid="pane-glance" data-mode="text" data-screen-id={screenId} aria-hidden="true"
    style:background-color={rows?.bg} style:color={rows?.fg}>
    {#if rows}
      <pre>{#if rows.runs}{#each rows.runs as row, i}{#each row as run}<span style={runStyle(run, rows.defaults)}>{run.t}</span>{/each}{#if i < rows.runs.length - 1}{'\n'}{/if}{/each}{:else}{rows.lines.join('\n')}{/if}</pre>
    {:else if preview && preview.lines.length > 0}
      <pre>{preview.lines.join('\n')}</pre>
    {:else}
      <pre class="fallback">{line}</pre>
    {/if}
  </div>
{/if}

<style>
  .glance-strip {
    flex: 0 0 auto;
    font-family: var(--font-mono, monospace);
    font-size: calc(11 * var(--px));
    line-height: calc(18 * var(--px));
    padding: 0 6px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--fg-muted);
  }
  /* Bottom-anchored: in a small box the newest rows are the ones worth seeing. */
  .glance-text {
    flex: 1 1 0;
    min-height: 0;
    display: flex;
    flex-direction: column;
    justify-content: flex-end;
    overflow: hidden;
    border-radius: 4px;
    background-color: var(--pty-bg, var(--term-bg, transparent));
  }
  .glance-text pre {
    margin: 0;
    padding: 2px 6px;
    font-family: var(--font-mono, monospace);
    font-size: calc(10 * var(--px));
    line-height: 1.2;
    white-space: pre;
    overflow: hidden;
  }
  .glance-text pre.fallback {
    white-space: pre-wrap;
    color: var(--fg-muted);
  }
</style>
