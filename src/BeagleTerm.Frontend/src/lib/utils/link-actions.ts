/**
 * What a link on a terminal's screen offers, as ONE model for the desktop window's context menu (`LinkMenu.svelte`)
 * and the phone's link sheet (`mobile/components/LinkSheet.svelte`). Pure: the surface says what it can do (facts),
 * and this decides which actions are offered, in what order, under which words. Each surface then performs an action
 * by its id.
 *
 * A web address: open it (where the "Open web pages in" setting says, then the other place — the window's browser
 * panel exists only on the desktop), or copy it. A file path (with its `:line[:col]`): open it in the viewer (over the
 * desktop, or as a panel beside the terminal), open its folder in a panel, or open it in the editor; save it to this device, copy it, type it at the terminal's prompt, or show it in the file tree. Actions a
 * surface cannot perform are left out rather than shown disabled, except Save on a phone without the Transfer files
 * scope, which stays so its sheet can say how to turn the scope on.
 */
import { findPaths } from './agent-path-links';
import { urlsIn } from './link-scan';
import { loopbackPort } from '$lib/stores/browser-open';

export type MenuLink =
  | { kind: 'url'; url: string }
  | { kind: 'path'; path: string; line?: number; column?: number };

export type LinkActionId =
  | 'open'
  | 'open-panel'
  | 'open-system'
  | 'open-on-phone'
  | 'open-on-computer'
  | 'copy-link'
  | 'open-viewer'
  | 'open-viewer-panel'
  | 'open-folder-panel'
  | 'open-editor'
  | 'save-local'
  | 'copy-path'
  | 'insert-path'
  | 'reveal';

export interface LinkAction {
  id: LinkActionId;
  label: string;
  /** What a plain click or tap on the link does. */
  primary?: boolean;
}

/** What the surface showing the link can do. Facts, not choices. */
export interface LinkSurface {
  surface: 'desktop' | 'phone';
  /** Typing into the terminal the link is on is allowed (a phone: the device's typing rules). */
  canType: boolean;
  /** The window can open a page in its own browser panel (desktop). */
  hasPanel?: boolean;
  /** Where a plain open of a web page goes on the desktop (the "Open web pages in" setting). */
  preferredPage?: 'panel' | 'system';
  /** The file viewer and editor overlays are there (a desktop terminal on a desktop; the phone's file viewer). */
  hasOverlays?: boolean;
  /** A file or its folder can be shown as a panel beside the terminal (a desktop terminal on a desktop). */
  hasPanels?: boolean;
  /** The computer the link is from can be told to open it (a phone: the link's terminal is known). */
  hasComputer?: boolean;
  /** The computer's web host opens its localhost pages on this phone. */
  hasPages?: boolean;
  /** A file can be saved to this device. */
  canSave?: boolean;
  /** The file tree can show it (desktop). */
  hasFileTree?: boolean;
}

/** The link as the terminal printed it: the address, or the path with its line (`src/a.ts:12:4`). */
export function linkText(link: MenuLink): string {
  if (link.kind === 'url') return link.url;
  if (link.line === undefined) return link.path;
  return link.column === undefined ? `${link.path}:${link.line}` : `${link.path}:${link.line}:${link.column}`;
}

/** A page on the computer the link is from (`localhost`), which another device cannot open: there it would be that device's own. */
export function onComputerOnly(link: MenuLink): boolean {
  return link.kind === 'url' && loopbackPort(link.url) !== null;
}

/** A localhost page the web host can bring to a phone: it speaks plain HTTP to the page's server. */
export function canOpenOnPhone(link: MenuLink): boolean {
  return link.kind === 'url' && onComputerOnly(link) && new URL(link.url).protocol === 'http:';
}

/** The actions a link offers on a surface, the one a plain click does first. */
export function linkActions(link: MenuLink, s: LinkSurface): LinkAction[] {
  if (link.kind === 'url') {
    if (s.surface === 'phone' && onComputerOnly(link)) {
      const here = !!s.hasPages && canOpenOnPhone(link);
      const out: LinkAction[] = here ? [{ id: 'open-on-phone', label: 'Open on this phone', primary: true }] : [];
      if (s.hasComputer) out.push({ id: 'open-on-computer', label: 'Open on the computer', ...(here ? {} : { primary: true }) });
      return [...out, { id: 'copy-link', label: 'Copy link' }];
    }
    if (s.surface === 'phone' || !s.hasPanel) {
      return [
        { id: 'open', label: s.surface === 'phone' ? 'Open in browser' : 'Open', primary: true },
        { id: 'copy-link', label: 'Copy link' }
      ];
    }
    const panel: LinkAction = { id: 'open-panel', label: 'Open in BeagleTerm browser' };
    const system: LinkAction = { id: 'open-system', label: 'Open in system browser' };
    const [first, second] = s.preferredPage === 'panel' ? [panel, system] : [system, panel];
    return [{ ...first, label: `${first.label} (default)`, primary: true }, second, { id: 'copy-link', label: 'Copy link address' }];
  }

  const out: LinkAction[] = [];
  if (s.surface === 'desktop' && s.hasOverlays) {
    out.push({ id: 'open-viewer', label: 'Open in viewer', primary: true });
    // Beside the terminal, not over it: a video keeps playing while the user types (Shift+click).
    if (s.hasPanels) out.push({ id: 'open-viewer-panel', label: 'Open in panel beside' });
    out.push({ id: 'open-editor', label: 'Open in editor' });
    if (s.hasPanels) out.push({ id: 'open-folder-panel', label: 'Open its folder in panel' });
  }
  // The phone's viewer (`mobile/components/FileBrowser.svelte`) opens it, and edits it from there.
  if (s.surface === 'phone' && s.hasOverlays) out.push({ id: 'open-viewer', label: 'Open', primary: true });
  if (s.surface === 'phone') out.push({ id: 'save-local', label: 'Download to this phone' });
  else if (s.canSave) out.push({ id: 'save-local', label: 'Save to this computer' });
  out.push({ id: 'copy-path', label: 'Copy path' });
  // A phone types through its compose box, which sends a message to the terminal.
  if (s.canType) out.push({ id: 'insert-path', label: s.surface === 'phone' ? 'Add to message' : 'Insert path at prompt' });
  if (s.surface === 'desktop' && s.hasFileTree) out.push({ id: 'reveal', label: 'Reveal in file tree' });
  return out;
}

/**
 * The links on a screen (rows with soft-wrapped rows already joined), for the keyboard's and a touch display's way
 * to them: addresses and paths, the one nearest the bottom first (the newest output is what someone reaching for a
 * link has just read), each once.
 */
export function linksOnRows(rows: readonly string[], max = 16): MenuLink[] {
  const seen = new Set<string>();
  const out: MenuLink[] = [];
  for (let i = rows.length - 1; i >= 0 && out.length < max; i--) {
    const row = rows[i];
    const found: { at: number; link: MenuLink }[] = [];
    const taken: [number, number][] = [];
    let from = 0;
    for (const url of urlsIn(row)) {
      const at = row.indexOf(url, from);
      if (at < 0) continue;
      from = at + url.length;
      taken.push([at, at + url.length]);
      found.push({ at, link: { kind: 'url', url } });
    }
    if (/[/\\.]/.test(row)) {
      for (const m of findPaths(row)) {
        if (taken.some(([a, b]) => m.start < b && m.end > a)) continue;
        const link: MenuLink = { kind: 'path', path: m.path };
        if (m.line !== undefined) link.line = m.line;
        if (m.column !== undefined) link.column = m.column;
        found.push({ at: m.start, link });
      }
    }
    found.sort((a, b) => b.at - a.at);
    for (const f of found) {
      if (out.length >= max) break;
      const key = `${f.link.kind}:${linkText(f.link)}`;
      if (seen.has(key)) continue;
      seen.add(key);
      out.push(f.link);
    }
  }
  return out;
}

/** A touch-first display (no hover, no right click): it gets a visible way to the link menu. */
export function isTouchFirst(win: Pick<Window, 'matchMedia'> | undefined = typeof window === 'undefined' ? undefined : window): boolean {
  try {
    return !!win?.matchMedia?.('(pointer: coarse)').matches;
  } catch {
    return false;
  }
}
