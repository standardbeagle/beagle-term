import { describe, it, expect } from 'vitest';
import { frameDocument, readFrameMessage, swapsInPlace, nextFrameHeight, FRAME_CSP, MAX_VALUES_BYTES, MIN_FRAME_HEIGHT, MAX_FRAME_HEIGHT } from './SurfaceFrame.svelte';

describe('frameDocument', () => {
  it('puts the policy first, before anything the program wrote', () => {
    const doc = frameDocument('<head><meta http-equiv="Content-Security-Policy" content="default-src *"></head><p>hi</p>', 'k1');
    const policy = doc.indexOf(FRAME_CSP);
    expect(policy).toBeGreaterThan(0);
    expect(policy).toBeLessThan(doc.indexOf('default-src *'));
    expect(doc.indexOf('<meta http-equiv')).toBeLessThan(doc.indexOf('<script>'));
  });

  it("gives its channel before anything the program wrote runs, with the load's key", () => {
    const doc = frameDocument('<script>later()</script>', 'k1');
    expect(doc.indexOf("type: 'hello', key: \"k1\"")).toBeGreaterThan(0);
    expect(doc.indexOf("type: 'hello'")).toBeLessThan(doc.indexOf('later()'));
  });

  it('allows no network', () => {
    expect(FRAME_CSP).toContain("connect-src 'none'");
    expect(FRAME_CSP).toContain("default-src 'none'");
    expect(FRAME_CSP).toContain("form-action 'none'");
  });
});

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

describe("the frame's own script", () => {
  it('runs in strict mode', () => {
    expect(frameDocument('', 'k1')).toMatch(/<script>\(\(\) => \{\s*'use strict';/);
  });
});

describe('readFrameMessage here', () => {
  it('takes an answer only with the number of its question', () => {
    expect(readFrameMessage({ beagle: 1, type: 'here', n: 2 })).toEqual({ type: 'here', n: 2 });
    expect(readFrameMessage({ beagle: 1, type: 'here' })).toBeNull();
  });
});

describe('readFrameMessage pressed', () => {
  it('takes a press only with the time since it was made', () => {
    expect(readFrameMessage({ beagle: 1, type: 'pressed', age: 12.5 })).toEqual({ type: 'pressed', age: 12.5 });
    for (const age of [undefined, -1, NaN, '5']) expect(readFrameMessage({ beagle: 1, type: 'pressed', age })).toBeNull();
  });
});

describe('readFrameMessage scroll', () => {
  it('takes a finite, non-negative scroll position only', () => {
    expect(readFrameMessage({ beagle: 1, type: 'scroll', top: 120 })).toEqual({ type: 'scroll', top: 120 });
    expect(readFrameMessage({ beagle: 1, type: 'scroll', top: -1 })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'scroll', top: NaN })).toBeNull();
    expect(readFrameMessage({ beagle: 1, type: 'scroll', top: '5' })).toBeNull();
  });
});

describe('frameDocument scrolling', () => {
  it('stops a wheel at the end of the page from chaining out of the frame', () => {
    expect(frameDocument('<p>x</p>', 'k1')).toContain('overscroll-behavior:contain');
  });

  it('measures the page by its box, never by scrollHeight (which never reports a shrink)', () => {
    const doc = frameDocument('<p>x</p>', 'k1');
    expect(doc).toMatch(/box = [^;]*Element\.prototype\.getBoundingClientRect\).*?type: 'height', height: ceil\(box\(root\)\.height\)/s);
    expect(doc).not.toContain('scrollHeight');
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
  it('takes the first measurement as it is, within bounds', () => {
    expect(nextFrameHeight(null, 300)).toBe(300);
    expect(nextFrameHeight(null, 3)).toBe(MIN_FRAME_HEIGHT);
    expect(nextFrameHeight(null, 1e9)).toBe(MAX_FRAME_HEIGHT);
    expect(nextFrameHeight(null, 120.2)).toBe(121);
  });

  it('grows with its content at once', () => {
    expect(nextFrameHeight(300, 340)).toBe(340);
  });

  it('keeps its height while the content shrinks a little, so a refresh does not resize the terminal under it', () => {
    expect(nextFrameHeight(300, 280)).toBe(300);
    expect(nextFrameHeight(300, 151)).toBe(300);
  });

  it('gives the room back when the content halves', () => {
    expect(nextFrameHeight(300, 140)).toBe(140);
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
