/** What happens once when the program is gone: its last output drawn, the block fitted to it, and the end reported. */
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { noteExitScreen } from '$lib/stores/exit-resume-hints.svelte';
import { isInlinePtyExitWatched, publishInlinePtyExited } from '$lib/stores/inline-pty-exits';
import { terminalFiles } from '$lib/stores/terminal-files.svelte';
import { typingQueues } from '$lib/stores/typing-queues.svelte';
import type { PtyBlock, BlockProps } from './block.svelte';
import type { Output } from './output.svelte';
import type { KeptScreen } from './kept-screen.svelte';
import type { LiveFit } from './live-fit.svelte';
import type { CardWindow } from './card-window.svelte';
import type { DroppedFiles } from './dropped-files.svelte';

/** What the other parts of the block do for this one. */
export interface ProgramExitDeps {
  /** The program had ended when the block was mounted: there is nothing to report. */
  readonly record: boolean;
  stopFollowingBox(): void;
}

export function createProgramExit(block: PtyBlock, props: BlockProps, output: Output, kept: KeptScreen, fit: LiveFit, card: CardWindow, dropped: DroppedFiles, deps: ProgramExitDeps) {
  let shrinkTimeoutId: ReturnType<typeof setTimeout> | null = null;
  /** The wait for output to go quiet before an exit is reported (publishExitWhenQuiet). */
  let exitPublishTimeoutId: ReturnType<typeof setTimeout> | null = null;

  /**
   * The normal screen's text, scrollback included, trailing blanks dropped. A row the terminal
   * wrapped is joined to the one before it without a break: a long line wraps wherever the
   * pane's width puts it, and a break there split words and ids (a session id cut in two at
   * the edge of a narrow pane was not found).
   */
  function readScreen(): string {
    const buffer = block.pty?.terminal.buffer.normal;
    if (!buffer) return '';
    const lines: string[] = [];
    for (let i = 0; i < buffer.length; i++) {
      const line = buffer.getLine(i);
      const text = line?.translateToString(true) ?? '';
      if (line?.isWrapped && lines.length > 0) lines[lines.length - 1] += text;
      else lines.push(text);
    }
    return lines.join('\n').trimEnd();
  }

  /**
   * Hands the final screen to whoever waits on this block, once output has been quiet for a
   * moment. The exit and the last output travel on nothing that orders them (output is flow
   * controlled, the exit is not), so the screen at the instant of the exit can lack the very
   * line that says why — a refusal printed as the program quit. Bounded: a stream that never
   * goes quiet is published as it stands.
   */
  const EXIT_QUIET_MS = 250;
  const EXIT_SETTLE_MAX_MS = 3000;
  function publishExitWhenQuiet(exitCode: number | null, since = Date.now()) {
    if (block.destroyed) return;
    const quiet = block.pendingWrites === 0 && Date.now() - output.lastOutputAt >= EXIT_QUIET_MS;
    if (quiet || Date.now() - since >= EXIT_SETTLE_MAX_MS) {
      const screen = readScreen();
      // Its own resume line (`claude … --resume <id>`), for the ended tile's Resume.
      noteExitScreen(props.executionId, screen);
      if (isInlinePtyExitWatched(props.executionId)) publishInlinePtyExited(props.executionId, { exitCode, screen });
      return;
    }
    exitPublishTimeoutId = setTimeout(() => publishExitWhenQuiet(exitCode, since), 50);
  }

  function handleExit(exitCode: number | null) {
    // The program is gone: if it had the keyboard, the command input of its pane takes it back.
    if (block.containerRef && !block.exited) centerFocus.handBack(block.containerRef);
    // What the gate holds is the program's last words: written before the flow ends. A hidden
    // terminal that overflowed has no screen left to resync from, so it says what it skipped.
    if (output.outputGate?.end()) output.writeNotice('\x1b[90m[output while hidden was skipped]\x1b[0m');
    block.exited = true;
    if (block.processId) typingQueues.ended(block.processId);
    if (dropped.filesTerminal) terminalFiles.ended(dropped.filesTerminal);
    // The program is gone: no reader left to free, and nothing more streams in.
    output.endFlow(false);
    block.focused = false;
    // A card window first (it restores what the live fit had), then the live fit's pixel lock: shrinkToContent
    // sets the final height itself.
    card.releaseCardWindow();
    fit.endLiveFit(true);
    deps.stopFollowingBox();
    let leftAlternate = false;
    function waitAndShrink() {
      if (block.destroyed) return;
      if (block.pendingWrites > 0) {
        shrinkTimeoutId = setTimeout(waitAndShrink, 50);
      } else if (!leftAlternate && block.pty?.terminal.buffer.active.type === 'alternate') {
        // The program is gone but its full-screen frame is still up (killed, or it exited
        // without leaving the alternate screen). Nothing else will leave it, and measuring it
        // keeps the block at full height — leave it, then shrink to what the normal screen holds.
        leftAlternate = true;
        block.pendingWrites++;
        block.pty.terminal.write('\x1b[?1049l', () => { block.pendingWrites--; });
        shrinkTimeoutId = setTimeout(waitAndShrink, 0);
      } else {
        output.retireGpu();
        kept.shrinkToContent();
        shrinkTimeoutId = null;
        // Output has drained and the normal screen is back: what it says is final, once
        // nothing more is arriving.
        publishExitWhenQuiet(exitCode);
      }
    }
    shrinkTimeoutId = setTimeout(waitAndShrink, 50);
    const sid = block.processId ?? '';
    if (!deps.record) props.onSessionExited?.(sid, exitCode);
  }

  function dispose() {
    if (shrinkTimeoutId !== null) clearTimeout(shrinkTimeoutId);
    if (exitPublishTimeoutId !== null) clearTimeout(exitPublishTimeoutId);
  }

  return {
    handleExit, dispose
  };
}

export type ProgramExit = ReturnType<typeof createProgramExit>;
