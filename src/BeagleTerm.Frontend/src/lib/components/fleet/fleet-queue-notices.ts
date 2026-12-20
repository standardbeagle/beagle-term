/**
 * The state review's queue notices (`state-review-false-bottleneck-<host>`, `state-review-shortage-<host>`) get their
 * one-click acts under the notice in the post card: registered with core's generic post-extras seam from here — fleet's
 * own code — so core never names fleet (.claude/rules/fleet-is-a-plugin.md).
 */
import { registerPostExtra } from '$lib/utils/post-extras';
import { queueNoticeOf } from './fleet-queue-view';
import FleetQueueNoticeExtra from './FleetQueueNoticeExtra.svelte';

export const QUEUE_NOTICE_EXTRA = 'queue-notices';

export function registerQueueNoticeExtra(): () => void {
  return registerPostExtra(QUEUE_NOTICE_EXTRA, {
    matches: (post) => queueNoticeOf(post.key) !== null,
    component: FleetQueueNoticeExtra
  });
}
