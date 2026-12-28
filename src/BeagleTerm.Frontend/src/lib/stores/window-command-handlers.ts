/**
 * The `window.call` verbs (editor, viewer, panel, chat, overlay, dock): what a CLI or agent on any
 * host can do to this window's overlays and panels, through that host's daemon.
 *
 * Every verb is a thin call into the store or overlay-manager action the UI itself uses — the same
 * `openEditor` `/edit` reaches, the same `widgetPanelStore.open` the go-to overlay uses, the same
 * `handlePtyRequest` `/claude` goes through. Nothing here decides anything those do not.
 *
 * Two rules are this module's own:
 *
 * - **A path opens on the host the call came from.** `/etc/hosts` on an SSH host is not the
 *   Windows machine's. The owner process an editor, viewer, panel or chat binds to is the caller's
 *   own terminal when it is on that host and on the target desktop, else a terminal of the target
 *   desktop on that host; with neither, the call is `not-found` rather than opened somewhere else.
 * - **The user's unsaved text is never discarded.** Opening another file over a dirty editor, or
 *   closing one, answers `dirty`; `discard` answers `refused` — only the user, in the window, may
 *   throw their edits away.
 *
 * Pure over {@link WindowCommandDeps} (the real stores are wired in window-call-wiring.ts), so
 * resolution and every main path are unit-tested with fakes.
 */
import type { Desktop, DesktopProcess } from '$lib/types/desktop';
import { isViewProcess } from '$lib/types/desktop';
import type { DesktopOverlayState, AgentChatSlot } from './desktop-overlay.svelte';
import type { OverlayManager, PtyRequestEvent } from './overlay-manager.svelte';
import { editedFile, type EditorController } from '$lib/utils/editor-file';
import { WindowCommandError, type WindowCallContext, type WindowDomain } from './window-calls';
import { findColumn, type DockColumn } from '$lib/utils/dock-columns';

/** What the handlers read of a desktop's overlay state. */
export type WindowOverlay = Pick<
  DesktopOverlayState,
  'editingFilePath' | 'editorOwnerProcessId' | 'editorContent' | 'editorDirty' | 'editorIdentity'
  | 'viewerFilePath' | 'viewerOwnerProcessId' | 'allChats' | 'closeChat' | 'selectChat'
>;

/** What the handlers read of a widget panel. */
export interface WindowPanel {
  readonly id: string;
  readonly kind: string;
  target: { sessionManagerId: string; repoPath: string };
  connected: boolean;
  data: Record<string, unknown>;
}

export interface WindowCommandDeps {
  desktops(): readonly Desktop[];
  activeDesktopId(): string | null;
  /** The connection key a process's sessions live on (`processConnectionKey`). */
  hostOf(process: DesktopProcess): string;
  /** The session manager a daemon process (an inline PTY, say) runs under, if this window knows it. */
  sessionManagerOfDaemonProcess(daemonProcessId: string): string | undefined;
  /** The repository root (else the cwd) of a process's session, as the session last reported it. */
  repoOf(process: DesktopProcess): string | null;
  overlayOf(desktopId: string): WindowOverlay | undefined;
  ensureOverlay(desktopId: string): WindowOverlay;
  /** The user edits this file for a program that waits for it (edit-rounds). */
  answersRound?(desktopId: string, path: string): boolean;
  overlays: {
    openEditor(overlay: WindowOverlay, path: string, opts: { ownerProcessId: string; line?: number; column?: number; focus?: boolean }): void;
    closeEditor(overlay: WindowOverlay): void;
    updateEditorBuffer(overlay: WindowOverlay, content: string, dirty: boolean): void;
    editorController(overlay: WindowOverlay): EditorController | undefined;
    /** `hostKey`: the connection key of the host the path is on (the calling host). */
    openViewer(overlay: WindowOverlay, path: string, opts: { ownerProcessId: string; hostKey?: string; focus?: boolean }): void;
    closeViewer(overlay: WindowOverlay, opts?: { all?: boolean }): void;
    handlePtyRequest(overlay: WindowOverlay, event: PtyRequestEvent, opts?: { focus?: boolean }): void;
  };
  panels: {
    panelsFor(desktopId: string): readonly WindowPanel[];
    open(desktopId: string, kind: string, target: { sessionManagerId: string; repoPath: string }, args: null, ownerProcessId: string): WindowPanel;
    refresh(desktopId: string, panelId: string): 'ok' | 'not-found' | 'frozen' | 'not-refillable';
    close(desktopId: string, panelId: string): void;
    /**
     * An HTTP request panel, pre-filled from a definition the daemon parsed (`bctl http`). Null
     * when the definition cannot be kept (no URL, too large).
     */
    openHttp(desktopId: string, sessionManagerId: string, request: unknown, response: unknown, ownerProcessId: string):
      { id: string } | null;
  };
  panelKinds: {
    readonly kinds: readonly { kind: string; title: string }[];
    /** Whether a panel of this kind can fetch its own contents with no arguments. */
    opensBare(kind: string): boolean;
  };
  browsers: { panelsFor(desktopId: string): readonly { id: string; url: string; title: string }[] };
  /**
   * File and folder viewers shown as panes beside the terminal (`viewer` processes, viewer-panels.ts).
   * Absent where the window has none: `viewer open --panel` is then unsupported.
   */
  viewerPanels?: {
    /** `hostKey`: the connection key of the host the path is on (the calling host), recorded as the panel's host. */
    open(desktopId: string, path: string, opts: { owner: string; beside: string; hostKey: string }): string | null;
    close(desktopId: string, processId: string): void;
  };
  dock: {
    dockedFor(desktopId: string): readonly string[];
    /** The desktop's dock columns (dock-columns.ts) and the column a docked process is in. */
    columnsFor(desktopId: string): readonly DockColumn[];
    columnOf(desktopId: string, processId: string): string;
    /** Puts a process of the desktop in a column, docking it if it was not. */
    moveToColumn(desktopId: string, processId: string, columnId: string): void;
    readonly visible: boolean;
    open(): void;
    toggleVisible(): void;
  };
  /** A chat's activity state (`chatActivityState`): disconnected, needs-input, stalled, working, ready. */
  chatState(slot: AgentChatSlot): string;
  /**
   * Bring a desktop (and one of its processes) forward when the window has focus; otherwise light
   * its tab instead (desktop-sync's rule — a script never steals the keyboard). True when it switched.
   */
  focus(desktopId: string, processId?: string): boolean;
  /**
   * `window.show` is about to switch desktops for a capture, not for the user: the keyboard must
   * stay where the user has it (center-focus noteQuietSwitch).
   */
  quietSwitch?(desktopId: string): void;
}

// --- Arguments -----------------------------------------------------------------------------------

function str(v: unknown): string | undefined {
  return typeof v === 'string' && v.length > 0 ? v : undefined;
}

function required(args: Record<string, unknown>, name: string): string {
  const v = str(args[name]);
  if (v === undefined) throw new WindowCommandError('invalid', `${name} is required`);
  return v;
}

function positive(v: unknown): number | undefined {
  return typeof v === 'number' && Number.isInteger(v) && v > 0 ? v : undefined;
}

function short(text: string): string {
  return text.length > 120 ? `…${text.slice(-119)}` : text;
}

// --- Target resolution ---------------------------------------------------------------------------

export interface Located {
  desktop: Desktop;
  process: DesktopProcess;
}

/**
 * The desktop process a process reference means: a desktop process by its own or its daemon id,
 * else the terminal whose session a daemon process (an inline PTY — an agent running in a
 * PowerShell tab) runs under.
 */
export function locateProcess(deps: WindowCommandDeps, id: string | null | undefined): Located | undefined {
  if (!id) return undefined; // an empty id matches nothing (never `undefined === undefined`)
  for (const desktop of deps.desktops()) {
    const process = desktop.processes.find((p) => p.id === id || p.daemonProcessId === id);
    if (process) return { desktop, process };
  }
  const sm = deps.sessionManagerOfDaemonProcess(id);
  if (!sm) return undefined;
  for (const desktop of deps.desktops()) {
    const process = desktop.processes.find((p) => !isViewProcess(p) && p.sessionManagerId === sm);
    if (process) return { desktop, process };
  }
  return undefined;
}

/**
 * The desktop a call names. The GUI backend resolves a typed reference by the one rule
 * (`DesktopReference`, over every host) and sends `desktopId`; this does not re-implement it. A bare
 * `desktop` reaching here (no resolver ran) is honoured only as an exact id.
 */
function namedDesktop(deps: WindowCommandDeps, args: Record<string, unknown>): Desktop | undefined {
  const ref = str(args.desktopId) ?? str(args.desktop);
  if (!ref) return undefined;
  const exact = deps.desktops().find((d) => d.id === ref);
  if (!exact) throw new WindowCommandError('not-found', `no desktop ${short(ref)}`);
  return exact;
}

/** `args.desktop`, else the desktop holding the caller, else the active desktop. */
export function targetDesktop(deps: WindowCommandDeps, args: Record<string, unknown>, ctx: WindowCallContext): Desktop {
  const named = namedDesktop(deps, args);
  if (named) return named;
  const caller = locateProcess(deps, ctx.callerProcessId);
  if (caller) return caller.desktop;
  const active = deps.activeDesktopId();
  const desktop = deps.desktops().find((d) => d.id === active);
  if (!desktop) throw new WindowCommandError('not-found', 'no desktop is open');
  return desktop;
}

/** The desktops a list verb covers: the one `args.desktop` names, else all of them. */
function listedDesktops(deps: WindowCommandDeps, args: Record<string, unknown>): readonly Desktop[] {
  const named = namedDesktop(deps, args);
  return named ? [named] : deps.desktops();
}

/**
 * The process on `desktop` whose session a path is opened through, on the host the call came
 * from: `args.process` when given, else the caller's own terminal, else a terminal of the desktop
 * on that host (its foreground first). Agent processes present a chat and own no session.
 */
export function sessionOnHost(
  deps: WindowCommandDeps, desktop: Desktop, args: Record<string, unknown>, ctx: WindowCallContext
): DesktopProcess {
  const onHost = (p: DesktopProcess) => !isViewProcess(p) && deps.hostOf(p) === ctx.host;
  const named = str(args.process);
  if (named) {
    const found = locateProcess(deps, named);
    if (!found || found.desktop.id !== desktop.id) throw new WindowCommandError('not-found', `no terminal ${short(named)} on that desktop`);
    if (!onHost(found.process)) throw new WindowCommandError('not-found', 'that terminal is not on the calling host');
    return found.process;
  }
  const caller = locateProcess(deps, ctx.callerProcessId);
  if (caller && caller.desktop.id === desktop.id && onHost(caller.process)) return caller.process;
  const candidates = desktop.processes.filter(onHost);
  const chosen = candidates.find((p) => p.id === desktop.foregroundProcessId)
    ?? candidates.find((p) => !!p.sessionManagerId)
    ?? candidates[0];
  if (!chosen) throw new WindowCommandError('not-found', 'no session on that host');
  return chosen;
}

/**
 * The one item an `id|path` reference names: exact id, else exact path, else a unique path suffix
 * (at a separator). More than one is `ambiguous`; none is `not-found`.
 */
export function pickByIdOrPath<T extends { id: string; paths: readonly string[] }>(items: readonly T[], ref: string, what: string): T {
  const byId = items.find((i) => i.id === ref);
  if (byId) return byId;
  const exact = items.filter((i) => i.paths.includes(ref));
  if (exact.length === 1) return exact[0];
  const pool = exact.length > 1 ? exact : items.filter((i) => i.paths.some((p) => isPathSuffix(p, ref)));
  if (pool.length > 1) throw new WindowCommandError('ambiguous', `more than one ${what} matches ${short(ref)}`);
  if (pool.length === 0) throw new WindowCommandError('not-found', `no ${what} ${short(ref)}`);
  return pool[0];
}

function isPathSuffix(path: string, ref: string): boolean {
  if (!path.endsWith(ref) || path.length === ref.length) return path === ref;
  const before = path[path.length - ref.length - 1];
  return before === '/' || before === '\\' || ref.startsWith('/') || ref.startsWith('\\');
}

// --- Handlers ------------------------------------------------------------------------------------

export function createWindowCommandDomains(deps: WindowCommandDeps): Record<string, WindowDomain> {
  const processOn = (desktop: Desktop, id: string | null) => (id ? desktop.processes.find((p) => p.id === id) : undefined);
  const hostOfId = (desktop: Desktop, id: string | null) => {
    const p = processOn(desktop, id);
    return p ? deps.hostOf(p) : null;
  };

  // Editors and viewers: one of each per desktop, under the attachment id the layout stores it by.
  function editors(args: Record<string, unknown>) {
    return listedDesktops(deps, args).flatMap((desktop) => {
      const overlay = deps.overlayOf(desktop.id);
      const path = overlay ? editedFile(overlay) : null;
      if (!overlay || !path) return [];
      const resolved = overlay.editorIdentity?.resolvedPath;
      return [{ id: `editor:${desktop.id}`, desktop, overlay, path, paths: resolved && resolved !== path ? [path, resolved] : [path] }];
    });
  }

  type ViewerEntry = { id: string; desktop: Desktop; path: string; paths: string[]; overlay?: WindowOverlay; panel: boolean };

  /** The viewer overlay of each desktop, then its viewer panels (by their process id). */
  function viewers(args: Record<string, unknown>): ViewerEntry[] {
    return listedDesktops(deps, args).flatMap((desktop): ViewerEntry[] => {
      const overlay = deps.overlayOf(desktop.id);
      const path = overlay?.viewerFilePath;
      const out: ViewerEntry[] = overlay && path ? [{ id: `viewer:${desktop.id}`, desktop, overlay, path, paths: [path], panel: false }] : [];
      for (const p of desktop.processes) {
        if (p.type === 'viewer') out.push({ id: p.id, desktop, path: p.command, paths: [p.command], panel: true });
      }
      return out;
    });
  }

  function editorRef(args: Record<string, unknown>) {
    const ref = str(args.id) ?? str(args.path);
    if (!ref) throw new WindowCommandError('invalid', 'id or path is required');
    return pickByIdOrPath(editors(args), ref, 'editor');
  }

  function panels(args: Record<string, unknown>) {
    return listedDesktops(deps, args).flatMap((desktop) => deps.panels.panelsFor(desktop.id).map((panel) => ({ desktop, panel })));
  }

  function panelById(id: string) {
    const found = panels({}).find((p) => p.panel.id === id);
    if (!found) throw new WindowCommandError('not-found', `no panel ${short(id)}`);
    return found;
  }

  function chats(args: Record<string, unknown>) {
    return listedDesktops(deps, args).flatMap((desktop) => {
      const overlay = deps.overlayOf(desktop.id);
      return overlay ? overlay.allChats().map((slot) => ({ desktop, overlay, slot })) : [];
    });
  }

  function chatById(id: string) {
    const all = chats({});
    const found = all.find((c) => c.slot.id === id) ?? all.find((c) => c.slot.session.sessionId === id);
    if (!found) throw new WindowCommandError('not-found', `no chat ${short(id)}`);
    return found;
  }

  function requireConnected(owner: DesktopProcess): string {
    if (!owner.sessionManagerId) throw new WindowCommandError('busy', 'that session is not connected yet');
    return owner.sessionManagerId;
  }

  const editor: WindowDomain = {
    open(args, ctx) {
      const path = required(args, 'path');
      const desktop = targetDesktop(deps, args, ctx);
      const owner = sessionOnHost(deps, desktop, args, ctx);
      const overlay = deps.ensureOverlay(desktop.id);
      // An unsaved buffer of a different file (or the same path on another host) is the user's work on
      // screen: another program never takes its place, though openEditor would keep the draft.
      if (overlay.editingFilePath) {
        const edited = editedFile(overlay) ?? overlay.editingFilePath;
        const sameHost = hostOfId(desktop, overlay.editorOwnerProcessId) === ctx.host;
        const sameFile = sameHost && edited === path;
        if (!sameFile && overlay.editorDirty) {
          throw new WindowCommandError('dirty', `the editor on that desktop has unsaved changes to ${short(edited)}`);
        }
        // The user is editing it for a program that waits: only the user ends that (edit-rounds).
        // It waits for the file the editor was opened on, also once that was saved as another one.
        if (!(sameHost && overlay.editingFilePath === path) && deps.answersRound?.(desktop.id, overlay.editingFilePath)) {
          throw new WindowCommandError('busy', `the user is editing ${short(overlay.editingFilePath)} for another program on that desktop`);
        }
      }
      // A window command is another program's doing, never a keystroke here: what it opens shows
      // without taking the keyboard from wherever the user is typing (docs/features/focus.md §c).
      deps.overlays.openEditor(overlay, path, { ownerProcessId: owner.id, line: positive(args.line), column: positive(args.column), focus: false });
      return { id: `editor:${desktop.id}`, path, desktop: desktop.id };
    },
    list(args) {
      return {
        editors: editors(args).map((e) => ({
          id: e.id, path: e.path, desktop: e.desktop.id, dirty: e.overlay.editorDirty,
          host: hostOfId(e.desktop, e.overlay.editorOwnerProcessId)
        }))
      };
    },
    read(args) {
      const e = editorRef(args);
      const text = e.overlay.editorContent;
      if (text === null) throw new WindowCommandError('busy', 'the file has not been loaded in the window yet');
      return { id: e.id, path: e.path, dirty: e.overlay.editorDirty, text };
    },
    write(args) {
      const e = editorRef(args);
      if (typeof args.text !== 'string') throw new WindowCommandError('invalid', 'text is required');
      const controller = deps.overlays.editorController(e.overlay);
      if (controller) {
        const r = controller.replace(args.text);
        if (!r.ok) throw new WindowCommandError(r.reason, r.detail);
      } else {
        // Not mounted (another desktop is showing): the text becomes the unsaved draft the editor
        // opens with — and, being unverified, is checked against the file before any save.
        deps.overlays.updateEditorBuffer(e.overlay, args.text, true);
      }
      return { id: e.id, dirty: true };
    },
    async save(args) {
      const e = editorRef(args);
      const controller = deps.overlays.editorController(e.overlay);
      if (!controller) throw new WindowCommandError('refused', 'the editor is not showing; switch to its desktop');
      const r = await controller.save();
      if (!r.ok) throw new WindowCommandError(r.reason, r.detail);
      return { id: e.id, saved: true };
    },
    close(args) {
      const e = editorRef(args);
      if (e.overlay.editorDirty) {
        if (args.discard === true) throw new WindowCommandError('refused', 'close it in the window');
        throw new WindowCommandError('dirty', `unsaved changes to ${short(e.path)}`);
      }
      // As in open: a program waits for this edit, and only the user ends it.
      if (deps.answersRound?.(e.desktop.id, e.overlay.editingFilePath ?? e.path)) {
        throw new WindowCommandError('busy', `the user is editing ${short(e.path)} for another program on that desktop`);
      }
      deps.overlays.closeEditor(e.overlay);
      return { id: e.id, closed: true };
    }
  };

  const viewer: WindowDomain = {
    open(args, ctx) {
      const path = required(args, 'path');
      const desktop = targetDesktop(deps, args, ctx);
      // A flag that is not a boolean is refused, never read as "no": `panel: "true"` used to open the
      // overlay (id `viewer:<desktop>`) when the caller asked for a panel.
      if (args.panel !== undefined && typeof args.panel !== 'boolean') throw new WindowCommandError('invalid', 'panel must be true or false');
      const owner = sessionOnHost(deps, desktop, args, ctx);
      // The file is on the host the call came from; the viewer records it, so it reads there even
      // when its owner terminal is gone or not connected yet — never on this machine.
      if (args.panel === true) {
        // Beside the caller's terminal, not over the desktop: the user keeps typing while it shows.
        if (!deps.viewerPanels) throw new WindowCommandError('unsupported', 'this window cannot show viewer panels');
        const id = deps.viewerPanels.open(desktop.id, path, { owner: owner.id, beside: owner.id, hostKey: ctx.host });
        if (!id) throw new WindowCommandError('failed', 'the panel could not be added');
        return { id, path, desktop: desktop.id, panel: true };
      }
      deps.overlays.openViewer(deps.ensureOverlay(desktop.id), path, { ownerProcessId: owner.id, hostKey: ctx.host, focus: false });
      return { id: `viewer:${desktop.id}`, path, desktop: desktop.id };
    },
    list(args) {
      return { viewers: viewers(args).map((v) => ({ id: v.id, path: v.path, desktop: v.desktop.id, ...(v.panel ? { panel: true } : {}) })) };
    },
    close(args) {
      const ref = str(args.id) ?? str(args.path);
      if (!ref) throw new WindowCommandError('invalid', 'id or path is required');
      const v = pickByIdOrPath(viewers(args), ref, 'viewer');
      if (v.panel || !v.overlay) {
        deps.viewerPanels?.close(v.desktop.id, v.id);
        return { id: v.id, closed: true };
      }
      // a command's close means closed: not back to a folder the viewer was showing before
      deps.overlays.closeViewer(v.overlay, { all: true });
      return { id: v.id, closed: true };
    }
  };

  const panel: WindowDomain = {
    kinds() {
      return {
        kinds: deps.panelKinds.kinds.map((k) => ({
          kind: k.kind, label: k.title, needsRepo: true, opens: deps.panelKinds.opensBare(k.kind)
        }))
      };
    },
    open(args, ctx) {
      const kind = required(args, 'kind');
      if (!deps.panelKinds.kinds.some((k) => k.kind === kind)) throw new WindowCommandError('invalid', `unknown panel kind ${short(kind)}`);
      if (!deps.panelKinds.opensBare(kind)) {
        throw new WindowCommandError('unsupported', `${short(kind)} panels open from the command that makes them, not from panel open`);
      }
      const desktop = targetDesktop(deps, args, ctx);
      const owner = sessionOnHost(deps, desktop, args, ctx);
      const sessionManagerId = requireConnected(owner);
      const repo = str(args.repo) ?? deps.repoOf(owner);
      if (!repo) throw new WindowCommandError('invalid', 'repo is required (the session has not reported a directory)');
      const opened = deps.panels.open(desktop.id, kind, { sessionManagerId, repoPath: repo }, null, owner.id);
      return { id: opened.id, kind, repo: opened.target.repoPath, desktop: desktop.id };
    },
    list(args) {
      return {
        panels: panels(args).map(({ desktop, panel: p }) => ({
          id: p.id, kind: p.kind, repo: p.target.repoPath, desktop: desktop.id, frozen: !p.connected
        }))
      };
    },
    read(args) {
      const { panel: p } = panelById(required(args, 'id'));
      return { id: p.id, kind: p.kind, repo: p.target.repoPath, data: p.data };
    },
    refresh(args) {
      const { desktop, panel: p } = panelById(required(args, 'id'));
      const outcome = deps.panels.refresh(desktop.id, p.id);
      if (outcome === 'frozen') throw new WindowCommandError('refused', 'the panel is disconnected; reconnect it in the window');
      if (outcome === 'not-refillable') throw new WindowCommandError('unsupported', 'this panel cannot fetch its own contents');
      if (outcome === 'not-found') throw new WindowCommandError('not-found', `no panel ${short(p.id)}`);
      return { id: p.id, refreshed: true };
    },
    close(args) {
      const { desktop, panel: p } = panelById(required(args, 'id'));
      deps.panels.close(desktop.id, p.id);
      return { id: p.id, closed: true };
    },
    /**
     * `bctl http` / MCP `http_request`: the daemon of the caller's host parsed the request and
     * asks for it to be shown beside the caller. The panel renders what it is given; it parses nothing.
     */
    http(args, ctx) {
      const request = args.request;
      if (!request || typeof request !== 'object') throw new WindowCommandError('invalid', 'request is required');
      const desktop = targetDesktop(deps, args, ctx);
      const owner = sessionOnHost(deps, desktop, args, ctx);
      const sessionManagerId = requireConnected(owner);
      const opened = deps.panels.openHttp(desktop.id, sessionManagerId, request, args.response ?? null, owner.id);
      if (!opened) throw new WindowCommandError('invalid', 'the request has no URL or is too large to keep');
      return { id: opened.id, kind: 'httpRequest', desktop: desktop.id };
    }
  };

  // What `chat open` can start. A legacy `copilot` chat (a read-only Copilot SDK transcript) can
  // still be listed and closed, but nothing opens one: Copilot CLI is an ACP agent (`agent: copilot`).
  const CHAT_COMMANDS: Record<string, PtyRequestEvent['type']> = { acp: 'acp', claude: 'claude' };

  const chat: WindowDomain = {
    open(args, ctx) {
      const kind = required(args, 'kind');
      const type = Object.prototype.hasOwnProperty.call(CHAT_COMMANDS, kind) ? CHAT_COMMANDS[kind] : undefined;
      if (!type) throw new WindowCommandError('invalid', 'kind must be acp or claude');
      const desktop = targetDesktop(deps, args, ctx);
      const owner = sessionOnHost(deps, desktop, args, ctx);
      const sessionManagerId = requireConnected(owner);
      const overlay = deps.ensureOverlay(desktop.id);
      const before = new Set(overlay.allChats().map((s) => s.id));
      // Exactly what typing `/claude` (or `/acp <agent>`) in that terminal does. `agent` names the
      // ACP agent (copilot, agy, opencode, codex, cursor, or any ACP CLI command line); `command` is its older name.
      // With neither, no picker: the host starts what bare `/acp` would preselect (D10) — BEAGLE_ACP_COMMAND, else
      // the project's last agent, else its default.
      // `cwd` (acp, claude): a directory on that host, made absolute by the caller; the host refuses one that is not there.
      const command = type === 'acp' ? (str(args.agent) ?? str(args.command)) : str(args.command);
      const cwd = str(args.cwd);
      // `permission` (acp): the level asked for. The caller's host checked it and, for Allow all from anything but a
      // window, asked the user first and stamped `permissionConsent` (ChatOpenPermission); unstamped Allow all is
      // refused here rather than quietly opened at a lower level the caller did not ask for.
      const permission = str(args.permission);
      const permissionConsent = str(args.permissionConsent);
      if (permission && type !== 'acp') throw new WindowCommandError('invalid', 'permission applies to an acp chat only');
      if (permission === 'allow-all' && permissionConsent !== 'user') {
        throw new WindowCommandError('refused', 'Allow all needs the user’s consent; ask for it through a BeagleTerm terminal');
      }
      deps.overlays.handlePtyRequest(overlay, {
        type, args: [], command, sessionManagerId, ...(cwd ? { cwd } : {}),
        ...(permission ? { permission } : {}),
        // Not the user's own act unless they said Allow: the host then never starts it at Allow all, whether from a
        // flag in `agent`, a remembered level or the default.
        ...(type === 'acp' && permissionConsent !== 'user' ? { openedByCaller: true } : {})
      }, { focus: false });
      const slot = overlay.allChats().find((s) => !before.has(s.id));
      if (!slot) throw new WindowCommandError('failed', 'the chat did not open');
      // Say which agent started, so a caller can see its choice arrived: an `agent` lost on the way
      // (an older bctl dropped arguments it did not know) used to open the default agent with
      // nothing in the reply to tell the two apart.
      return { id: slot.id, kind, desktop: desktop.id, ...(type === 'acp' ? { agent: command ?? 'default' } : {}) };
    },
    list(args) {
      return {
        chats: chats(args).map(({ desktop, slot }) => ({
          id: slot.id, kind: slot.kind, desktop: desktop.id, owner: slot.ownerProcessId, state: deps.chatState(slot)
        }))
      };
    },
    close(args) {
      const { overlay, slot } = chatById(required(args, 'id'));
      overlay.closeChat(slot.kind, slot.id);
      return { id: slot.id, closed: true };
    }
  };

  type OverlayEntry = { id: string; type: string; label: string; desktop: Desktop; processId?: string; slot?: AgentChatSlot; overlay?: WindowOverlay };

  function overlayEntries(args: Record<string, unknown>): OverlayEntry[] {
    const out: OverlayEntry[] = [];
    for (const e of editors(args)) out.push({ id: e.id, type: 'editor', label: e.path, desktop: e.desktop });
    for (const v of viewers(args)) out.push({ id: v.id, type: 'viewer', label: v.path, desktop: v.desktop, ...(v.panel ? { processId: v.id } : {}) });
    for (const { desktop, panel: p } of panels(args)) {
      const title = deps.panelKinds.kinds.find((k) => k.kind === p.kind)?.title ?? p.kind;
      out.push({ id: p.id, type: 'panel', label: `${title} ${p.target.repoPath}`, desktop });
    }
    for (const { desktop, overlay, slot } of chats(args)) {
      out.push({ id: slot.id, type: 'chat', label: slot.kind, desktop, processId: slot.processId ?? undefined, slot, overlay });
    }
    for (const desktop of listedDesktops(deps, args)) {
      for (const b of deps.browsers.panelsFor(desktop.id)) out.push({ id: b.id, type: 'browser', label: b.title || b.url, desktop });
      for (const pid of deps.dock.dockedFor(desktop.id)) {
        const p = processOn(desktop, pid);
        out.push({ id: pid, type: 'dock', label: p?.name ?? pid, desktop, processId: pid });
      }
    }
    return out;
  }

  const overlay: WindowDomain = {
    list(args) {
      return { overlays: overlayEntries(args).map((o) => ({ id: o.id, type: o.type, label: o.label, desktop: o.desktop.id })) };
    },
    focus(args) {
      const id = required(args, 'id');
      const entry = overlayEntries({}).find((o) => o.id === id);
      if (!entry) throw new WindowCommandError('not-found', `nothing open is ${short(id)}`);
      const focused = deps.focus(entry.desktop.id, entry.processId);
      if (focused && entry.slot && entry.overlay) entry.overlay.selectChat(entry.slot.kind, entry.slot.id);
      return { id, focused };
    }
  };

  const dock: WindowDomain = {
    list(args) {
      return {
        docked: listedDesktops(deps, args).flatMap((desktop) => deps.dock.dockedFor(desktop.id).map((pid) => {
          const p = processOn(desktop, pid);
          return {
            processId: pid, daemonProcessId: p?.daemonProcessId ?? null, desktop: desktop.id, label: p?.name ?? pid,
            column: deps.dock.columnOf(desktop.id, pid)
          };
        })),
        columns: listedDesktops(deps, args).map((desktop) => ({
          desktop: desktop.id,
          columns: deps.dock.columnsFor(desktop.id).map((c, i) => ({ id: c.id, type: c.type, position: i + 1 }))
        })),
        visible: deps.dock.visible
      };
    },
    /**
     * Put a terminal in a dock column (docking it if it was not): `process` is its desktop process id,
     * its daemon process id or its name; `column` an id, a 1-based position, or a type.
     */
    move(args) {
      const ref = required(args, 'process');
      const columnRef = required(args, 'column');
      for (const desktop of listedDesktops(deps, args)) {
        const p = desktop.processes.find((x) => x.id === ref || x.daemonProcessId === ref)
          ?? desktop.processes.find((x) => x.name === ref);
        if (!p) continue;
        const column = findColumn(deps.dock.columnsFor(desktop.id), columnRef);
        if (!column) throw new WindowCommandError('not-found', `desktop ${short(desktop.id)} has no dock column ${short(columnRef)}`);
        deps.dock.moveToColumn(desktop.id, p.id, column.id);
        return { processId: p.id, desktop: desktop.id, column: column.id, type: column.type };
      }
      throw new WindowCommandError('not-found', `no terminal is ${short(ref)}`);
    },
    show() {
      deps.dock.open();
      return { visible: deps.dock.visible };
    },
    hide() {
      if (deps.dock.visible) deps.dock.toggleVisible();
      return { visible: deps.dock.visible };
    }
  };

  // The window itself. `screenshot` is answered in the GUI backend (WindowHub), which never forwards
  // it here; `show` is the one thing it asks of the page around a capture of another desktop —
  // switch to it (by the focus rule above), and say which desktop was showing so it can switch back.
  const window: WindowDomain = {
    show(args) {
      const desktopId = required(args, 'desktopId');
      if (!deps.desktops().some((d) => d.id === desktopId)) {
        throw new WindowCommandError('not-found', `no desktop is ${short(desktopId)}`);
      }
      const previous = deps.activeDesktopId();
      if (previous !== desktopId) deps.quietSwitch?.(desktopId);
      const shown = previous === desktopId || deps.focus(desktopId);
      return { shown, previous };
    }
  };

  return { editor, viewer, panel, chat, overlay, dock, window };
}

/** OverlayManager satisfies the handlers' `overlays` dep; this keeps the two in step at compile time. */
export type OverlayManagerForWindow = Pick<
  OverlayManager,
  'openEditor' | 'closeEditor' | 'updateEditorBuffer' | 'editorController' | 'openViewer' | 'closeViewer' | 'handlePtyRequest'
>;
