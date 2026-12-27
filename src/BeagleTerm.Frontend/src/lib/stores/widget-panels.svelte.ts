import { telemetryStore } from './telemetry.svelte';
import { flushSync } from 'svelte';
import { send } from '$lib/stores/messages';
import type { WidgetKind } from '$lib/types';
import { sameGitTarget, type GitTarget } from '$lib/stores/git';
import type { PanelArgs } from '$lib/stores/widget-refill';
import { panelKinds, type PanelClient } from '$lib/stores/widget-panel-kinds.svelte';
import { nextRead, type PanelRead } from '$lib/utils/read-order';

/** Attachment kind for a widget panel. Mirrors `DesktopAttachmentKinds.Widget`. */
const WIDGET_ATTACHMENT_KIND = 'widget';

/**
 * True when a panel of this kind can survive a restart.
 *
 * A restored panel starts with no data — the contents were never worth storing, since they are a
 * snapshot of a repository that has moved on — and re-derives them (stores/widget-refill.ts). A
 * kind that cannot would come back permanently blank, which is worse than not restoring it at all.
 * `gitDag` and `gitBlame` qualify because the panel carries the arguments their command ran with
 * (`WidgetPanel.args`); a blame panel whose object named no file has none, and is not persisted.
 */
export function isPersistablePanelKind(kind: WidgetKind): boolean {
  // Asked of the kind registry: git and code kinds are built in, plugins may register more.
  return panelKinds.isPersistable(kind);
}

/** The shape stored in the attachment payload. Read back by `restore`. */
interface WidgetPanelPayload {
  widgetKind: WidgetKind;
  repoPath: string;
  /** Frozen panels come back frozen: Disconnect is a decision, not a transient UI state. */
  connected: boolean;
  /** What the contents were made with (DAG count, blame file and lines). See widget-refill.ts. */
  args?: PanelArgs | null;
}

/** One attachment as the layout returns it. */
export interface WidgetAttachment {
  id: string;
  kind: string;
  ownerProcessId?: string | null;
  payload?: Partial<WidgetPanelPayload> | null;
}

/**
 * Widget panels: rich views (git status, DAG, bisect, conflicts) that live beside the terminals on
 * a desktop rather than inside one execution's output.
 *
 * ## Identity is (session, repo, kind)
 *
 * A panel is bound to the repository it was **spawned from**, and stays there. Running the same
 * command again in the same working tree refreshes the panel that already exists; running it after
 * a `cd` — or on another host — spawns a second panel next to the first. Binding to "the active
 * desktop's session" instead would make a panel silently change repository underneath the user
 * while still showing the old title, which is the failure this identity rule exists to prevent.
 *
 * ## Frozen is not closed
 *
 * `disconnect()` stops the panel querying and marks its contents stale; the data stays on screen
 * and `reconnect()` resumes against the same target. `close()` removes it. They are separate
 * controls because they answer different questions — "stop this talking to my repo" and "I am done
 * looking at this" — and collapsing them means the only way to stop the traffic is to lose the view.
 *
 * ## Lifetime
 *
 * Per desktop, and persisted by the server-owned layout as a desktop ATTACHMENT — the same
 * mechanism inline PTYs and agent chats use. What is stored is the BINDING, never the contents:
 * a panel's data is a snapshot of a repository that will have moved on, so it is re-derived on
 * restore instead. Only kinds that can re-derive their own contents are persisted at all.
 */
export interface WidgetPanel {
  /**
   * Stable per panel: the keyed-each key, the close/disconnect handle, AND the attachment id the
   * layout stores it under, so a panel keeps its identity across a restart.
   */
  readonly id: string;
  readonly kind: WidgetKind;
  /**
   * Live binding. `sessionManagerId` is re-derived on restore from {@link ownerProcessId} — a
   * session manager id is minted per connect and means nothing after a restart, whereas the
   * process id is persisted by the layout and survives.
   */
  target: GitTarget;
  /**
   * The desktop process whose session spawned this panel. The durable half of the binding.
   *
   * Mutable, not fixed at construction: a panel restored with a dropped/unresolved owner (see
   * `restore`) is adopted by a later `spawnOrRefresh` for the same (repoPath, kind) rather than
   * left frozen forever beside a duplicate — see the `frozenUnowned` branch below.
   */
  ownerProcessId: string | null;
  /** The most recent payload for this panel. Retained while frozen so the view survives. */
  data: Record<string, unknown>;
  /**
   * The arguments `data` was made with, for the kinds whose command takes some (gitDag, gitBlame);
   * null otherwise. Persisted with the binding, so a restart can re-derive the same contents.
   */
  args: PanelArgs | null;
  /**
   * False once disconnected. The data on screen is then a snapshot, not live.
   *
   * Live state, not intent: a restored panel whose session has not connected yet is also
   * `false` here, because it has nowhere to send a request. See {@link wantsConnection}.
   */
  connected: boolean;
  /**
   * What the USER decided — the half of `connected` that is persisted. Disconnect clears it and
   * Reconnect sets it; an unresolvable binding at restore does not touch it. Keeping the two
   * apart is what stops a panel that was merely frozen-while-waiting from being persisted as
   * frozen-by-choice and coming back frozen on every reload after.
   */
  wantsConnection: boolean;
  /** True when a refresh arrived for a frozen panel and was not applied. */
  stale: boolean;
  /**
   * Why the panel's own fetch of its contents failed, or null. A restored panel starts empty and
   * refills itself; a failed refill used to leave it blank and silent, indistinguishable from a
   * clean repository. Cleared when data arrives. Reconnect is the retry.
   */
  loadError: string | null;
  /**
   * Bound to `target`, shared with the widget so its own calls are frozen too. Replaced (not
   * mutated) when a restored panel is re-bound to a new session — the client captures its target.
   */
  client: PanelClient;
}

/** Short repo label for a panel title: the last path segment, or the whole path if there is none. */
export function repoLabel(repoPath: string): string {
  const trimmed = repoPath.replace(/[/\\]+$/, '');
  const idx = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  return idx >= 0 ? trimmed.slice(idx + 1) || trimmed : trimmed;
}

/** Persisted args, read defensively: the layout hands back whatever was stored. */
function readArgs(raw: unknown): PanelArgs | null {
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return null;
  const out: PanelArgs = {};
  for (const [k, v] of Object.entries(raw as Record<string, unknown>)) {
    if (typeof v === 'string' || typeof v === 'number' || typeof v === 'boolean') out[k] = v;
  }
  return Object.keys(out).length ? out : null;
}

function createWidgetPanelStore() {
  // desktopId -> panels, in spawn order.
  let byDesktop = $state<Map<string, WidgetPanel[]>>(new Map());

  function panelsFor(desktopId: string | null): WidgetPanel[] {
    if (!desktopId) return [];
    return byDesktop.get(desktopId) ?? [];
  }

  function replace(desktopId: string, panels: WidgetPanel[]): void {
    const next = new Map(byDesktop);
    if (panels.length === 0) next.delete(desktopId);
    else next.set(desktopId, panels);
    byDesktop = next;
  }

  /**
   * Tell the layout this panel exists, so a restart brings it back. Only the binding is stored;
   * the contents are not, because they are a snapshot of a repository that will have moved on by
   * the time anyone sees them again.
   *
   * `ownerProcessId` is the durable half of the binding. A `sessionManagerId` is minted per
   * connect and is meaningless after a restart, so persisting it would restore a panel pointing at
   * a session that no longer exists; the process id is persisted by the layout and is re-resolved
   * to whatever session manager that process ends up with.
   */
  function persist(desktopId: string, panel: WidgetPanel): void {
    if (!panelKinds.refillRequest(panel.kind, panel.args)) return;
    send('desktop:recordAttachment', {
      desktopId,
      id: panel.id,
      kind: WIDGET_ATTACHMENT_KIND,
      ownerProcessId: panel.ownerProcessId ?? undefined,
      payload: {
        widgetKind: panel.kind,
        repoPath: panel.target.repoPath,
        // The decision, not the live state: a panel waiting on its session is not one the
        // user froze, and persisting it as frozen would make every reload after come back frozen.
        connected: panel.wantsConnection,
        ...(panel.args ? { args: { ...panel.args } } : {})
      } satisfies WidgetPanelPayload
    });
  }

  function forget(panel: WidgetPanel): void {
    if (!isPersistablePanelKind(panel.kind)) return;
    send('desktop:forgetAttachment', { id: panel.id });
  }

  /**
   * A panel restored with a dropped or never-resolved owner comes back frozen at
   * `sessionManagerId: ''` (see `restore`) — it can never again match `sameGitTarget` against a
   * live session, so every later spawn for the same repository stacked a duplicate panel beside
   * it instead of thawing the one already there. Adopt it: rebind to the new owner/session
   * rather than duplicating — but only an OWNERLESS panel or one owned by this same process. A
   * panel whose owner simply has not reconnected yet also sits at sessionManagerId '', and a
   * spawn from another process (or another host whose repoPath string happens to match, ~/app
   * on WSL and on SSH) taking it over is a theft, not a thaw. Nor does adoption revive the
   * connection: a panel the user froze stays frozen on its new binding.
   */
  function adopt(desktopId: string, kind: WidgetKind, target: GitTarget, ownerProcessId: string | null): WidgetPanel | null {
    const panel = panelsFor(desktopId).find(
      (p) => p.kind === kind && p.target.repoPath === target.repoPath && !p.target.sessionManagerId
        && (p.ownerProcessId == null || p.ownerProcessId === ownerProcessId)
    );
    if (!panel) return null;
    panel.client.dispose();
    const client = panelKinds.createClient(kind, target);
    if (!panel.wantsConnection) client.disconnect();
    flushSync(() => {
      panel.ownerProcessId = ownerProcessId ?? panel.ownerProcessId;
      panel.target = target;
      panel.client = client;
      panel.connected = panel.wantsConnection;
    });
    return panel;
  }

  /**
   * Spawn a panel, or refresh the one already showing this (session, repo, kind).
   *
   * A refresh that arrives while the panel is frozen is **not** applied — it is recorded as
   * staleness. Overwriting frozen contents would make Disconnect mean nothing: the user asked the
   * panel to stop changing.
   */
  function spawnOrRefresh(
    desktopId: string,
    kind: WidgetKind,
    target: GitTarget,
    data: Record<string, unknown>,
    ownerProcessId: string | null = null
  ): WidgetPanel {
    telemetryStore.note('panel.widget');
    const existing = panelsFor(desktopId).find(
      (p) => p.kind === kind && sameGitTarget(p.target, target)
    );

    if (existing) {
      const args = panelKinds.argsOf(kind, data);
      const argsChanged = existing.connected && !!args && JSON.stringify(args) !== JSON.stringify(existing.args);
      flushSync(() => {
        if (existing.connected) {
          noteShown(existing.id, nextRead());
          existing.data = data;
          existing.stale = false;
          if (argsChanged) existing.args = args;
        } else {
          existing.stale = true;
        }
      });
      // `Get-GitBlame other.ts` in the same repo refreshes this panel onto another file.
      if (argsChanged) persist(desktopId, existing);
      return existing;
    }

    const adopted = adopt(desktopId, kind, target, ownerProcessId);
    if (adopted) {
      flushSync(() => {
        if (adopted.connected) {
          adopted.data = data;
          adopted.args = panelKinds.argsOf(kind, data) ?? adopted.args;
          adopted.stale = false;
        } else {
          adopted.stale = true;
        }
      });
      persist(desktopId, adopted);
      return adopted;
    }

    const panel: WidgetPanel = $state({
      id: crypto.randomUUID(),
      kind,
      target,
      ownerProcessId,
      data,
      args: panelKinds.argsOf(kind, data),
      connected: true,
      wantsConnection: true,
      stale: false,
      loadError: null,
      client: panelKinds.createClient(kind, target)
    });

    flushSync(() => replace(desktopId, [...panelsFor(desktopId), panel]));
    persist(desktopId, panel);
    return panel;
  }

  /**
   * Rebuild this desktop's panels from the attachments the layout returned.
   *
   * `resolveSessionManagerId` maps a persisted process id to the session manager that process now
   * has. A panel whose owner is gone — or whose session has not connected — comes back **frozen**
   * rather than being dropped: a binding we cannot resolve right now is not proof the repository
   * is gone, and deleting layout state on a failed restore is what eroded desktops to nothing
   * before. The user can close it, or reconnect once the session is back.
   */
  function restore(
    desktopId: string,
    attachments: readonly WidgetAttachment[],
    resolveSessionManagerId: (ownerProcessId: string | null) => string | undefined
  ): void {
    const restored: WidgetPanel[] = [];

    for (const attachment of attachments) {
      if (attachment.kind !== WIDGET_ATTACHMENT_KIND) continue;
      const payload = attachment.payload;
      const widgetKind = payload?.widgetKind;
      const repoPath = payload?.repoPath;
      // A binding with no repository cannot be re-established, and guessing one from the session
      // cwd is the exact failure the binding exists to prevent.
      if (!widgetKind || !repoPath) continue;
      const args = readArgs(payload?.args);
      // A kind nobody has registered (a plugin not loaded yet) is skipped, not forgotten: the
      // attachment stays in the layout for the next restore that knows the kind.
      if (!panelKinds.refillRequest(widgetKind, args)) continue;

      const ownerProcessId = attachment.ownerProcessId ?? null;
      const sessionManagerId = resolveSessionManagerId(ownerProcessId);
      const target: GitTarget = { sessionManagerId: sessionManagerId ?? '', repoPath };

      const client = panelKinds.createClient(widgetKind, target);
      // Frozen if the user froze it, and also if we could not resolve its session — a panel with
      // no session must not sit there issuing requests that cannot be routed. The two are kept
      // apart: `wantsConnection` is the user's decision and is what gets persisted; `connected`
      // is whether the panel can talk right now. Restore runs before sessions finish connecting,
      // so "not resolvable yet" is the common case, and bindSession thaws it once the owner
      // process has its session.
      const wantsConnection = payload?.connected ?? true;
      const connected = wantsConnection && !!sessionManagerId;
      if (!connected) client.disconnect();

      const panel: WidgetPanel = $state({
        id: attachment.id,
        kind: widgetKind,
        target,
        ownerProcessId,
        // Contents are re-derived, never restored — see widget-refill.ts.
        data: panelKinds.pointing(widgetKind, args) ?? {},
        args,
        connected,
        wantsConnection,
        // Nothing on screen yet, so there is nothing to have gone stale.
        stale: false,
        loadError: null,
        client
      });
      restored.push(panel);
    }

    if (restored.length === 0) return;

    // Restored panels replace rather than append: restore runs once per desktop, and a second run
    // (a reconnect that re-reads the layout) must not double them.
    const existing = panelsFor(desktopId).filter(
      (p) => !restored.some((r) => r.id === p.id)
    );
    flushSync(() => replace(desktopId, [...existing, ...restored]));

    for (const panel of restored) {
      if (panel.connected) void refill(desktopId, panel);
    }
  }

  /** Panel id → the read (`nextRead`) its contents are from. An answer to an earlier one is older, and is dropped. */
  const shown = new Map<string, number>();
  /** Panel id → the read that fetches the scope it was just given: until it lands, the screen has the scope before. */
  const rescoping = new Map<string, number>();
  function noteShown(panelId: string, asked: number): void {
    shown.set(panelId, asked);
    rescoping.delete(panelId);
  }
  function forgetReads(panelId: string): void {
    shown.delete(panelId);
    rescoping.delete(panelId);
  }

  /**
   * Fetch a restored panel's contents. Failure keeps the panel rather than closing it: the panel
   * is a binding the user asked for, and one failed read does not mean the repository is gone.
   * But it is RECORDED (`loadError`), so the panel says it could not load instead of sitting
   * there blank, and Reconnect retries it.
   */
  async function refill(desktopId: string, panel: WidgetPanel): Promise<void> {
    const request = panelKinds.refillRequest(panel.kind, panel.args);
    if (!request) return;
    const { client, args } = panel;
    const asked = nextRead();
    if (rescoping.has(panel.id)) rescoping.set(panel.id, asked);
    const outcome = await client.call<Record<string, unknown>>(request.method, request.params);
    if (outcome.ok) {
      applyData(desktopId, panel.id, panelKinds.normalize(panel.kind, outcome.value, args), { asked });
      return;
    }
    if (rescoping.get(panel.id) === asked) rescoping.delete(panel.id);
    // Something asked for later is on screen: this one's failure is no longer the panel's.
    if (asked < (shown.get(panel.id) ?? 0)) return;
    // Aborted means the panel was frozen, re-bound or closed under the call — that act explains
    // the missing contents, and a re-bound panel has already started its own refill.
    if (outcome.error.code === 'aborted' || panel.client !== client || !panel.connected) return;
    if (!find(desktopId, panel.id)) return;
    panel.loadError = outcome.error.message;
    if (panel.data.pending) panel.data = { ...panel.data, pending: 'failed' };
    flushSync();
  }

  function find(desktopId: string, panelId: string): WidgetPanel | undefined {
    return panelsFor(desktopId).find((p) => p.id === panelId);
  }

  /**
   * Re-point a restored panel at the session its owning process ended up with. Restore runs before
   * sessions finish connecting, so a panel can be created frozen and adopted a moment later — and
   * adopting it THAWS it if the user never froze it. Binding does not decide for the user: a panel
   * they disconnected stays disconnected on its new session.
   */
  function bindSession(desktopId: string, ownerProcessId: string, sessionManagerId: string): void {
    for (const panel of panelsFor(desktopId)) {
      if (panel.ownerProcessId !== ownerProcessId) continue;
      if (panel.target.sessionManagerId === sessionManagerId) continue;

      flushSync(() => {
        panel.target = { ...panel.target, sessionManagerId };
      });
      // The client captured the old target, so it is replaced rather than mutated.
      panel.client.dispose();
      const client = panelKinds.createClient(panel.kind, panel.target);
      if (!panel.wantsConnection) client.disconnect();
      flushSync(() => {
        panel.client = client;
        // Resolvable now, so the live state follows the user's decision. This must land before
        // persist(): the persisted flag is `wantsConnection`, but the refill below is gated on
        // `connected`, and a thawed panel with no contents is the bug this exists to fix.
        panel.connected = panel.wantsConnection;
      });
      if (panel.connected) void refill(desktopId, panel);
      persist(desktopId, panel);
    }
  }

  /**
   * Apply a payload the panel's own widget just fetched (a refresh after staging, say). The panel
   * owns `data`; a widget that kept its own copy would drift from the one a later `git status` in
   * the terminal writes here.
   */
  function applyData(desktopId: string, panelId: string, data: Record<string, unknown>, read?: PanelRead): void {
    const panel = find(desktopId, panelId);
    if (!panel) return;
    if (read) {
      if (read.asked < (shown.get(panelId) ?? 0)) return;
      if (read.automatic && rescoping.has(panelId)) return;
      noteShown(panelId, read.asked);
    }
    // A widget that re-scoped itself (a code summary narrowed to one module) changed what its
    // contents were made with; the binding's args follow, so a restart restores that scope.
    const args = panel.connected ? panelKinds.argsOf(panel.kind, data) : null;
    const argsChanged = panel.connected && JSON.stringify(args) !== JSON.stringify(panel.args)
      && panelKinds.isPersistable(panel.kind) && !!panelKinds.refillRequest(panel.kind, args);
    if (panel.connected) {
      panel.data = data;
      panel.stale = false;
      panel.loadError = null;
      if (argsChanged) panel.args = args;
    } else {
      panel.stale = true;
    }
    flushSync();
    if (argsChanged) persist(desktopId, panel);
  }

  /**
   * Open a panel that has no payload to start from — a Code Summary from the go-to overlay, a
   * module's summary from the module map — and let it fetch its own contents. The same identity
   * rule as {@link spawnOrRefresh}: an existing (session, root, kind) panel is re-scoped to
   * `args` and refilled rather than duplicated.
   */
  function open(
    desktopId: string,
    kind: WidgetKind,
    target: GitTarget,
    args: PanelArgs | null = null,
    ownerProcessId: string | null = null
  ): WidgetPanel {
    telemetryStore.note('panel.widget');
    const bound = panelsFor(desktopId).find((p) => p.kind === kind && sameGitTarget(p.target, target));
    const existing = bound ?? adopt(desktopId, kind, target, ownerProcessId);
    if (existing) {
      const pointing = panelKinds.pointing(kind, args);
      const changed = !!pointing || JSON.stringify(args) !== JSON.stringify(existing.args);
      if (changed) {
        existing.args = args;
        if (pointing) existing.data = { ...existing.data, ...pointing };
        // Every read out now is of the scope before.
        const now = nextRead();
        noteShown(existing.id, now);
        if (existing.connected) rescoping.set(existing.id, now);
        // Frozen: it keeps what it shows, and Reconnect loads what was asked for.
        else existing.stale = true;
        flushSync();
      }
      if (changed || !bound) persist(desktopId, existing);
      if (existing.connected) void refill(desktopId, existing);
      return existing;
    }
    const panel: WidgetPanel = $state({
      id: crypto.randomUUID(),
      kind,
      target,
      ownerProcessId,
      data: panelKinds.pointing(kind, args) ?? {},
      args,
      connected: true,
      wantsConnection: true,
      stale: false,
      loadError: null,
      client: panelKinds.createClient(kind, target)
    });
    replace(desktopId, [...panelsFor(desktopId), panel]);
    flushSync();
    persist(desktopId, panel);
    void refill(desktopId, panel);
    return panel;
  }

  /** Freeze: stop querying, keep what is on screen. Persisted, so it survives a restart. */
  function disconnect(desktopId: string, panelId: string): void {
    const panel = find(desktopId, panelId);
    // A panel waiting for its host can be frozen too: the user's decision, kept across its host coming back.
    if (!panel || (!panel.connected && !panel.wantsConnection)) return;
    panel.client.disconnect();
    flushSync(() => {
      panel.connected = false;
      panel.wantsConnection = false;
    });
    persist(desktopId, panel);
  }

  /**
   * Resume against the same target, or retry a connected panel whose load failed. Staleness and
   * the load error clear when fresh data actually arrives.
   */
  function reconnect(desktopId: string, panelId: string): void {
    const panel = find(desktopId, panelId);
    if (!panel || (panel.connected && !panel.loadError)) return;
    panel.client.connect();
    flushSync(() => {
      panel.connected = true;
      panel.wantsConnection = true;
    });
    persist(desktopId, panel);
    void refill(desktopId, panel);
  }

  /**
   * Re-derive a live panel's contents now (`window.call panel refresh`). The same refill restore
   * and Reconnect use. Answers why not: a frozen panel stays frozen (Disconnect is the user's
   * decision), and a kind whose binding cannot re-derive its contents has nothing to refresh with.
   */
  function refresh(desktopId: string, panelId: string): 'ok' | 'not-found' | 'frozen' | 'not-refillable' {
    const panel = find(desktopId, panelId);
    if (!panel) return 'not-found';
    if (!panel.connected) return 'frozen';
    if (!panelKinds.refillRequest(panel.kind, panel.args)) return 'not-refillable';
    void refill(desktopId, panel);
    return 'ok';
  }

  /** Remove the panel and release its client. Disposal is what stops a late reply landing. */
  function close(desktopId: string, panelId: string): void {
    const panel = find(desktopId, panelId);
    if (!panel) return;
    panel.client.dispose();
    forgetReads(panelId);
    flushSync(() => replace(desktopId, panelsFor(desktopId).filter((p) => p.id !== panelId)));
    forget(panel);
  }

  /**
   * Drop every panel on a desktop — used when the desktop itself is removed. The layout cascades
   * its attachments when the desktop row goes, so this does not forget them one by one.
   */
  function closeDesktop(desktopId: string): void {
    for (const panel of panelsFor(desktopId)) {
      panel.client.dispose();
      forgetReads(panel.id);
    }
    flushSync(() => replace(desktopId, []));
  }

  /**
   * Drop all in-memory panels without touching what is persisted. This is teardown, not closing:
   * a reload must not be able to erase the layout on its way out.
   */
  function reset(): void {
    for (const panels of byDesktop.values()) {
      for (const panel of panels) panel.client.dispose();
    }
    shown.clear();
    rescoping.clear();
    flushSync(() => {
      byDesktop = new Map();
    });
  }

  return {
    /** Every desktop's panels, replaced whole on each write. The rail's panels splitter reads it (§2.5). */
    get byDesktop(): ReadonlyMap<string, readonly WidgetPanel[]> { return byDesktop; },
    panelsFor,
    spawnOrRefresh,
    open,
    restore,
    bindSession,
    applyData,
    disconnect,
    reconnect,
    refresh,
    close,
    closeDesktop,
    reset
  };
}

export const widgetPanelStore = createWidgetPanelStore();
