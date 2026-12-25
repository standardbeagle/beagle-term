// @vitest-environment happy-dom
import { describe, it, expect } from 'vitest';
import { drawPieces, linkAt } from './screen-text-dom';
import type { TextPiece } from './screen-text';

const red = 'color:#cc0000';
const blue = 'color:#3465a4';
const line = (color: string): TextPiece[] => [
  { text: 'plain ', style: '' },
  { text: 'coloured', style: color },
  { text: '\n', style: '', wrap: true },
  { text: 'https://a.example/x', style: color, href: 'https://a.example/x' },
  { text: ' in ', style: '' },
  { text: 'src/a.ts:3', style: '', path: { start: 0, end: 10, path: 'src/a.ts', line: 3 } },
  { text: '\n', style: '' },
];
const pre = () => document.body.appendChild(document.createElement('pre'));

describe('drawPieces', () => {
  it('puts one node per piece into the page, whatever the length', () => {
    const el = pre();
    const pieces = Array.from({ length: 500 }, () => line(red)).flat();
    drawPieces(el, pieces);
    expect(el.childNodes.length).toBe(pieces.length);
    expect(el.textContent).toBe(pieces.map((p) => p.text).join(''));
    // Text nodes, plus one element around each run that is not plain: no markers of any kind.
    let nodes = 0;
    for (const walker = document.createTreeWalker(el); walker.nextNode();) nodes++;
    expect(nodes).toBe(500 * (7 + 4));
  });

  it('draws styles, links, paths and wrapped breaks as what they are', () => {
    const el = pre();
    drawPieces(el, line(red));
    const [, coloured, wrap, address, , path] = [...el.childNodes] as HTMLElement[];
    expect(coloured.style.color).toBe('#cc0000');
    expect(wrap.className).toBe('pty-wrap');
    expect(address.getAttribute('href')).toBe('https://a.example/x');
    expect(address.style.color).toBe('#cc0000');
    expect([path.getAttribute('href'), path.className, path.title]).toEqual(['file://src/a.ts', 'pty-path', 'Open src/a.ts']);
    expect(address.getAttribute('draggable')).toBe('false');
  });

  it('keeps the nodes when only the colours change, so a selection stays', () => {
    const el = pre();
    drawPieces(el, line(red));
    const before = [...el.childNodes];
    drawPieces(el, line(blue));
    expect([...el.childNodes].every((n, i) => n === before[i])).toBe(true);
    expect((before[1] as HTMLElement).style.color).toBe('#3465a4');
    expect((before[3] as HTMLElement).style.color).toBe('#3465a4');
  });

  it('draws again when the text is another one', () => {
    const el = pre();
    drawPieces(el, line(red));
    drawPieces(el, [{ text: 'short', style: '' }]);
    expect(el.innerHTML).toBe('short');
  });

  it('finds the link an event landed on, and none beside it', () => {
    const el = pre();
    drawPieces(el, line(red));
    const found: (string | undefined)[] = [];
    el.addEventListener('click', (e) => { e.preventDefault(); const l = linkAt(e); found.push(l?.piece.href ?? l?.piece.path?.path); });
    const [address, path] = el.querySelectorAll('a');
    address.click();
    path.click();
    el.querySelector('span')!.click();
    expect(found).toEqual(['https://a.example/x', 'src/a.ts', undefined]);
  });
});
