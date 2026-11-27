/**
 * Which code project the active desktop is standing in, from what the app already knows:
 *
 *  1. the foreground process's session and that session's cwd (`sessionManagerStore.getCwd`, the
 *     one place a cwd is read from), resolved to its git working tree by the HOST
 *     (`codeIntelStore.resolveProject` → `resolveRepo`, the same reading tasks use);
 *  2. failing that, a repository a widget panel on this desktop is already bound to on the same
 *     session — its `repoPath` is exactly the identity this needs.
 *
 * Not a parallel resolver: no path heuristics, no marker-file guessing. Outside a repository there
 * is no project, and the code sources simply are not asked.
 */
import { codeIntelStore } from '$lib/stores/code-intel.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { getConnectionKind, getHostname } from './source';
import type { SearchProject } from './search-sources';

export interface CodeProjectFacts {
  desktopId: string | null;
  foreground: { id: string; sessionManagerId?: string } | null;
  cwd: string | undefined;
  panels: ReadonlyArray<{ target: { sessionManagerId: string; repoPath: string }; ownerProcessId: string | null }>;
}

export async function resolveCodeProject(
  facts: CodeProjectFacts,
  resolve: (sessionManagerId: string, cwd: string) => Promise<string | null>,
  hostLabel: (sessionManagerId: string) => string | undefined = () => undefined
): Promise<SearchProject | null> {
  const { desktopId, foreground, cwd } = facts;
  const sm = foreground?.sessionManagerId;
  if (!desktopId || !sm) return null;
  const base = { desktopId, sessionManagerId: sm, hostLabel: hostLabel(sm) };
  if (cwd) {
    const root = await resolve(sm, cwd).catch(() => null);
    if (root) return { ...base, root, ownerProcessId: foreground.id };
  }
  // Newest panel first: the repository the user most recently asked about on this host.
  for (let i = facts.panels.length - 1; i >= 0; i--) {
    const p = facts.panels[i];
    if (p.target.sessionManagerId === sm && p.target.repoPath) {
      return { ...base, root: p.target.repoPath, ownerProcessId: p.ownerProcessId ?? foreground.id };
    }
  }
  return null;
}

/** The active desktop's project, read from the live stores. */
export function currentCodeProject(): Promise<SearchProject | null> {
  const desktop = desktopStore.activeDesktop;
  const fg = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId) ?? null;
  return resolveCodeProject(
    {
      desktopId: desktop?.id ?? null,
      foreground: fg ? { id: fg.id, sessionManagerId: fg.sessionManagerId } : null,
      cwd: sessionManagerStore.getCwd(fg?.sessionManagerId),
      panels: desktop ? widgetPanelStore.panelsFor(desktop.id) : []
    },
    (sm, cwd) => codeIntelStore.resolveProject(sm, cwd),
    (sm) => (getConnectionKind(sm) !== 'local' ? getHostname(sm) : undefined)
  );
}
