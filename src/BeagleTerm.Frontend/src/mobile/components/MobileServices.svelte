<script lang="ts">
  /**
   * The services of every host the phone can reach, as the window's dock shows them (docs/features/services.md): one quiet
   * line under the terminals, `Background · 14 running`, that opens their list. No ring, motion or clock. Starting or
   * stopping one takes the device's "Start agents" or "Full terminal" scope; without it the list says so.
   */
  import { onMount, untrack } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { inTrouble, lastStartWords, parseServices, recycleWords, serviceActions, serviceId, servicesLine, serviceWords, sortServices, type ServiceRow } from '$lib/utils/services';
  import type { MobileTransport } from '../transport';
  import BottomSheet from './BottomSheet.svelte';

  interface Host { via: string | null; key: string; label?: string | null }
  interface Props {
    transport: MobileTransport;
    /** Remote hosts that are online. This computer is always asked. */
    remote: readonly Host[];
    scopes: readonly string[];
  }

  let { transport, remote, scopes }: Props = $props();

  interface Row extends ServiceRow { uid: string; host: Host }
  type Action = 'start' | 'restart' | 'stop';
  const LABEL: Record<Action, string> = { start: 'Start', restart: 'Restart', stop: 'Stop' };
  const POLL_MS = 15_000;
  const COMPUTER: Host = { via: null, key: 'local' };

  /** Each host's last answer: a slow one holds up no other. */
  let byHost = $state.raw<Record<string, Row[]>>({});
  let open = $state(false);
  let busy = $state<string | null>(null);
  let refused = $state<{ uid: string; text: string } | null>(null);
  let gone = false;
  /** The read under way at each host, and whether something changed there meanwhile. */
  const reading = new Map<string, { done: Promise<void>; again: boolean }>();

  const rows = $derived(sortServices([COMPUTER, ...remote].flatMap((h) => byHost[h.via ?? ''] ?? [])));
  const mayAct = $derived(scopes.includes('agents') || scopes.includes('terminal'));
  /** A terminal is ended on the computer: a phone has no way to. */
  const actionsOf = (r: Row) => (r.declared ? serviceActions(r) : []);
  const facts = (r: Row): string => [lastStartWords(r), recycleWords(r), remote.length ? (r.host.via ? hostLabelOf(r.host.key, r.host.label) : 'Your computer') : null,
    r.outside ? 'run by its own supervisor' : null].filter(Boolean).join(' · ');
  const to = (host: Host) => (host.via ? { sessionManagerId: host.via } : {});

  /** Reads one host again; a call during its read makes one more. */
  function readHost(host: Host): Promise<void> {
    const key = host.via ?? '';
    const now = reading.get(key);
    if (now) {
      now.again = true;
      return now.done;
    }
    const mine = { done: Promise.resolve(), again: false };
    reading.set(key, mine);
    mine.done = (async () => {
      do {
        mine.again = false;
        const r = await transport.request<{ services?: unknown }>('service:list', to(host));
        // Could not ask is not "has none"; a computer from before services has never answered.
        if (r.ok && !gone) byHost = { ...byHost, [key]: parseServices(r.value.services).map((s) => ({ ...s, uid: `${key}/${serviceId(s)}`, host })) };
      } while (mine.again && !gone);
    })().finally(() => reading.delete(key));
    return mine.done;
  }

  const read = () => { for (const host of [COMPUTER, ...remote]) void readHost(host); };

  async function act(row: Row, action: Action): Promise<void> {
    if (busy) return;
    busy = row.uid;
    refused = null;
    const r = await transport.request(`service:${action}`, { name: row.name, ...to(row.host) });
    if (!r.ok) refused = { uid: row.uid, text: r.error.message };
    await readHost(row.host);
    busy = null;
  }

  onMount(() => {
    const timer = setInterval(() => { if (document.visibilityState !== 'hidden') read(); }, POLL_MS);
    return () => {
      gone = true;
      clearInterval(timer);
    };
  });
  // Asked at once, and again when a host comes or goes.
  const hosts = $derived(remote.map((h) => h.via).join(' '));
  $effect(() => { void hosts; untrack(read); });
</script>

{#if rows.length}
  <button type="button" class="line" data-testid="mobile-services-line" aria-haspopup="dialog" onclick={() => { open = true; read(); }}>{servicesLine(rows)}</button>
{/if}

{#if open}
  <!-- Out of the page it is on: a pull on the sheet must not refresh that. -->
  <div use:portal>
  <BottomSheet title="Background" onclose={() => (open = false)} testid="mobile-services">
    <div class="scroll">
      {#if !mayAct}
        <p class="note">To start and stop these here, allow this phone "Start agents" in Settings → Remote access on your computer.</p>
      {/if}
      <ul>
        {#each rows as row (row.uid)}
          <li data-testid="mobile-service" data-name={row.name} data-state={row.state}>
            <span class="name">{row.name}</span>
            <span class="state" class:trouble={inTrouble(row)}>{serviceWords(row)}</span>
            {#if facts(row)}<span class="state">{facts(row)}</span>{/if}
            {#if inTrouble(row) && row.lastError}<span class="state">{row.lastError}</span>{/if}
            {#if refused?.uid === row.uid}<span class="state trouble" role="alert">{refused.text}</span>{/if}
            {#if mayAct && actionsOf(row).length}
              <span class="acts">
                {#each actionsOf(row) as action (action)}
                  <button type="button" disabled={busy !== null} data-action={action} aria-label="{LABEL[action]} {row.name}"
                    onclick={() => void act(row, action)}>{LABEL[action]}</button>
                {/each}
              </span>
            {/if}
          </li>
        {:else}
          <li class="state">No services are left.</li>
        {/each}
      </ul>
    </div>
  </BottomSheet>
  </div>
{/if}

<style>
  .line {
    display: block; width: 100%; min-height: 44px; margin-top: 12px; padding: 0 4px; border: none; border-top: 1px solid var(--border);
    background: transparent; color: var(--text-muted); font: inherit; font-size: 15px; text-align: left;
  }
  .scroll { flex: 1; min-height: 0; overflow-y: auto; overscroll-behavior: contain; padding: 0 16px 24px; border-top: 1px solid var(--border); }
  .note { margin: 0; padding: 10px 0; color: var(--text-muted); font-size: 15px; line-height: 1.4; }
  ul { list-style: none; margin: 0; padding: 0; }
  li { display: flex; flex-direction: column; gap: 2px; padding: 10px 0; border-bottom: 1px solid var(--border); overflow-wrap: anywhere; }
  .name { font-size: 17px; font-weight: 600; }
  .state { font-size: 14px; color: var(--text-muted); }
  .trouble { color: var(--tx-error, var(--intent-error)); }
  .acts { display: flex; gap: 8px; padding-top: 6px; }
  .acts button { min-height: 44px; padding: 0 16px; border-radius: 10px; border: 1px solid var(--border); background: var(--surface-overlay); color: var(--text-primary); font: inherit; font-size: 16px; }
  .acts button:disabled { opacity: 0.5; }
</style>
