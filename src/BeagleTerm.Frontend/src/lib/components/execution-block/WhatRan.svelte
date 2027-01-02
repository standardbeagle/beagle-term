<script lang="ts">
  /** The left of a command's header: what ran, how it went and where. One line, always. */
  import HelpCard from '../assist/HelpCard.svelte';
  import PlaceCwd from '../PlaceCwd.svelte';
  import TypingNote from '../TypingNote.svelte';
  import type { Execution } from '$lib/types';
  import BlockBadges from './BlockBadges.svelte';
  import type { HeaderFacts } from './header-facts.svelte';

  interface Props {
    execution: Execution;
    facts: HeaderFacts;
    hasPty: boolean;
    liveSessionId: string | undefined;
    collapsed: boolean;
    onToggle: () => void;
    rowMachine: string | null;
    lastLine: string;
    failureTail: string[];
    showHelpCard: boolean;
    hoveringCommand: boolean;
  }

  let {
    execution, facts, hasPty, liveSessionId, collapsed, onToggle, rowMachine, lastLine, failureTail,
    showHelpCard = $bindable(), hoveringCommand = $bindable()
  }: Props = $props();

  const showNoOutput = $derived(
    !!execution.endTime && execution.outputs.length === 0 && !execution.backgrounded && !execution.dismissed
  );
  /**
   * The room the header asks for beside its buttons before they go to a line of their own: a readable start of the
   * command (all of a short one), its marks and its labels (the start of a long one). Never the last line of the output or the
   * place, which change while a command runs: the header's height must not follow them.
   */
  // A Chinese, Japanese or Korean character is as wide as two others.
  const commandChars = $derived(Math.min(facts.tileName.length + (facts.tileName.match(/[\u2e80-\uffff]/g)?.length ?? 0), 14));
  const labelChars = $derived(
    (showNoOutput ? 10 : 0) + (execution.endTime ? 5 + String(execution.exitCode ?? '').length : 0) + (execution.recovered ? 14 : 0)
    + (execution.dismissed || execution.abandoned || execution.cancelled || execution.backgrounded ? 12 : 0) + (execution.cutOff ? 12 : 0));
  const whatWidth = $derived(
    `calc(${commandChars + 8 + labelChars + (execution.enhanced?.title.length ?? 0)}ch + ${rowMachine ? 84 : 0}px)`);
</script>

<div class="what" style:flex-basis={whatWidth}>
  <button
    type="button"
    class="collapse-toggle"
    onclick={onToggle}
    title={collapsed ? 'Expand' : 'Collapse'}
    aria-label={collapsed ? 'Expand the output' : 'Collapse the output'}
    aria-expanded={!collapsed}
  >
    {collapsed ? '\u25B8' : '\u25BE'}
  </button>
  <span class="prompt">$</span>
  <!-- A long preview of the output beside it takes no more than what is left of the line. -->
  <!-- svelte-ignore a11y_no_static_element_interactions -->
  <span class="command" class:has-card={showHelpCard} style:min-width="min({commandChars}ch, 100%)" onmouseenter={() => { hoveringCommand = true; }} onmouseleave={() => { hoveringCommand = false; }}>
    {#if facts.daemonName}<span class="command-text" data-testid="pty-name" title={execution.command}>{facts.daemonName.name}</span>{:else}<span class="command-text" title={execution.command}>{execution.command}</span>{/if}
    {#if showHelpCard}
      <HelpCard line={execution.command} sessionManagerId={execution.sessionManagerId} onClose={() => { showHelpCard = false; hoveringCommand = false; }} />
    {/if}
  </span>
  {#if collapsed && lastLine && !failureTail.length}
    <span class="last-line" title={lastLine}>{lastLine}</span>
  {/if}
  {#if rowMachine}
    <span class="machine-col" data-testid="row-machine" title={rowMachine}>{rowMachine}</span>
  {/if}
  <BlockBadges {execution} processId={facts.ptyProcessId} outcome />
  {#if hasPty}<TypingNote processId={execution.endTime ? null : liveSessionId} />{/if}
  {#if facts.ptyContext}
    <span class="pty-context" data-testid="pty-context">
      {#if facts.ptyContext.where}
        <span class="pty-host" data-testid="pty-host" title={`Running on ${facts.ptyContext.whereTitle}`}>{facts.ptyContext.where}</span>
      {/if}
      {#if facts.ptyContext.place.source !== null}
        <PlaceCwd place={facts.ptyContext.place} hostLine={facts.ptyContext.whereTitle ?? null} />
      {/if}
      {#if facts.ptyContext.title && facts.daemonName?.nameSource !== 'title'}
        <span class="pty-title" data-testid="pty-title" title={facts.ptyContext.title}>{facts.ptyContext.title}</span>
      {/if}
    </span>
  {/if}
  {#if showNoOutput}
    <!-- Inline in the header: an empty command costs one line, not two. -->
    <span class="no-output">no output</span>
  {/if}
  {#if execution.enhanced}
    <span class="enhanced-as" data-testid="execution-enhanced"
      title={execution.enhanced.view === false ? `Ran ${execution.enhanced.title} instead of the standard command` : `Opened as ${execution.enhanced.title} instead of the standard command's text`}>{execution.enhanced.title}</span>
  {/if}
</div>

<style>
  .last-line {
    flex: 1 1 auto;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-size: 12px;
    color: var(--fg-faint, #6f7378);
  }

  .machine-col {
    flex: 0 0 76px;
    width: 76px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    text-align: right;
    font-size: 12px;
    color: var(--fg-muted, #9aa0a6);
  }

  /* Everything that says what ran and how it went. One line, always. */
  .what {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    flex: 1 1 auto;
    min-width: 0;
  }

  /* The header's chrome is not the command: a selection shows, and copies, "$ command" and nothing else. */
  .collapse-toggle, .pty-context, .no-output, .enhanced-as {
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

  /* The command, the last line and the place give way first (down to the command's own minimum), so a label is cut only
     when nothing else is left to cut. */
  .what > .command, .what > .last-line, .what > .pty-context {
    flex-shrink: 1000;
  }

  .command {
    color: var(--fg-primary);
    min-width: 0;
    display: flex;
  }

  /* One line, however long the command: a long script path wrapped the header onto three lines and pushed the
     terminal down. The whole line is its tooltip. */
  .command-text {
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  /* A long label ("Ended — the server no longer has this command") is cut before it lies over the buttons. */
  .what > :global(.badge), .what > .no-output, .what > :global(.readonly-hint) {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  /* How it ended is a few characters, and always whole. */
  .what > :global(.badge:is(.success, .exit-code, .exit-finding, .exit-unknown)) {
    flex-shrink: 0;
  }

  /* Where the terminal is: shrinks (and ellipsizes) before the command or the controls do. */
  .pty-context {
    display: inline-flex;
    align-items: center;
    gap: var(--spacing-xs);
    min-width: 0;
    flex: 1 1 auto;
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

  .pty-title {
    font-style: italic;
  }

  .pty-title::before {
    content: '\2014  ';
  }

  .enhanced-as {
    color: var(--fg-muted);
    font-size: 0.8em;
    white-space: nowrap;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .no-output {
    color: var(--fg-muted);
    font-style: italic;
    font-size: 0.8em;
  }
</style>
