<script lang="ts">
  /**
   * What is hooked up to BeagleTerm, on the phone (docs/features/addons.md, "On the phone"): each host's list as its
   * daemon says it, the ones that need the user first, with a switch and Restart. Adding, changing and removing are the
   * computer's; the session server refuses them from here too. Turning one on runs a program as the user, so it takes the
   * device's "Start agents" or "Full terminal" scope, and without it the switches say so instead of failing on a tap.
   */
  import { onMount } from 'svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { groupCount, groupOf, kindBesideHeading, kindWords, nextStep, parseHooked, restartWords, sortHooked, stateWords, toneOf, whenWords, type HookedItem } from '$lib/utils/hooked-items';
  import type { MobileTransport } from '../transport';
  import BottomSheet from './BottomSheet.svelte';

  interface Props {
    transport: MobileTransport;
    /** Remote hosts that are online: how to reach each and its key. This computer is always listed. */
    remote: readonly { via: string; key: string; label?: string | null }[];
    scopes: readonly string[];
    onclose: () => void;
  }

  let { transport, remote, scopes, onclose }: Props = $props();

  interface Row extends HookedItem { uid: string; via: string | null; hostKey: string; hostLabel: string | null }
  let rows = $state.raw<Row[]>([]);
  let errors = $state<string[]>([]);
  let loaded = $state(false);
  let busy = $state<string | null>(null);
  let open = $state<string | null>(null);
  let problem = $state<{ uid: string; text: string } | null>(null);
  let gone = false;
  /** What the user's computer calls itself: from a phone, "this PC" would be the wrong one. */
  let computer = $state<string | null>(null);

  const maySwitch = $derived(scopes.includes('agents') || scopes.includes('terminal'));
  const manyHosts = $derived(remote.length > 0);

  const line = (row: Row): string => [
    `${stateWords(row)}${row.state === 'backoff' && row.retryAt ? ` ${whenWords(row.retryAt)}` : ''}`,
    kindBesideHeading(row),
  ].filter(Boolean).join(' · ');

  async function read(): Promise<void> {
    const places = [{ via: null as string | null, key: 'local', label: null as string | null }, ...remote.map((r) => ({ via: r.via, key: r.key, label: r.label ?? null }))];
    const failed: string[] = [];
    const lists = await Promise.all(places.map(async (p): Promise<Row[]> => {
      const r = await transport.request<{ items?: unknown; host?: unknown }>('addon:hooked', p.via ? { sessionManagerId: p.via } : {});
      if (!r.ok) {
        failed.push(`${hostLabelOf(p.key, p.label)}: ${r.error.message}`);
        return rows.filter((x) => x.via === p.via);
      }
      if (!p.via && typeof r.value.host === 'string') computer = r.value.host.toLowerCase();
      return parseHooked(r.value.items).map((i) => ({ ...i, uid: `${p.via ?? ''}/${i.id}`, via: p.via, hostKey: p.key, hostLabel: p.label }));
    }));
    if (gone) return;
    rows = sortHooked(lists.flat());
    errors = failed;
    loaded = true;
  }

  async function act(row: Row, change: { on: boolean } | { restart: true }) {
    if (busy) return;
    busy = row.uid;
    problem = null;
    const r = await transport.request('addon:switch', { id: row.id, ...change, ...(row.via ? { sessionManagerId: row.via } : {}) });
    if (!r.ok) problem = { uid: row.uid, text: r.error.message };
    await read();
    busy = null;
  }

  onMount(() => {
    void read();
    const timer = setInterval(() => void read(), 5000);
    return () => {
      gone = true;
      clearInterval(timer);
    };
  });
</script>

<BottomSheet title="Add-ons" {onclose} testid="mobile-addons">
  <div class="scroll">
    {#if !manyHosts && computer}<p class="note where">On {computer}</p>{/if}
    {#each errors as e (e)}<p class="note" role="alert">{e}</p>{/each}
    {#if !loaded}
      <p class="note">Loading…</p>
    {:else if !rows.length && !errors.length}
      <p class="note">Nothing is hooked up. Add programs, status-bar commands and agent tools in Settings on your computer.</p>
    {/if}
    {#if loaded && rows.length && !maySwitch}
      <p class="note">To turn these on and off here, allow this phone "Start agents" in Settings → Remote access on your computer.</p>
    {/if}
    <ul>
      {#each rows as row, at (row.uid)}
        {#if at === 0 || groupOf(rows[at - 1]) !== groupOf(row)}<li class="group"><h3>{groupCount(groupOf(row), rows)}</h3></li>{/if}
        <li class="item" data-testid="mobile-addon" data-id={row.id} data-state={row.state}>
          <div class="line">
            <button type="button" class="open" aria-expanded={open === row.uid} onclick={() => (open = open === row.uid ? null : row.uid)}>
              <span class="chevron" class:down={open === row.uid} aria-hidden="true">›</span>
              <span class="name">{row.name}</span>
              <span class="state"><span class="dot {toneOf(row)}" aria-hidden="true"></span>{line(row)}{#if manyHosts}{' · '}{hostLabelOf(row.hostKey, row.hostLabel)}{/if}</span>
            </button>
            {#if row.can.switch && row.on !== null}
              <button type="button" class="switch" role="switch" aria-checked={row.on} aria-label="{row.name} on" disabled={!maySwitch || busy !== null}
                onclick={() => void act(row, { on: !row.on })}><span class="thumb"></span></button>
            {/if}
          </div>
          {#if row.trouble && row.reason}<p class="reason">{row.reason}</p>{/if}
          {#if problem?.uid === row.uid}<p class="problem" role="alert">{problem.text}</p>{/if}
          {#if open === row.uid}
            <dl>
              <dt>What</dt><dd>{row.about ?? kindWords(row.kind)}</dd>
              {#if row.shows.length}<dt>Shows in</dt><dd>{row.shows.join(', ')}</dd>{/if}
              {#if row.reason && !row.trouble}<dt>Note</dt><dd>{row.reason}</dd>{/if}
              {#if row.command}<dt>Command</dt><dd class="mono">{row.command}</dd>{/if}
              {#if row.addedBy}<dt>Added by</dt><dd>{row.addedBy}</dd>{/if}
              {#if row.secrets?.length}<dt>Secrets</dt><dd class="mono">{row.secrets.join(', ')}</dd>{/if}
            </dl>
          {/if}
          {#if row.output && (row.trouble || open === row.uid)}<p class="said">Last output{#if whenWords(row.outputAt)}, {whenWords(row.outputAt)}{/if}</p><pre>{row.output}</pre>{/if}
          {#if nextStep(row, false)}<p class="reason">{nextStep(row, false)}</p>{/if}
          {#if row.can.restart && maySwitch && (row.trouble || open === row.uid)}
            <button type="button" class="restart" disabled={busy !== null} onclick={() => void act(row, { restart: true })}>
              {busy === row.uid ? 'Working…' : restartWords(row)}
            </button>
          {/if}
        </li>
      {/each}
    </ul>
  </div>
</BottomSheet>

<style>
  .scroll { flex: 1; min-height: 0; overflow-y: auto; overscroll-behavior: contain; padding: 0 16px 24px; border-top: 1px solid var(--border); }
  .chevron { width: 12px; height: 24px; line-height: 24px; text-align: center; font-size: 17px; color: var(--text-muted); transition: transform 0.12s; }
  .chevron.down { transform: rotate(90deg); }
  ul { list-style: none; margin: 0; padding: 0; }
  .group h3 { margin: 18px 0 6px; font-size: 15px; font-weight: 650; color: var(--text-muted); }
  /* Under the name, past the chevron. */
  .item > :not(.line) { margin-left: 16px; }
  .item { padding: 6px 0; border-top: 1px solid var(--border); display: flex; flex-direction: column; gap: 6px; }
  .line { display: flex; align-items: center; gap: 12px; }
  .open {
    flex: 1; min-width: 0; min-height: 44px; padding: 4px 0; border: none; background: transparent; color: var(--text-primary); text-align: left;
    display: grid; grid-template-columns: 16px minmax(0, 1fr); align-content: center; row-gap: 2px; font: inherit;
  }
  .name { font-size: 17px; font-weight: 600; overflow-wrap: anywhere; }
  .state { grid-column: 2; font-size: 14px; color: var(--text-muted); overflow-wrap: anywhere; }
  .dot { display: inline-block; width: 8px; height: 8px; margin-right: 6px; border-radius: 50%; border: 1px solid var(--text-muted); }
  .dot.ok { background: var(--state-work); border-color: var(--state-work); }
  .dot.warn { background: var(--state-needs); border-color: var(--state-needs); }
  .dot.bad { background: var(--state-fail); border-color: var(--state-fail); }
  .switch {
    position: relative; flex: none; width: 52px; height: 44px; border: none; background: transparent; padding: 0;
  }
  .switch::before {
    content: ''; position: absolute; left: 1px; right: 1px; top: 7px; height: 30px; border-radius: 15px; border: 1px solid var(--border);
    background: var(--surface-overlay); box-sizing: border-box;
  }
  .thumb { position: absolute; top: 11px; left: 5px; width: 22px; height: 22px; border-radius: 50%; background: var(--text-muted); transition: transform 0.12s; }
  .switch[aria-checked='true']::before { background: var(--accent); border-color: var(--accent); }
  .switch[aria-checked='true'] .thumb { transform: translateX(20px); background: var(--text-on-accent); }
  .switch:disabled { opacity: 0.5; }
  .reason, .note, .problem { margin: 0; font-size: 15px; line-height: 1.4; overflow-wrap: anywhere; }
  .note { padding: 10px 0; color: var(--text-muted); }
  .said { margin: 0; font-size: 14px; color: var(--text-muted); }
  .note.where { padding-bottom: 0; }
  .problem { color: var(--tx-error, var(--intent-error)); }
  dl { margin: 0; display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 4px 12px; font-size: 14px; }
  dt { color: var(--text-muted); }
  dd { margin: 0; overflow-wrap: anywhere; }
  .mono, pre { font-family: var(--font-mono, monospace); font-size: 13px; }
  pre { margin: 0; padding: 8px; max-height: 160px; overflow: auto; white-space: pre-wrap; overflow-wrap: anywhere; border: 1px solid var(--border); border-radius: 8px; background: var(--surface-raised); }
  .restart { align-self: flex-start; min-height: 44px; padding: 0 16px; border-radius: 10px; border: 1px solid var(--border); background: var(--surface-overlay); color: var(--text-primary); font: inherit; font-size: 16px; }
  @media (prefers-reduced-motion: reduce) { .thumb { transition: none; } }
</style>
