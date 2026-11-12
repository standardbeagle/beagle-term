import type { FrontendNotification } from '$lib/types/notification-types';
import type { AttentionOptions } from '$lib/stores/attention.svelte';
import type { NotificationTarget } from '$lib/stores/notification-target';

export interface BlockedRouteDeps {
  /**
   * Where the notification's source is — the same resolution the toast's "Go to" uses
   * (`resolveNotificationTarget`), so a source the attention path can light is exactly one the
   * user can go to.
   */
  resolve(n: FrontendNotification): NotificationTarget;
  request(desktopId: string, source: string, reason: string, opts?: AttentionOptions): void;
}

/**
 * Sends a Blocked notification (a process that looks like it is waiting on stdin) to the attention
 * path — the tab light and the OS signal — instead of a toast that fades while the process waits.
 * Returns false when no TAB claims the source (none at all, or its desktop is detached and has no
 * tab to light); the notification store then keeps a toast that never auto-dismisses.
 *
 * NOT durable. The block is inferred from terminal output (BuiltInWatchRules), and nothing reports
 * when the prompt is answered, so a durable source would never be cleared: every time the window lost
 * focus it was re-lit and the taskbar flashed, and every time the user came back, looking at the
 * desktop put the light straight down — a flash with no indicator to explain it. Non-durable, the
 * prompt is told once and retired the first time the user looks at its desktop.
 */
export function routeBlockedNotification(n: FrontendNotification, deps: BlockedRouteDeps): boolean {
  const target = deps.resolve(n);
  if (target.kind !== 'focus') return false;
  deps.request(target.desktopId, `notification:${n.groupKey ?? n.sourceId}`, n.title, {
    desktopName: target.desktopName,
    kind: 'needs-input',
    durable: false,
    // Already in the drawer: the notification store records every backend notification.
    logged: true
  });
  return true;
}
