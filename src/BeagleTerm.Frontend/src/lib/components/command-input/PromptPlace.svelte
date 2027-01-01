<!-- Where the next command runs: the folder and the branch, and `shell` when the running program is somewhere else. -->
<script lang="ts">
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  import { terminalPlaceOf } from '$lib/stores/process-identity';
  import { formatPlacePath } from '$lib/utils/path-display';
  import type { PromptTarget } from './prompt-target.svelte';

  let { prompt }: { prompt: PromptTarget } = $props();

  /**
   * Where the program running in front of this shell works (Decision 5): the newest live terminal started at its
   * prompt, by the one accessor. When it is somewhere else, the prompt says `shell` — the next typed command runs
   * HERE, and the running program is THERE (its header says where). The prompt is the shell's, never a third copy of
   * the program's place.
   */
  const runningLive = $derived(
    !prompt.promptProcess || prompt.promptProcess.type === 'pty' ? undefined : desktopStore.liveInlineDaemonIds(prompt.promptProcess.id).at(-1)
  );
  const runningPlace = $derived.by(() => {
    if (!prompt.promptProcess || !runningLive) return null;
    const place = terminalPlaceOf(runningLive, { sessionManagerId: prompt.promptProcess.sessionManagerId });
    return place.cwd || place.source === 'unknown' ? place : null;
  });
  /** What the running program is called, for the shell card's second row (the daemon's name for it). */
  const runningName = $derived((runningLive ? processActivity.nameOf(runningLive)?.name : undefined) || 'The running program');
  /**
   * The two-row card a press on `shell` opens (Decision 5): where the next command runs, and where the running program
   * works. Not a tooltip: a tap has no hover, and the two directories are exactly what differs.
   */
  let shellCardOpen = $state(false);
  let shellLabelEl: HTMLElement | undefined = $state();
  $effect(() => {
    if (!shellDiffers) shellCardOpen = false;
  });
  $effect(() => {
    if (!shellCardOpen) return;
    const onDown = (e: PointerEvent) => { if (!shellLabelEl?.parentElement?.contains(e.target as Node)) shellCardOpen = false; };
    // Stopped here: the card is the top layer, so the same Escape must not also reach the line or its error.
    const onKey = (e: KeyboardEvent) => { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); shellCardOpen = false; shellLabelEl?.focus(); } };
    window.addEventListener('pointerdown', onDown, true);
    window.addEventListener('keydown', onKey, true);
    return () => { window.removeEventListener('pointerdown', onDown, true); window.removeEventListener('keydown', onKey, true); };
  });
  const shellDiffers = $derived(!!runningPlace && !!prompt.promptRawCwd && runningPlace.cwd !== prompt.promptRawCwd);
  const runningPlaceText = $derived(runningPlace?.cwd
    ? formatPlacePath(runningPlace.cwd, runningPlace.home, runningPlace.platform)
    : 'an unknown directory');
</script>

<div class="place">
{#if prompt.targetWithoutShell}
  <span class="prompt-cwd" data-testid="prompt-cwd">{prompt.targetWithoutShell}</span>
{:else if desktopStore.isSessionReady || !desktopStore.connectionStatus}
  {#if shellDiffers}
    <span class="prompt-shell-wrap">
      <button type="button" class="prompt-shell" data-testid="prompt-shell" bind:this={shellLabelEl}
        aria-haspopup="dialog" aria-expanded={shellCardOpen}
        aria-label={`shell: next command runs in ${prompt.promptCwd ?? prompt.promptRawCwd}; ${runningName} works in ${runningPlaceText}`}
        onpointerdown={(e) => e.stopPropagation()}
        onclick={(e) => { e.stopPropagation(); shellCardOpen = !shellCardOpen; }}>shell</button>
      {#if shellCardOpen}
        <span class="shell-card" role="dialog" aria-label="Where the shell and the running program are" data-testid="prompt-shell-card">
          <span class="row"><span class="k">Next command runs in</span> <span class="v" title={prompt.promptRawCwd}>{prompt.promptCwd ?? prompt.promptRawCwd}</span></span>
          <span class="row"><span class="k">{runningName} works in</span> <span class="v" title={runningPlace?.cwd ?? undefined}>{runningPlaceText}</span></span>
        </span>
      {/if}
    </span>
  {/if}
  {#if prompt.promptCwd}
    <span class="prompt-cwd" data-testid="prompt-cwd" title={prompt.promptRawCwd}
      >{#if prompt.promptFolder.lead}<span class="cwd-lead" class:short={prompt.promptFolder.lead.length < 3}>{prompt.promptFolder.lead}</span>{/if}<span
        class="cwd-name">{prompt.promptFolder.name}</span></span>
  {/if}
  {#if prompt.promptGitBranch}
    <span class="prompt-git" title={`git branch ${prompt.promptGitBranch}`}>&#x2387; {prompt.promptGitBranch}</span>
  {/if}
{/if}
</div>

<style>
  .place {
    display: flex;
    align-items: flex-start;
    gap: var(--spacing-sm);
    min-width: 0;
    max-width: 100%;
  }
  /* Three times the folder's share comes off the branch: the folder is the project's name. */
  :global(.command-input.stacked-twice) .prompt-git { flex-shrink: 3; min-width: 2.5em; }
  /* Its line stays while the folder of a machine named in the line is not known yet. */
  :global(.command-input.stacked-twice) .place { min-height: calc(1.4 * 0.9em + var(--spacing-xs)); }

  /* cwd + git branch are part of the prompt: per-session context shown inline
     before the `$`, truncated so a deep path never crowds out the input. */
  /* Dim and lowercase, but readable (4.5:1): it is shown exactly when the two directories differ. */
  .prompt-shell-wrap {
    position: relative;
    display: inline-flex;
    flex-shrink: 0;
  }
  .shell-card {
    position: absolute;
    bottom: calc(100% + 4px);
    left: 0;
    z-index: 30;
    display: flex;
    flex-direction: column;
    gap: 4px;
    min-width: 260px;
    max-width: min(560px, 80vw);
    padding: 8px 10px;
    border: 1px solid var(--border-color, #444);
    border-radius: 6px;
    background: var(--bg-elevated, var(--bg-primary));
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.35);
    font-size: calc(12 * var(--px));
    white-space: nowrap;
  }
  .shell-card .row { display: flex; gap: 6px; min-width: 0; }
  .shell-card .k { color: var(--fg-secondary); flex-shrink: 0; }
  .shell-card .v { color: var(--fg-primary); font-family: var(--font-mono); white-space: normal; overflow-wrap: anywhere; }
  .prompt-shell {
    border: 0;
    background: none;
    font-family: inherit;
    cursor: pointer;
    color: var(--fg-muted);
    font-size: 0.8em;
    text-transform: lowercase;
    letter-spacing: 0.02em;
    white-space: nowrap;
    padding-top: var(--spacing-xs);
    line-height: 1.6;
    flex-shrink: 0;
  }

  .prompt-cwd {
    color: var(--accent-blue);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
    max-width: 32ch;
    font-size: 0.9em;
    padding-top: var(--spacing-xs);
    line-height: 1.4;
  }
  /* A known folder: what leads to it is cut before its own name, which is the project's. */
  .prompt-cwd:has(.cwd-name) { display: flex; }
  .cwd-lead, .cwd-name { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
  .cwd-lead { flex: 0 1000 auto; min-width: 1em; }
  .cwd-lead.short { flex-shrink: 0; min-width: 0; }
  .cwd-name { flex: 0 1 auto; min-width: 0; }

  .prompt-git {
    color: var(--accent-orange);
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
    font-size: 0.9em;
    padding-top: var(--spacing-xs);
    line-height: 1.4;
  }
</style>
