/**
 * The Serve submenu's items, from the host's answer (docs/features/serve.md). Pure: what each item DOES is
 * passed in, so every explorer surface (listing rows, the listing's own folder, the file tree) shows the same
 * menu for the same answer.
 *
 *   not running → one item per entry: "dev  —  pnpm dev" (the command it will run, never hidden)
 *   running     → "dev: go to terminal" and, when it listens, "dev: open in browser" — never a second start
 */
import type { ServeDetection, ServeEntry, ServeState } from '$lib/stores/serve.svelte';

export interface ServeMenuItem {
  key: string;
  label: string;
  title?: string;
  disabled?: boolean;
  testId: string;
  run: () => void;
}

export interface ServeMenuActions {
  start(entry: ServeEntry): void;
  goTo(entry: ServeEntry): void;
  open(entry: ServeEntry): void;
  /** Whether the running entry has a page to open (it listens on a port this host could read). */
  canOpen(entry: ServeEntry): boolean;
}

const noop = () => {};

function entryItems(entry: ServeEntry, actions: ServeMenuActions): ServeMenuItem[] {
  if (entry.running) {
    const name = entry.label;
    const items: ServeMenuItem[] = [{
      key: `${entry.id}:goto`, label: `${name}: running — go to terminal`, title: entry.display,
      testId: 'serve-goto', run: () => actions.goTo(entry)
    }];
    if (actions.canOpen(entry)) {
      items.push({
        key: `${entry.id}:open`, label: `${name}: open in browser`,
        title: `Open what ${entry.display} serves`, testId: 'serve-open', run: () => actions.open(entry)
      });
    }
    return items;
  }
  if (!entry.command) {
    return [{ key: entry.id, label: `${entry.label} (unavailable)`, title: entry.reason ?? undefined, disabled: true,
      testId: 'serve-unavailable', run: noop }];
  }
  return [{
    key: entry.id,
    label: entry.display && entry.display !== entry.label ? `${entry.label}  —  ${entry.display}` : entry.label,
    title: `Run ${entry.display} in a new terminal${entry.source ? ` (from ${entry.source})` : ''}`,
    testId: 'serve-start',
    run: () => actions.start(entry)
  }];
}

export function serveMenuItems(state: ServeState | undefined, actions: ServeMenuActions): ServeMenuItem[] {
  if (!state || state.status === 'loading') {
    return [{ key: 'loading', label: 'Looking for what can be served…', disabled: true, testId: 'serve-loading', run: noop }];
  }
  if (state.status === 'error') {
    return [{ key: 'error', label: `Cannot tell: ${state.error}`, disabled: true, testId: 'serve-error', run: noop }];
  }
  const d: ServeDetection = state.detection;
  const items: ServeMenuItem[] = [];
  if (d.static) items.push(...entryItems(d.static, actions));
  for (const c of d.commands) items.push(...entryItems(c, actions));
  if (items.length === 0) items.push({ key: 'none', label: 'Nothing to serve here', disabled: true, testId: 'serve-none', run: noop });
  return items;
}
