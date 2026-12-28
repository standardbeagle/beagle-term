<!--
  The short form that adds or changes something hooked up to BeagleTerm (Settings → Add-ons): a program kept running, a
  status-bar command, or an MCP server for agent chats. For a program, "Browse programs" lists what the chosen host has.
-->
<script lang="ts">
  import { hooked } from '$lib/stores/hooked.svelte';
  import { draftOfOffer, seemsToHoldSecret, type AddDraft, type AddKind } from '$lib/utils/addon-drafts';
  import type { AddonOffer } from '$lib/utils/hooked-items';
  import Field from './kit/Field.svelte';
  import Segmented from './kit/Segmented.svelte';
  import McpServerFields from './McpServerFields.svelte';
  import StatusCommandFields from './StatusCommandFields.svelte';

  interface Props {
    draft: AddDraft;
    errors: Record<string, string>;
    editing: boolean;
    hosts: { value: string; label: string }[];
  }

  let { draft: d, errors, editing, hosts }: Props = $props();

  const kinds: { value: AddKind; label: string; description: string }[] = [
    { value: 'program', label: 'Program', description: 'Starts with BeagleTerm and is kept running' },
    { value: 'status', label: 'Status-bar command', description: 'Its last line of output is shown on the status bar' },
    { value: 'mcp', label: 'MCP server', description: 'Tools given to every agent chat you start' },
  ];
  const hostName = $derived(hosts.find((h) => h.value === d.host)?.label ?? 'this host');
  const WHAT: Record<AddKind, string> = $derived({
    program: `Runs as you on ${hostName}: starts with BeagleTerm's session server there, and again after a crash.`,
    status: `Runs on ${hostName} while it is connected, without your shell profile. The last line it prints is shown.`,
    mcp: 'Given to every /acp agent chat you start, besides BeagleTerm\'s own tools.',
  });

  let browsing = $state(false);
  let found = $state<{ host: string; offers: AddonOffer[]; secrets: string[]; error: string | null } | null>(null);
  let find = $state('');
  const shown = $derived.by(() => {
    const q = find.trim().toLowerCase();
    return (found?.offers ?? []).filter((o) => !q || `${o.name} ${o.about ?? ''}`.toLowerCase().includes(q));
  });

  const sections = $derived(([
    ['Made for BeagleTerm', shown.filter((o) => o.installed && o.source !== 'program')],
    [`Programs on ${hostName}`, shown.filter((o) => o.installed && o.source === 'program')],
  ] as [string, AddonOffer[]][]).filter(([, offers]) => offers.length));

  async function look() {
    const host = d.host;
    const answer = await hooked.offers(host);
    if (host === d.host) found = { host, ...answer };
  }
  function browse() {
    browsing = !browsing;
    if (browsing) void look();
  }
  $effect(() => {
    if (browsing && found && found.host !== d.host) void look();
  });

  /** Made for BeagleTerm and not here: named under the list, never among what can be chosen. */
  const absent = $derived((found?.offers ?? []).filter((o) => !o.installed));

  function choose(offer: AddonOffer) {
    const next = draftOfOffer(offer, d.host);
    d.name = next.name;
    d.command = next.command;
    d.about = next.about;
    browsing = false;
  }
</script>

{#if d.takeOver}
  <p class="sk-hint takeover">The terminal this runs in now ends once the add-on runs, so there is never a second copy.</p>
{:else if !editing}
  <Field label="What to add" group hint={WHAT[d.kind]}>
    {#snippet children({ describedBy })}
      <div class="kinds"><Segmented options={kinds} value={d.kind} {describedBy} onChange={(v) => (d.kind = v)} /></div>
    {/snippet}
  </Field>
{/if}

{#if d.kind !== 'mcp' && hosts.length > 1}
  <Field label="Host" error={errors.host}>
    {#snippet children({ id, describedBy, invalid })}
      <select {id} class="sk-input" bind:value={d.host} disabled={editing && d.kind === 'program'} aria-describedby={describedBy} aria-invalid={invalid}>
        {#each hosts as h (h.value)}<option value={h.value}>{h.label}</option>{/each}
      </select>
    {/snippet}
  </Field>
{/if}

<Field label={d.kind === 'status' ? 'Label' : 'Name'} optional={d.kind === 'status'} error={errors.name}
  hint={d.kind === 'status' ? 'Shown before the output.' : d.kind === 'mcp' ? 'How the agent knows the server.' : undefined}>
  {#snippet children({ id, describedBy, invalid })}
    <input {id} class="sk-input" bind:value={d.name} autocomplete="off" spellcheck="false" disabled={editing && d.kind === 'program'}
      placeholder={d.kind === 'status' ? 'Disk' : d.kind === 'mcp' ? 'github' : 'ai-usage'} aria-describedby={describedBy} aria-invalid={invalid} />
  {/snippet}
</Field>

{#if d.kind !== 'mcp'}
  <Field label="Command" error={errors.command}
    warning={d.kind === 'program' && seemsToHoldSecret(d.command) ? 'This looks like it holds a key. Store it in Settings → Secrets and name it below instead.' : null}
    hint={d.kind === 'program' ? 'The program and its arguments. Quote an argument that has spaces.' : undefined}>
    {#snippet children({ id, describedBy, invalid })}
      <input {id} class="sk-input mono wide" bind:value={d.command} autocomplete="off" spellcheck="false"
        placeholder={d.kind === 'program' ? 'ai-usage --status' : 'df -h / | tail -1'} aria-describedby={describedBy} aria-invalid={invalid} />
    {/snippet}
  </Field>
{/if}

{#if d.kind === 'program' && !editing && !d.takeOver}
  <div class="browse">
    <button type="button" class="sk-btn" aria-expanded={browsing} onclick={browse}>{browsing ? 'Hide programs' : 'Browse programs'}</button>
    {#if browsing}
      <div class="found" data-testid="addon-offers">
        {#if !found || found.host !== d.host}
          <p class="sk-hint">Looking on {hostName}…</p>
        {:else if found.error}
          <p class="sk-error" role="alert">{found.error}</p>
        {:else}
          {#if found.offers.length > 8}
            <input type="search" class="sk-input" bind:value={find} placeholder="Filter programs" aria-label="Filter programs" />
          {/if}
          {#each sections as [title, offers] (title)}
            <h5>{title}</h5>
            <ul aria-label={title}>
              {#each offers as o (o.name)}
                <li>
                  <button type="button" class="offer" onclick={() => choose(o)} data-name={o.name}>
                    <span class="offer-name">{o.name}</span>
                    <span class="sk-hint">{o.about ?? o.path ?? ''}</span>
                  </button>
                </li>
              {/each}
            </ul>
          {:else}
            <p class="sk-hint none">No program matches. Type its path above.</p>
          {/each}
        {/if}
      </div>
      {#each absent as o (o.name)}
        <p class="sk-hint absent" data-absent={o.name}><strong>{o.name}</strong> is not installed on {hostName}. {o.about ?? ''}{o.about ? '.' : ''}{#if o.get}{' '}Get it from {o.get}.{/if}</p>
      {/each}
    {/if}
  </div>
{/if}

{#if d.kind === 'program'}
  <Field label="What it does" optional>
    {#snippet children({ id, describedBy })}
      <input {id} class="sk-input wide" bind:value={d.about} maxlength="200" autocomplete="off" aria-describedby={describedBy} />
    {/snippet}
  </Field>
  <Field label="Secrets" optional error={errors.secrets}
    hint={found?.secrets.length ? `This host holds: ${found.secrets.join(', ')}` : 'Names from Settings → Secrets, set as environment variables. Never type a key here.'}>
    {#snippet children({ id, describedBy, invalid })}
      <input {id} class="sk-input mono" bind:value={d.secretsText} autocomplete="off" spellcheck="false" placeholder="OPENAI_API_KEY"
        aria-describedby={describedBy} aria-invalid={invalid} />
    {/snippet}
  </Field>
{:else if d.kind === 'status'}
  <StatusCommandFields draft={d.status} {errors} />
{:else}
  <McpServerFields draft={d.mcp} {errors} />
{/if}

<style>
  .mono { font-family: var(--font-mono, monospace); font-size: 0.92em; }
  .wide { max-width: 100%; }
  .browse { margin-bottom: 14px; }
  .takeover { margin: 0 0 14px; }
  .found { margin-top: 6px; padding: 8px; border: 1px solid var(--border); border-radius: 6px; background: var(--surface-raised); }
  .found { max-height: 13rem; overflow-y: auto; }
  .found h5 { margin: 8px 8px 2px; font-size: 0.82em; font-weight: 600; color: var(--text-muted); }
  .found ul { list-style: none; margin: 0; padding: 0; }
  .offer {
    display: flex; flex-direction: column; gap: 1px; width: 100%; padding: 6px 8px; border: none; border-radius: 4px; background: transparent;
    color: var(--text-primary); font: inherit; text-align: left; cursor: pointer; overflow-wrap: anywhere;
  }
  .offer:hover:not(:disabled) { background: var(--bg-hover); }
  .offer:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
  .absent { margin: 6px 0 0; }
  .kinds { display: inline-flex; align-self: flex-start; max-width: 100%; }
  .offer-name { font-weight: 600; font-size: 0.92em; }
  .none { padding: 6px 8px; }
</style>
