<!--
  Settings → Object styles: how a result of objects is drawn. The default view, the user's Strata stylesheet
  with its diagnostics (line:column, from the same parser the daemon renders with), and a view per type. The
  stylesheet applies as it is typed: every styled result re-draws with the new text (the hot reload).
-->
<script lang="ts">
  import { onDestroy } from 'svelte';
  import {
    defaultObjectView, objectStylesheet, objectTypeViews, MAX_STYLESHEET_CHARS, type ObjectView
  } from '$lib/stores/object-preferences.svelte';
  import { OBJECT_VIEWS, checkStylesheet, parseTypeViews, serializeTypeViews, type StyleDiagnostic } from '../object-grid/styled-view';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';

  const EXAMPLE = `/* One element per object, named by its type; its properties are attributes. */
Process[CPU > 100]               { color: red; font-weight: bold; }
ServiceController[Status="Stopped"] { color: brightblack; }
ServiceController[Status="Running"] Cell.Status { color: green; }
FileInfo[Length > 1000000] Cell.Length { color: yellow; }
Cell:first-child                 { font-weight: bold; }
`;

  let text = $state(objectStylesheet.value);
  let diagnostics = $state<StyleDiagnostic[]>([]);
  let checkFailed = $state(false);
  let editor: HTMLTextAreaElement | undefined = $state();
  let saveTimer: ReturnType<typeof setTimeout> | undefined;
  let checkController: AbortController | null = null;

  async function check(css: string) {
    checkController?.abort();
    const controller = new AbortController();
    checkController = controller;
    const result = await checkStylesheet(css, controller.signal);
    if (controller.signal.aborted) return;
    checkFailed = result === null;
    diagnostics = result ?? [];
  }

  void check(text);

  function onInput(next: string) {
    text = next;
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => {
      objectStylesheet.set(text);
      void check(text);
    }, 300);
  }

  onDestroy(() => {
    clearTimeout(saveTimer);
    if (text !== objectStylesheet.value) objectStylesheet.set(text);
    checkController?.abort();
  });

  /** Moves the caret to a diagnostic's line and column. */
  function reveal(d: StyleDiagnostic) {
    if (!editor) return;
    const lines = text.split('\n');
    let offset = 0;
    for (let i = 0; i < Math.min(d.line - 1, lines.length); i++) offset += lines[i].length + 1;
    offset += Math.max(0, d.column - 1);
    editor.focus();
    editor.setSelectionRange(offset, offset + Math.max(0, d.length ?? 0));
  }

  const typeViews = $derived(parseTypeViews(objectTypeViews.value));
  const typeEntries = $derived(Object.entries(typeViews));
  let newType = $state('');
  let newView = $state<ObjectView>('styled');

  function setTypeView(typeName: string, view: ObjectView | null) {
    const next = { ...typeViews };
    if (view) next[typeName] = view;
    else delete next[typeName];
    objectTypeViews.set(serializeTypeViews(next));
  }

  function addType() {
    const name = newType.trim();
    if (!name) return;
    setTypeView(name, newView);
    newType = '';
  }

  const errors = $derived(diagnostics.filter(d => d.severity === 'error').length);
</script>

<SettingGroup title="Results" description="How a result of objects is drawn. Each result also has a Grid / Styled / Text switch of its own.">
  <SettingRow label="Show results as" modified={defaultObjectView.modified} onReset={() => defaultObjectView.reset()} defaultText="Grid">
    {#snippet control(ids)}
      <Segmented options={OBJECT_VIEWS.map(v => ({ value: v.value, label: v.label, description: v.title }))}
        value={defaultObjectView.value} onChange={(v) => defaultObjectView.set(v)}
        labelledBy={ids.labelId} describedBy={ids.describedBy} />
    {/snippet}
  </SettingRow>
</SettingGroup>

<SettingGroup title="Stylesheet">
  {#snippet description()}
    Strata CSS. Each object is an element named by its type (<code>Process</code>, <code>FileInfo</code>,
    <code>ServiceController</code>) with its properties as attributes (<code>[CPU &gt; 100]</code>,
    <code>[Status="Stopped"]</code>); each shown column is a <code>Cell</code> with the column as its class
    (<code>Cell.Status</code>). Colors by ANSI name follow the theme. Changes apply to styled results as you type.
  {/snippet}
  {#snippet actions()}
    {#if !text.trim()}
      <button type="button" class="sk-btn" onclick={() => onInput(EXAMPLE)}>Insert an example</button>
    {/if}
  {/snippet}
  <div class="sheet">
    <textarea
      bind:this={editor}
      class="sheet-editor"
      aria-label="Object stylesheet"
      spellcheck="false"
      maxlength={MAX_STYLESHEET_CHARS}
      value={text}
      oninput={(e) => onInput((e.currentTarget as HTMLTextAreaElement).value)}
      placeholder={'Process[CPU > 100] { color: red; }'}
      data-testid="stylesheet-editor"
    ></textarea>
    <div class="sheet-status" data-testid="stylesheet-status" aria-live="polite">
      {#if checkFailed}
        Could not check the stylesheet.
      {:else if diagnostics.length === 0}
        {text.trim() ? 'No problems.' : 'Empty: styled results use the terminal\'s colors.'}
      {:else}
        {errors} error{errors === 1 ? '' : 's'}, {diagnostics.length - errors} warning{diagnostics.length - errors === 1 ? '' : 's'} — the rest applies.
      {/if}
    </div>
    {#if diagnostics.length > 0}
      <ul class="diagnostics" data-testid="stylesheet-diagnostics">
        {#each diagnostics.slice(0, 50) as d, i (i)}
          <li class={d.severity}>
            <button type="button" onclick={() => reveal(d)}>
              <span class="where">{d.line}:{d.column}</span>
              <span class="msg">{d.message}{#if d.recovery}{' '}— {d.recovery}{/if}</span>
            </button>
          </li>
        {/each}
      </ul>
    {/if}
  </div>
</SettingGroup>

<SettingGroup title="View per type" description="Open results of these types in their own view. The type name is the full .NET name shown in a grid row's details, e.g. System.ServiceProcess.ServiceController.">
  {#each typeEntries as [typeName, view] (typeName)}
    <SettingRow label={typeName}>
      {#snippet control(ids)}
        <div class="type-row">
          <Segmented options={OBJECT_VIEWS.map(v => ({ value: v.value, label: v.label }))} value={view}
            onChange={(v) => setTypeView(typeName, v)} labelledBy={ids.labelId} />
          <button type="button" class="sk-btn" aria-label={`Remove ${typeName}`} onclick={() => setTypeView(typeName, null)}>Remove</button>
        </div>
      {/snippet}
    </SettingRow>
  {/each}
  <div class="add-type">
    <input class="sk-input" placeholder="Type name" aria-label="Type name" bind:value={newType}
      onkeydown={(e) => { if (e.key === 'Enter') addType(); }} data-testid="type-view-name" />
    <select class="sk-select" aria-label="View" bind:value={newView}>
      {#each OBJECT_VIEWS as v (v.value)}<option value={v.value}>{v.label}</option>{/each}
    </select>
    <button type="button" class="sk-btn" onclick={addType} disabled={!newType.trim()}>Add</button>
  </div>
</SettingGroup>

<style>
  .sheet { display: flex; flex-direction: column; gap: 6px; }
  .sheet-editor {
    min-height: 180px; resize: vertical; font-family: var(--font-mono, monospace); font-size: calc(12 * var(--px));
    background: var(--surface-raised, #1b1b1b); color: var(--text-primary, #ddd);
    border: 1px solid var(--border-color, #444); border-radius: 4px; padding: 6px; tab-size: 2;
  }
  .sheet-status { font-size: calc(12 * var(--px)); opacity: 0.8; }
  .diagnostics { list-style: none; margin: 0; padding: 0; font-size: calc(12 * var(--px)); max-height: 160px; overflow: auto; }
  .diagnostics button { background: none; border: none; color: inherit; text-align: left; cursor: pointer; padding: 1px 0; font: inherit; display: flex; gap: 8px; }
  .diagnostics .error .where { color: var(--ansi-red, #f44); }
  .diagnostics .warning .where { color: var(--ansi-yellow, #dd8); }
  .where { font-family: var(--font-mono, monospace); min-width: 4em; }
  .type-row, .add-type { display: flex; gap: 8px; align-items: center; }
  .add-type { padding: 6px 0; }
</style>
