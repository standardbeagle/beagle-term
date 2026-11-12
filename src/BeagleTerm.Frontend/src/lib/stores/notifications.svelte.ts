import { on, send } from '$lib/stores/messages';
import type {
  FrontendNotification, NotificationNewPayload, NotificationListPayload, NotificationDemand,
  NotificationOrigin
} from '$lib/types';
import type { NotificationTarget } from '$lib/stores/notification-target';

/**
 * Resolving and going to a notification's source. Registered from App.svelte for the same reason
 * as the Blocked router: it needs the desktop store, which already imports this one.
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
  /** What this is about, when the raiser knows — gives the toast and drawer entry a "Go to". */
  origin?: NotificationOrigin;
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

  private _initialized = false;
  private _unsubs: (() => void)[] = [];

  initialize() {
    if (this._initialized) return;
    this._initialized = true;

    this._unsubs.push(
      on<NotificationNewPayload>('notification:new', (payload) => {
        const notification: FrontendNotification = {
          ...payload,
          read: false
        };

        // Prepend to list, cap at MAX_NOTIFICATIONS
        this.notifications = [notification, ...this.notifications].slice(0, MAX_NOTIFICATIONS);

        // Add toast
        this.addToast(notification);
      }),

      on<NotificationListPayload>('notification:list', (payload) => {
        this.notifications = payload.notifications.map((n) => ({ ...n, read: true }));
      })
    );

    // Request initial notification list
    send('notification:list', {});
  }

  /**
   * Routes a Blocked notification to the attention path (tab flash, taskbar, tray), returning
   * true when it found a desktop to light up. Registered from App.svelte rather than imported:
   * resolving a sourceId to a desktop needs the desktop store, and the desktop store already
   * imports this one.
   */
  private blockedRouter: ((n: FrontendNotification) => boolean) | null = null;

  setBlockedRouter(fn: ((n: FrontendNotification) => boolean) | null) {
    this.blockedRouter = fn;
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

  private addToast(notification: FrontendNotification) {
    const demand = notification.demand ?? 'Outcome';

    // Ambient is state, not an event: it belongs in the drawer or sidebar that already shows
    // that state, and it was the bulk of the noise — every listener appearing produced a toast
    // that shoved an earlier one off screen.
    if (demand === 'Ambient') return;

    // Blocked belongs on the attention path, which does not fade — a toast that dismisses
    // itself while the process sits there waiting is how a stdin prompt goes unnoticed. But if
    // no desktop claims the source (or nothing registered a router), it falls THROUGH to a
    // toast that never auto-dismisses: blocked work must never be silent.
    if (demand === 'Blocked' && this.blockedRouter?.(notification)) return;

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
    this.notifications = [notification, ...this.notifications].slice(0, MAX_NOTIFICATIONS);
    this.addToast(notification);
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
    this.addToast(this.record(title, message, { severity, ...opts }));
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
      ...(opts.origin ? { origin: opts.origin } : {})
    };
    this.notifications = [notification, ...this.notifications].slice(0, MAX_NOTIFICATIONS);
    return notification;
  }

  destroy() {
    this._unsubs.forEach((u) => u());
    this._unsubs = [];
    this.blockedRouter = null;
    this.sourceFocus = null;
    this.toasts.forEach((t) => clearTimeout(t.timeoutId));
    this._initialized = false;
  }
}

export const notificationStore = new NotificationStore();
