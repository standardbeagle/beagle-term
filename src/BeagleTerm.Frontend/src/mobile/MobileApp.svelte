<script lang="ts">
  /**
   * The phone's shell (DESIGN.md "Mobile UI"): one column, the inbox. It earns the wire first (the
   * transport's `start()`: pairing on the web host, nothing on the dev server), then lists what needs the
   * user. It owns no state of its own beyond which screen it is on; the store holds the records.
   *
   * Never imports desktop state (`mobile-import-boundary.test.ts`): desktop restore attaches every PTY with
   * takeover, and a phone must never resize or claim a desktop terminal.
   */
  import { flushSync, onMount, setContext } from 'svelte';
  import { chooseTransport, type MobileTransport, type SessionState } from './transport';
  import { createMobileInbox, type MobileInboxStore } from './mobile-inbox.svelte';
  import GivenSection from '$lib/components/posts/GivenSection.svelte';
  import InboxSection from './components/InboxSection.svelte';
  import IgnoredTerminals from './components/IgnoredTerminals.svelte';
  import { NO_STATUS_WORD } from '$lib/utils/activity-why';
  import TerminalView from './components/TerminalView.svelte';
  import PathSheet from './components/PathSheet.svelte';
  import { ASK_COMPUTER_LINK, computerLinkOf, computerOffer, type AskComputerLink, type ComputerLink } from './computer-link';
  import OverEverything from './components/OverEverything.svelte';
  import PhonePageLine from './components/PhonePageLine.svelte';
  import { phoneOffer, phonePage } from './phone-page.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { knownTime } from './terminals-model';
  import { CONSOLE } from '$lib/utils/card-identity';
  import { rowKeyForRef, terminalName, type InboxHost } from './inbox-model';
  import { createPushClient, refFromHash, type PushClient } from './push-client';
  import PushControl from './components/PushControl.svelte';
  import ApproveControl from './components/ApproveControl.svelte';
  import { createApprovals, type Approvals } from './approvals';
  import TerminalsView from './components/TerminalsView.svelte';
  import MobileServices from './components/MobileServices.svelte';
  import ChatPermission from './components/ChatPermission.svelte';
  import AcceptedSnackbar from './components/AcceptedSnackbar.svelte';
  import UndoSnackbar from './components/UndoSnackbar.svelte';
  import {
    browserUpdateEnv,
    createUpdater,
    dropBustParam,
    HELLO_TYPE,
    saveResume,
    takeResume,
    UPDATED_SHOW_MS,
    wireUpdater,
    type UpdateEnv,
    type UpdateState
  } from './app-update';
  import { onUpdateHoldsReleased, updateHolds } from './update-holds';
  import BuildInfo from './components/BuildInfo.svelte';
  import WhatsNew from './components/WhatsNew.svelte';
  import { fetchChangelog, markNewsSeen, noteLaunch, ownCommit, type Changelog, type News } from './changelog';
  import { pullToRefresh, type PullPhase } from './pull-refresh';
  import SettingsDrawer from './components/SettingsDrawer.svelte';
  import AddonsSheet from './components/AddonsSheet.svelte';
  import ProjectScreen from './components/ProjectScreen.svelte';
  import MessagesSheet from './components/MessagesSheet.svelte';
  import { edgeSwipeOpen } from './edge-drawer';
  import { quickReplies } from './quick-replies.svelte';
  import { groupAt, type ProjectAt, type ProjectGroup } from './terminals-model';
  import ChatsView from './components/ChatsView.svelte';
  import ErrandBar from '$lib/components/posts/ErrandBar.svelte';
  import { errandsSaid } from '$lib/utils/errand-words';
  import { openUrlOnPhone } from './open-link';
  import ChatView from './components/ChatView.svelte';
  import { createMobileChats, type MobileChats } from './chats.svelte';
  import { startInputMode, inputMode } from '$lib/stores/input-mode.svelte';
  import { planView, type PlanPage } from '$lib/stores/plan-view.svelte';
  import { loadWithRetry } from '$lib/utils/load-retry';

  /** The planning pages, loaded with the first one opened. */
  let planScreen: Promise<typeof import('./components/PlanScreen.svelte')> | null = null;
  const loadPlanScreen = () => (planScreen ??= loadWithRetry(() => import('./components/PlanScreen.svelte')).catch((e) => { planScreen = null; throw e; }));
  let lastPlanPage: PlanPage = 'overview';

  /** A host the inbox cannot reach, as the rest of the app names it; the link itself is "Your computer". */
  const hostName = (h: InboxHost) => (h.hostKey ? hostLabelOf(h.hostKey, h.label) : 'Your computer');

  interface Props {
    /** Test seam: a transport to use instead of choosing one. */
    transport?: MobileTransport;
    /** Test seam: the push client (W6) to use on the web host instead of the browser's. */
    push?: PushClient;
    /** Test seam: consent approvals with WebAuthn, on the web host, instead of the browser's. */
    approvals?: Approvals;
    /** Test seam: how the app looks for a newer build (the browser's service worker and `/m/version` otherwise). */
    updates?: UpdateEnv;
    /** Test seam: where "What's new" gets the host's changelog (`/changelog.json` otherwise). */
    changelog?: () => Promise<Changelog | null>;
  }

  let { transport: given, push: givenPush, approvals: givenApprovals, updates: givenUpdates, changelog: givenChangelog }: Props = $props();

  /** Which list is on screen: what needs the user, or every terminal. */
  let view = $state<'inbox' | 'terminals' | 'chats'>('inbox');
  /** The settings drawer (☰, the bottom bar, or a swipe from just inside the left edge). */
  let drawerOpen = $state(false);
  let addonsOpen = $state(false);
  /** A project's own screen, in a bottom sheet. */
  let project = $state<ProjectGroup | null>(null);
  /** The tab it opens on, when it is not the first. */
  let projectTab = $state<'messages' | undefined>();
  let refreshing = $state(false);
  let pull = $state<{ distance: number; phase: PullPhase | 'refreshing' }>({ distance: 0, phase: 'idle' });
  let pullEl = $state<HTMLElement | null>(null);
  /**
   * The app keeps itself current (`app-update.ts`): it moves onto a newer build by itself when the page is idle, and
   * shows only a dot (an update waits for you to finish typing), "Updated" for a moment, or "Update pending".
   */
  const updateEnv = givenUpdates ?? browserUpdateEnv(updateHolds);
  const updater = createUpdater(updateEnv, {
    beforeReload: () =>
      saveResume(updateEnv.session, { view, opened: store?.opened?.processId ?? null, scrollTop: scrollEl?.scrollTop ?? 0,
        plan: planView.page ? { page: planView.page, projectKey: planView.projectKey } : null })
  });
  let upd = $state<UpdateState>(updater.state);
  let scrollEl = $state<HTMLElement | null>(null);
  /** Where the page was before an update's reload, until it is back there. */
  let resume = takeResume(updateEnv.session);
  if (resume) view = resume.view;
  if (resume?.plan) planView.open(resume.plan.page, { projectKey: resume.plan.projectKey });
  let unwireUpdates: (() => void) | null = null;
  /** The last move between builds and whether the user has looked at it (`changelog.ts`); a dot until they have. */
  let news = $state<News | null>(noteLaunch(updateEnv.local, ownCommit()));
  let whatsNewOpen = $state(false);
  const unseenNews = $derived(!!news && !news.seen);
  function openWhatsNew(): void {
    whatsNewOpen = true;
    drawerOpen = false;
    news = markNewsSeen(updateEnv.local) ?? news;
  }
  const RESUME_WAIT_MS = 15_000;

  /** Connects the updater to the wire (a reconnect, the host's hello) and to the page (visibility, typing, holds). */
  function wireUpdates(t: MobileTransport): void {
    if (unwireUpdates) return;
    const onDoc = (type: string, h: () => void, capture = false) => {
      document.addEventListener(type, h, capture);
      return () => document.removeEventListener(type, h, capture);
    };
    unwireUpdates = wireUpdater(updater, {
      onLink: (h) => t.onLink((status, reconnected) => h(status, reconnected)),
      onHello: (h) => t.on(HELLO_TYPE, h),
      onVisibility: (h) => onDoc('visibilitychange', () => h(document.visibilityState === 'visible')),
      onActivity: (h) => {
        // Typing stopped (a field emptied, a field left) or a hold released: maybe idle now. A blur's new focus is
        // only known after it, hence the next task.
        const later = () => setTimeout(h, 0);
        const offs = [onDoc('input', later, true), onDoc('focusout', later, true), onDoc('change', later, true), onDoc('click', later, true),
          onUpdateHoldsReleased(h)];
        return () => offs.forEach((o) => o());
      },
      every: (ms, fn) => {
        const id = setInterval(fn, ms);
        return () => clearInterval(id);
      },
      visible: () => document.visibilityState === 'visible',
      now: () => Date.now()
    });
    void updater.check().catch(() => {});
  }

  /**
   * Refresh (the header button, pull-to-refresh): re-lists every host — posts, terminals, projects — and moves onto a
   * newer build if the host serves one, past every cache. Never a bare reload: that would drop the wire and re-pair
   * nothing new.
   */
  async function refresh(): Promise<void> {
    if (refreshing) return;
    refreshing = true;
    try {
      const check = updater.check({ manual: true }).catch(() => 'current' as const);
      readScopes();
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
  /** The remote hosts that can be asked now, for the lists that go to each. */
  const onlineHosts = $derived((store?.remoteHosts ?? []).filter((h) => h.state === 'online').map((h) => ({ via: h.sessionManagerId, key: h.connectionKey, label: h.hostLabel })));
  /** The `/acp` agent chats (the Agent chats scope): listed while the Chats tab or a project is on screen. */
  let chats = $state.raw<MobileChats | null>(null);
  let destroyed = false;
  let transport = $state.raw<MobileTransport | null>(null);
  let unsubLost: (() => void) | null = null;

  async function begin(): Promise<void> {
    session = { kind: 'starting' };
    let state: SessionState;
    try {
      transport ??= given ?? (await chooseTransport());
      state = await transport.start();
    } catch (error) {
      // Its parts are loaded on the way. Left to throw, the page said "Connecting" for good, with nothing to press.
      console.error('[mobile] could not start', error);
      state = { kind: 'error', message: 'This page did not load completely. Check the connection, then try again.' };
    }
    if (destroyed) return;
    session = state;
    if (state.kind !== 'ready' || !transport) return;
    if (transport.name === 'paired' && !pushClient) {
      const client = givenPush ?? createPushClient();
      pushClient = client;
      void client.register().catch(() => {});
      client.onFocusRequest((ref) => (focusRef = ref));
      void client.clearShown().catch(() => {});
    }
    if (transport.name === 'paired') approvals ??= givenApprovals ?? createApprovals();
    store?.stop();
    const where = () => [view, project?.id, store?.opened?.processId, chats?.opened?.chatId].join('\u0000');
    const next = createMobileInbox(transport, { approvals, where });
    next.start();
    store = next;
    chats?.stop();
    chats = createMobileChats(transport, () => [
      null,
      ...next.remoteHosts.filter((h) => h.state === 'online').map((h) => h.sessionManagerId)
    ], where);
    wireUpdates(transport);
    // A device revoked (or expired) while the page is open: back to the pairing screen, nothing more asked.
    unsubLost ??=
      transport.onSessionLost?.((lost) => {
        store?.stop();
        store = null;
        chats?.stop();
        chats = null;
        session = lost;
      }) ?? null;
  }

  $effect(() => { if (planView.page && planView.page !== 'project') lastPlanPage = planView.page; });
  /** Brings a row of the inbox in view; false when the inbox does not have it. */
  function showRow(ref: string): boolean {
    if (!inbox || !rowKeyForRef(ref, inbox)) return false;
    view = 'inbox';
    focusRef = ref;
    return true;
  }

  /** A project's Messages, over the planning pages. */
  function showMessages(at: ProjectAt): void {
    if (!store) return;
    projectTab = 'messages';
    project = groupAt(store.terminals, at, store.remoteHosts.find((h) => h.connectionKey === at.hostKey)?.sessionManagerId ?? null);
  }

  onMount(() => {
    void begin();
    // A phone is touched until something else is used on it.
    const stopInputMode = startInputMode();
    inputMode.note('touch');
    dropBustParam();
    const unsubUpdates = updater.subscribe((s) => {
      upd = s;
      flushSync();
    });
    const updatedTimer = upd.status === 'updated' ? setTimeout(() => updater.clearUpdated(), UPDATED_SHOW_MS) : null;
    const onHash = () => (focusRef = refFromHash(location.hash));
    // Back on screen: what the notifications said is in front of the user, so they (and the badge) go.
    const onVisible = () => {
      if (document.visibilityState !== 'visible') return;
      void pushClient?.clearShown().catch(() => {});
      readScopes(); // turned on at the computer meanwhile
    };
    window.addEventListener('hashchange', onHash);
    document.addEventListener('visibilitychange', onVisible);
    return () => {
      destroyed = true;
      stopInputMode();
      planView.close();
      if (updatedTimer) clearTimeout(updatedTimer);
      unsubUpdates();
      unwireUpdates?.();
      window.removeEventListener('hashchange', onHash);
      document.removeEventListener('visibilitychange', onVisible);
      unsubLost?.();
      store?.stop();
      chats?.stop();
    };
  });

  const inbox = $derived(store?.inbox);
  // Back where the page was before an update's reload: the terminal it showed, once the list has it, and the scroll.
  // The terminal may be listed a moment after the first listing, so it is tried as the list fills, for a while.
  const resumeUntil = Date.now() + RESUME_WAIT_MS;
  let scrolled = false;
  // The user going anywhere else first ends it: the old terminal must not come up over what they are typing into.
  $effect(() => {
    const elsewhere = !!store?.opened || !!store?.messagesFor || !!chats?.opened || !!project || drawerOpen || addonsOpen
      || whatsNewOpen || view !== resume?.view;
    if (elsewhere) resume = null;
    if (!resume || !store?.listed || !inbox) return;
    const r = resume;
    if (!scrolled && r.scrollTop && scrollEl) {
      scrolled = true;
      const el = scrollEl;
      requestAnimationFrame(() => (el.scrollTop = r.scrollTop));
    }
    const id = r.opened;
    if (!id) { resume = null; return; }
    // After this effect, not in it: open() flushes, and a flush inside a running effect breaks the effect's own reads.
    const from = store;
    queueMicrotask(() => {
      if (destroyed || resume !== r || store !== from) return;
      if (from.open(id) || Date.now() > resumeUntil) resume = null;
    });
  });
  /** The row the notification points at, once the inbox shows it. */
  const focusKey = $derived(inbox ? rowKeyForRef(focusRef, inbox) : null);
  $effect(() => {
    // Found: drop the ref from the address, so a reload does not jump back to it.
    if (focusKey && location.hash) history.replaceState(null, '', location.pathname + location.search);
  });
  const opened = $derived(store?.opened ?? null);
  /**
   * The device's scopes, re-read whenever a terminal or a project opens (Full terminal and Start agents can be turned
   * on or off at the computer).
   */
  let scopes = $state<readonly string[]>(['observe', 'respond']);
  const openedChat = $derived(chats?.opened ?? null);
  $effect(() => {
    if ((!opened && !project && !openedChat && !addonsOpen && view !== 'chats' && view !== 'terminals') || !transport) return;
    readScopes();
  });
  /** What the phone may do is known; until then nothing says that it may not. */
  let scopesRead = $state(false);
  const canRun = $derived(scopesRead ? scopes.includes('terminal') : null);
  const readScopes = (): void => {
    void transport?.scopes().then((s) => { scopes = s; scopesRead = true; }).catch(() => {});
    // Opening the computer's pages goes with Full terminal.
    void phonePage.refresh();
  };
  /** Chats that wait on the user, for the dock's count. */
  const chatsWaiting = $derived(chats ? chats.chats.filter((c) => !c.exited && c.waiting > 0).length : 0);
  /** A chat's project, for the open chat's title. */
  const chatWhere = (chatId: string): string | null => {
    const c = chats?.chats.find((x) => x.chatId === chatId);
    return c ? (c.place?.project ?? c.place?.folder ?? null) : null;
  };
  /** A host's name for a routing id, as the rest of the phone names it (null: this computer). */
  const chatHostName = (via: string | null): string | null => {
    if (!via) return null;
    const h = store?.remoteHosts.find((r) => r.sessionManagerId === via);
    return h ? hostLabelOf(h.connectionKey, h.hostLabel) : null;
  };
  const linkWord = $derived(
    store?.link === 'connected' ? 'Connected' : store?.link === 'disconnected' ? 'Offline' : 'Connecting…'
  );

  // Only a paired phone reaches a web host that opens pages.
  const paired = $derived(session.kind === 'ready' && transport?.name === 'paired');
  $effect(() => (paired ? phonePage.watch() : undefined));

  // A page on the computer itself: a tap on a link to it, wherever it is shown, says so instead of opening a dead page.
  let computerLink = $state<ComputerLink | null>(null);
  function keepComputerLink(e: MouseEvent): void {
    const link = computerLinkOf(e.target);
    if (!link) return;
    e.preventDefault();
    e.stopPropagation();
    computerLink = link;
  }
  // A link in a page's frame is not in this document: what shows the page asks.
  setContext<AskComputerLink>(ASK_COMPUTER_LINK, (link) => (computerLink = link));
  const closeComputerLink = () => (computerLink = null);
</script>

<svelte:window onclickcapture={keepComputerLink} />

<div class="mobile" data-testid="mobile-app"
  use:edgeSwipeOpen={{ enabled: session.kind === 'ready' && !drawerOpen && !project && !opened && !planView.isOpen, onOpen: () => (drawerOpen = true) }}>
  <header class="bar">
    {#if session.kind === 'ready'}
      <button type="button" class="menu" data-testid="mobile-menu" aria-label="Settings" aria-expanded={drawerOpen}
        onclick={() => (drawerOpen = true)}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor" d="M3 6h18v2H3zm0 5h18v2H3zm0 5h18v2H3z"/></svg>
      </button>
    {/if}
    <h1>{view === 'inbox' ? 'Inbox' : view === 'chats' ? 'Chats' : 'Terminals'}</h1>
    {#if upd.status === 'updated'}
      <button type="button" class="chip" data-testid="mobile-updated" aria-label="Updated. See what's new"
        disabled={!news} onclick={openWhatsNew}>Updated</button>
    {:else if upd.status === 'pending'}
      <span class="chip pending" role="status" data-testid="mobile-update-pending"
        title="A newer version did not load yet. Refresh to try again.">Update pending</span>
    {/if}
    {#if store}
      <span class="link" data-link={store.link} data-testid="mobile-link" role="status">
        <span class="dot" aria-hidden="true"></span>{linkWord}
      </span>
    {/if}
    <button type="button" class="refresh" data-testid="mobile-refresh"
      aria-label={upd.status === 'ready' ? 'Refresh (a new version is ready)' : 'Refresh'}
      title={upd.status === 'ready' ? 'A new version is ready. It loads when you finish what you are typing.' : 'Refresh'}
      data-update={upd.status}
      disabled={refreshing || session.kind === 'starting'} data-refreshing={refreshing || undefined} onclick={() => void refresh()}>
      <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
        d="M12 4a8 8 0 0 1 7.75 6h-2.1A6 6 0 1 0 18 14h2.05A8 8 0 1 1 12 4zm5 1h3v5h-5V8h1.9A6 6 0 0 0 12 6V4c2 0 3.8.7 5 1.9z"/></svg>
    </button>
  </header>
  {#snippet waitsForYou()}
    {#if store}
      <span class="visually-hidden" role="status">{errandsSaid(store.errands)}</span>
      <ErrandBar touch errands={store.errands} now={store.now} open={(p, url) => openUrlOnPhone(hostLabelOf(p.hostKey), url)}
        done={(p) => store!.errandDone(p)} dismiss={(p) => store!.errandDismiss(p)} snooze={(p, until) => store!.snooze(p, until)} />
    {/if}
  {/snippet}
  <!-- An open terminal, chat or project page covers this one, and has the line itself. -->
  {#if !opened && !openedChat && !planView.isOpen}{@render waitsForYou()}{/if}
  <!-- A terminal covers this screen and shows the line itself: twice, it would be read out twice. -->
  {#if !opened}<PhonePageLine />{/if}
  <main class="scroll" bind:this={scrollEl} use:pullToRefresh={{ onRefresh: refresh, onPull: (distance, phase) => (pull = { distance, phase }) }}>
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
    {:else if store && chats && view === 'chats'}
      <ChatsView {chats} {scopes} {approvals} onscopes={readScopes} hostName={chatHostName} />
    {:else if store && inbox && view === 'terminals'}
      {#each inbox.unreachable as h ((h.hostKey ?? '') + (h.sessionManagerId ?? ''))}
        <p class="banner" role="alert" data-testid="mobile-unreachable"><strong>{hostName(h)}</strong> {h.reason}</p>
      {/each}
      <TerminalsView {store} {canRun} onscopes={readScopes} onproject={(g) => (project = g)} />
      {#if transport}<MobileServices {transport} {scopes} remote={onlineHosts} />{/if}
    {:else if store && inbox}
      {#each inbox.unreachable as h ((h.hostKey ?? '') + (h.sessionManagerId ?? ''))}
        <p class="banner" role="alert" data-testid="mobile-unreachable"><strong>{hostName(h)}</strong> {h.reason}</p>
      {/each}

      {#if !store.listed && store.listError}
        <p class="banner" role="alert" data-testid="mobile-list-error">Waiting for your computer: {store.listError}</p>
      {/if}

      <GivenSection list={store.given} />
      <InboxSection {store} {focusKey} id="needs" title="Needs you" rows={inbox.needs} clearable
        empty={store.listed ? 'Nothing needs you right now.' : 'Looking…'} />
      {#if inbox.review.length}
        <InboxSection {store} {focusKey} id="review" title="To review" rows={inbox.review} />
      {/if}
      <InboxSection {store} {focusKey} id="done" title="Done" rows={inbox.done} clearable empty="Nothing finished in the last day." />
      {#if inbox.working.length}
        <InboxSection {store} {focusKey} id="working" title="Working" rows={inbox.working} />
      {/if}
      {#if inbox.noStatus.length}
        <InboxSection {store} {focusKey} id="no-status" title={NO_STATUS_WORD} rows={inbox.noStatus} />
      {/if}
      {#if inbox.idle.length}
        <InboxSection {store} {focusKey} id="idle" title="Idle" rows={inbox.idle} />
      {/if}
      {#if inbox.snoozed.length}
        <InboxSection {store} {focusKey} id="snoozed" title="Snoozed" rows={inbox.snoozed} />
      {/if}
      <IgnoredTerminals {store} />
    {/if}
  </main>

  {#if session.kind === 'ready' && store}
    <!-- The main actions, under the thumb: the two lists, and settings. -->
    <nav class="dock" aria-label="Views" data-testid="mobile-dock">
      <button type="button" class="dock-btn" aria-pressed={view === 'inbox'} data-testid="mobile-tab-inbox" onclick={() => (view = 'inbox')}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
          d="M4 4h16v10h-4l-2 3h-4l-2-3H4zm0 12h4l2 3h4l2-3h4v4H4z"/></svg>
        <span>Inbox</span>{#if inbox?.needs.length}<span class="count">{inbox.needs.length}</span>{/if}
      </button>
      <button type="button" class="dock-btn" aria-pressed={view === 'terminals'} data-testid="mobile-tab-terminals"
        onclick={() => (view = 'terminals')}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
          d="M3 5h18v14H3zm2 2v10h14V7zm2 2 4 3-4 3v-2l1.5-1L7 11zm5 5h5v1.5h-5z"/></svg>
        <span>Terminals</span>
      </button>
      <button type="button" class="dock-btn" aria-pressed={view === 'chats'} data-testid="mobile-tab-chats"
        onclick={() => (view = 'chats')}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
          d="M4 4h16v11H8l-4 4zm2 2v8.2L7.2 13H18V6zm2 2h8v1.5H8zm0 3h5v1.5H8z"/></svg>
        <span>Chats</span>{#if chatsWaiting}<span class="count">{chatsWaiting}</span>{/if}
      </button>
      <button type="button" class="dock-btn" aria-pressed={planView.isOpen} data-testid="mobile-tab-projects" onclick={() => planView.open(lastPlanPage)}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
          d="M3 5h9v3H3zm5 5.5h9v3H8zm5 5.5h8v3h-8z"/></svg>
        <span>Projects</span>
      </button>
      <button type="button" class="dock-btn" aria-pressed={drawerOpen} data-testid="mobile-tab-settings" onclick={() => (drawerOpen = true)}>
        <svg viewBox="0 0 24 24" width="22" height="22" aria-hidden="true"><path fill="currentColor"
          d="M12 8a4 4 0 1 1 0 8 4 4 0 0 1 0-8zm8.5 4 2-1.6-2-3.4-2.4.8a7 7 0 0 0-1.7-1L16 4h-4l-.4 2.8a7 7 0 0 0-1.7 1L7.5 7 5.5 10.4 7.5 12l-2 1.6 2 3.4 2.4-.8c.5.4 1.1.8 1.7 1L12 20h4l.4-2.8c.6-.2 1.2-.6 1.7-1l2.4.8 2-3.4z"/></svg>
        <span>Settings</span>{#if unseenNews}<span class="news-dot" data-testid="mobile-news-dot" aria-label="What's new"></span>{/if}
      </button>
    </nav>
  {/if}

  {#if store && transport && planView.isOpen}
    {#await loadPlanScreen() then { default: PlanScreen }}
      <PlanScreen places={store} {transport} above={opened || openedChat ? undefined : waitsForYou} offline={store.link === 'disconnected'} {showRow} {showMessages} />
    {:catch}
      <section class="gate over" data-testid="mobile-plan-failed">
        <h2>The project pages did not load</h2>
        <p>Your computer may be out of reach.</p>
        <button type="button" class="primary" data-panel-close onclick={() => planView.close()}>Close</button>
      </section>
    {/await}
  {/if}

  {#if drawerOpen}
    <SettingsDrawer onclose={() => (drawerOpen = false)} replies={quickReplies.list} onreplies={(next) => quickReplies.set(next)}>
      <BuildInfo info={upd} news={!!news} unseen={unseenNews} onwhatsnew={openWhatsNew} />
      {#if pushClient}
        <PushControl client={pushClient} />
      {/if}
      {#if approvals}
        <ApproveControl {approvals} />
      {/if}
      <button type="button" class="drawer-link" data-testid="mobile-open-addons"
        onclick={() => { addonsOpen = true; drawerOpen = false; }}>
        <span>Add-ons</span><span class="drawer-link-hint">What is hooked up to BeagleTerm</span>
      </button>
    </SettingsDrawer>
  {/if}

  {#if store && transport && addonsOpen}
    <AddonsSheet {transport} {scopes} onclose={() => (addonsOpen = false)}
      remote={onlineHosts} />
  {/if}

  {#if computerLink}
    <OverEverything onclose={closeComputerLink}>
      <PathSheet link={{ kind: 'url', url: computerLink.url }} onclose={closeComputerLink} {...computerOffer(transport, computerLink, scopes)}
        {...phoneOffer(phonePage, computerLink)} />
    </OverEverything>
  {/if}

  {#if whatsNewOpen && news}
    <WhatsNew from={news.from} to={news.to} load={givenChangelog ?? fetchChangelog} onclose={() => (whatsNewOpen = false)} />
  {/if}

  {#if store && project && !opened && !openedChat}
    {#key project.id}
      <ProjectScreen {store} transport={transport ?? undefined} {scopes} group={project} tab={projectTab} onclose={() => { project = null; projectTab = undefined; }}
        {canRun} chats={chats ?? undefined} {approvals} onscopes={readScopes} />
    {/key}
  {/if}

  {#if store && !opened}
    <UndoSnackbar pending={store.pending} onundo={(key) => store?.undoClear(key)} />
    <AcceptedSnackbar text={store.accepted} raised={store.pending.length > 0} />
  {/if}

  {#if chats && openedChat && transport && !opened}
    {#key openedChat.chatId}
      <ChatView {transport} target={openedChat} above={waitsForYou} onclose={() => chats?.close()}
        where={chatWhere(openedChat.chatId)} promptCache={store?.promptCache(`acp-${openedChat.chatId}`)}
        onresume={scopes.includes('agents') ? () => chats!.resume(openedChat) : undefined}>
        {#snippet permission(p)}
          <ChatPermission transport={transport!} {scopes} {...p} />
        {/snippet}
      </ChatView>
    {/key}
  {/if}

  {#if store && opened && transport}
    {#key opened.processId}
      <TerminalView {transport} {scopes} above={waitsForYou} name={store.look(opened.processId)?.identity.agent === CONSOLE ? `${CONSOLE.label} · ${store.look(opened.processId)!.identity.lead}` : terminalName(opened)}
        console={store.look(opened.processId)?.identity.agent === CONSOLE} onclose={() => store?.close()}
        target={{ processId: opened.processId, sessionManagerId: opened.via, agent: opened.agent }}
        takeLine={() => store?.run.takeLine(opened!.processId) ?? null} onunrun={(line) => store?.run.giveBack(line)}
        when={store.openedListed ? knownTime(opened) : null} now={store.now} promptCache={store.promptCache(opened.processId)}
        unread={opened.unread ?? 0} onmessages={() => store?.showMessages(opened!.processId)} />
    {/key}
  {/if}

  {#if store?.messagesFor}
    {#key store.messagesFor.processId}
      <MessagesSheet {store} activity={store.messagesFor} onclose={() => store?.showMessages(null)} />
    {/key}
  {/if}
</div>

<style>
  .drawer-link {
    display: flex; flex-direction: column; gap: 2px; min-height: 56px; padding: 10px 14px; border-radius: 12px; border: 1px solid var(--border);
    background: var(--surface-raised); color: var(--text-primary); font: inherit; font-size: 16px; font-weight: 600; text-align: left;
  }
  .drawer-link-hint { font-size: 14px; font-weight: 400; color: var(--text-muted); }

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

  .menu {
    width: 44px;
    height: 44px;
    margin-left: -10px;
    display: inline-grid;
    place-items: center;
    border: none;
    border-radius: 10px;
    background: transparent;
    color: var(--text-primary);
    flex: none;
  }

  .dock {
    display: flex;
    flex: none;
    border-top: 1px solid var(--border);
    background: var(--surface-raised);
    padding: 4px calc(8px + env(safe-area-inset-right)) calc(4px + env(safe-area-inset-bottom)) calc(8px + env(safe-area-inset-left));
  }

  .dock-btn {
    position: relative;
    flex: 1;
    min-height: 56px;
    display: flex;
    flex-direction: column;
    align-items: center;
    justify-content: center;
    gap: 2px;
    border: none;
    border-radius: 12px;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    font-size: 12px;
    font-weight: 600;
    -webkit-tap-highlight-color: transparent;
  }

  .dock-btn[aria-pressed='true'] {
    color: var(--text-primary);
    background: var(--surface-overlay);
  }

  .dock-btn .count {
    position: absolute;
    top: 4px;
    left: calc(50% + 8px);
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

  .chip {
    padding: 2px 8px;
    border-radius: 999px;
    font-size: 12px;
    font-weight: 600;
    white-space: nowrap;
    background: var(--intent-success-bg, var(--surface-overlay));
    color: var(--text-primary);
  }

  button.chip {
    border: none;
    font-family: inherit;
    min-height: 28px;
  }

  .news-dot {
    position: absolute;
    top: 8px;
    left: calc(50% + 8px);
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--accent, var(--intent-info));
  }

  .chip.pending {
    background: var(--intent-warning-bg, var(--surface-overlay));
  }

  .refresh {
    position: relative;
  }

  /* A new version is ready and waits for the user to finish: a dot on Refresh, nothing more. */
  .refresh[data-update='ready']::after {
    content: '';
    position: absolute;
    top: 9px;
    right: 9px;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--accent, var(--intent-info));
  }

  .gate.over {
    position: fixed;
    inset: 0;
    z-index: 15;
    background: var(--surface-base);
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

  /* A phone on its side is 390 px high or less: at their upright size the bar and the tabs took 130 of them, and a
     question's first answer was below the fold. Slimmer bars, the tabs' words beside their icons, less air. The
     fingers' sizes stay: 44 px and up. */
  @media (orientation: landscape) and (max-height: 500px) {
    .bar {
      padding-top: calc(2px + env(safe-area-inset-top));
      padding-bottom: 2px;
    }
    h1 { font-size: 17px; }
    .dock { padding-top: 2px; padding-bottom: calc(2px + env(safe-area-inset-bottom)); }
    .dock-btn { flex-direction: row; gap: 8px; min-height: 44px; }
    .dock-btn .count { position: static; }
    .news-dot { left: calc(50% + 40px); }
    .scroll { gap: 10px; padding-top: 4px; }
    /* Takes back exactly the room above and below it, as upright. */
    .pull { margin: -4px 0 -10px; }
  }
</style>
