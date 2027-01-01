/**
 * Gives a terminal that is off screen its new size in full.
 *
 * xterm's renderer pauses while its terminal is off screen, and then puts its part of a resize off to an idle task. Its
 * viewport does not wait: in the next frame it scrolls to the last line, in a view still as tall as the old rows. With
 * fewer rows than before that line is out of reach, xterm ends up above it, takes that for the user scrolling up, and
 * stops following the output (xterm 6: Viewport._sync, RenderService.handleResize, BufferService.isUserScrolling).
 * A desktop coming back is exactly that: it is fitted before the browser has reported it on screen.
 *
 * So the renderer's part is done at once. xterm has no public way to ask for it; every step is guarded, and a later
 * xterm that moves it is left as it is.
 *
 * No import from `@xterm/xterm`: a unit test may not pull in the emulator (AGENTS.md § Gotchas).
 */
interface Resizable {
  onResize(listener: () => void): { dispose(): void };
}

/** Call after `terminal.open()`, so xterm's own listener has put the task off when this one runs it. */
export function resizeWhileHidden(terminal: Resizable): { dispose(): void } {
  return terminal.onResize(() => {
    const service = (terminal as { _core?: { _renderService?: { _pausedResizeTask?: { flush?(): void } } } })._core?._renderService;
    service?._pausedResizeTask?.flush?.();
  });
}
