/** What takes the keyboard when someone comes back to this desktop, told to the one focus owner (center-focus.svelte.ts). */
import { serveCenterFocus } from '$lib/stores/center-focus.svelte';
import { hasLivePty } from '$lib/stores/desktop-executions';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import type { CenterFocusSpec } from '$lib/utils/center-focus';
import { frontKindOf } from '$lib/utils/placeholder';
import type { TerminalView } from './terminal-view.svelte';

export function createCenterSpec(term: TerminalView, fullscreenId: () => string | null) {
  // --- The center's keyboard (center-focus.svelte.ts) -----------------------------------------

  /**
   * What takes the keyboard when someone comes back to this desktop: the foreground's own input.
   * A chat's composer; a terminal process's live xterm; for a console, a terminal that is filling
   * the view or is still running as the newest block (a TUI started from the prompt), else the
   * command input.
   */
  const centerSpec = $derived.by((): CenterFocusSpec => {
    const fg = term.desktopForSplit?.processes.find((p) => p.id === term.foregroundId) ?? null;
    const front = frontKindOf(fg);
    if (!fg || front === 'none' || front === 'page') return { kind: 'none' };
    if (front === 'chat') return { kind: 'chat', processId: fg.id };
    const mine = term.renderedExecutions.filter((r) => r.processId === fg.id && !r.parked);
    const fullscreenExecutionId = fullscreenId();
    const full = fullscreenExecutionId !== null
      ? mine.find((r) => r.execution.id === fullscreenExecutionId && hasLivePty(r.execution))
      : undefined;
    if (full) return { kind: 'xterm', executionId: full.execution.id };
    const newest = mine[mine.length - 1];
    if (front === 'terminal') {
      const live = mine.filter((r) => hasLivePty(r.execution));
      return {
        kind: 'xterm', executionId: live[live.length - 1]?.execution.id ?? null,
        connecting: live.length === 0 && fg.state !== 'exited' && !fg.sessionManagerId && !restoreStatus.connectFailure(fg.id)
      };
    }
    if (newest && hasLivePty(newest.execution)) return { kind: 'xterm', executionId: newest.execution.id };
    return { kind: 'input', connecting: !fg.sessionId && !restoreStatus.connectFailure(fg.id) };
  });

  serveCenterFocus({
    desktopId: () => term.desktopId ?? desktopStore.activeDesktopId,
    isActive: () => (!term.desktopId || term.desktopId === desktopStore.activeDesktopId) && !term.layerHidden,
    root: () => term.terminalEl,
    spec: () => centerSpec
  });

  return {
    get centerSpec() { return centerSpec; },
  };
}
