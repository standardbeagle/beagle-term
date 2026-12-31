<script lang="ts">
  /**
   * A command as a form: a tab per parameter set, a field per parameter with the control its type needs, and the
   * exact command line the form means, written by the daemon as values change. Run puts that line through the
   * session like anything typed (so it is in history); Insert puts it on the command line to edit first.
   */
  import { onDestroy, onMount, tick } from 'svelte';
  import type { CommandFormParameter, CommandFormSchema, FormBuild, FormValue } from '$lib/types/command-form';
  import {
    ARGUMENTS_KEY, buildLine, initialSet, orderedParameters, placeholderFor, positionalValues, readForm, splitList,
    takesFreeText, takesPipeline, valuesFor, type Values
  } from './form-model';

  interface Props {
    command?: string;
    line?: string;
    sessionManagerId?: string;
    onRun: (commandLine: string) => void;
    onInsert: (commandLine: string) => void;
    onClose: () => void;
  }

  let { command, line, sessionManagerId, onRun, onInsert, onClose }: Props = $props();

  let form = $state<CommandFormSchema | null>(null);
  let loadError = $state<string | null>(null);
  let loading = $state(true);
  let setName = $state<string | undefined>(undefined);
  let values = $state<Values>({});
  /** Fields the user switched to "type an expression". */
  let exprMode = $state<Record<string, boolean>>({});
  let built = $state<FormBuild | null>(null);
  let buildError = $state<string | null>(null);
  let showDescription = $state(false);

  const lifetime = new AbortController();
  onDestroy(() => lifetime.abort());

  async function load(request: { command?: string; line?: string; positional?: string[] }, keepValues: boolean) {
    const outcome = await readForm(sessionManagerId, request, lifetime.signal);
    if (lifetime.signal.aborted) return;
    loading = false;
    if (!outcome.ok) { loadError = outcome.error; return; }
    if (!outcome.form) { loadError = `No command named '${request.command ?? request.line?.trim().split(/\s+/)[0] ?? ''}' in this session`; return; }
    loadError = null;
    form = outcome.form;
    if (!keepValues) {
      const given: Values = { ...outcome.values };
      for (const [k, v] of Object.entries(given)) if (v && typeof v === 'object' && '$expr' in v) exprMode[k] = true;
      if (outcome.fromSelection) {
        const set0 = initialSet(outcome.form, given);
        const pipe = set0?.parameters.find(takesPipeline);
        if (pipe) given[pipe.name] = { $sel: true };
      }
      values = given;
      setName = initialSet(outcome.form, given)?.name;
    } else if (!outcome.form.parameterSets.some(s => s.name === setName)) {
      setName = initialSet(outcome.form, values)?.name;
    }
  }

  // The form has the keyboard from the start, or what is typed next goes to the command line behind it and Escape
  // closes nothing. Its first field gets it once there is one, unless the user has moved on by then.
  let root = $state<HTMLElement>();
  onMount(async () => {
    root?.focus();
    await load(line ? { line } : { command }, false);
    await tick();
    if (document.activeElement === root) root?.querySelector<HTMLElement>('.cf-field [id]')?.focus();
  });

  const set = $derived(form?.parameterSets.find(s => s.name === setName) ?? form?.parameterSets[0]);
  const fields = $derived(orderedParameters(set));
  const commandName = $derived(form?.name ?? command ?? '');
  // Where it comes from: never PowerShell's internal __DynamicModule_<guid> (an older daemon still sends it as module).
  const formSource = $derived(form?.source ?? (form?.module && !/^__DynamicModule_/i.test(form.module) ? form.module : null));
  const freeText = $derived(form ? takesFreeText(form) : false);
  const argumentsText = $derived(typeof values[ARGUMENTS_KEY] === 'string' ? (values[ARGUMENTS_KEY] as string) : '');

  // The line, written by the daemon from what is filled in, a beat after typing stops.
  let buildTimer: ReturnType<typeof setTimeout> | undefined;
  let buildController: AbortController | null = null;
  /** False from an edit until its line is built: `built` is then the line for older values. */
  let upToDate = $state(false);
  /** What was pressed ahead of the build. The next edit takes it back. */
  let pressed: (() => void) | null = null;
  let build: (() => void) | null = null;
  $effect(() => {
    if (!form) return;
    const snapshot = $state.snapshot(valuesFor(set, values, takesFreeText(form))) as Values;
    const name = set?.name;
    clearTimeout(buildTimer);
    buildController?.abort();
    buildController = null;
    upToDate = false;
    pressed = null;
    build = () => void buildNow(name, snapshot);
    buildTimer = setTimeout(build, 120);
  });

  async function buildNow(name: string | undefined, snapshot: Values) {
    clearTimeout(buildTimer);
    const controller = new AbortController();
    buildController = controller;
    const outcome = await buildLine(sessionManagerId, commandName, name, snapshot, controller.signal);
    if (controller.signal.aborted || lifetime.signal.aborted) return;
    buildController = null;
    const act = pressed;
    pressed = null;
    if (!outcome.ok) { buildError = outcome.error; return; }
    built = outcome.value;
    buildError = null;
    upToDate = true;
    act?.();
  }

  const run = () => press(() => { if (built?.ready) onRun(built.commandLine); });
  const insert = () => press(() => { if (built?.commandLine) onInsert(built.commandLine); });

  /** Acts on the line for the values as they are now: a press ahead of its build waits for it. */
  function press(act: () => void) {
    if (upToDate) { act(); return; }
    pressed = act;
    if (!buildController) build?.();
  }

  // A command whose parameters depend on others (a provider path) is re-read when those values change.
  let lastPositional = '';
  let rereadTimer: ReturnType<typeof setTimeout> | undefined;
  $effect(() => {
    if (!form?.hasDynamicParameters) return;
    const positional = positionalValues(set, values);
    const key = JSON.stringify(positional);
    if (key === lastPositional) return;
    lastPositional = key;
    clearTimeout(rereadTimer);
    rereadTimer = setTimeout(() => void load({ command: commandName, positional }, true), 500);
  });

  onDestroy(() => { clearTimeout(buildTimer); clearTimeout(rereadTimer); buildController?.abort(); });

  function set_(name: string, value: FormValue | undefined) {
    const next = { ...values };
    if (value === undefined || value === '') delete next[name];
    else next[name] = value;
    values = next;
  }

  function textOf(p: CommandFormParameter): string {
    const v = values[p.name];
    if (v === undefined || typeof v === 'boolean') return '';
    if (Array.isArray(v)) return v.join(', ');
    if (typeof v === 'object') return '$expr' in v ? v.$expr : '';
    return String(v);
  }

  function onText(p: CommandFormParameter, text: string) {
    if (exprMode[p.name]) set_(p.name, text ? { $expr: text } : undefined);
    else if (p.isArray && !['scriptblock', 'hashtable', 'expression'].includes(p.kind)) set_(p.name, text ? splitList(text) : undefined);
    else set_(p.name, text);
  }

  function toggleExpr(p: CommandFormParameter) {
    const text = textOf(p);
    exprMode = { ...exprMode, [p.name]: !exprMode[p.name] };
    onText(p, text);
  }

  const fromSel = (p: CommandFormParameter) => {
    const v = values[p.name];
    return !!v && typeof v === 'object' && !Array.isArray(v) && '$sel' in v;
  };

  function multiChecked(p: CommandFormParameter, option: string): boolean {
    const v = values[p.name];
    return Array.isArray(v) && v.some(x => String(x).toLowerCase() === option.toLowerCase());
  }

  function toggleMulti(p: CommandFormParameter, option: string, on: boolean) {
    const current = Array.isArray(values[p.name]) ? (values[p.name] as string[]) : [];
    const next = on ? [...current, option] : current.filter(x => x.toLowerCase() !== option.toLowerCase());
    set_(p.name, next.length ? next : undefined);
  }

  const problemOf = (name: string) => built?.problems.find(pr => pr.parameter.toLowerCase() === name.toLowerCase())?.message;
  const isMissing = (name: string) => !!built?.missing.some(m => m.toLowerCase() === name.toLowerCase());

  function onKey(e: KeyboardEvent) {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && built && (built.ready || !upToDate)) {
      e.preventDefault();
      run();
    }
  }
</script>

<!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
<div class="command-form" data-testid="command-form" role="form" aria-label={`Form for ${commandName}`} tabindex="-1" bind:this={root} onkeydown={onKey}>
  <header class="cf-head">
    <div class="cf-title">
      <span class="cf-name">{commandName}</span>
      {#if formSource}<span class="cf-module" title={form?.sourcePath ?? undefined} data-testid="form-source">{formSource}</span>{/if}
    </div>
    <button data-panel-close type="button" class="cf-close" aria-label="Close form" onclick={onClose}>×</button>
  </header>

  {#if loading}
    <div class="cf-note">Reading {commandName || 'the command'}…</div>
  {:else if loadError}
    <div class="cf-error" data-testid="form-error">{loadError}</div>
  {:else if form}
    {#if form.synopsis}<p class="cf-synopsis">{form.synopsis}</p>{/if}
    {#if form.description}
      <button type="button" class="cf-link" onclick={() => (showDescription = !showDescription)}>
        {showDescription ? 'Hide description' : 'Description'}
      </button>
      {#if showDescription}<p class="cf-description">{form.description}</p>{/if}
    {/if}

    {#if freeText}
      <div class="cf-field" data-testid="form-arguments">
        <div class="cf-label-row">
          <label for="cf-args" class="cf-label">Arguments</label>
          <span class="cf-type">{form.arguments === 'native' ? 'passed to the program as typed' : 'passed as $args, as typed'}</span>
        </div>
        <input id="cf-args" class="cf-input mono" spellcheck="false"
          placeholder={form.arguments === 'native' ? `e.g. --help` : 'the words to pass'}
          value={argumentsText} oninput={(e) => set_(ARGUMENTS_KEY, (e.currentTarget as HTMLInputElement).value)} />
        <div class="cf-help" data-testid="form-arguments-note">
          {#if form.arguments === 'native'}
            {form.name} is a native program{#if form.path}{' '}({form.path}){/if}: PowerShell does not know its options, so type them as you would on the command line.
          {:else}
            {form.name} declares no named parameters; it reads whatever follows its name.
          {/if}
        </div>
      </div>
      {#if problemOf(ARGUMENTS_KEY)}<div class="cf-problem" data-testid="field-problem">{problemOf(ARGUMENTS_KEY)}</div>{/if}
    {/if}

    {#if form.noParameters}
      <div class="cf-line" data-testid="form-line" aria-live="polite">
        <code>{built?.commandLine ?? commandName}</code>
      </div>
      {#if buildError}<div class="cf-error">{buildError}</div>{/if}
    {:else}
      {#if form.parameterSets.length > 1}
        <div class="cf-tabs" role="tablist" aria-label="Parameter sets">
          {#each form.parameterSets as s (s.name)}
            <button type="button" role="tab" aria-selected={s.name === set?.name} class:active={s.name === set?.name}
              onclick={() => (setName = s.name)}>{s.name === '__AllParameterSets' ? 'All' : s.name}{#if s.isDefault}{' '}★{/if}</button>
          {/each}
        </div>
      {/if}

      <div class="cf-fields">
        {#each fields as p (p.name)}
          {@const id = `cf-${p.name}`}
          <div class="cf-field" class:missing={isMissing(p.name)} data-testid="form-field" data-parameter={p.name}>
            <div class="cf-label-row">
              <label for={id} class="cf-label">-{p.name}{#if p.mandatory}<span class="cf-req" title="Mandatory">*</span>{/if}</label>
              <span class="cf-type">{p.type}</span>
              {#if p.isDynamic}<span class="cf-badge" title="Added by the values above">dynamic</span>{/if}
              {#if p.position !== null}<span class="cf-badge" title="Can be given by position">pos {p.position}</span>{/if}
              {#if takesPipeline(p)}
                <label class="cf-sel"><input type="checkbox" checked={fromSel(p)}
                  onchange={(e) => set_(p.name, (e.currentTarget as HTMLInputElement).checked ? { $sel: true } : undefined)} /> from $sel</label>
              {/if}
              {#if p.kind !== 'switch' && !fromSel(p)}
                <button type="button" class="cf-expr" class:on={exprMode[p.name]} title="Type a PowerShell expression ($var, (Get-Item .))"
                  aria-pressed={!!exprMode[p.name]} onclick={() => toggleExpr(p)}>ƒx</button>
              {/if}
            </div>

            {#if fromSel(p)}
              <div class="cf-note">Takes the rows selected in a grid ($sel), piped in.</div>
            {:else if exprMode[p.name] || p.kind === 'expression' || p.kind === 'scriptblock' || p.kind === 'hashtable'}
              <textarea {id} class="cf-input mono" rows={p.kind === 'scriptblock' ? 3 : 1} spellcheck="false"
                placeholder={p.kind === 'scriptblock' && !exprMode[p.name] ? '{ $_ }' : p.kind === 'hashtable' && !exprMode[p.name] ? '@{ Key = 1 }' : placeholderFor(p)}
                value={textOf(p)} oninput={(e) => onText(p, (e.currentTarget as HTMLTextAreaElement).value)}></textarea>
            {:else if p.kind === 'switch'}
              <label class="cf-check"><input {id} type="checkbox" checked={values[p.name] === true}
                onchange={(e) => set_(p.name, (e.currentTarget as HTMLInputElement).checked || undefined)} /> On</label>
            {:else if p.kind === 'bool'}
              <select {id} class="cf-input" value={values[p.name] === true ? 'true' : values[p.name] === false ? 'false' : ''}
                onchange={(e) => { const v = (e.currentTarget as HTMLSelectElement).value; set_(p.name, v === '' ? undefined : v === 'true'); }}>
                <option value="">(not set)</option><option value="true">$true</option><option value="false">$false</option>
              </select>
            {:else if p.kind === 'enum' && p.multiple}
              <div class="cf-multi" role="group" aria-labelledby={id}>
                {#each p.validValues ?? [] as option (option)}
                  <label class="cf-check"><input type="checkbox" checked={multiChecked(p, option)}
                    onchange={(e) => toggleMulti(p, option, (e.currentTarget as HTMLInputElement).checked)} /> {option}</label>
                {/each}
              </div>
            {:else if p.kind === 'enum'}
              <select {id} class="cf-input" value={textOf(p)} onchange={(e) => onText(p, (e.currentTarget as HTMLSelectElement).value)}>
                <option value="">{p.default ? `(default: ${p.default})` : '(not set)'}</option>
                {#each p.validValues ?? [] as option (option)}<option value={option}>{option}</option>{/each}
              </select>
            {:else if p.kind === 'securestring'}
              <label class="cf-check"><input {id} type="checkbox" checked={values[p.name] === 'prompt'}
                onchange={(e) => set_(p.name, (e.currentTarget as HTMLInputElement).checked ? 'prompt' : undefined)} /> Ask for it when the command runs</label>
            {:else if p.kind === 'credential'}
              <div class="cf-row">
                <input {id} class="cf-input" placeholder="User name (the password is asked for when it runs)"
                  value={values[p.name] === 'prompt' ? '' : textOf(p)} oninput={(e) => onText(p, (e.currentTarget as HTMLInputElement).value)} />
                <label class="cf-check"><input type="checkbox" checked={values[p.name] === 'prompt'}
                  onchange={(e) => set_(p.name, (e.currentTarget as HTMLInputElement).checked ? 'prompt' : undefined)} /> Ask for all of it</label>
              </div>
            {:else}
              <input {id} class="cf-input" class:mono={p.kind === 'path'} spellcheck="false"
                inputmode={p.kind === 'integer' || p.kind === 'number' ? 'decimal' : undefined}
                type={p.kind === 'datetime' ? 'text' : 'text'}
                placeholder={placeholderFor(p)} value={textOf(p)}
                oninput={(e) => onText(p, (e.currentTarget as HTMLInputElement).value)} />
            {/if}

            {#if problemOf(p.name)}<div class="cf-problem" data-testid="field-problem">{problemOf(p.name)}</div>{/if}
            {#if p.description}<div class="cf-help">{p.description}</div>{/if}
            {#if p.aliases.length > 0}<div class="cf-aliases">Also: {p.aliases.map(a => '-' + a).join(', ')}</div>{/if}
          </div>
        {/each}
        {#if fields.length === 0 && !freeText}<div class="cf-note" data-testid="form-no-parameters">{form.parameterSets.length > 1 ? 'This set takes no parameters.' : `${form.name} takes no parameters: Run runs it as it is.`}</div>{/if}
        {#if form.hasCommonParameters}<div class="cf-aliases">Common parameters (-Verbose, -ErrorAction, -WhatIf …) can be added on the command line.</div>{/if}
      </div>

      <div class="cf-line" data-testid="form-line" aria-live="polite">
        <code>{built?.commandLine ?? commandName}</code>
      </div>
      {#if buildError}<div class="cf-error">{buildError}</div>{/if}
      {#if built && built.missing.length > 0}
        <div class="cf-missing" data-testid="form-missing">Still needed: {built.missing.map(m => '-' + m).join(', ')}</div>
      {/if}
    {/if}

    {#if form.examples.length > 0}
      <details class="cf-examples">
        <summary>Examples ({form.examples.length})</summary>
        {#each form.examples as ex, i (i)}
          <div class="cf-example">
            {#if ex.title}<div class="cf-ex-title">{ex.title}</div>{/if}
            <button type="button" class="cf-ex-code" title="Put this on the command line" data-testid="form-example"
              onclick={() => onInsert(ex.code)}><code>{ex.code}</code></button>
            {#if ex.remarks}<div class="cf-help">{ex.remarks}</div>{/if}
          </div>
        {/each}
      </details>
    {/if}
  {/if}

  <footer class="cf-actions">
    <button type="button" onclick={onClose}>Cancel</button>
    <button type="button" disabled={!built || (upToDate && !built.commandLine)} onclick={insert}>Insert</button>
    <button type="button" class="primary" disabled={!built || (upToDate && !built.ready)} title="Ctrl+Enter" data-testid="form-run"
      onclick={run}>Run</button>
  </footer>
</div>

<style>
  .command-form:focus { outline: none; }
  .command-form { display: flex; flex-direction: column; gap: 8px; min-width: min(420px, 92vw); max-width: min(720px, 92vw); max-height: 80vh; overflow: auto;
    background: var(--surface-overlay, #1e1e1e); color: var(--text-primary, #ddd); border: 1px solid var(--border-color, #444); border-radius: 6px; padding: 12px; font-size: 13px; }
  /* The form scrolls as a whole (max-height + overflow above), so no part of it may shrink to make
     room: a child that is itself a scroll container (.cf-line, overflow-x: auto) has a zero automatic
     minimum height, and in a form taller than 80vh it was squeezed to half a line under the buttons. */
  .command-form > * { flex-shrink: 0; }
  .cf-head { display: flex; justify-content: space-between; align-items: center; }
  .cf-name { font-family: var(--font-mono, monospace); font-weight: 600; font-size: 14px; }
  .cf-module { margin-left: 8px; opacity: 0.6; font-size: 11px; }
  .cf-close { background: none; border: none; color: inherit; font-size: 18px; cursor: pointer; }
  .cf-synopsis { margin: 0; opacity: 0.9; }
  .cf-description { margin: 0; opacity: 0.8; white-space: pre-wrap; }
  .cf-link { background: none; border: none; color: var(--accent, #6af); padding: 0; cursor: pointer; align-self: flex-start; font: inherit; font-size: 12px; }
  .cf-tabs { display: flex; gap: 2px; flex-wrap: wrap; border-bottom: 1px solid var(--border-color, #444); }
  .cf-tabs button { background: none; border: none; border-bottom: 2px solid transparent; color: inherit; padding: 4px 8px; cursor: pointer; opacity: 0.7; }
  .cf-tabs button.active { border-bottom-color: var(--accent, #6af); opacity: 1; }
  .cf-fields { display: flex; flex-direction: column; gap: 10px; }
  .cf-field.missing .cf-label { color: var(--ansi-yellow, #dd8); }
  .cf-label-row { display: flex; gap: 6px; align-items: center; flex-wrap: wrap; }
  .cf-label { font-family: var(--font-mono, monospace); font-weight: 600; }
  .cf-req { color: var(--ansi-red, #f66); margin-left: 2px; }
  .cf-type, .cf-badge { font-size: 11px; opacity: 0.6; }
  .cf-badge { border: 1px solid var(--border-color, #555); border-radius: 3px; padding: 0 4px; }
  .cf-sel { font-size: 11px; margin-left: auto; }
  .cf-expr { background: none; border: 1px solid transparent; border-radius: 3px; color: inherit; opacity: 0.5; cursor: pointer; font-size: 11px; }
  .cf-expr.on { border-color: var(--accent, #6af); opacity: 1; }
  .cf-input { width: 100%; box-sizing: border-box; background: var(--surface-raised, #151515); color: inherit; border: 1px solid var(--border-color, #444); border-radius: 3px; padding: 3px 6px; font: inherit; }
  .mono { font-family: var(--font-mono, monospace); }
  .cf-row { display: flex; gap: 8px; align-items: center; }
  .cf-multi { display: flex; flex-wrap: wrap; gap: 4px 12px; }
  .cf-check { display: inline-flex; gap: 4px; align-items: center; }
  .cf-help { font-size: 12px; opacity: 0.7; margin-top: 2px; white-space: pre-wrap; }
  .cf-aliases { font-size: 11px; opacity: 0.55; }
  .cf-problem, .cf-error { color: var(--ansi-red, #f66); font-size: 12px; }
  .cf-missing { color: var(--ansi-yellow, #dd8); font-size: 12px; }
  .cf-note { opacity: 0.7; font-size: 12px; }
  .cf-line { background: var(--surface-raised, #151515); border-radius: 3px; padding: 6px; font-family: var(--font-mono, monospace); overflow-x: auto; white-space: pre; }
  .cf-examples summary { cursor: pointer; opacity: 0.8; }
  .cf-example { margin: 6px 0; }
  .cf-ex-title { font-size: 12px; opacity: 0.8; }
  .cf-ex-code { display: block; width: 100%; text-align: left; background: var(--surface-raised, #151515); color: inherit; border: 1px solid transparent; border-radius: 3px; padding: 4px 6px; cursor: pointer; white-space: pre-wrap; }
  .cf-ex-code:hover { border-color: var(--accent, #6af); }
  .cf-actions { display: flex; gap: 8px; justify-content: flex-end; }
  .cf-actions button { background: none; border: 1px solid var(--border-color, #555); color: inherit; border-radius: 3px; padding: 3px 12px; cursor: pointer; }
  .cf-actions button.primary { background: var(--accent, #2a6ad0); border-color: transparent; color: var(--text-on-accent); }
  .cf-actions button:disabled { opacity: 0.4; cursor: default; }
</style>
