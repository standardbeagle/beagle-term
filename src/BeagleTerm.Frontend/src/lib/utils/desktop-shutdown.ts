/**
 * Shutting down a desktop, asked the way the user is asked everywhere they can do it — an open
 * tab's menu or the Detached list — so the two never word or sequence it differently.
 *
 * When the stop cannot be verified — an unreachable host, or a record whose owning daemon is gone
 * — the backend keeps the desktop and every retry costs the full connect deadline. Offer the
 * deliberate escape: forget the rows anyway. Force is a second confirmation, never the default,
 * because it can leave work running on a host we can no longer reach.
 */
export async function confirmShutdownDesktop(
  desktop: { id: string; name: string; processCount: number },
  acts: { confirm(message: string): boolean; shutdown(id: string, force?: boolean): Promise<boolean> }
): Promise<boolean> {
  const { id, name, processCount } = desktop;
  const running = processCount === 1 ? '1 process' : `${processCount} processes`;
  const detail = processCount > 0
    ? `\n\nThis ends ${running} still running on it. It cannot be undone.`
    : '\n\nThis cannot be undone.';
  if (!acts.confirm(`Shut down "${name}"?${detail}`)) return false;
  if (await acts.shutdown(id)) return true;
  if (!acts.confirm(
    `Could not stop everything on "${name}".\n\n`
    + 'Forget it anyway? Its recorded work will be removed. Anything still running on a host '
    + 'that cannot be reached keeps running, untracked. This cannot be undone.'
  )) return false;
  return acts.shutdown(id, true);
}
