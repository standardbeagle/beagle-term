<!--
  Settings → Status bar: commands whose output is shown on the status bar (docs/features/status-items.md). Each runs on
  its host's session server — no shell profile, a hard timeout, never two at once — and the item shows the last line it
  printed; an error shows in the warning colour with the error output in the tooltip. Clicking the item runs it again.
  Programs in a terminal can put their own items there too: `beaglectl status set <key> <text>`.
-->
<script lang="ts">
  import { statusCommands } from '$lib/stores/status-commands.svelte';
  import { statusItemsDeps } from '$lib/stores/status-items-wiring';
  import { hostLabelOf } from '$lib/utils/host-name';
  import {
    newStatusCommandId, validateStatusCommand, MIN_INTERVAL_SECONDS, MAX_TIMEOUT_SECONDS,
    type StatusCommandSetting
  } from '$lib/utils/status-items';
  import CollectionEditor from './kit/CollectionEditor.svelte';
  import Field from './kit/Field.svelte';
  import Segmented from './kit/Segmented.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';

  type Mode = 'interval' | 'click';
  interface Draft {
    label: string;
    command: string;
    host: string;
    mode: Mode;
    intervalText: string;
    timeoutText: string;
  }

  const modes: { value: Mode; label: string; description: string }[] = [
    { value: 'interval', label: 'Every…', description: 'Run it again and again, on a timer' },
    { value: 'click', label: 'On click', description: 'Run it only when you click the item' },
  ];

  const commands = $derived(statusCommands.list);

  /** This computer, every connected host, and any host a command already names. */
  const hosts = $derived.by(() => {
    const out = new Map<string, string>([['local', hostLabelOf('local')]]);
    for (const sm of statusItemsDeps.connectedSessionManagers()) {
      const h = statusItemsDeps.hostOf(sm);
      if (h && !out.has(h.key)) out.set(h.key, h.label);
    }
    for (const c of commands) if (!out.has(c.host)) out.set(c.host, `${hostLabelOf(c.host)} (not connected)`);
    return [...out.entries()].map(([value, label]) => ({ value, label }));
  });

  const hostName = (key: string) => hosts.find((h) => h.value === key)?.label ?? key;

  function createDraft(): Draft {
    return { label: '', command: '', host: 'local', mode: 'interval', intervalText: '30', timeoutText: '' };
  }

  function editDraft(c: StatusCommandSetting): Draft {
    return {
      label: c.label, command: c.command, host: c.host, mode: c.intervalSeconds === null ? 'click' : 'interval',
      intervalText: String(c.intervalSeconds ?? 30), timeoutText: c.timeoutSeconds === undefined ? '' : String(c.timeoutSeconds),
    };
  }

  function toSetting(d: Draft, id: string): StatusCommandSetting {
    const timeout = d.timeoutText.trim() === '' ? undefined : Number(d.timeoutText);
    return {
      id, label: d.label.trim(), command: d.command.trim(), host: d.host,
      intervalSeconds: d.mode === 'click' ? null : Number(d.intervalText),
      ...(timeout !== undefined ? { timeoutSeconds: timeout } : {}),
    };
  }

  function validate(d: Draft, ctx: { mode: 'create' | 'edit'; item: StatusCommandSetting | null; submitted: boolean }): Record<string, string> {
    if (!ctx.submitted && !d.command) return {};
    const others = commands.filter((c) => c !== ctx.item);
    const problem = validateStatusCommand(toSetting(d, ctx.item?.id ?? newStatusCommandId(others)), others);
    if (!problem) return {};
    const field = /Label/.test(problem) ? 'label'
      : /command/i.test(problem) ? 'command'
      : /Refresh/.test(problem) ? 'interval'
      : /Timeout/.test(problem) ? 'timeout'
      : /host/.test(problem) ? 'host'
      : 'command';
    return { [field]: problem };
  }

  async function save(d: Draft, mode: 'create' | 'edit', item: StatusCommandSetting | null): Promise<string | null> {
    const next = toSetting(d, item?.id ?? newStatusCommandId(commands));
    const list = mode === 'edit' && item ? commands.map((c) => (c === item ? next : c)) : [...commands, next];
    return statusCommands.save(list) ? null : 'The list is too long to save.';
  }

  /** The bar shows them in this order (each host's daemon takes its place from the list), so the user sets it. */
  async function reorder(from: number, to: number): Promise<string | null> {
    const list = [...commands];
    const [moved] = list.splice(from, 1);
    list.splice(to, 0, moved);
    return statusCommands.save(list) ? null : 'Could not save the new order.';
  }

  async function remove(item: StatusCommandSetting): Promise<string | null> {
    return statusCommands.save(commands.filter((c) => c !== item)) ? null : 'Could not save the list.';
  }
</script>

{#snippet emptyState()}
  No status-bar commands. Add one to keep a value in view — the last line a command prints, refreshed on a timer or
  when you click it. Programs can also put their own items there with <code>beaglectl status set</code>.
{/snippet}

{#snippet commandRow(c: StatusCommandSetting)}
  <div class="name-line">
    <strong>{c.label || c.command}</strong>
    <span class="sk-badge">{hostLabelOf(c.host)}</span>
    <span class="sk-badge">{c.intervalSeconds === null ? 'on click' : `every ${c.intervalSeconds}s`}</span>
  </div>
  <div class="sk-muted mono">{c.command}</div>
{/snippet}

{#snippet commandEditor({ draft: d, errors }: { draft: Draft; errors: Record<string, string>; mode: 'create' | 'edit'; item: StatusCommandSetting | null })}
  <Field label="Command" error={errors.command} hint="One line, run without your shell profile on the host. Its last line of output is shown.">
    {#snippet children({ id, describedBy, invalid })}
      <input {id} class="sk-input mono" bind:value={d.command} autocomplete="off" spellcheck="false"
        placeholder="ai-usage --short" aria-describedby={describedBy} aria-invalid={invalid} />
    {/snippet}
  </Field>
  <div class="editor-grid">
    <Field label="Label" optional error={errors.label} hint="Shown before the output.">
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input" bind:value={d.label} autocomplete="off" placeholder="AI"
          aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
    <Field label="Host" error={errors.host} hint="It runs only while this host is connected.">
      {#snippet children({ id, describedBy, invalid })}
        <select {id} class="sk-input" bind:value={d.host} aria-describedby={describedBy} aria-invalid={invalid}>
          {#each hosts as h (h.value)}
            <option value={h.value}>{h.label}</option>
          {/each}
        </select>
      {/snippet}
    </Field>
  </div>
  <div class="editor-grid">
    <Field label="Runs" group>
      {#snippet children({ describedBy })}
        <Segmented options={modes} value={d.mode} {describedBy} onChange={(v) => (d.mode = v)} />
      {/snippet}
    </Field>
    {#if d.mode === 'interval'}
      <Field label="Every (seconds)" error={errors.interval} hint={`At least ${MIN_INTERVAL_SECONDS}. A run still going when the next is due is skipped.`}>
        {#snippet children({ id, describedBy, invalid })}
          <input {id} class="sk-input" inputmode="numeric" bind:value={d.intervalText}
            aria-describedby={describedBy} aria-invalid={invalid} />
        {/snippet}
      </Field>
    {/if}
    <Field label="Timeout (seconds)" optional error={errors.timeout} hint={`Default 10, at most ${MAX_TIMEOUT_SECONDS}. A run past it is stopped.`}>
      {#snippet children({ id, describedBy, invalid })}
        <input {id} class="sk-input" inputmode="numeric" bind:value={d.timeoutText}
          placeholder="10" aria-describedby={describedBy} aria-invalid={invalid} />
      {/snippet}
    </Field>
  </div>
{/snippet}

<SettingGroup title="Status-bar commands"
  description="Each runs on its host's session server and shows the last line it printed. A failed run shows in the warning colour, with its error output in the tooltip. Click an item to run it again. The bar shows them in this order: drag a command, or use its arrows, to move it.">
  <CollectionEditor
    items={commands}
    getKey={(c) => c.id}
    noun="command"
    itemLabel={(c) => c.label || c.command}
    searchText={(c) => `${c.label} ${c.command} ${hostName(c.host)}`}
    empty={emptyState}
    {createDraft}
    {editDraft}
    {validate}
    {save}
    {remove}
    {reorder}
    removeWarning={() => 'Its item leaves the status bar.'}
    row={commandRow}
    editor={commandEditor}
  />
</SettingGroup>

<style>
  .name-line { display: flex; align-items: center; gap: 6px; flex-wrap: wrap; }
  .mono { font-family: var(--font-mono, monospace); font-size: 0.92em; }
  .editor-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(12rem, 1fr)); gap: 0 18px; }
</style>
