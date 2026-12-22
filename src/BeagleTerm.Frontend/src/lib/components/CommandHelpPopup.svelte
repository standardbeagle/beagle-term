<script lang="ts">
  /**
   * The command bar's signature help: the command under the caret, its parameter sets as
   * PowerShell spells them (the current parameter highlighted), and what the current parameter
   * is — type, whether it is mandatory, positional or pipeline-bound, its aliases, its allowed
   * values and its help text. Everything here comes from the session's own runspace
   * (`sm:command-help`), so it describes the command as THIS host defines it, functions and
   * modules included.
   */
  import type { CommandHelpAtCursor } from '$lib/types/command-help';
  import {
    type HelpMode,
    MAX_LISTED_PARAMETERS,
    MAX_SHOWN_SETS,
    argumentNote,
    commandSource,
    currentParameter,
    formButtonTitle,
    orderedSets,
    parameterSignature,
    syntaxSegments,
    syntaxWorthShowing,
  } from '$lib/utils/command-help';

  /** The command bar's own shortcut for the form (CommandInput's keydown). */
  const FORM_SHORTCUT = 'Ctrl+Shift+F';

  interface Props {
    help: CommandHelpAtCursor;
    /**
     * `command` (the name is being typed): what the command is — synopsis, path, its syntax. `parameter` (the
     * command is entered): just the parameter under the caret, under a one-line name.
     */
    mode?: HelpMode;
    /** Which side of the bar it opens on; the bar measures this (it can sit at the top). */
    placement?: 'above' | 'below';
    /** The room on that side, in px. Unset, it falls back to a share of the viewport. */
    maxHeight?: number;
    onDismiss?: () => void;
    /** Opens the command as a form (shown when given, for every command: the form says what it can do). */
    onForm?: () => void;
  }
  let { help, mode = 'command', placement = 'above', maxHeight, onDismiss, onForm }: Props = $props();

  const command = $derived(help.command!);
  const current = $derived(currentParameter(help));
  const sets = $derived(orderedSets(command, current?.name ?? null));
  const shownSets = $derived(sets.slice(0, MAX_SHOWN_SETS).filter((s) => syntaxWorthShowing(command, s)));
  const hiddenSets = $derived(Math.max(0, sets.length - MAX_SHOWN_SETS));
  const source = $derived(commandSource(command));
  const note = $derived(argumentNote(command));
  // The parameters of the set the card leads with: name, type, required or optional, position.
  const listedSet = $derived(sets.find((s) => s.parameters.length > 0) ?? null);
  const listed = $derived(listedSet ? listedSet.parameters.slice(0, MAX_LISTED_PARAMETERS) : []);
  const unlisted = $derived(listedSet ? Math.max(0, listedSet.parameters.length - MAX_LISTED_PARAMETERS) : 0);
</script>

<div
  class="command-help"
  class:placement-below={placement === 'below'}
  class:compact={mode === 'parameter'}
  role="tooltip"
  data-testid="command-help"
  data-command={command.name}
  data-parameter={current?.name ?? ''}
  data-placement={placement}
  data-mode={mode}
  style:max-height={maxHeight != null ? `${maxHeight}px` : undefined}
>
  <div class="header">
    <span class="name">{command.name}</span>
    {#if command.aliasOf}
      <span class="alias" title="alias">{command.aliasOf} →</span>
    {/if}
    <span class="kind" title={source?.path ?? undefined} data-testid="command-help-kind">{command.commandType}{source ? ` · ${source.label}` : ''}</span>
    {#if onForm}
      <button type="button" class="form-btn" title={formButtonTitle(command, FORM_SHORTCUT)} data-testid="help-form"
        onmousedown={(e) => e.preventDefault()} onclick={onForm}>Open form <kbd>{FORM_SHORTCUT}</kbd></button>
    {/if}
    {#if onDismiss}
      <button type="button" class="dismiss" title="Hide (Esc)" aria-label="Hide command help"
        onmousedown={(e) => e.preventDefault()} onclick={onDismiss}>×</button>
    {/if}
  </div>

  {#if mode === 'command' && command.synopsis}
    <div class="synopsis">{command.synopsis}</div>
  {/if}

  {#if mode === 'command' && command.path}
    <div class="path" title={command.path}>{command.path}</div>
  {/if}

  {#if mode === 'command' && shownSets.length > 0}
    <div class="syntax">
      {#each shownSets as set (set.name)}
        <div class="syntax-line" class:default={set.isDefault} title={`Parameter set: ${set.name}`}>
          {#each syntaxSegments(set.syntax, current?.name ?? null) as segment, i (i)}
            {#if segment.active}<mark>{segment.text}</mark>{:else}{segment.text}{/if}
          {/each}
        </div>
      {/each}
      {#if hiddenSets > 0}
        <div class="more">+{hiddenSets} more parameter set{hiddenSets === 1 ? '' : 's'}</div>
      {/if}
    </div>
  {/if}

  {#if mode === 'command' && !current && note}
    <div class="arguments-note" data-testid="command-help-arguments">{note}</div>
  {/if}

  {#if mode === 'command' && !current && listed.length > 0}
    <ul class="param-list" data-testid="command-help-parameters"
      aria-label={sets.length > 1 && listedSet ? `Parameters of set ${listedSet.name}` : 'Parameters'}>
      {#each listed as p (p.name)}
        <li class="param-row" data-parameter={p.name}>
          <code class="param-name">-{p.name}</code>
          <span class="param-type">{p.isSwitch ? 'switch' : p.type}</span>
          {#if p.mandatory}<span class="tag required">required</span>{:else}<span class="tag">optional</span>{/if}
          {#if p.position != null}<span class="tag">position {p.position}</span>{/if}
          {#if p.valueFromPipeline}<span class="tag">pipeline</span>{/if}
        </li>
      {/each}
      {#if unlisted > 0}<li class="more">+{unlisted} more</li>{/if}
    </ul>
  {/if}

  {#if current}
    <div class="parameter" data-testid="command-help-parameter">
      <div class="parameter-head">
        <code>{parameterSignature(current)}</code>
        {#if current.mandatory}<span class="tag required">required</span>{/if}
        {#if current.position != null}<span class="tag">position {current.position}</span>{/if}
        {#if current.valueFromPipeline}<span class="tag">pipeline</span>{/if}
        {#if current.aliases.length > 0}
          <span class="tag" title="aliases">{current.aliases.map((a) => `-${a}`).join(' ')}</span>
        {/if}
      </div>
      {#if current.description}
        <div class="parameter-description">{current.description}</div>
      {/if}
      {#if current.validValues && current.validValues.length > 0}
        <div class="valid-values">
          {#each current.validValues as value (value)}<code>{value}</code>{/each}
        </div>
      {/if}
    </div>
  {:else if mode === 'command' && command.description && !command.synopsis}
    <div class="synopsis">{command.description}</div>
  {/if}
</div>

<style>
  .command-help {
    position: absolute;
    bottom: 100%;
    left: 0;
    max-width: min(720px, 100%);
    margin-bottom: 4px;
    padding: 6px 10px;
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 -4px 12px var(--scrim-overlay);
    font-size: 0.85em;
    color: var(--fg-primary);
    z-index: 99;
    pointer-events: auto;
    max-height: 40vh;
    overflow-y: auto;
  }

  .command-help.placement-below {
    bottom: auto;
    top: 100%;
    margin-bottom: 0;
    margin-top: 4px;
    box-shadow: 0 4px 12px var(--scrim-overlay);
  }

  /* Parameter help: one line naming the command, then the parameter — no synopsis, path or syntax. */
  .command-help.compact { padding: 4px 8px; }
  .command-help.compact .kind { display: none; }
  .command-help.compact .parameter { margin-top: 2px; }

  .header {
    display: flex;
    align-items: baseline;
    gap: 8px;
  }

  .name {
    font-family: var(--font-mono);
    font-weight: 600;
  }

  .alias,
  .kind,
  .more {
    color: var(--fg-muted);
    font-size: 0.9em;
  }

  .alias {
    order: -1;
    font-family: var(--font-mono);
  }

  .dismiss {
    margin-left: auto;
    background: none;
    border: none;
    color: var(--fg-muted);
    cursor: pointer;
    padding: 0 2px;
    font-size: 1.1em;
    line-height: 1;
  }

  .dismiss:hover {
    color: var(--fg-primary);
  }

  .synopsis,
  .parameter-description {
    margin-top: 4px;
    white-space: pre-wrap;
    color: var(--fg-secondary, var(--fg-primary));
  }

  .path {
    margin-top: 2px;
    font-family: var(--font-mono);
    color: var(--fg-muted);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .syntax {
    margin-top: 6px;
    font-family: var(--font-mono);
    font-size: 0.95em;
  }

  .syntax-line {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    color: var(--fg-muted);
  }

  .syntax-line.default {
    color: var(--fg-primary);
  }

  .syntax-line + .syntax-line {
    margin-top: 2px;
  }

  mark {
    background: color-mix(in srgb, var(--accent-blue) 25%, transparent);
    color: var(--fg-primary);
    border-radius: 2px;
  }

  .parameter {
    margin-top: 6px;
    padding-top: 6px;
    border-top: 1px solid var(--border-color);
  }

  .parameter-head {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 6px;
  }

  .parameter-head code,
  .valid-values code {
    font-family: var(--font-mono);
  }

  .tag {
    font-size: 0.85em;
    padding: 0 5px;
    border-radius: 3px;
    background: var(--bg-secondary);
    color: var(--fg-muted);
  }

  .tag.required {
    color: var(--accent-yellow, #d7a700);
  }

  .valid-values {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
    margin-top: 4px;
  }

  .valid-values code {
    padding: 0 4px;
    border-radius: 3px;
    background: var(--bg-secondary);
  }
  .form-btn { margin-left: auto; display: inline-flex; align-items: baseline; gap: 6px; background: none;
    border: 1px solid var(--border-color, #555); border-radius: 3px; color: inherit; font-size: calc(11 * var(--px)); padding: 1px 6px;
    cursor: pointer; white-space: nowrap; }
  .form-btn:hover { border-color: var(--accent-blue, #4a9eff); }
  .form-btn kbd { font-family: var(--font-mono); font-size: 0.9em; color: var(--fg-muted); }
  .form-btn + .dismiss { margin-left: 0; }
  .command-help.compact .form-btn kbd { display: none; }

  .arguments-note { margin-top: 4px; color: var(--fg-secondary, var(--fg-primary)); }

  .param-list { list-style: none; margin: 6px 0 0; padding: 0; }
  .param-row { display: flex; flex-wrap: wrap; align-items: baseline; gap: 6px; }
  .param-row + .param-row { margin-top: 1px; }
  .param-name { font-family: var(--font-mono); }
  .param-type { font-family: var(--font-mono); color: var(--fg-muted); font-size: 0.95em; }
</style>
