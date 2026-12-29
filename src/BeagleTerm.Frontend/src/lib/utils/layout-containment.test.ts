import { describe, it, expect } from 'vitest';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

/**
 * The window never scrolls sideways (a maximized tablet window panned right and could not be panned
 * back). Two CSS facts made that possible, and these pin the rules that close them:
 *
 * - A flex item's automatic minimum width is its min-content width, and a terminal's xterm has a
 *   fixed pixel width. Without `min-width: 0` on every flex item of the shell, `.main` could not
 *   shrink below its widest terminal, overflowed its row, and the terminal re-fit to the too-wide
 *   parent and stayed that way.
 * - `overflow: hidden` is still a scroll container: `focus()` / `scrollIntoView()` pan it, with no
 *   scrollbar to pan it back. The shell's boxes use `overflow: clip`, which is never scrollable.
 *
 * Read from source because happy-dom does no layout; the E2E layout spec asserts the outcome
 * (`scrollWidth <= innerWidth`) in a real browser.
 */

const SRC = fileURLToPath(new URL('../../', import.meta.url));

function ruleBody(css: string, selector: string): string {
  const escaped = selector.replace(/[.*+?^${}()|[\]\\#]/g, '\\$&');
  const m = new RegExp(`(?:^|\\n)\\s*${escaped}\\s*\\{([^}]*)\\}`).exec(css);
  if (!m) throw new Error(`no rule for ${selector}`);
  return m[1];
}

function styleOf(file: string): string {
  const text = readFileSync(SRC + file, 'utf8');
  const m = /<style[^>]*>([\s\S]*)<\/style>/.exec(text);
  return m ? m[1] : text;
}

describe('the shell never overflows the window', () => {
  const app = styleOf('App.svelte');

  for (const selector of ['.app', '.content', '.main', '.desktop-content', '.desktop-main']) {
    it(`${selector} can shrink to the room it is given and cannot be panned`, () => {
      const body = ruleBody(app, selector);
      expect(body).toMatch(/min-width:\s*0\b/);
      expect(body).toMatch(/overflow:\s*clip\b/);
      expect(body).not.toMatch(/overflow:\s*hidden\b/);
    });
  }

  it('the box of the tiles and the question panel shrinks and clips as they do', () => {
    const body = ruleBody(styleOf('lib/components/NoticeFrame.svelte'), '.notice-frame');
    expect(body).toMatch(/min-width:\s*0\b/);
    expect(body).toMatch(/min-height:\s*0\b/);
    expect(body).toMatch(/overflow:\s*clip\b/);
  });

  it('#app keeps every overflow out of the viewport, which is always scrollable', () => {
    const body = ruleBody(readFileSync(SRC + 'styles/global.css', 'utf8'), '#app');
    expect(body).toMatch(/overflow:\s*clip\b/);
    expect(body).toMatch(/min-width:\s*0\b/);
  });

  it('the status bar clips what does not fit instead of widening the page', () => {
    const body = ruleBody(styleOf('lib/components/StatusBar.svelte'), '.status-bar');
    expect(body).toMatch(/min-width:\s*0\b/);
    expect(body).toMatch(/overflow-x:\s*clip\b/);
  });
});

/**
 * An icon of the dock keeps its size whatever its terminal says, and whether its column scrolls. The E2E dock-columns spec
 * watches the outcome in a browser; these are the rules it rests on.
 */
describe('the icons of a compact dock column keep their size', () => {
  it('the column keeps room for a scrollbar it does not have yet', () => {
    const body = ruleBody(styleOf('lib/components/DockSidebar.svelte'),
      ".dock-column[data-column-type='compact']:not(.collapsed) .dock-column-body");
    expect(body).toMatch(/scrollbar-gutter:\s*stable\b/);
  });

  it('a line that has nothing to say leaves its room', () => {
    const line = /height:\s*1\.3em/;
    const icon = styleOf('lib/components/DockIcon.svelte');
    expect(ruleBody(icon, '.icon-about')).toMatch(line);
    expect(ruleBody(icon, '.dock-icon:not(:has(> .icon-about))::after')).toMatch(line);
    expect(ruleBody(styleOf('lib/components/DockWorkItem.svelte'), ".dock-work[data-view='icon']:not(:has(> .work-about))::after")).toMatch(line);
  });
});
