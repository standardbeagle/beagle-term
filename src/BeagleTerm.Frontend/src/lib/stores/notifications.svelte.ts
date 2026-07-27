import { on, send } from '$lib/stores/messages';
import type { FrontendNotification, NotificationNewPayload, NotificationListPayload } from '$lib/types';

const MAX_NOTIFICATIONS = 200;
const MAX_TOASTS = 3;
const DEFAULT_DISMISS_MS = 5000;
const ERROR_DISMISS_MS = 10000;

export interface Toast {
  id: string;
  notification: FrontendNotification;
  timeoutId: ReturnType<typeof setTimeout>;
}

class NotificationStore {
  notifications = $state<FrontendNotification[]>([]);
  toasts = $state<Toast[]>([]);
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

  private addToast(notification: FrontendNotification) {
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

    const timeoutId = setTimeout(() => {
      this.dismissToast(notification.id);
    }, dismissMs);

    const toast: Toast = {
      id: notification.id,
      notification,
      timeoutId
    };

    // Add to front, keep only MAX_TOASTS
    this.toasts = [toast, ...this.toasts].slice(0, MAX_TOASTS);

    // Clear any excess toast timeouts
    if (this.toasts.length > MAX_TOASTS) {
      const removed = this.toasts.slice(MAX_TOASTS);
      removed.forEach((t) => clearTimeout(t.timeoutId));
    }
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
    send('notification:dismissAll', {});
  }

  markAllRead() {
    this.notifications = this.notifications.map((n) => ({ ...n, read: true }));
  }

  dismissToast(id: string) {
    const toast = this.toasts.find((t) => t.id === id);
    if (toast) {
      clearTimeout(toast.timeoutId);
      this.toasts = this.toasts.filter((t) => t.id !== id);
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
  showToast(title: string, message: string, severity: FrontendNotification['severity'] = 'info') {
    const notification: FrontendNotification = {
      id: crypto.randomUUID(),
      sourceId: 'frontend',
      source: 'frontend',
      severity,
      title,
      message,
      timestamp: new Date().toISOString(),
      read: false
    };
    this.notifications = [notification, ...this.notifications].slice(0, MAX_NOTIFICATIONS);
    this.addToast(notification);
  }

  destroy() {
    this._unsubs.forEach((u) => u());
    this._unsubs = [];
    this.toasts.forEach((t) => clearTimeout(t.timeoutId));
    this._initialized = false;
  }
}

export const notificationStore = new NotificationStore();
