import { describe, it, expect } from 'vitest';

/**
 * A terminal drawn full size — a Fullscreen block, a docked panel, a pane of a desktop's pane
 * layout — reaches its box's bottom edge exactly, and what the fit leaves under the last row is the
 * terminal's background, not the app's ("the background is poking out of the bottom of full docked
 * panels").
 *
 * Read from the component sources rather than mounted: mounting the terminal would import
 * @xterm/xterm, which no unit test may do (AGENTS.md).
 */
import inlinePty from './InlinePtyTerminal.svelte?raw';
import executionBlock from './ExecutionBlock.svelte?raw';
import terminal from './Terminal.svelte?raw';

/** The declarations of the first rule whose selector is exactly `selector`. */
function rule(source: string, selector: string): Record<string, string> {
  const style = source.slice(source.indexOf('<style'));
  const escaped = selector.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  // The selector alone, or one of a comma-separated list sharing the rule.
  const match = new RegExp(`(?:^|\\n|,)\\s*${escaped}\\s*(?:,[^{}]*)?\\{([^}]*)\\}`).exec(style);
  expect(match, `no rule for ${selector}`).not.toBeNull();
  const out: Record<string, string> = {};
  for (const decl of match![1].replace(/\/\*[\s\S]*?\*\//g, '').split(';')) {
    const i = decl.indexOf(':');
    if (i > 0) out[decl.slice(0, i).trim()] = decl.slice(i + 1).trim();
  }
  return out;
}

describe('a full-size terminal fills its box', () => {
  it('takes the rest of its column, with no fixed height or minimum leaking in', () => {
    const full = rule(inlinePty, '.inline-pty.fullscreen');
    expect(full.height).toBe('auto');
    expect(full.flex).toBe('1 1 0');
    expect(full['min-height']).toBe('0');
    // The standard block's 500px / 100px are the inline size only.
    expect(rule(inlinePty, '.inline-pty').height).toBe('500px');
  });

  it('paints the sub-row remainder with the terminal theme background', () => {
    expect(inlinePty).toMatch(/style:--pty-bg=\{textTheme\.background\}/);
    expect(rule(inlinePty, '.inline-pty.fullscreen').background).toMatch(/^var\(--pty-bg/);
    expect(rule(inlinePty, '.pty-container').background).toMatch(/^var\(--pty-bg/);
  });

  it('re-fits xterm when its own box changes size', () => {
    expect(inlinePty).toMatch(/resizeObserver\.observe\(containerRef\)/);
    const container = rule(inlinePty, '.pty-container');
    expect(container.height).toBe('100%');
    expect(container.width).toBe('100%');
  });

  it('the block around it is a flex column down to the bottom edge', () => {
    expect(executionBlock).toMatch(/class:fullscreen=\{filled\}/);
    expect(executionBlock).toMatch(/isFullscreen=\{filled\}/);
    const block = rule(executionBlock, '.execution-block.fullscreen');
    // The header spacing rule (`:has(.command-header.has-content)`) must not put a bottom margin back: inset 0
    // plus a margin is a strip of page under the terminal.
    expect(rule(executionBlock, '.execution-block.fullscreen:has(.command-header.has-content)').margin).toBe('0');
    expect(block.position).toBe('absolute');
    expect(block.inset).toBe('0');
    expect(block['flex-direction']).toBe('column');
    const content = rule(executionBlock, '.pty-fullscreen-content');
    expect(content.flex).toBe('1');
    expect(content['min-height']).toBe('0');
  });

  it('a pane of a layout is a flex column whose scroller ends at the pane box', () => {
    const col = rule(terminal, '.pane-col');
    expect(col.position).toBe('absolute');
    expect(col['box-sizing']).toBe('border-box');
    expect(col['flex-direction']).toBe('column');
    const pane = rule(terminal, '.pane');
    expect(pane.flex).toBe('1 1 0');
    expect(pane['min-height']).toBe('0');
    // A terminal tile's pane positions its full-size block against itself.
    const fill = rule(terminal, '.pane.fill');
    expect(fill.position).toBe('relative');
    expect(fill.overflow).toBe('hidden');
  });
});

describe('the cut above a terminal that shows the end of its output', () => {
  it('its label is readable over the line that runs on under it, pointed at or not', () => {
    const label = rule(executionBlock, '.earlier-fade-label');
    expect(label.background).toBe('var(--term-bg, var(--bg-primary))');
    const pointedAt = rule(executionBlock, '.earlier-fade-label:hover');
    expect(pointedAt.background, 'a tint instead of the background').toBeUndefined();
  });
});
