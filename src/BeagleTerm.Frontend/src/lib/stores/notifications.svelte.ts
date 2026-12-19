import { flushSync } from 'svelte';
import { on, send } from '$lib/stores/messages';
import type {
  FrontendNotification, NotificationNewPayload, NotificationListPayload, NotificationDemand,
  NotificationOrigin, NotificationScope, NotificationPayload
} from '$lib/types';
import type { NotificationTarget } from '$lib/stores/notification-target';
import {
  defaultSummary, joinsGroup, memberCount, mergeMember, strongerDemand, worseSeverity,
  type CoalesceClock, type CoalesceMember, type CoalesceSummary
} from '$lib/utils/notification-coalesce';

/**
 * Resolving and going to a notification's source. Registered from App.svelte: it needs the desktop
 * store, which already imports this one.
 */
export interface SourceFocus {
  resolve(n: FrontendNotification): NotificationTarget;
  focus(target: Extract<NotificationTarget, { kind: 'focus' }>): void;
}

/** Options every frontend raiser can pass. */
export interface RaiseOptions {
  severity?: FrontendNotification['severity'];
  demand?: NotificationDemand;
  groupKey?: string;
  /**
   * One fact, one entry: raised again under the same key, the earlier entry is replaced in place and
   * counted (`FrontendNotification.dedupeKey`). Use it for a condition that can be reported repeatedly
   * ("the replace question on host X expired"), where every raise is the same thing to the user.
   */
  dedupeKey?: string;
  /** What it is about, at the widest (`NotificationScope`). */
  scope?: NotificationScope;
  /** What this is about, when the raiser knows — gives the toast and drawer entry a "Go to". */
  origin?: NotificationOrigin;
  /**
   * Coalesce rather than count: with a `groupKey`, this report is one member of a burst (a host),
   * and the burst is ONE toast and ONE drawer entry, updated in place as members arrive, listing
   * each (`notification-coalesce.ts`). Same member id merges into its line.
   */
  member?: CoalesceMember;
  /** Says the burst in one sentence from its members. Defaults to the title plus their names. */
  summarize?: CoalesceSummary;
  /** Typed content the toast renders an action for (`serverReady` → Open), as a backend notification carries. */
  payload?: NotificationPayload;
}

const MAX_NOTIFICATIONS = 200;
const MAX_TOASTS = 3;
const DEFAULT_DISMISS_MS = 5000;
const ERROR_DISMISS_MS = 10000;

/**
 * How long a group stays open for new members to join it.
 *
 * Long enough to swallow a burst that is really one event — fifteen port forwards, six startup
 * reconnects — and short enough that two things the user actually did separately stay separate.
 */
const GROUP_WINDOW_MS = 2500;

export interface Toast {
  id: string;
  notification: FrontendNotification;
  timeoutId: ReturnType<typeof setTimeout>;
  /** When this toast (or its group) opened — the anchor for the grouping window. */
  openedAt: number;
}

class NotificationStore {
  notifications = $state<FrontendNotification[]>([]);
  toasts = $state<Toast[]>([]);
  /**
   * Events that arrived while the visible slots were full. Surfaced as "+N more" so a burst
   * says how much it is hiding instead of pretending it was three events.
   */
  overflowCount = $state(0);
  unreadCount = $derived(this.notifications.filter((n) => !n.read).length);
  errorCount = $derived(this.notifications.filter((n) => n.severity === 'error').length);
  hasInputRequests = $derived(this.notifications.some((n) => n.severity === 'inputRequired'));

  /** Open coalesced groups, by group key: the entry they update and their window's clock. */
  private groups = new Map<string, { notificationId: string; clock: CoalesceClock }>();

  private _initialized = false;
  private _unsubs: (() => void)[] = [];

  initialize() {
    if (this._initialized) return;
    this._initialized = true;

    this._unsubs.push(
      on<NotificationNewPayload>('notification:new', (payload) => {
        const notification = this.insert({ ...payload, read: false });
        this.addToast(notification);
        // A WebSocket handler is outside every Svelte event: without this the toast and the
        // drawer waited for the next unrelated event to paint (flush-sync rule).
        flushSync();
      }),

      on<NotificationListPayload>('notification:list', (payload) => {
        this.notifications = payload.notifications.map((n) => ({ ...n, read: true }));
        flushSync();
      })
    );

    // Request initial notification list
    send('notification:list', {});
  }

  private sourceFocus: SourceFocus | null = null;

  setSourceFocus(f: SourceFocus | null) {
    this.sourceFocus = f;
  }

  /**
   * Where this notification's source is NOW. Called from the toast and drawer templates, so it
   * re-resolves as desktops switch, detach and close; `none` until a resolver is registered.
   */
  targetOf(n: FrontendNotification): NotificationTarget {
    return this.sourceFocus?.resolve(n) ?? { kind: 'none' };
  }

  /**
   * Goes to the source of a notification — named by notification id or by the id of the toast
   * showing it — then closes its toast and marks it read: having gone to look is the
   * acknowledgement. Returns false, and changes nothing, when the source cannot be reached; the
   * UI offers no action in that case, so this is the guard against a stale click, not a path.
   */
  focusSource(id: string): boolean {
    const toast = this.toasts.find((t) => t.id === id || t.notification.id === id);
    const n = toast?.notification ?? this.notifications.find((x) => x.id === id);
    if (!n) return false;
    const target = this.targetOf(n);
    if (target.kind !== 'focus') return false;
    this.sourceFocus?.focus(target);
    if (toast) this.dismissToast(toast.id);
    this.markRead(n.id);
    return true;
  }

  /**
   * Puts an entry at the top of the list, capped at MAX_NOTIFICATIONS. An entry with a `dedupeKey`
   * that is already listed REPLACES that entry and keeps its id — so its toast, its "Go to" and a
   * click already on its way still name it — counting the repeat. Returns what was stored.
   */
  private insert(notification: FrontendNotification): FrontendNotification {
    const key = notification.dedupeKey;
    const prior = key ? this.notifications.find((n) => n.dedupeKey === key) : undefined;
    const stored: FrontendNotification = prior
      ? { ...notification, id: prior.id, read: false, repeatCount: (prior.repeatCount ?? 1) + 1 }
      : notification;
    const rest = prior ? this.notifications.filter((n) => n !== prior) : this.notifications;
    this.notifications = [stored, ...rest].slice(0, MAX_NOTIFICATIONS);
    return stored;
  }

  private addToast(notification: FrontendNotification) {
    const demand = notification.demand ?? 'Outcome';

    // Ambient is state, not an event: it belongs in the drawer or sidebar that already shows
    // that state, and it was the bulk of the noise — every listener appearing produced a toast
    // that shoved an earlier one off screen.
    if (demand === 'Ambient') return;

    // A Blocked notification is never routed to the tab light from here. Whether a terminal is
    // waiting on the user is the session daemon's verdict (`process.activity` →
    // `process-attention.ts`), which also says when it stops; a notification only says it once,
    // and lighting a tab from one is how terminal output that merely contained "y/n" turned a
    // working desktop orange. One that arrives anyway keeps a toast that never fades (armDismiss).

    // The same fact again: its toast, if one is up, shows the latest wording and starts its timer
    // over, rather than a second toast for the same thing.
    if (notification.dedupeKey) {
      const shown = this.toasts.find((t) => t.notification.dedupeKey === notification.dedupeKey);
      if (shown) {
        clearTimeout(shown.timeoutId);
        this.toasts = this.toasts.map((t) =>
          t.id === shown.id
            ? { ...t, notification, timeoutId: this.armDismiss(notification, shown.id) }
            : t
        );
        return;
      }
    }

    // Collapse into an open group rather than adding a second toast. The count is what makes a
    // burst readable: "3 ports forwarded" instead of three toasts racing each other.
    const key = notification.groupKey;
    if (key) {
      const open = this.toasts.find(
        (t) => t.notification.groupKey === key && Date.now() - t.openedAt < GROUP_WINDOW_MS
      );
      if (open) {
        clearTimeout(open.timeoutId);
        const merged: FrontendNotification = {
          ...notification,
          groupCount: (open.notification.groupCount ?? 1) + 1
        };
        this.toasts = this.toasts.map((t) =>
          t.id === open.id
            ? { ...t, notification: merged, timeoutId: this.armDismiss(merged, open.id) }
            : t
        );
        return;
      }
    }

    this.pushToast(notification);
  }

  /** Shows a notification as a new toast, without looking for a group to join. */
  private pushToast(notification: FrontendNotification) {
    if ((notification.demand ?? 'Outcome') === 'Ambient') return;
    const timeoutId = this.armDismiss(notification, notification.id);

    const toast: Toast = {
      id: notification.id,
      notification,
      timeoutId,
      openedAt: Date.now()
    };

    // Overflow COLLAPSES rather than evicting. Prepending and slicing to MAX_TOASTS dropped
    // toasts 4..n before their timer ever ran, so a burst of fifteen showed a flicker and left
    // the last three — the earlier ones were never readable at all. Keeping the oldest visible
    // and counting the rest is the honest version.
    const next = [toast, ...this.toasts];
    if (next.length > MAX_TOASTS) {
      for (const dropped of next.slice(MAX_TOASTS)) clearTimeout(dropped.timeoutId);
      this.overflowCount += next.length - MAX_TOASTS;
    }
    this.toasts = next.slice(0, MAX_TOASTS);
  }

  /** Arms the auto-dismiss timer, returning its handle. */
  private armDismiss(notification: FrontendNotification, toastId: string) {
    // A decision is never dismissed out from under the user: it stays until acted on or
    // explicitly dismissed. Likewise a Blocked notification that could not reach the attention
    // path — the fallback toast is the only thing saying a process is stuck. Everything else
    // fades.
    const demand = notification.demand ?? 'Outcome';
    if (demand === 'Decide' || demand === 'Blocked') {
      return setTimeout(() => {}, 0);
    }

    // Determine auto-dismiss duration
    let dismissMs = DEFAULT_DISMISS_MS;
    if (notification.severity === 'error' || notification.severity === 'inputRequired') {
      dismissMs = ERROR_DISMISS_MS;
    }
    if (notification.autoDismissAfter) {
      // Parse .NET TimeSpan (e.g., "00:00:05" or number of seconds)
      const parts = notification.autoDismissAfter.split(':');
      if (parts.length === 3) {
        const secs =
          parseInt(parts[0]) * 3600 + parseInt(parts[1]) * 60 + parseFloat(parts[2]);
        dismissMs = secs * 1000;
      }
    }

    return setTimeout(() => this.dismissToast(toastId), dismissMs);
  }

  dismiss(id: string) {
    this.notifications = this.notifications.filter((n) => n.id !== id);
    this.dismissToast(id);
    send('notification:dismiss', { id });
  }

  dismissAll() {
    this.notifications = [];
    this.groups.clear();
    this.toasts.forEach((t) => clearTimeout(t.timeoutId));
    this.toasts = [];
    this.overflowCount = 0;
    send('notification:dismissAll', {});
  }

  markAllRead() {
    this.notifications = this.notifications.map((n) => ({ ...n, read: true }));
  }

  markRead(id: string) {
    if (!this.notifications.some((n) => n.id === id && !n.read)) return;
    this.notifications = this.notifications.map((n) => (n.id === id ? { ...n, read: true } : n));
  }

  /**
   * Closes a toast, named by its own id or by the id of the notification it shows. The two part
   * when a group collapses: the toast keeps the id it opened with and shows the LATEST
   * notification, so a close keyed on the notification's id found nothing — and a `Decide` toast,
   * which never fades, could not be closed at all ("Sessions interrupted" after a restore).
   */
  dismissToast(id: string) {
    const toast = this.toasts.find((t) => t.id === id || t.notification.id === id);
    if (toast) {
      clearTimeout(toast.timeoutId);
      this.toasts = this.toasts.filter((t) => t.id !== toast.id);
    }
  }

  reportError(message: string) {
    const notification: FrontendNotification = {
      id: crypto.randomUUID(),
      sourceId: 'frontend',
      source: 'frontend',
      severity: 'error',
      title: 'Render error',
      message,
      timestamp: new Date().toISOString(),
      read: false
    };
    this.addToast(this.insert(notification));
  }

  /**
   * Show a frontend-generated toast notification (not from backend).
   * Useful for connection state changes and session reconciliation.
   */
  /**
   * @param opts.demand What this asks of the user — see NotificationDemand. Defaults to
   * `Outcome`: visible and collapsible, never blocking. Callers reporting STATE should pass
   * `Ambient`, and callers reporting a failure the user must resolve should pass `Decide`.
   * @param opts.groupKey Collapses a burst into one entry with a count. Set it whenever a
   * single user action can produce several of these — a startup that reconnects six hosts is
   * one event to the user, however many it is to us.
   * @param opts.origin What it is about — a desktop, a process — when the caller knows. The toast
   * and the drawer entry then offer to go there (`notification-target.ts`).
   */
  showToast(
    title: string,
    message: string,
    severity: FrontendNotification['severity'] = 'info',
    opts: Omit<RaiseOptions, 'severity'> = {}
  ) {
    if (opts.groupKey && opts.member) {
      this.coalesce(title, message, severity, opts as RaiseOptions & { groupKey: string; member: CoalesceMember });
      return;
    }
    this.addToast(this.record(title, message, { severity, ...opts }));
  }

  /**
   * One member of a burst (see {@link RaiseOptions.member}). Joins the group's entry while its
   * window is open — the drawer entry moves to the top with the new summary, and the toast is
   * updated where it stands (or shown again, if it already faded or was closed: a new member is
   * news). The merged entry is as severe and as demanding as its worst member, so a failure in a
   * burst of successes keeps the toast up, and stays listed by name.
   */
  private coalesce(
    title: string,
    message: string,
    severity: FrontendNotification['severity'],
    opts: RaiseOptions & { groupKey: string; member: CoalesceMember }
  ) {
    const key = opts.groupKey;
    const now = Date.now();
    const summarize = opts.summarize ?? defaultSummary(title, message);
    const group = this.groups.get(key);
    const existing = group && joinsGroup(group.clock, now)
      ? this.notifications.find((n) => n.id === group.notificationId)
      : undefined;

    if (!group || !existing) {
      const members = mergeMember([], opts.member);
      const said = summarize(members);
      const origin = opts.origin ?? opts.member.origin;
      const n: FrontendNotification = {
        id: crypto.randomUUID(),
        sourceId: 'frontend',
        source: 'frontend',
        severity,
        title: said.title,
        message: said.message,
        timestamp: new Date(now).toISOString(),
        read: false,
        demand: opts.demand ?? 'Outcome',
        groupKey: key,
        groupCount: memberCount(members),
        members,
        ...(origin ? { origin } : {})
      };
      this.notifications = [n, ...this.notifications].slice(0, MAX_NOTIFICATIONS);
      this.groups.set(key, { notificationId: n.id, clock: { openedAt: now, lastAt: now } });
      this.pushToast(n);
      return;
    }

    const members = mergeMember(existing.members ?? [], opts.member);
    const said = summarize(members);
    const merged: FrontendNotification = {
      ...existing,
      title: said.title,
      message: said.message,
      severity: worseSeverity(existing.severity, severity),
      demand: strongerDemand(existing.demand ?? 'Outcome', opts.demand ?? 'Outcome'),
      members,
      groupCount: memberCount(members),
      timestamp: new Date(now).toISOString(),
      read: false
    };
    // Several things have several places to go: each member's line carries its own "Go to".
    if (members.length > 1) delete merged.origin;
    group.clock.lastAt = now;
    this.notifications = [merged, ...this.notifications.filter((n) => n.id !== existing.id)];

    const toast = this.toasts.find((t) => t.notification.id === existing.id);
    if (toast) {
      clearTimeout(toast.timeoutId);
      this.toasts = this.toasts.map((t) =>
        t.id === toast.id ? { ...t, notification: merged, timeoutId: this.armDismiss(merged, toast.id) } : t
      );
    } else {
      this.pushToast(merged);
    }
  }

  /** Where one member of a coalesced notification leads now (its own origin). */
  memberTarget(n: FrontendNotification, member: CoalesceMember): NotificationTarget {
    if (!member.origin) return { kind: 'none' };
    return this.targetOf({ ...n, origin: member.origin });
  }

  /** Goes to one member's source. Returns false, changing nothing, when it cannot be reached. */
  focusMember(notificationId: string, memberId: string): boolean {
    const n = this.notifications.find((x) => x.id === notificationId)
      ?? this.toasts.find((t) => t.notification.id === notificationId)?.notification;
    const member = n?.members?.find((m) => m.id === memberId);
    if (!n || !member) return false;
    const target = this.memberTarget(n, member);
    if (target.kind !== 'focus') return false;
    this.sourceFocus?.focus(target);
    return true;
  }

  /**
   * Put an entry in the drawer WITHOUT a toast. For signals already delivered another way — the
   * attention path (tab flash, OS notification) records what it raised here, so the drawer is the
   * one history of everything the app told the user, whichever way it was told.
   */
  record(title: string, message: string, opts: RaiseOptions = {}): FrontendNotification {
    const notification: FrontendNotification = {
      id: crypto.randomUUID(),
      sourceId: 'frontend',
      source: 'frontend',
      severity: opts.severity ?? 'info',
      title,
      message,
      timestamp: new Date().toISOString(),
      read: false,
      demand: opts.demand ?? 'Outcome',
      groupKey: opts.groupKey,
      ...(opts.dedupeKey ? { dedupeKey: opts.dedupeKey } : {}),
      ...(opts.scope ? { scope: opts.scope } : {}),
      ...(opts.origin ? { origin: opts.origin } : {}),
      ...(opts.payload ? { payload: opts.payload } : {})
    };
    return this.insert(notification);
  }

  destroy() {
    this._unsubs.forEach((u) => u());
    this._unsubs = [];
    this.sourceFocus = null;
    this.toasts.forEach((t) => clearTimeout(t.timeoutId));
    this._initialized = false;
  }
}

export const notificationStore = new NotificationStore();
