<!--
  Settings → Add-ons (docs/features/addons.md, "One page"): everything hooked up to BeagleTerm, on every connected host and in
  this window — programs kept running, status-bar commands and items, menu actions, the agents given BeagleTerm's tools,
  MCP servers, plugins. Each host's daemon says what each is, how it is doing and what may be done with it; this lists
  them, switches them, and holds the one form that adds one. `bctl addon` does the same from a terminal, and asks here first.
-->
<script lang="ts">
  import { onMount, tick } from 'svelte';
  import { hooked, LOCAL_HOST, type PlacedItem } from '$lib/stores/hooked.svelte';
  import { statusCommands } from '$lib/stores/status-commands.svelte';
  import { statusItemsStore } from '$lib/stores/status-items.svelte';
  import { acpMcpServers, validateServer } from '$lib/stores/acp-mcp-preferences.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import {
    draftOfProgram, draftOfServer, draftOfStatus, nameFrom, newDraft, programErrors, programRequest, serverOf, statusSettingOf, type AddDraft,
  } from '$lib/utils/addon-drafts';
  import { groupCount, groupOf, kindWords, lineOf, stateWords } from '$lib/utils/hooked-items';
  import { newStatusCommandId, validateStatusCommand } from '$lib/utils/status-items';
  import AddonForm from './AddonForm.svelte';
  import HookedRow from './HookedRow.svelte';
  import CollectionEditor, { type RowActions } from './kit/CollectionEditor.svelte';
  import SettingGroup from './kit/SettingGroup.svelte';

  let list: { startCreate(draft: AddDraft, trigger?: EventTarget | null): void } | undefined = $state();
  let root: HTMLElement | undefined = $state();
  let opened = $state<Record<string, boolean>>({});
  let busy = $state<string | null>(null);
  let problems = $state<Record<string, string | null>>({});
  /** The last look in the plugin folder: under way, or how it ended. */
  let scan = $state<{ busy: boolean; error: string | null; done: boolean }>({ busy: false, error: null, done: false });

  const items = $derived(hooked.items);
  const manyHosts = $derived(hooked.hosts.length > 1);
  /** Where something can be added: this computer and every connected host. */
  const hosts = $derived(hooked.hosts.filter((h) => !h.away).map((h) => ({ value: h.key, label: h.name })));

  async function act(item: PlacedItem, what: () => Promise<string | null>) {
    if (busy) return;
    busy = item.key;
    problems[item.key] = null;
    problems[item.key] = await what();
    busy = null;
  }

  async function rescan() {
    if (scan.busy) return;
    scan = { busy: true, error: null, done: false };
    const error = await hooked.rescanPlugins();
    scan = { busy: false, error, done: !error };
  }

  function editDraft(item: PlacedItem): AddDraft {
    if (item.kind === 'status') {
      const c = statusCommands.list.find((x) => `status:${x.id}` === item.id);
      if (c) return draftOfStatus(c);
    }
    if (item.kind === 'mcp') {
      const s = acpMcpServers.list.find((x) => `mcp:user:${x.name}` === item.id);
      if (s) return draftOfServer(s);
    }
    return draftOfProgram(item.name, item.host ?? LOCAL_HOST, item.edit ?? { command: '', args: [] }, item.about);
  }

  /** Something started by hand becomes an add-on: the same command, and the terminal it runs in now ends once it does. */
  function keep(item: PlacedItem, event?: Event) {
    if (!item.edit) return;
    list?.startCreate(newDraft({
      host: item.host ?? LOCAL_HOST, name: nameFrom(item.edit.command) || nameFrom(item.name),
      command: lineOf([item.edit.command, ...item.edit.args]), takeOver: item.processId ?? undefined,
    }), event?.currentTarget ?? null);
    void tick().then(() => root?.querySelector('[data-sk-editor]')?.scrollIntoView({ block: 'nearest' }));
  }

  function validate(d: AddDraft, ctx: { mode: 'create' | 'edit'; item: PlacedItem | null; submitted: boolean }): Record<string, string> {
    if (!ctx.submitted) return {};
    if (d.kind === 'program') {
      const taken = ctx.mode === 'create' ? items.filter((i) => i.kind === 'program' && i.host === d.host).map((i) => i.name) : [];
      return programErrors(d, taken);
    }
    if (d.kind === 'status') {
      const others = statusCommands.list.filter((c) => `status:${c.id}` !== ctx.item?.id);
      const problem = validateStatusCommand(statusSettingOf(d, newStatusCommandId(others)), others);
      if (!problem) return {};
      return { [/Label/.test(problem) ? 'name' : /Refresh/.test(problem) ? 'interval' : /Timeout/.test(problem) ? 'timeout' : /host/.test(problem) ? 'host' : 'command']: problem };
    }
    const problem = validateServer(serverOf(d), acpMcpServers.list.filter((s) => `mcp:user:${s.name}` !== ctx.item?.id));
    if (!problem) return {};
    return { [/^Name|named|own server/.test(problem) ? 'name' : /command/.test(problem) ? 'command' : /URL/.test(problem) ? 'url' : d.mcp.type === 'stdio' ? 'secrets' : 'header']: problem };
  }

  async function save(d: AddDraft, mode: 'create' | 'edit', item: PlacedItem | null): Promise<string | null> {
    if (d.kind === 'program') return hooked.addProgram(d.host, programRequest(d, mode === 'edit'));
    if (d.kind === 'status') {
      const id = item ? item.id.slice('status:'.length) : newStatusCommandId(statusCommands.list);
      const next = statusSettingOf(d, id);
      const all = item ? statusCommands.list.map((c) => (c.id === id ? next : c)) : [...statusCommands.list, next];
      const refused = statusCommands.save(all);
      if (refused) return refused;
      statusItemsStore.configureAll();
      void hooked.refresh();
      return null;
    }
    const server = serverOf(d);
    const all = item ? acpMcpServers.list.map((s) => (`mcp:user:${s.name}` === item.id ? { ...server, off: s.off } : s)) : [...acpMcpServers.list, server];
    return acpMcpServers.save(all);
  }

  /** A status-bar command's neighbours on its host's bar: the bar shows them in the order of the user's list. */
  function moves(item: PlacedItem) {
    if (item.kind !== 'status') return undefined;
    const all = statusCommands.list;
    const at = all.findIndex((c) => `status:${c.id}` === item.id);
    if (at < 0) return undefined;
    const to = (step: 1 | -1) => {
      for (let i = at + step; i >= 0 && i < all.length; i += step) if (all[i].host === all[at].host) return i;
      return -1;
    };
    const swap = (other: number) => () => {
      const next = [...all];
      [next[at], next[other]] = [next[other], next[at]];
      statusCommands.save(next);
      statusItemsStore.configureAll();
      void hooked.refresh();
    };
    const [left, right] = [to(-1), to(1)];
    return { earlier: left >= 0 ? swap(left) : undefined, later: right >= 0 ? swap(right) : undefined };
  }

  const removeWarning = (item: PlacedItem) =>
    item.kind === 'program' ? 'It is ended now and no longer starts with this host. The program itself stays installed.'
    : item.kind === 'status' ? 'Its item leaves the status bar.'
    : item.kind === 'action' ? 'It leaves the menus and the palette on this host.'
    : 'Agent chats started after this no longer get it.';

  onMount(() => {
    void hooked.refresh().then(async () => {
      // Opened from the status bar's mark: the item it was about, opened and in view.
      const wanted = items.find((i) => i.id.toLowerCase() === settingsDialog.item);
      if (!wanted) return;
      opened[wanted.key] = true;
      await tick();
      const row = root?.querySelector<HTMLElement>(`[data-id="${CSS.escape(wanted.id)}"]`);
      row?.scrollIntoView({ block: 'center' });
      row?.querySelector<HTMLElement>('.disclose')?.focus();
    });
    // The states move on their own (a crash, a restart after its wait, another window's change): current while it is open.
    const timer = setInterval(() => void hooked.refresh(), 5000);
    return () => clearInterval(timer);
  });
</script>

{#snippet empty()}
  Nothing is hooked up yet. Add a program to keep running, a command for the status bar, or an MCP server for your agents.
{/snippet}

{#snippet row(item: PlacedItem, actions: RowActions)}
  <HookedRow {item} {actions} withHost={manyHosts} open={!!opened[item.key]} busy={busy === item.key} problem={problems[item.key] ?? null}
    onToggle={() => (opened[item.key] = !opened[item.key])}
    onSwitch={(on) => void act(item, () => hooked.setOn(item, on))}
    onRestart={() => void act(item, () => hooked.restart(item))}
    onKeep={() => keep(item)}
    onMove={moves(item)} />
{/snippet}

{#snippet form({ draft, errors, mode }: { draft: AddDraft; errors: Record<string, string>; mode: 'create' | 'edit' })}
  <AddonForm {draft} {errors} editing={mode === 'edit'} {hosts} />
{/snippet}

<SettingGroup title={manyHosts ? `On ${hooked.hosts.length} hosts` : `On ${hostLabelOf(LOCAL_HOST)}`}
  description="Programs kept running, status-bar commands, menu actions, your agents' tools and plugins.">
  <div class="addons" data-testid="addons-settings" bind:this={root}>
    {#each hooked.hosts as h (h.key)}
      {#if h.away}
        <p class="note">{h.name} is not connected. Its programs keep running there; this is what was hooked up when it was last seen.</p>
      {:else if h.error}
        <p class="note" role="alert">{manyHosts ? `${h.name}: ` : ''}{h.error}</p>
      {/if}
      {#each h.problems as problem, i (i)}
        <p class="note" data-testid="addon-problem">{manyHosts ? `${h.name}: ` : ''}{problem}{#if h.path} <code>{h.path}</code>{/if}</p>
      {/each}
    {/each}
    <CollectionEditor
      bind:this={list}
      {items}
      getKey={(i) => i.key}
      noun="add-on"
      itemLabel={(i) => i.name}
      searchText={(i) => `${i.name} ${i.about ?? ''} ${i.command ?? ''} ${i.host ? hostLabelOf(i.host, i.label) : ''} ${kindWords(i.kind)} ${stateWords(i)} ${i.shows.join(' ')}`}
      {groupOf}
      groupTitle={(g) => groupCount(g, items)}
      {empty}
      loading={!hooked.loaded}
      createDraft={() => newDraft({ host: hosts[0]?.value ?? LOCAL_HOST })}
      {editDraft}
      {validate}
      {save}
      savedText={(d, mode) => (d.kind === 'program' ? `${d.name.trim()} ${mode === 'edit' ? 'changed' : 'added'} on ${hostLabelOf(d.host)}. ${mode === 'edit' ? 'Restart it to run the new command.' : 'It starts with that host from now on.'}` : null)}
      remove={(i) => hooked.remove(i)}
      {removeWarning}
      removeWord="Remove"
      rowActions
      {row}
      editor={form}
    />
    <div class="rescan">
      <button type="button" class="sk-btn" data-testid="plugins-rescan" disabled={scan.busy} onclick={rescan}>{scan.busy ? 'Rescanning…' : 'Rescan plugins'}</button>
      {#if scan.error}
        <p class="sk-error" role="alert" data-testid="plugins-rescan-error">{scan.error}</p>
      {:else}
        <p class="note" role="status">{scan.done ? `Plugins found: ${items.filter((i) => i.kind === 'plugin').length}` : 'Looks in the plugin folder again.'}</p>
      {/if}
    </div>
  </div>
</SettingGroup>

<style>
  .addons { display: flex; flex-direction: column; gap: 6px; width: 100%; }
  .note { margin: 0; font-size: 0.88em; line-height: 1.45; overflow-wrap: anywhere; }
  .note { color: var(--text-muted); }
  .rescan { display: flex; flex-wrap: wrap; align-items: center; gap: 4px 10px; }
  .rescan p { margin: 0; }
</style>
