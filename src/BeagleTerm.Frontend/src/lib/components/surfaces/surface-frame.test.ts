import { describe, it, expect } from 'vitest';
import { frameDocument, isDocument, readFrameMessage, swapsInPlace, nextFrameHeight, MAX_VALUES_BYTES, MIN_FRAME_HEIGHT, MAX_FRAME_HEIGHT, MAX_PAGE_WIDTH } from './SurfaceFrame.svelte';
import { ownViewportUnits } from './page-room';

describe('readFrameMessage', () => {
  it('takes an action with a clean id and object values', () => {
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'approve', values: { a: 1 } }))
      .toEqual({ type: 'action', actionId: 'approve', values: { a: 1 } });
  });

  it('refuses a dirty id, array values, oversized values and foreign shapes', () => {
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a b' })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a', values: [1] })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'action', actionId: 'a', values: { v: 'x'.repeat(MAX_VALUES_BYTES) } })).toBeNull();
    expect(readFrameMessage({ type: 'action', actionId: 'a' })).toBeNull();
    expect(readFrameMessage('approve')).toBeNull();
  });

  it('takes a finite height only', () => {
    expect(readFrameMessage({ beagle: 1, type: 'height', height: 300 })).toEqual({ type: 'height', height: 300 });
    expect(readFrameMessage({ beagle: 1, type: 'height', height: Infinity })).toBeNull();
  });
});

describe('readFrameMessage here', () => {
  it('takes an answer only with the number of its question', () => {
    expect(readFrameMessage({ beagle: 1, type: 'here', n: 2 })).toEqual({ type: 'here', n: 2 });
    expect(readFrameMessage({ beagle: 1, type: 'here' })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'letGo', n: 3 })).toEqual({ type: 'letGo', n: 3 });
    expect(readFrameMessage({ beagle: 1, type: 'letGo' })).toBeNull();
  });
});

describe('readFrameMessage dropped', () => {
  it('takes a key with what was held down with it, and not without its name', () => {
    const plain = { shiftKey: false, ctrlKey: false, altKey: false, metaKey: false };
    expect(readFrameMessage({ beagle: 1, type: 'dropped', age: 5, key: 'a' })).toEqual({ type: 'dropped', age: 5, key: 'a', ...plain });
    expect(readFrameMessage({ beagle: 1, type: 'dropped', age: 5, key: 'c', ctrlKey: true })).toEqual({ type: 'dropped', age: 5, key: 'c', ...plain, ctrlKey: true });
    expect(readFrameMessage({ beagle: 1, type: 'dropped', age: 5 })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'dropped', key: 'a' })).toBeNull();
  });
});

describe('readFrameMessage pressed', () => {
  it('takes a press only with the time since it was made', () => {
    expect(readFrameMessage({ beagle: 1, type: 'pressed', age: 12.5 })).toEqual({ type: 'pressed', age: 12.5 });
    for (const age of [undefined, -1, NaN, '5']) expect(readFrameMessage({ beagle: 1, type: 'pressed', age })).toBeNull();
  });
});

describe('readFrameMessage width and show', () => {
  const say = (m: Record<string, unknown>) => readFrameMessage({ beagle: 1, ...m });
  it('takes the width a page would like, bounded', () => {
    expect(say({ type: 'width', width: 900 })).toEqual({ type: 'width', width: 900 });
    expect(say({ type: 'width', width: 1e9 })).toEqual({ type: 'width', width: MAX_PAGE_WIDTH });
    for (const width of [0, -5, NaN, '900']) expect(say({ type: 'width', width })).toBeNull();
  });
  it('takes a part to bring into view with finite measures only', () => {
    expect(say({ type: 'show', top: 120, height: 20 })).toEqual({ type: 'show', top: 120, height: 20, start: false });
    expect(say({ type: 'show', top: -3, height: 0, start: true })).toEqual({ type: 'show', top: 0, height: 0, start: true });
    for (const m of [{ top: NaN, height: 1 }, { top: 1, height: -1 }, { top: '1', height: 1 }]) expect(say({ type: 'show', ...m })).toBeNull();
  });
});

describe('a page and the box that scrolls it', () => {
  it('is as high as its content, whatever it says of the window', () => {
    const doc = frameDocument('<style>.a{height:100vh}</style><div class="a" style="min-height: 50vh">100vh</div>');
    expect(doc).toContain('html,body{height:auto!important');
    expect(doc).toContain('.a{height:calc(var(--page-vh, 1vh) * 100)}');
    expect(doc).toContain('>100vh<');
  });
});

describe('vh in a page', () => {
  it('is rewritten in styles only, and left alone in a condition and in a style that never ends', () => {
    expect(ownViewportUnits('<style>@media (min-height:50vh){.a{top:1.5vh}}</style><p>9vh</p><style>.b{top:2vh}</style>'))
      .toBe('<style>@media (min-height:50vh){.a{top:calc(var(--page-vh, 1vh) * 1.5)}}</style><p>9vh</p><style>.b{top:calc(var(--page-vh, 1vh) * 2)}</style>');
    expect(ownViewportUnits('<style>.a{top:1vh}')).toBe('<style>.a{top:1vh}');
  });
  it('takes one way through a page made to be slow', () => {
    const many = 200_000;
    const at = performance.now();
    for (const html of ['<style>'.repeat(many), '<style'.repeat(many), `<style>${'@media '.repeat(many)}</style>`, `<style>${'1'.repeat(many)}</style>`]) ownViewportUnits(html);
    expect(performance.now() - at).toBeLessThan(4_000);
  });
});

describe('a whole document', () => {
  // As the reported page is written: unquoted attributes, no head or body tag, one inline style.
  const report = '<!doctype html><meta charset=utf-8><title>Report</title><style>:root{color-scheme:light dark}</style><h1 class=t>Slim</h1>';

  it('is told from a piece of a page drawn as part of the panel', () => {
    expect(isDocument(report)).toBe(true);
    expect(isDocument('<html lang=en><body>x</body></html>')).toBe(true);
    expect(isDocument('<style>p{color:red}</style><p>x</p>')).toBe(false);
    expect(isDocument('<header>x</header><p>title</p>')).toBe(false);
    expect(isDocument('<svg><title>Load</title></svg><p>x</p>')).toBe(false);
    expect(isDocument('\uFEFF<!-- made by a tool -->\n<TITLE>x</TITLE>')).toBe(true);
  });

  it("keeps a browser's own defaults: the panel's font size and colours are for pieces", () => {
    expect(frameDocument(report, 'dark')).not.toContain('font:12px');
    expect(frameDocument(report, 'dark')).not.toContain('html{color-scheme');
    expect(frameDocument('<p>x</p>', 'dark')).toContain('html{color-scheme:dark;font:12px');
  });

  it('may ask for the two keys and for no other', () => {
    const say = (m: Record<string, unknown>) => readFrameMessage({ beagle: 1, ...m });
    expect(say({ type: 'key', key: 'escape' })).toEqual({ type: 'key', key: 'escape' });
    expect(say({ type: 'key', key: 'Enter' })).toBeNull();
    expect(say({ type: 'found', found: 'yes' })).toBeNull();
  });
});

describe('swapsInPlace', () => {
  it('swaps a page with no script in place', () => {
    expect(swapsInPlace('<style>.r{padding:4px}</style><div class="app"><h1>Fleet queue</h1></div>')).toBe(true);
    expect(swapsInPlace('<button onclick="beagle.action(\'go\')">Go</button>')).toBe(true);
  });

  it('reloads a page with a script or a document-level tag', () => {
    expect(swapsInPlace('<p>x</p><script>let n = 0</script>')).toBe(false);
    expect(swapsInPlace('<SCRIPT src="x"></SCRIPT>')).toBe(false);
    expect(swapsInPlace('<html><head><title>t</title></head><body>x</body></html>')).toBe(false);
    expect(swapsInPlace('<base href="x">')).toBe(false);
  });

  it('is not fooled by a word that starts like a tag', () => {
    expect(swapsInPlace('<bodyguard>x</bodyguard><p>scripts are run elsewhere</p>')).toBe(true);
  });
});

describe('nextFrameHeight', () => {
  it('is the height of the content, within bounds', () => {
    expect(nextFrameHeight(300)).toBe(300);
    expect(nextFrameHeight(120.2)).toBe(121);
    expect(nextFrameHeight(3)).toBe(MIN_FRAME_HEIGHT);
    expect(nextFrameHeight(1e9)).toBe(MAX_FRAME_HEIGHT);
    // A report of several MB in a narrow panel.
    expect(nextFrameHeight(4_000_000)).toBe(4_000_000);
  });
});

describe('readFrameMessage link', () => {
  it('takes a followed link, bounded', () => {
    const plain = { middle: false, shiftKey: false, ctrlKey: false, metaKey: false };
    expect(readFrameMessage({ beagle: 1, type: 'link', href: 'https://example.com/' })).toEqual({ type: 'link', href: 'https://example.com/', ...plain });
    expect(readFrameMessage({ beagle: 1, type: 'link', href: 'x', middle: true, ctrlKey: 1 })).toEqual({ type: 'link', href: 'x', ...plain, middle: true });
    expect(readFrameMessage({ beagle: 1, type: 'link', href: 5 })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'link', href: 'x'.repeat(9000) })).toMatchObject({ href: 'x'.repeat(8193) });
  });
});
