// Types only: the emulator itself is a lazily loaded chunk (`$lib/terminal/xterm-loader`), handed
// to createPtyInstance by a caller that has awaited it. A runtime import here would put xterm back
// in the entry bundle.
import { cursorBlinkRest } from './cursor-blink-rest';
import type { IMarker, Terminal } from '@xterm/xterm';
import type { SerializeAddon } from '@xterm/addon-serialize';
import { registerTerminalIdentity } from '$lib/terminal/terminal-identity';
import { REPORT_ONLY_WINDOW_OPTIONS } from '$lib/terminal/window-options';
import { registerColorSchemeReporting } from '$lib/terminal/color-scheme-report';
import { drawItermImage, imageHandlerOf } from '$lib/terminal/iterm-image';
import type { XtermModule } from '$lib/terminal/xterm-loader';
import { attachGpuRenderer, type GpuRenderer } from '$lib/terminal/gpu-renderer';
import { themeStore } from '$lib/theme/theme.svelte';
import { parseOsc52Request } from './osc52';
import { applyOsc52 } from './clipboard-policy';
import { keepScrollbarVisible } from './xterm-scrollbar';
import { resizeWhileHidden } from './xterm-hidden-resize';
import { settingsStore } from '$lib/stores/settings.svelte';
import { clipboardPrompt } from '$lib/stores/clipboard-prompt.svelte';
import { osc133ExitCode, osc133Kind, pickPromptLine } from './shell-marks';
import { typographyStore } from '$lib/theme/typography.svelte';
import { isLeaderChord } from '$lib/leader/keys';
import { isTerminalCopyChord, isTerminalPasteChord, unclaimedTerminalKey } from './terminal-focus';
import { parseOsc7Cwd, parseOsc9Cwd } from './terminal-context';
import { addPromptMark } from './prompt-marks';
import { isShiftEnterCompanion, shiftEnterSequence } from './terminal-shift-enter';
import { shiftEnterMode } from '$lib/stores/terminal-preferences.svelte';
import { filesBesideText, pastedFiles } from './terminal-image-paste';
import { claimDrop, droppedFiles } from './host-file-transfer';
import { copyText, isSelectionCopyKey } from './terminal-copy';
import { opensOnClick, registerPathLinks } from '$lib/terminal/path-links';
import { registerXtermBottom } from './reveal-latest';
import { attachTouchScroll, terminalDrawsItsOwnScroll, terminalTakesDrag, type WheelDirection, type Point } from './touch-scroll';
import type { PathMatch } from './agent-path-links';

// Re-exported, not defined here: the shrink math is pure and lives in its own module so its unit
// test does not have to import this file — and with it xterm and four addons. See pty-shrink.ts.
export { computeShrinkHeight, type ShrinkBuffer } from './pty-shrink';

// Fallbacks only. The live values come from typographyStore, which is what the Settings screen
// writes to; these are what a terminal gets before any preference has loaded, and they are kept
// exported because the E2E geometry tests pin against them.
export const PTY_FONT_SIZE = 14;
export const PTY_LINE_HEIGHT = 1.0;
export const PTY_FONT_FAMILY = 'Cascadia Mono, Consolas, Menlo, Monaco, monospace';
// MUST match the `--scrollbar-width` CSS custom property in global.css. xterm's own scrollbar
// is drawn at that width (global.css overrides xterm 6's default 14px), so the
// column math must reserve exactly that many pixels or the last column drifts. Keep the
// two in sync — they are the single source of truth for usable terminal width.
export const PTY_SCROLLBAR_WIDTH = 10;

/**
 * One OSC 133 prompt: its absolute buffer line, and the status its command finished with (absent
 * while it runs, or when the shell gave none). Kept beside the serialized screen because the
 * SerializeAddon writes cells and colours only — no OSC — so a replayed screen would otherwise come
 * back with no exit-status bars and nothing for Ctrl+Shift+Up/Down to jump to.
 */
export interface PromptMark {
  line: number;
  code?: number;
}

export interface PtyInstance {
  terminal: Terminal;
  serializeAddon: SerializeAddon;
  /** The live prompt marks, oldest first. */
  promptMarks: () => PromptMark[];
  /** Re-creates saved marks on a terminal the saved screen has just been written into. */
  restorePromptMarks: (marks: readonly PromptMark[]) => void;
  /**
   * The terminal's WebGL renderer: released when nothing will stream into it again (an exited
   * block) or while it is out of sight, acquired again when it is seen. See gpu-renderer.ts.
   */
  gpuRenderer: GpuRenderer;
  /**
   * Re-measures the DOM renderer's glyph spacing. A DOM renderer built while the terminal had no
   * box — WebGL released in a background desktop or parked slot (`display:none`), or a terminal
   * opened there — measured every glyph as 0 wide and set the rows' letter-spacing to a whole
   * cell, so its first frame on being shown is double-spaced. Call it once the terminal has a box
   * again, before paint (a ResizeObserver callback). A no-op on WebGL, which measures its own.
   */
  remeasure: () => void;
  /** Whether the terminal holds a picture a program drew (sixel, iTerm2): those exist only on its canvas. */
  hasImages: () => boolean;
  dispose: () => void;
}

type XtermElement = HTMLElement & { __beagleXterm?: Terminal };

export function exposeTerminalForTests(terminal: Terminal): () => void {
  const element = terminal.element as XtermElement | undefined;
  if (!element || !import.meta.env.DEV) return () => {};

  element.__beagleXterm = terminal;
  return () => {
    if (element.__beagleXterm === terminal) delete element.__beagleXterm;
  };
}

/** What the program in a terminal says about where it is and what it is called (terminal-context.ts). */
export interface PtyContextListener {
  /** A directory the program reported (OSC 7 / OSC 9;9). */
  onCwd?: (path: string) => void;
  /** The window title the program set (OSC 0 / OSC 2). */
  onTitle?: (title: string) => void;
  /**
   * A link in the terminal was clicked. The terminal's owner opens it knowing the host it is on
   * (browser-open.ts: a localhost address there is forwarded first). Without it, xterm's default
   * `window.open` — a bare WebView in the desktop window. The click's event carries its modifiers,
   * which name where it opens (link-open.svelte.ts).
   */
  onLink?: (uri: string, event: MouseEvent) => void;
  /**
   * A file path printed in the terminal was clicked (path-links.ts). The owner opens it on the
   * terminal's host. Without it, paths stay plain text.
   */
  onPath?: (path: PathMatch, event: MouseEvent) => void;
  /** A right click on a link: the owner shows the link menu there. */
  onLinkMenu?: (uri: string, at: { x: number; y: number }) => void;
  /** A right click on a printed file path: the owner shows the path's menu there (link-actions.ts). */
  onPathMenu?: (path: PathMatch, at: { x: number; y: number }) => void;
  /**
   * The keyboard's way to a link (Ctrl+Shift+L, the Menu key, or Shift+F10): canvas links cannot take focus,
   * so the owner is handed the visible screen's rows, wrapped lines joined, to list its links.
   */
  onLinksRequested?: (rows: string[], at: { x: number; y: number }) => void;
  /**
   * Files were pasted with no text beside them (a screenshot, a file copied in the file manager), or dropped on
   * the terminal. The terminal's owner puts them on the terminal's host and pastes their paths
   * (host-file-transfer.ts). `folders` counts dropped folders, which cannot be read in the page and are left out.
   * Without it, a paste does what it always did (xterm pastes the clipboard's text) and a drop is the pane's.
   */
  onAttachFiles?: (files: File[], folders: number) => void;
  /** Files that lay beside a pasted text (a picture copied out of a page). The text was pasted; often there are none. */
  onFilesBesideText?: (files: File[]) => void;
  /**
   * The daemon process id of the program in this terminal, for a question it asks the user (an OSC 52
   * read): the id whose ring lights while it waits (question-placement.ts).
   */
  asker?: () => string | null;
}

function isWebUri(uri: string): boolean {
  try {
    const u = new URL(uri);
    return u.protocol === 'http:' || u.protocol === 'https:';
  } catch {
    return false;
  }
}

export function createPtyInstance(
  xterm: XtermModule,
  container: HTMLElement,
  keyEventHandler?: (event: KeyboardEvent) => boolean,
  context?: PtyContextListener,
  /**
   * False for a terminal that will never stream (a replayed record): it must not take a WebGL
   * context even briefly, or restoring a desktop of finished blocks costs the live terminals
   * theirs (Chromium drops the oldest). See gpu-renderer.ts.
   */
  gpu = true
): PtyInstance {
  const { Terminal, Unicode11Addon, UnicodeGraphemesAddon, WebLinksAddon, SerializeAddon, ImageAddon } = xterm;
  // The link under the pointer — a printed URL or an OSC 8 hyperlink — for a right click on it
  // (both report hover, not context menus).
  let hoveredLink: string | null = null;
  let hoveredPath: PathMatch | null = null;
  const terminal = new Terminal({
    cursorBlink: true,
    cursorStyle: 'block',
    fontFamily: typographyStore.current.monoFamily,
    fontSize: typographyStore.current.terminalSize,
    lineHeight: typographyStore.current.terminalLineHeight,
    // A bare LF is a cursor DOWN, column kept — never CR+LF. ConPTY uses it to reach the cell below
    // the cursor (`  A<LF>B` puts B under A's end); converting it threw that text to column 0, which
    // is how Claude Code's two-space-indented lines came out flush left with stray fragments while it
    // redrew. A Linux PTY turns `\n` into `\r\n` itself (onlcr), and every write of our own sends CR LF.
    convertEol: false,
    rescaleOverlappingGlyphs: true,
    theme: themeStore.getXtermTheme(),
    allowProposedApi: true,
    // Size reports only, so sixel and image tools can size a picture; nothing that moves or resizes
    // the window, nothing that reads the title back. See window-options.ts.
    windowOptions: { ...REPORT_ONLY_WINDOW_OPTIONS },
    // OSC 8 hyperlinks ("Click here to authenticate" in a sign-in flow) are not the web-links
    // addon's: without a handler xterm runs its own confirm() + window.open(), which in the desktop
    // window is a bare WebView popup with none of the user's sign-ins and no choice of browser. They
    // go to the same owner callbacks as a printed URL, so one place decides where every link opens.
    linkHandler: {
      activate: (event, uri) => { if (isWebUri(uri) && opensOnClick(event)) context?.onLink?.(uri, event); },
      hover: (_event, uri) => { hoveredLink = isWebUri(uri) ? uri : null; },
      leave: () => { hoveredLink = null; },
      allowNonHttpProtocols: false
    }
  });

  const unicode11Addon = new Unicode11Addon();
  terminal.loadAddon(unicode11Addon);
  terminal.unicode.activeVersion = '11';

  const unicodeGraphemesAddon = new UnicodeGraphemesAddon();
  terminal.loadAddon(unicodeGraphemesAddon);

  const onLink = context?.onLink;
  const webLinksAddon = onLink
    ? new WebLinksAddon((event, uri) => { if (opensOnClick(event)) onLink(uri, event); }, {
        hover: (_event, text) => { hoveredLink = text; },
        leave: () => { hoveredLink = null; }
      })
    : new WebLinksAddon();
  terminal.loadAddon(webLinksAddon);
  const onPath = context?.onPath;
  const disposePathLinks = onPath
    ? registerPathLinks(terminal, onPath, context?.onPathMenu ? (p) => { hoveredPath = p; } : undefined)
    : null;

  const serializeAddon = new SerializeAddon();
  terminal.loadAddon(serializeAddon);

  // Images a program draws (sixel, the iTerm2 inline-image protocol: `img2sixel`, `chafa`,
  // `imgcat`, matplotlib's sixel backend) render in place. Kept per terminal, so the store is
  // bounded well below the addon's 128 MB default: a desktop holds many terminals. They are a live
  // view only — a reattach repaints the daemon's text screen, which holds no pixels.
  const imageAddon = ImageAddon ? new ImageAddon({ storageLimit: 32 }) : null;
  if (imageAddon) terminal.loadAddon(imageAddon);

  // Answers what xterm.js does not when a program asks which terminal this is (XTVERSION), from
  // the same identity the daemon puts in the environment. See terminal-identity.ts.
  registerTerminalIdentity(terminal);

  // Dark/light reporting: CSI ? 996 n, and a pushed report on every theme change while the program
  // holds mode 2031 (color-scheme-report.ts). From the theme the terminal is drawn with.
  const colorScheme = registerColorSchemeReporting(terminal, {
    current: () => (themeStore.current.appearance === 'light' ? 'light' : 'dark'),
    onChange: (fn) => themeStore.onChange(() => fn())
  });

  // OSC 1337 SetUserVar is the daemon's (OscSignals.cs keeps a bounded per-process map and sends it
  // with process:activity; see user-vars.ts). Here it is only swallowed, so it is not handed to the
  // image addon. Registered after the addon so it runs first: an image the addon would refuse although iTerm2
  // draws it is put right here (iterm-image.ts), and anything else falls through to the addon.
  const imageHandler = imageHandlerOf(imageAddon);
  terminal.parser.registerOscHandler(1337, (data) => data.startsWith('SetUserVar=') || drawItermImage(imageHandler, data));

  // OSC 52: a program (often over SSH) writing to, or asking for, the clipboard. What it may do is
  // the user's clipboard policy (Settings > Privacy); see clipboard-policy.ts.
  terminal.parser.registerOscHandler(52, (data) => {
    const req = parseOsc52Request(data);
    if (req) {
      void applyOsc52(req, {
        writePolicy: () => settingsStore.clipboardWrite,
        readPolicy: () => settingsStore.clipboardRead,
        readClipboard: () => navigator.clipboard.readText(),
        writeClipboard: (text) => navigator.clipboard.writeText(text),
        confirm: (c) => clipboardPrompt.ask(c, { el: container, activityId: context?.asker?.() ?? null }),
        reply: (reply) => terminal.input(reply, false)
      });
    }
    return true;
  });

  // OSC 133 prompt marks, from shells with integration enabled. Each prompt start leaves a marker
  // on its line; Ctrl+Shift+Up/Down scroll to the previous/next one. Markers dispose themselves
  // when their line scrolls out of the buffer; `addPromptMark` drops those entries as new prompts
  // arrive (and caps the list), so it does not grow one entry per command for the terminal's life.
  const prompts: Array<{ marker: IMarker; code?: number }> = [];
  let lastPrompt: { marker: IMarker; code?: number } | undefined;
  // Dot a prompt line green for success, red for any other status.
  const markStatus = (prompt: { marker: IMarker; code?: number }, code: number): void => {
    prompt.code = code;
    const dot = terminal.registerDecoration({ marker: prompt.marker, x: 0, width: 1 });
    dot?.onRender((el) => {
      el.classList.add('cmd-status', code === 0 ? 'cmd-ok' : 'cmd-fail');
      el.title = code === 0 ? 'Succeeded' : `Exit status ${code}`;
    });
  };
  // Where the program is now, for the window's header. Handled (true) when it is a directory
  // report; xterm has no default for either, so nothing else is lost.
  terminal.parser.registerOscHandler(7, (data) => {
    const path = parseOsc7Cwd(data);
    if (path) context?.onCwd?.(path);
    return true;
  });
  // Only the ConEmu cwd form (9;9) is handled here. A notification (OSC 9;text, 777, 99) and
  // progress (9;4) are the daemon's: it reads the same stream (OscSignals.cs) and one path feeds the
  // dock card's progress bar and attention. Handling them here too would raise each twice.
  terminal.parser.registerOscHandler(9, (data) => {
    const path = parseOsc9Cwd(data);
    if (!path) return false;
    context?.onCwd?.(path);
    return true;
  });
  terminal.onTitleChange((title) => context?.onTitle?.(title));
  terminal.parser.registerOscHandler(133, (data) => {
    const kind = osc133Kind(data);
    if (kind === 'A') {
      const marker = terminal.registerMarker(0);
      lastPrompt = marker ? { marker } : undefined;
      if (lastPrompt) addPromptMark(prompts, lastPrompt);
    } else if (kind === 'D' && lastPrompt && !lastPrompt.marker.isDisposed) {
      // The command that started at the last prompt has finished (a status the shell did not
      // give leaves no dot).
      const code = osc133ExitCode(data);
      if (code !== undefined) markStatus(lastPrompt, code);
      lastPrompt = undefined;
    }
    return true;
  });
  const promptMarks = (): PromptMark[] =>
    prompts
      .filter((p) => !p.marker.isDisposed)
      .map((p) => (p.code === undefined ? { line: p.marker.line } : { line: p.marker.line, code: p.code }));
  const restorePromptMarks = (marks: readonly PromptMark[]): void => {
    // registerMarker takes an offset from the cursor; the saved lines are absolute.
    const buf = terminal.buffer.active;
    const cursor = buf.baseY + buf.cursorY;
    for (const mark of marks) {
      if (mark.line < 0 || mark.line >= buf.length) continue;
      const marker = terminal.registerMarker(mark.line - cursor);
      if (!marker) continue;
      const prompt: { marker: IMarker; code?: number } = { marker };
      addPromptMark(prompts, prompt);
      if (mark.code !== undefined) markStatus(prompt, mark.code);
    }
  };
  const jumpPrompt = (dir: 'up' | 'down'): void => {
    const live = promptMarks().map((m) => m.line);
    const target = pickPromptLine(live, terminal.buffer.active.viewportY, dir);
    if (target !== undefined) terminal.scrollToLine(target);
  };

  // A copy clears the selection when it was Ctrl+C, so the next Ctrl+C is the program's ^C again.
  const copySelection = (clear: boolean) => {
    const selection = terminal.getSelection();
    if (!selection) return;
    if (clear) terminal.clearSelection();
    void copyText(selection).then((ok) => {
      if (!ok) console.warn('[pty] copy to clipboard failed');
    });
  };

  terminal.attachCustomKeyEventHandler((event) => {
    if (keyEventHandler && keyEventHandler(event) === false) return false;
    // Copy and paste are the terminal's, not the program's. Returning false keeps xterm from
    // sending them (Ctrl+V would be \x16, Ctrl/Shift+Insert an escape sequence) WITHOUT cancelling
    // the event: a paste then arrives through the browser's native `paste` event on xterm's
    // textarea, multiline included, and a copy is done by the listener below.
    if (isTerminalPasteChord(event) || isTerminalCopyChord(event)) return false;
    // Ctrl+C over a selection copies it; with nothing selected it is ^C, as always (terminal-copy.ts).
    if (isSelectionCopyKey(event) && terminal.hasSelection()) {
      event.preventDefault();
      copySelection(true);
      return false;
    }
    // The screen's links, from the keyboard. Ctrl+Shift+L reaches a program as Ctrl+L (a terminal
    // cannot send Shift with a Ctrl letter), and the Menu key sends nothing at all, so neither is
    // taken from a program that could tell it apart.
    if (context?.onLinksRequested && event.type === 'keydown' && !event.altKey && !event.metaKey &&
        ((event.ctrlKey && event.shiftKey && event.key.toLowerCase() === 'l') ||
         (event.key === 'ContextMenu' && !event.ctrlKey && !event.shiftKey) ||
         (event.key === 'F10' && event.shiftKey && !event.ctrlKey))) {
      event.preventDefault();
      const rect = container.getBoundingClientRect();
      context.onLinksRequested(visibleRows(terminal), { x: rect.left + 12, y: rect.top + 12 });
      return false;
    }
    // xterm sends `\r` for Shift+Enter — indistinguishable from Enter, so Claude Code submitted
    // instead of breaking the line. Send Alt+Enter, as its /terminal-setup does (terminal-shift-enter.ts).
    const mode = shiftEnterMode();
    const shiftEnter = shiftEnterSequence(event, mode);
    if (shiftEnter !== null) {
      event.preventDefault();
      terminal.input(shiftEnter, true);
      return false;
    }
    if (isShiftEnterCompanion(event, mode)) return false;
    // Ctrl+' only gets here when the app let it through (the leader pressed twice, or another
    // leader chosen). xterm has no byte for it; a terminal sends the apostrophe.
    if (event.type === 'keydown' && isLeaderChord(event, "ctrl+'")) {
      event.preventDefault();
      terminal.input("'", true);
      return false;
    }
    // Prompt jump scrolls the shell's own scrollback. A full-screen program (alternate screen) has
    // none to jump through and may bind the chord itself, so there it is the program's key.
    if (event.type === 'keydown' && event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey &&
        (event.key === 'ArrowUp' || event.key === 'ArrowDown') &&
        terminal.buffer.active.type === 'normal') {
      jumpPrompt(event.key === 'ArrowUp' ? 'up' : 'down');
      return false;
    }
    return true;
  });

  terminal.open(container);
  // A rail click that reveals this terminal's CLI brings it to its bottom too (reveal-latest.ts).
  const unregisterBottom = registerXtermBottom(container, () => terminal.scrollToBottom());
  // The scrollbar is shown whenever there is history to scroll, not only after a hover (xterm-scrollbar.ts).
  keepScrollbarVisible(terminal);
  // Fitted while off screen, it goes on following its output (xterm-hidden-resize.ts).
  const hiddenResize = resizeWhileHidden(terminal);
  // WebGL needs the opened terminal (gpu-renderer.ts: why, and when it is given back).
  const { WebglAddon } = xterm;
  const renderer = attachGpuRenderer(terminal, gpu && WebglAddon ? () => new WebglAddon() : undefined);

  // A focused terminal takes the whole keyboard. xterm cancels every key it turns into input, so
  // what bubbles up to here is what it did not take — and that would otherwise reach the page's
  // own listeners and then WebView2's accelerators (reload, zoom, DevTools, print). See
  // unclaimedTerminalKey. Only the app's eject chord is handled before this (window-keys.ts).
  const onUnclaimedKey = (event: KeyboardEvent) => {
    switch (unclaimedTerminalKey(event)) {
      case 'paste':
        event.stopPropagation();
        return;
      case 'copy': {
        event.preventDefault();
        event.stopPropagation();
        copySelection(false);
        return;
      }
      case 'swallow':
        event.preventDefault();
        event.stopPropagation();
        return;
      case 'pass':
        return;
    }
  };
  container.addEventListener('keydown', onUnclaimedKey);

  // Capture phase, ahead of xterm's own paste handler on its textarea: a clipboard of files only is
  // taken here, anything with text goes on to xterm unchanged.
  const onAttachFiles = context?.onAttachFiles;
  const onPaste = (event: ClipboardEvent) => {
    if (!onAttachFiles) return;
    const files = pastedFiles(event.clipboardData);
    if (!files.length) return context?.onFilesBesideText?.(filesBesideText(event.clipboardData));
    event.preventDefault();
    event.stopPropagation();
    onAttachFiles(files, 0);
  };
  container.addEventListener('paste', onPaste, true);
  // A file dropped on the terminal goes to ITS program, the same as a pasted one: claimed here, so the pane around
  // it (which would copy it into the shell's directory) leaves it alone.
  const onDragOver = (event: DragEvent) => {
    if (!onAttachFiles || !event.dataTransfer?.types.includes('Files')) return;
    event.preventDefault();
    event.dataTransfer.dropEffect = 'copy';
  };
  const onDrop = (event: DragEvent) => {
    if (!onAttachFiles) return;
    const { files, folders } = droppedFiles(event.dataTransfer);
    if (!files.length && !folders) return;
    event.preventDefault();
    claimDrop(event);
    onAttachFiles(files, folders);
  };
  container.addEventListener('dragover', onDragOver);
  container.addEventListener('drop', onDrop);
  const onContextMenu = (event: MouseEvent) => {
    // A keyboard context menu (no pointer position) is the key handler's: it lists the screen's links.
    if (hoveredLink && context?.onLinkMenu) {
      event.preventDefault();
      event.stopPropagation();
      context.onLinkMenu(hoveredLink, { x: event.clientX, y: event.clientY });
    } else if (hoveredPath && context?.onPathMenu) {
      event.preventDefault();
      event.stopPropagation();
      context.onPathMenu(hoveredPath, { x: event.clientX, y: event.clientY });
    }
  };
  container.addEventListener('contextmenu', onContextMenu, true);
  // A touchscreen drag over a program that draws its own scrolling (the alternate screen, or mouse reporting on)
  // is a mouse wheel: xterm's touch handling only scrolls its viewport, which the alternate screen does not have,
  // so a full-screen Claude Code did not scroll under a finger at all. Each notch is a wheel event on xterm's
  // screen, so xterm sends exactly what a wheel would — the report the program asked for, or an arrow. The normal
  // buffer with no mouse reporting is left to xterm's own touch scrolling (touch-scroll.ts; the phone shares it).
  const detachTouchScroll = attachTouchScroll(container, {
    // A desktop wheel's own effect, notch by notch: the program's (mouse report / arrows) or the scrollback's.
    claim: (direction) => terminalTakesDrag(terminal, direction),
    notch: (direction, at) =>
      terminalDrawsItsOwnScroll(terminal) ? wheelNotch(container, direction, at) : terminal.scrollLines(direction === 'up' ? -1 : 1)
  });
  const disposeTestExposure = exposeTerminalForTests(terminal);
  // The cursor blinks while someone types here and rests after (cursor-blink-rest.ts): a focused terminal
  // left alone must not keep the page drawing twice a second.
  const blink = cursorBlinkRest(terminal.options);
  const blinkData = terminal.onData(() => blink.wake());
  const onBlinkFocus = () => blink.wake();
  terminal.textarea?.addEventListener('focus', onBlinkFocus);
  blink.wake();
  const unregisterTheme = themeStore.registerTerminal(terminal);

  return {
    terminal,
    serializeAddon,
    promptMarks,
    restorePromptMarks,
    gpuRenderer: renderer,
    remeasure: () => {
      if (renderer.active) return;
      // Not paused while hidden, unlike a refresh: it resets the spacing before this frame paints.
      (terminal as any)._core?._renderService?.handleCharSizeChanged?.();
    },
    hasImages: () => ((imageAddon as { storageUsage?: number } | null)?.storageUsage ?? 0) > 0,
    dispose: () => {
      hiddenResize.dispose();
      blink.dispose();
      blinkData.dispose();
      terminal.textarea?.removeEventListener('focus', onBlinkFocus);
      container.removeEventListener('keydown', onUnclaimedKey);
      container.removeEventListener('paste', onPaste, true);
      container.removeEventListener('dragover', onDragOver);
      container.removeEventListener('drop', onDrop);
      container.removeEventListener('contextmenu', onContextMenu, true);
      detachTouchScroll();
      unregisterTheme();
      colorScheme.dispose();
      disposePathLinks?.();
      unregisterBottom();
      disposeTestExposure();
      renderer.release();
      terminal.dispose();
    }
  };
}

/**
 * The size of one cell in CSS pixels. `measured` is false when xterm has not measured its cells yet
 * and the size is a canvas estimate of a `W`: xterm draws a cell at a width rounded to device
 * pixels, so on a HiDPI screen the estimate runs a little narrow, and a fit computed from it has a
 * few columns too many — a long line then wraps past the right edge of the pane.
 */
export function measureCellDimensions(terminal: Terminal): { width: number; height: number; measured: boolean } {
  const core = (terminal as any)?._core;
  const dims = core?._renderService?.dimensions;
  if (dims?.css?.cell?.width && dims?.css?.cell?.height) {
    return { width: dims.css.cell.width, height: dims.css.cell.height, measured: true };
  }
  const canvas = document.createElement('canvas');
  const ctx = canvas.getContext('2d')!;
  ctx.font = `${PTY_FONT_SIZE}px ${PTY_FONT_FAMILY}`;
  const metrics = ctx.measureText('W');
  return { width: metrics.width, height: Math.ceil(PTY_FONT_SIZE * PTY_LINE_HEIGHT), measured: false };
}

/**
 * Columns and rows for a container. The returned cell size is for the caller to cache and pass
 * back — and it is 0 when it was only an estimate (`measured: false`), so an estimate is never
 * cached: the next fit measures again, by which time xterm usually has.
 */
export function calculateDimensions(
  terminal: Terminal,
  containerWidth: number,
  containerHeight: number,
  cachedCellWidth?: number,
  cachedCellHeight?: number
): { cols: number; rows: number; cellWidth: number; cellHeight: number; measured: boolean } {
  let cellWidth = cachedCellWidth || 0;
  let cellHeight = cachedCellHeight || 0;
  let measured = true;
  if (!cellWidth || !cellHeight) {
    const dims = measureCellDimensions(terminal);
    cellWidth = dims.width;
    cellHeight = dims.height;
    measured = dims.measured;
  }
  const availableWidth = containerWidth - PTY_SCROLLBAR_WIDTH;
  const cols = Math.max(Math.floor(availableWidth / cellWidth), 1);
  const rows = Math.max(Math.floor(containerHeight / cellHeight), 1);
  return measured
    ? { cols, rows, cellWidth, cellHeight, measured }
    : { cols, rows, cellWidth: 0, cellHeight: 0, measured };
}

/**
 * The rows on screen now, a wrapped line joined to the row it continues (so a long address is whole). `all`: every row
 * the terminal holds, for a finished block whose whole output is what is on screen.
 */
export function visibleRows(terminal: { rows: number; buffer: { active: { viewportY: number; length: number; getLine(i: number): { isWrapped: boolean; translateToString(trim?: boolean): string } | undefined } } }, all = false): string[] {
  const buffer = terminal.buffer.active;
  const rows: string[] = [];
  const end = all ? buffer.length : buffer.viewportY + terminal.rows;
  for (let i = all ? 0 : buffer.viewportY; i < end; i++) {
    const line = buffer.getLine(i);
    if (!line) break;
    const text = line.translateToString(true);
    if (line.isWrapped && rows.length > 0) rows[rows.length - 1] += text;
    else rows.push(text);
  }
  return rows;
}

/** One wheel notch at client point `at`, dispatched where xterm listens for the wheel. */
function wheelNotch(container: HTMLElement, direction: WheelDirection, at: Point): void {
  const target = (container.querySelector('.xterm-screen') as HTMLElement | null) ?? container;
  target.dispatchEvent(
    new WheelEvent('wheel', {
      deltaY: direction === 'up' ? -1 : 1,
      deltaMode: WheelEvent.DOM_DELTA_LINE,
      clientX: at.x,
      clientY: at.y,
      bubbles: true,
      cancelable: true
    })
  );
}
