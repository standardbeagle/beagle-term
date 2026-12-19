/**
 * What a surface's `open` action does when the user presses it (docs/features/surfaces.md).
 *
 * The target is the posting program's: a web address, or a path on ITS host — which may be a WSL
 * distro or an SSH machine, not the computer the window runs on. So:
 *
 * - an http(s) address goes through the app's page opener (`openPage`), with the host's localhost
 *   port forwarded, to the user's browser or a browser panel as their setting says. The panel goes on
 *   the desktop the user is looking at — the press is theirs — never the owner terminal's desktop,
 *   where it used to land unseen when that desktop was not the open one;
 * - a path opens in the window's viewer (which decides viewer or editor by the file) bound to a
 *   session on the posting host, so the file is read there — the same mechanism `beaglectl ui viewer
 *   open` uses. The viewer reads through its owner's session manager, and a PTY tile's is not one the
 *   backend serves files through ("Session '…' is not registered", E2E), so the owner is a process
 *   holding the session manager the surface came through, else a PowerShell process on the same host
 *   (`pickViewerOwner`) — on the posting terminal's desktop first. That desktop is brought forward;
 * - anything else is refused with a reason the card shows. A press is never a silent no-op.
 *
 * Nothing here names a transport: the owning terminal's pane is what reaches its host.
 */
import type { Surface } from '$lib/stores/surfaces.svelte';

export type SurfaceOpenTarget =
  | { kind: 'web'; url: string }
  | { kind: 'file'; path: string }
  | { kind: 'unsupported' };

/** The messages a card shows. Fixed text: nothing from the target or an exception is echoed. */
export const OPEN_ERRORS = {
  unsupported: 'This button opens neither a web page nor a file, so it cannot be opened.',
  noTerminal: 'No session on the host that posted this is open in this window, so its file cannot be opened here.',
  noViewer: 'Files cannot be opened from here.',
} as const;

const SCHEME = /^([a-z][a-z0-9+.-]*):/i;
const DRIVE = /^[a-z]:[\\/]/i;

/** What a target names: a web page, a path on the posting host, or neither. */
export function classifyOpenTarget(raw: string | null | undefined): SurfaceOpenTarget {
  const target = (raw ?? '').trim();
  if (!target) return { kind: 'unsupported' };
  if (DRIVE.test(target)) return { kind: 'file', path: target };
  const scheme = SCHEME.exec(target)?.[1].toLowerCase();
  if (scheme === 'http' || scheme === 'https') return { kind: 'web', url: target };
  if (scheme === 'file') {
    let url: URL;
    try {
      url = new URL(target);
    } catch {
      return { kind: 'unsupported' };
    }
    // file://otherhost/... names another machine's share; only this host's own files are paths here.
    if (url.hostname && url.hostname.toLowerCase() !== 'localhost') return { kind: 'unsupported' };
    let path: string;
    try {
      path = decodeURIComponent(url.pathname);
    } catch {
      return { kind: 'unsupported' };
    }
    // file:///C:/x is a Windows path; drop the slash before its drive letter.
    if (/^\/[a-z]:\//i.test(path)) path = path.slice(1);
    return path ? { kind: 'file', path } : { kind: 'unsupported' };
  }
  if (scheme) return { kind: 'unsupported' };
  // No scheme: a path, absolute or relative to the terminal's directory (the viewer resolves it there).
  return { kind: 'file', path: target };
}

/** What `pickViewerOwner` reads of a desktop. */
export interface OwnerDesktop {
  id: string;
  processes: ReadonlyArray<{ id: string; type: string; sessionManagerId?: string }>;
}

/**
 * The process a path target's viewer reads through, and its desktop. Desktops are searched in the
 * order the user would expect to see it: the posting terminal's, the one showing, then the rest. In
 * each, a process holding the surface's own session manager wins, else a PowerShell process whose
 * session manager is on the same host (`sameHost`). Undefined when the window has no such session.
 */
export function pickViewerOwner(
  desktops: readonly OwnerDesktop[],
  surfaceSessionManagerId: string,
  preferred: ReadonlyArray<string | null | undefined>,
  sameHost: (sessionManagerId: string) => boolean
): { desktopId: string; processId: string } | undefined {
  const order = [...preferred, ...desktops.map((d) => d.id)].filter((id, i, all): id is string => !!id && all.indexOf(id) === i);
  for (const id of order) {
    const d = desktops.find((x) => x.id === id);
    if (!d) continue;
    const exact = d.processes.find((p) => p.sessionManagerId === surfaceSessionManagerId);
    const shell = exact ?? d.processes.find((p) => p.type === 'powershell' && !!p.sessionManagerId && sameHost(p.sessionManagerId));
    if (shell) return { desktopId: d.id, processId: shell.id };
  }
  return undefined;
}

export interface SurfaceOpenDeps {
  /** The app's page opener (`openPage`): null when the page opened, else a short reason. */
  openPage(request: { url: string; sessionManagerId: string }): Promise<string | null>;
  /** The process (and desktop) a viewer on the posting host reads through (`pickViewerOwner`). */
  viewerOwner(): { desktopId: string; processId: string } | undefined;
  activeDesktopId(): string | null;
  setActiveDesktop(desktopId: string): void;
  /** Opens the viewer on a desktop, bound to a process there; absent where no overlay manager is mounted. */
  openViewer?(desktopId: string, path: string, ownerProcessId: string): void;
}

/** Carries out an `open` action. Resolves to null when it opened, else the error the card shows. */
export async function openSurfaceTarget(
  surface: Pick<Surface, 'ownerProcessId' | 'sessionManagerId'>,
  rawTarget: string | null | undefined,
  deps: SurfaceOpenDeps
): Promise<string | null> {
  const target = classifyOpenTarget(rawTarget);
  if (target.kind === 'web') return deps.openPage({ url: target.url, sessionManagerId: surface.sessionManagerId });
  if (target.kind === 'unsupported') return OPEN_ERRORS.unsupported;

  if (!deps.openViewer) return OPEN_ERRORS.noViewer;
  const pane = deps.viewerOwner();
  if (!pane) return OPEN_ERRORS.noTerminal;
  if (deps.activeDesktopId() !== pane.desktopId) deps.setActiveDesktop(pane.desktopId);
  deps.openViewer(pane.desktopId, target.path, pane.processId);
  return null;
}
