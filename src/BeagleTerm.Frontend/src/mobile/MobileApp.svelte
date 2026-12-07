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

  /** A host the inbox cannot reach, as the rest of the app names it; the link itself is "Your computer". */
  const hostName = (h: InboxHost) => (h.hostKey ? hostLabelOf(h.hostKey, h.label) : 'Your computer');

  interface Props {
    /** Test seam: a transport to use instead of choosing one. */
    transport?: MobileTransport;
    /** Test seam: the push client (W6) to use on the web host instead of the browser's. */
    push?: PushClient;
    /** Test seam: consent approvals with WebAuthn, on the web host, instead of the browser's. */
    approvals?: Approvals;
  }

  let { transport: given, push: givenPush, approvals: givenApprovals }: Props = $props();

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
    const onHash = () => (focusRef = refFromHash(location.hash));
    // Back on screen: what the notifications said is in front of the user, so they (and the badge) go.
    const onVisible = () => {
      if (document.visibilityState === 'visible') void pushClient?.clearShown().catch(() => {});
    };
    window.addEventListener('hashchange', onHash);
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      destroyed = true;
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
    <h1>Inbox</h1>
    {#if store}
      <span class="link" data-link={store.link} data-testid="mobile-link" role="status">
        <span class="dot" aria-hidden="true"></span>{linkWord}
      </span>
    {/if}
  </header>

  <main class="scroll">
    {#if session.kind === 'starting'}
      <p class="center muted">Connecting to your computer…</p>
    {:else if session.kind !== 'ready'}
      <section class="gate" data-testid="mobile-gate" data-gate={session.kind}>
        <h2>{session.kind === 'unpaired' ? 'Pair this phone' : 'Cannot reach your computer'}</h2>
        <p>{session.message}</p>
        <button type="button" class="primary" onclick={() => void begin()}>Try again</button>
      </section>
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
