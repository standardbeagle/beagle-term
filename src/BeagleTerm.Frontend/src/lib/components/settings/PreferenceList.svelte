<!--
  Every contributed preference (`contributePreference`), VS Code style: a search box, settings
  grouped by the section their owner declared, the control chosen by type, a modified marker and a
  reset-to-default button. Nothing here knows any particular setting — a widget that contributes
  one appears here without touching this file.
-->
<script lang="ts">
  import { preferences } from '$lib/stores/preferences.svelte';
  import {
    enumLabel, groupPreferences, listedPreferences, matchesPreferenceQuery, parsePreferenceInput,
    type PreferenceSchema, type PreferenceValue
  } from '$lib/preferences/schema';

  interface Props {
    /** The search text; bound so the Settings screen can open at a query. */
    query?: string;
  }

  let { query = $bindable('') }: Props = $props();

  /** Segmented buttons for a short enum, a dropdown past this. */
  const SEGMENTED_MAX = 5;

  const groups = $derived(groupPreferences(
    listedPreferences(preferences.schemas).filter((s) => matchesPreferenceQuery(s, query, preferences.isModified(s.id)))
  ));

  /** Text typed into a number/string field that the schema refused, per setting. */
  let invalid = $state<Record<string, string>>({});

  function display(value: PreferenceValue | undefined): string {
    return value === undefined ? '' : String(value);
  }

  function defaultText(s: PreferenceSchema): string {
    if (s.type === 'enum') return enumLabel(s, s.default);
    if (s.type === 'boolean') return s.default ? 'on' : 'off';
    return s.type === 'string' && s.default === '' ? '(empty)' : String(s.default);
  }

  function commitText(s: PreferenceSchema, text: string) {
    const parsed = parsePreferenceInput(s, text);
    if (parsed === undefined) {
      invalid = { ...invalid, [s.id]: s.type === 'number' ? numberHint(s) : 'Too long.' };
      return;
    }
    const { [s.id]: _, ...rest } = invalid;
    invalid = rest;
    preferences.set(s.id, parsed);
  }

  function numberHint(s: PreferenceSchema): string {
    if (s.type !== 'number') return '';
    const kind = s.integer ? 'a whole number' : 'a number';
    if (s.min !== undefined && s.max !== undefined) return `Enter ${kind} from ${s.min} to ${s.max}.`;
    if (s.min !== undefined) return `Enter ${kind} of at least ${s.min}.`;
    if (s.max !== undefined) return `Enter ${kind} of at most ${s.max}.`;
    return `Enter ${kind}.`;
  }

  function reset(s: PreferenceSchema) {
    const { [s.id]: _, ...rest } = invalid;
    invalid = rest;
    preferences.reset(s.id);
  }
</script>

<div class="prefs">
  <input
    type="search"
    class="pref-search"
    placeholder="Search settings (@modified for changed ones)"
    aria-label="Search command and widget settings"
    bind:value={query}
  />

  {#if listedPreferences(preferences.schemas).length === 0}
    <div class="pref-empty">No command or widget has contributed settings yet.</div>
  {:else if groups.length === 0}
    <div class="pref-empty">No settings match “{query}”.</div>
  {/if}

  {#each groups as group (group.section)}
    <section class="pref-group" aria-label={group.section}>
      <h3 class="pref-section">{group.section}</h3>
      {#each group.items as s (s.id)}
        {@const value = preferences.get(s.id)}
        {@const modified = preferences.isModified(s.id)}
        <div class="pref" class:modified data-pref-id={s.id}>
          <div class="pref-head">
            <span class="pref-title">{s.title}</span>
            <code class="pref-id">{s.id}</code>
            {#if modified}
              <span class="pref-modified" title="Changed from the default">modified</span>
              <button type="button" class="pref-reset" onclick={() => reset(s)}
                title="Reset to default ({defaultText(s)})" aria-label="Reset {s.title} to default">↺</button>
            {/if}
          </div>
          {#if s.type !== 'boolean'}<div class="pref-desc">{s.description}</div>{/if}

          {#if s.type === 'enum'}
            {#if s.values.length <= SEGMENTED_MAX}
              <div class="segmented" role="radiogroup" aria-label={s.title}>
                {#each s.values as v (v.value)}
                  <button type="button" role="radio" aria-checked={value === v.value} class:selected={value === v.value}
                    title={v.description} onclick={() => preferences.set(s.id, v.value)}>{v.label ?? v.value}</button>
                {/each}
              </div>
            {:else}
              <select class="pref-input" aria-label={s.title} value={display(value)}
                onchange={(e) => preferences.set(s.id, (e.currentTarget as HTMLSelectElement).value)}>
                {#each s.values as v (v.value)}
                  <option value={v.value}>{v.label ?? v.value}{v.value === s.default ? ' (default)' : ''}</option>
                {/each}
              </select>
            {/if}
            {@const current = s.values.find((v) => v.value === value)}
            {#if current?.description}<div class="pref-value-desc">{current.description}</div>{/if}
          {:else if s.type === 'boolean'}
            <label class="pref-check">
              <input type="checkbox" checked={value === true}
                onchange={(e) => preferences.set(s.id, (e.currentTarget as HTMLInputElement).checked)} />
              <span>{s.description}</span>
            </label>
          {:else if s.type === 'number'}
            <input type="number" class="pref-input pref-number" aria-label={s.title}
              min={s.min} max={s.max} step={s.step ?? (s.integer ? 1 : 'any')}
              value={display(value)} aria-invalid={invalid[s.id] ? 'true' : undefined}
              onchange={(e) => commitText(s, (e.currentTarget as HTMLInputElement).value)} />
          {:else}
            <input type="text" class="pref-input" aria-label={s.title} placeholder={s.placeholder}
              maxlength={s.maxLength} value={display(value)} aria-invalid={invalid[s.id] ? 'true' : undefined}
              onchange={(e) => commitText(s, (e.currentTarget as HTMLInputElement).value)} />
          {/if}
          {#if invalid[s.id]}<div class="pref-error" role="alert">{invalid[s.id]}</div>{/if}
        </div>
      {/each}
    </section>
  {/each}
</div>

<style>
  .prefs {
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .pref-search {
    width: 100%;
    box-sizing: border-box;
    padding: 7px 10px;
    margin-bottom: 12px;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 5px;
    color: var(--text-primary);
    font-size: 0.9em;
  }

  .pref-search:focus {
    outline: none;
    border-color: var(--accent);
  }

  .pref-empty {
    font-size: 0.85em;
    color: var(--text-subtle);
  }

  .pref-section {
    margin: 8px 0 6px;
    font-size: 0.8em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-subtle);
  }

  /* The left rule is VS Code's modified marker: present on every row so changing a value does
     not shift the layout, coloured only when the value differs from the default. */
  .pref {
    padding: 8px 0 14px 12px;
    margin-bottom: 8px;
    border-left: 2px solid transparent;
  }

  .pref.modified {
    border-left-color: var(--accent);
  }

  .pref-head {
    display: flex;
    align-items: baseline;
    flex-wrap: wrap;
    gap: 8px;
    margin-bottom: 4px;
  }

  .pref-title {
    font-size: 0.95em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .pref-id {
    font-family: var(--font-mono, monospace);
    font-size: 0.75em;
    color: var(--text-subtle);
  }

  .pref-modified {
    font-size: 0.72em;
    color: var(--accent);
  }

  .pref-reset {
    background: transparent;
    border: 1px solid transparent;
    border-radius: 4px;
    color: var(--text-muted);
    cursor: pointer;
    padding: 0 5px;
    line-height: 1.4;
  }

  .pref-reset:hover {
    border-color: var(--border);
    color: var(--text-primary);
  }

  .pref-desc,
  .pref-value-desc {
    font-size: 0.85em;
    color: var(--text-subtle);
    line-height: 1.4;
    margin-bottom: 8px;
  }

  .pref-value-desc {
    margin: 6px 0 0;
  }

  .pref-input {
    background-color: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: var(--border-radius);
    padding: 6px 8px;
    font-size: 0.95em;
    min-width: 16rem;
  }

  .pref-number {
    min-width: 8rem;
  }

  .pref-input[aria-invalid='true'] {
    border-color: var(--intent-error);
  }

  .pref-error {
    margin-top: 4px;
    font-size: 0.8em;
    color: var(--intent-error);
  }

  .pref-check {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    font-size: 0.85em;
    color: var(--text-subtle);
    cursor: pointer;
  }

  .pref-check input {
    accent-color: var(--accent);
    margin-top: 2px;
  }

  .segmented {
    display: inline-flex;
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
  }

  .segmented button {
    padding: 6px 16px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-size: 0.9em;
    cursor: pointer;
  }

  .segmented button + button {
    border-left: 1px solid var(--border);
  }

  .segmented button:hover {
    background-color: var(--bg-hover);
  }

  .segmented button.selected {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }
</style>
