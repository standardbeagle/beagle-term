<!--
  Every contributed preference (`contributePreference`), VS Code style: a search box, settings
  grouped by the section their owner declared, the control chosen by type, a modified marker and a
  reset-to-default button — built from the same rows and controls as the built-in pages, so a
  contributed setting looks and behaves like a built-in one. Nothing here knows any particular
  setting: a widget that contributes one appears here without touching this file.
-->
<script lang="ts">
  import { preferences } from '$lib/stores/preferences.svelte';
  import {
    enumLabel, groupPreferences, listedPreferences, matchesPreferenceQuery, parsePreferenceInput,
    type PreferenceSchema, type PreferenceValue
  } from '$lib/preferences/schema';
  import SettingGroup from './kit/SettingGroup.svelte';
  import SettingRow from './kit/SettingRow.svelte';
  import Segmented from './kit/Segmented.svelte';
  import Switch from './kit/Switch.svelte';

  interface Props {
    /** The search text; bound so the Settings screen can open at a query. */
    query?: string;
  }

  let { query = $bindable('') }: Props = $props();

  /** Segmented buttons for a short enum, a dropdown past this. */
  const SEGMENTED_MAX = 5;

  const all = $derived(listedPreferences(preferences.schemas));
  const groups = $derived(groupPreferences(
    all.filter((s) => matchesPreferenceQuery(s, query, preferences.isModified(s.id)))
  ));
  const modifiedCount = $derived(all.filter((s) => preferences.isModified(s.id)).length);

  /** Text typed into a number/string field that the schema refused, per setting. */
  let invalid = $state<Record<string, string>>({});

  function display(value: PreferenceValue | undefined): string {
    return value === undefined ? '' : String(value);
  }

  function defaultText(s: PreferenceSchema): string {
    if (s.type === 'enum') return enumLabel(s, s.default);
    if (s.type === 'boolean') return s.default ? 'On' : 'Off';
    return s.type === 'string' && s.default === '' ? 'empty' : String(s.default);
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
  <div class="search-line">
    <input
      type="search"
      class="sk-input pref-search"
      placeholder="Search settings"
      aria-label="Search command and widget settings"
      aria-describedby="pref-search-hint"
      bind:value={query}
    />
    {#if modifiedCount > 0}
      <button type="button" class="sk-btn sk-btn-quiet" aria-pressed={query.trim() === '@modified'}
        onclick={() => (query = query.trim() === '@modified' ? '' : '@modified')}>
        Changed ({modifiedCount})
      </button>
    {/if}
  </div>
  <div id="pref-search-hint" class="sk-hint">Type <code>@modified</code> to list only the settings you changed.</div>

  {#if all.length === 0}
    <div class="pref-empty">No command or widget has contributed settings yet.</div>
  {:else if groups.length === 0}
    <div class="pref-empty">
      No settings match “{query}”.
      <button type="button" class="sk-btn sk-btn-quiet" onclick={() => (query = '')}>Clear search</button>
    </div>
  {/if}

  {#each groups as group (group.section)}
    <SettingGroup title={group.section}>
      {#each group.items as s (s.id)}
        {@const value = preferences.get(s.id)}
        <div data-pref-id={s.id}>
          <SettingRow
            label={s.title}
            tag={s.id}
            description={s.description}
            modified={preferences.isModified(s.id)}
            onReset={() => reset(s)}
            defaultText={defaultText(s)}
          >
            {#snippet control({ labelId, describedBy })}
              {#if s.type === 'enum'}
                {#if s.values.length <= SEGMENTED_MAX}
                  <Segmented
                    options={s.values.map((v) => ({ value: v.value, label: v.label ?? v.value, description: v.description }))}
                    value={display(value)}
                    labelledBy={labelId}
                    {describedBy}
                    onChange={(v) => preferences.set(s.id, v)}
                  />
                {:else}
                  <select class="sk-select" aria-labelledby={labelId} aria-describedby={describedBy} value={display(value)}
                    onchange={(e) => preferences.set(s.id, (e.currentTarget as HTMLSelectElement).value)}>
                    {#each s.values as v (v.value)}
                      <option value={v.value}>{v.label ?? v.value}{v.value === s.default ? ' (default)' : ''}</option>
                    {/each}
                  </select>
                {/if}
              {:else if s.type === 'boolean'}
                <Switch checked={value === true} labelledBy={labelId} {describedBy} onChange={(on) => preferences.set(s.id, on)} />
              {:else if s.type === 'number'}
                <input type="number" class="sk-input number" aria-labelledby={labelId} aria-describedby={describedBy}
                  min={s.min} max={s.max} step={s.step ?? (s.integer ? 1 : 'any')}
                  value={display(value)} aria-invalid={invalid[s.id] ? 'true' : undefined}
                  onchange={(e) => commitText(s, (e.currentTarget as HTMLInputElement).value)} />
              {:else}
                <input type="text" class="sk-input" aria-labelledby={labelId} aria-describedby={describedBy} placeholder={s.placeholder}
                  maxlength={s.maxLength} value={display(value)} aria-invalid={invalid[s.id] ? 'true' : undefined}
                  onchange={(e) => commitText(s, (e.currentTarget as HTMLInputElement).value)} />
              {/if}
            {/snippet}
            {#snippet footer()}
              {#if invalid[s.id]}
                <div class="sk-error" role="alert">{invalid[s.id]}</div>
              {:else if s.type === 'enum'}
                {@const current = s.values.find((v) => v.value === value)}
                {#if current?.description}<div class="sk-hint">{current.description}</div>{/if}
              {/if}
            {/snippet}
          </SettingRow>
        </div>
      {/each}
    </SettingGroup>
  {/each}
</div>

<style>
  .prefs { display: flex; flex-direction: column; gap: 6px; }
  .search-line { display: flex; gap: 8px; align-items: center; }
  .search-line :global(.pref-search) { max-width: none; flex: 1; }
  .pref-empty { font-size: 0.85em; color: var(--text-subtle); padding: 12px 0; }
  .prefs :global(.number) { max-width: 8rem; }
</style>
