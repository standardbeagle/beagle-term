<script lang="ts">
  /**
   * The phone's shell (DESIGN.md "Mobile UI"): one column, the inbox. It earns the wire first (the
   * transport's `start()`: pairing on the web host, nothing on the dev server), then lists what needs the
   * user. It owns no state of its own beyond which screen it is on; the store holds the records.
   *
   * Never imports desktop state (`mobile-import-boundary.test.ts`): desktop restore attaches every PTY with
   * takeover, and a phone must never resize or claim a desktop terminal.
   */
  import { onMount } from 'svelte';
  import { chooseTransport, type MobileTransport, type SessionState } from './transport';
  import { createMobileInbox, type MobileInboxStore } from './mobile-inbox.svelte';
  import InboxSection from './components/InboxSection.svelte';
  import TerminalView from './components/TerminalView.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { rowKeyForRef, terminalName, type InboxHost } from './inbox-model';
  import { createPushClient, refFromHash, type PushClient } from './push-client';
  import PushControl from './components/PushControl.svelte';
  import ApproveControl from './components/ApproveControl.svelte';
  import { createApprovals, type Approvals } from './approvals';
  import TerminalsView from './components/TerminalsView.svelte';
  import UndoSnackbar from './components/UndoSnackbar.svelte';
  import { browserUpdateEnv, checkForUpdate, takeUpdatedFlag, type UpdateEnv } from './app-update';
  import { pullToRefresh, type PullPhase } from './pull-refresh';

  /** A host the inbox cannot reach, as the rest of the app names it; the link itself is "Your computer". */
  const hostName = (h: InboxHost) => (h.hostKey ? hostLabelOf(h.hostKey, h.label) : 'Your computer');

  interface Props {
    /** Test seam: a transport to use instead of choosing one. */
    transport?: MobileTransport;
    /** Test seam: the push client (W6) to use on the web host instead of the browser's. */
    push?: PushClient;
    /** Test seam: consent approvals with WebAuthn, on the web host, instead of the browser's. */
    approvals?: Approvals;
    /** Test seam: how Refresh looks for a newer build (the browser's service worker and `/m/` otherwise). */
    updates?: UpdateEnv;
  }

  let { transport: given, push: givenPush, approvals: givenApprovals, updates: givenUpdates }: Props = $props();

  /** Which list is on screen: what needs the user, or every terminal. */
  let view = $state<'inbox' | 'terminals'>('inbox');
  let refreshing = $state(false);
  let pull = $state<{ distance: number; phase: PullPhase | 'refreshing' }>({ distance: 0, phase: 'idle' });
  let pullEl = $state<HTMLElement | null>(null);
  /** "Updated" once, on the page a Refresh moved onto a newer build. */
  let updated = $state(false);
  let updatedTimer: ReturnType<typeof setTimeout> | null = null;

  /**
   * Refresh (the header button, pull-to-refresh): re-lists every host — posts, terminals, projects — and moves onto a
   * newer build if the host serves one. Never a bare reload: that would drop the wire and re-pair nothing new.
   */
  async function refresh(): Promise<void> {
    if (refreshing) return;
    refreshing = true;
    try {
      const check = checkForUpdate(givenUpdates ?? browserUpdateEnv()).catch(() => 'current' as const);
      if (store) await store.refresh();
      else if (session.kind !== 'ready' && session.kind !== 'starting') await begin();
      await check;
    } finally {
      refreshing = false;
    }
  }

  $effect(() => {
    if (!pullEl) return;
    // Through the CSSOM: the web host's CSP refuses style attributes.
    pullEl.style.height = `${pull.distance}px`;
  });

  /** Consent approvals (Face ID / fingerprint): only on the web host — the dev server has no /api/consent. */
  let approvals = $state.raw<Approvals | null>(null);

  /** Web Push (W6): only on the web host — the dev server has no /api/push. */
  let pushClient = $state.raw<PushClient | null>(null);
  /** The item a tapped notification points at (`/m/#ref=…`, or the worker's message while open). */
  let focusRef = $state<string | null>(typeof location === 'undefined' ? null : refFromHash(location.hash));

  let session = $state<SessionState | { kind: 'starting' }>({ kind: 'starting' });
  let store = $state<MobileInboxStore | null>(null);
  let destroyed = false;
  let transport = $state.raw<MobileTransport | null>(null);
  let unsubLost: (() => void) | null = null;

  async function begin(): Promise<void> {
    session = { kind: 'starting' };
    transport ??= given ?? (await chooseTransport());
    const state = await transport.start();
    if (destroyed) return;
    session = state;
    if (state.kind !== 'ready') return;
    if (transport.name === 'paired' && !pushClient) {
      const client = givenPush ?? createPushClient();
      pushClient = client;
      void client.register().catch(() => {});
      client.onFocusRequest((ref) => (focusRef = ref));
      void client.clearShown().catch(() => {});
    }
    if (transport.name === 'paired') approvals ??= givenApprovals ?? createApprovals();
    store?.stop();
    const next = createMobileInbox(transport, { approvals });
    next.start();
    store = next;
    // A device revoked (or expired) while the page is open: back to the pairing screen, nothing more asked.
    unsubLost ??=
      transport.onSessionLost?.((lost) => {
        store?.stop();
        store = null;
        session = lost;
      }) ?? null;
  }

  onMount(() => {
    void begin();
    if (takeUpdatedFlag(givenUpdates ? givenUpdates.storage : browserUpdateEnv().storage)) {
      updated = true;
      updatedTimer = setTimeout(() => (updated = false), 4000);
    }
    const onHash = () => (focusRef = refFromHash(location.hash));
    // Back on screen: what the notifications said is in front of the user, so they (and the badge) go.
    const onVisible = () => {
      if (document.visibilityState === 'visible') void pushClient?.clearShown().catch(() => {});
    };
    window.addEventListener('hashchange', onHash);
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      destroyed = true;
      if (updatedTimer) clearTimeout(updatedTimer);
      window.removeEventListener('hashchange', onHash);
      document.removeEventListener('visibilitychange', onVisible);
      unsubLost?.();
      store?.stop();
    };
  });

  const inbox = $derived(store?.inbox);
  /** The row the notification points at, once the inbox shows it. */
  const focusKey = $derived(inbox ? rowKeyForRef(focusRef, inbox) : null);
  $effect(() => {
    // Found: drop the ref from the address, so a reload does not jump back to it.
    if (focusKey && location.hash) history.replaceState(null, '', location.pathname + location.search);
  });
  const opened = $derived(store?.opened ?? null);
  /** The device's scopes, re-read whenever a terminal opens (Full terminal can be turned on or off at the computer). */
  let scopes = $state<readonly string[]>(['observe', 'respond']);
  $effect(() => {
    if (!opened || !transport) return;
    void transport.scopes().then((s) => (scopes = s)).catch(() => {});
  });
  const linkWord = $derived(
    store?.link === 'connected' ? 'Connected' : store?.link === 'disconnected' ? 'Offline' : 'Connecting…'
  );
</script>

<div class="mobile" data-testid="mobile-app">
  <header class="bar">
    <h1>{view === 'inbox' ? 'Inbox' : 'Terminals'}</h1>
    {#if store}
      <span class="link" data-link={store.link} data-testid="mobile-link" role="status">
        <span class="dot" aria-hidden="true"></span>{linkWord}
      </span>
    {/if}
    <button type="button" class="refresh" data-testid="mobile-refresh" aria-label="Refresh" title="Refresh"
      disabled={refreshing || session.kind === 'starting'} data-refreshing={refreshing || undefined} onclick={() => void refresh()}>
      <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
        d="M12 4a8 8 0 0 1 7.75 6h-2.1A6 6 0 1 0 18 14h2.05A8 8 0 1 1 12 4zm5 1h3v5h-5V8h1.9A6 6 0 0 0 12 6V4c2 0 3.8.7 5 1.9z"/></svg>
    </button>
  </header>
  {#if session.kind === 'ready' && store}
    <nav class="tabs" aria-label="Views">
      <button type="button" class="tab" aria-pressed={view === 'inbox'} data-testid="mobile-tab-inbox" onclick={() => (view = 'inbox')}>
        Inbox{#if inbox?.needs.length}<span class="count">{inbox.needs.length}</span>{/if}
      </button>
      <button type="button" class="tab" aria-pressed={view === 'terminals'} data-testid="mobile-tab-terminals"
        onclick={() => (view = 'terminals')}>Terminals</button>
    </nav>
  {/if}
  {#if updated}
    <p class="updated" role="status" data-testid="mobile-updated">Updated</p>
  {/if}

  <main class="scroll" use:pullToRefresh={{ onRefresh: refresh, onPull: (distance, phase) => (pull = { distance, phase }) }}>
    <div class="pull" bind:this={pullEl} data-phase={pull.phase} data-testid="mobile-pull" aria-hidden={pull.phase === 'idle'}>
      {#if pull.phase !== 'idle'}
        {pull.phase === 'refreshing' ? 'Refreshing…' : pull.phase === 'armed' ? 'Release to refresh' : 'Pull to refresh'}
      {/if}
    </div>
    {#if session.kind === 'starting'}
      <p class="center muted">Connecting to your computer…</p>
    {:else if session.kind !== 'ready'}
      <section class="gate" data-testid="mobile-gate" data-gate={session.kind}>
        <h2>{session.kind === 'unpaired' ? 'Pair this phone' : 'Cannot reach your computer'}</h2>
        <p>{session.message}</p>
        <button type="button" class="primary" onclick={() => void begin()}>Try again</button>
      </section>
    {:else if store && inbox && view === 'terminals'}
      {#each inbox.unreachable as h ((h.hostKey ?? '') + (h.sessionManagerId ?? ''))}
        <p class="banner" role="alert" data-testid="mobile-unreachable"><strong>{hostName(h)}</strong> {h.reason}</p>
      {/each}
      <TerminalsView {store} />
    {:else if store && inbox}
      {#each inbox.unreachable as h ((h.hostKey ?? '') + (h.sessionManagerId ?? ''))}
        <p class="banner" role="alert" data-testid="mobile-unreachable"><strong>{hostName(h)}</strong> {h.reason}</p>
      {/each}

      {#if !store.listed && store.listError}
        <p class="banner" role="alert" data-testid="mobile-list-error">Waiting for your computer: {store.listError}</p>
      {/if}

      <InboxSection {store} {focusKey} id="needs" title="Needs you" rows={inbox.needs}
        empty={store.listed ? 'Nothing needs you right now.' : 'Looking…'} />
      <InboxSection {store} {focusKey} id="done" title="Done" rows={inbox.done} clearable empty="Nothing finished in the last day." />
      {#if inbox.working.length}
        <InboxSection {store} {focusKey} id="working" title="Working" rows={inbox.working} />
      {/if}
      {#if inbox.idle.length}
        <InboxSection {store} {focusKey} id="idle" title="Idle" rows={inbox.idle} />
      {/if}
      {#if pushClient}
        <PushControl client={pushClient} />
      {/if}
      {#if approvals}
        <ApproveControl {approvals} />
      {/if}
    {/if}
  </main>

  {#if store && !opened}
    <UndoSnackbar pending={store.pending} onundo={(key) => store?.undoClear(key)} />
  {/if}

  {#if store && opened && transport}
    {#key opened.processId}
      <TerminalView {transport} {scopes} name={opened.title ?? terminalName(opened)} onclose={() => store?.close()}
        target={{ processId: opened.processId, sessionManagerId: opened.via, agent: opened.agent }} />
    {/key}
  {/if}
</div>

<style>
  .mobile {
    /* A phone's own reading size: inputs under 16px make iOS zoom on focus. */
    font-family: system-ui, -apple-system, 'Segoe UI', Roboto, sans-serif;
    font-size: 16px;
    line-height: 1.4;
    color: var(--text-primary);
    background: var(--surface-base);
    height: 100%;
    display: flex;
    flex-direction: column;
    min-width: 0;
  }

  .bar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    padding: calc(10px + env(safe-area-inset-top)) calc(16px + env(safe-area-inset-right)) 10px
      calc(16px + env(safe-area-inset-left));
    background: var(--surface-raised);
    border-bottom: 1px solid var(--border);
    flex: none;
  }

  h1 {
    font-size: 20px;
    font-weight: 650;
    margin-right: auto;
  }

  .refresh {
    width: 44px;
    height: 44px;
    display: inline-grid;
    place-items: center;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
  }

  .refresh:disabled {
    opacity: 0.5;
  }

  .refresh[data-refreshing] svg {
    animation: spin 0.9s linear infinite;
  }

  @media (prefers-reduced-motion: reduce) {
    .refresh[data-refreshing] svg {
      animation: none;
    }
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }

  .tabs {
    display: flex;
    gap: 6px;
    padding: 6px calc(12px + env(safe-area-inset-right)) 6px calc(12px + env(safe-area-inset-left));
    background: var(--surface-raised);
    border-bottom: 1px solid var(--border);
    flex: none;
  }

  .tab {
    flex: 1;
    min-height: 44px;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-weight: 600;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    gap: 6px;
  }

  .tab[aria-pressed='true'] {
    background: var(--surface-overlay);
    color: var(--text-primary);
  }

  .count {
    min-width: 22px;
    padding: 0 6px;
    border-radius: 999px;
    background: var(--intent-warning);
    color: var(--surface-base);
    font-size: 13px;
    line-height: 22px;
  }

  .updated {
    text-align: center;
    padding: 6px;
    font-size: 14px;
    font-weight: 600;
    background: var(--intent-success-bg, var(--surface-overlay));
    flex: none;
  }

  .pull {
    flex: none;
    height: 0;
    margin: -12px 0 -20px;
    display: grid;
    place-items: center;
    overflow: hidden;
    font-size: 14px;
    color: var(--text-muted);
  }

  .link {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    font-size: 13px;
    color: var(--text-muted);
  }

  .dot {
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--intent-warning);
  }

  .link[data-link='connected'] .dot {
    background: var(--intent-success);
  }

  .link[data-link='disconnected'] .dot {
    background: var(--intent-error);
  }

  .scroll {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    overscroll-behavior: contain;
    -webkit-overflow-scrolling: touch;
    padding: 12px calc(12px + env(safe-area-inset-right)) calc(24px + env(safe-area-inset-bottom))
      calc(12px + env(safe-area-inset-left));
    display: flex;
    flex-direction: column;
    gap: 20px;
  }

  .center {
    text-align: center;
    margin-top: 30vh;
  }

  .muted {
    color: var(--text-muted);
  }

  .gate {
    margin-top: 18vh;
    display: flex;
    flex-direction: column;
    gap: 14px;
    text-align: center;
    padding: 0 12px;
  }

  .gate h2 {
    font-size: 20px;
  }

  .gate p {
    color: var(--text-muted);
  }

  .banner {
    padding: 10px 12px;
    border-radius: 10px;
    background: var(--intent-warning-bg);
    border: 1px solid color-mix(in srgb, var(--intent-warning) 40%, transparent);
    font-size: 14px;
  }

  .primary {
    align-self: center;
    min-height: 44px;
    min-width: 44px;
    padding: 0 22px;
    border-radius: 10px;
    border: none;
    background: var(--accent);
    color: var(--text-on-accent);
    font: inherit;
    font-weight: 600;
  }
</style>
