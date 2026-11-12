import type { FrontendNotification } from '$lib/types/notification-types';
import type { AttentionOptions } from '$lib/stores/attention.svelte';

export interface BlockedRouteDeps {
  /** The desktop that owns the notification's source, if any. */
  findDesktop(sourceId: string): string | undefined;
  desktopName(desktopId: string): string | undefined;
  request(desktopId: string, source: string, reason: string, opts?: AttentionOptions): void;
}

/**
 * Sends a Blocked notification (a process that looks like it is waiting on stdin) to the attention
 * path — the tab light and the OS signal — instead of a toast that fades while the process waits.
 * Returns false when no desktop claims the source; the notification store then keeps a toast that
 * never auto-dismisses.
 *
 * NOT durable. The block is inferred from terminal output (BuiltInWatchRules), and nothing reports
 * when the prompt is answered, so a durable source would never be cleared: every time the window lost
 * focus it was re-lit and the taskbar flashed, and every time the user came back, looking at the
 * desktop put the light straight down — a flash with no indicator to explain it. Non-durable, the
 * prompt is told once and retired the first time the user looks at its desktop.
 */
export function routeBlockedNotification(n: FrontendNotification, deps: BlockedRouteDeps): boolean {
  const desktopId = deps.findDesktop(n.sourceId);
  if (!desktopId) return false;
  deps.request(desktopId, `notification:${n.groupKey ?? n.sourceId}`, n.title, {
    desktopName: deps.desktopName(desktopId),
    kind: 'needs-input',
    durable: false,
    // Already in the drawer: the notification store records every backend notification.
    logged: true
  });
  return true;
}
