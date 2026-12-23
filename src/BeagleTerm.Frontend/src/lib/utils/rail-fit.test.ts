import { describe, expect, it } from 'vitest';
import { nameParts, oneLineRows, ownNameLines, railRoom, secondLinePx } from './rail-fit';

const rows = [
  { key: 'ask', needs: true },
  { key: 'work', needs: false },
  { key: 'idle-new', needs: false, idleSince: 900 },
  { key: 'idle-old', needs: false, idleSince: 100 }
];

const SECOND = secondLinePx(14);

describe('oneLineRows', () => {
  it('gives every row its title line while they all fit', () => {
    expect(oneLineRows(rows, 400, 400, SECOND).size).toBe(0);
  });
  it('takes only as many as it must, the ones idle longest first', () => {
    expect([...oneLineRows(rows, 400, 399, SECOND)]).toEqual(['idle-old']);
    expect([...oneLineRows(rows, 400, 400 - SECOND, SECOND)]).toEqual(['idle-old']);
    expect([...oneLineRows(rows, 400, 399 - SECOND, SECOND)]).toEqual(['idle-old', 'idle-new']);
  });
  it('never takes the one that needs the user, however little room there is', () => {
    expect([...oneLineRows(rows, 4000, 10, SECOND)]).toEqual(['idle-old', 'idle-new', 'work']);
  });
  it('decides nothing for a list that is not laid out', () => {
    expect(oneLineRows(rows, 0, 0, SECOND).size).toBe(0);
    expect(oneLineRows(rows, 100, 0, SECOND).size).toBe(0);
  });
});

describe('railRoom', () => {
  it('gives the name the row before it is cut, by the width and the text size', () => {
    expect(railRoom(299, 14)).toBe('all');
    expect(railRoom(263, 14)).toBe('all');
    expect(railRoom(240, 14)).toBe('name');
    expect(railRoom(299, 20)).toBe('name');
    expect(railRoom(180, 14)).toBe('tall');
    expect(railRoom(180, 32)).toBe('tall');
    expect(railRoom(499, 32)).toBe('all');
  });

  it('never gives more room to a narrower list or a larger text', () => {
    const order = ['tall', 'name', 'all'];
    for (let text = 8; text <= 32; text++) {
      for (let width = 181; width <= 500; width++) {
        expect(order.indexOf(railRoom(width, text))).toBeGreaterThanOrEqual(order.indexOf(railRoom(width - 1, text)));
        expect(order.indexOf(railRoom(width, text))).toBeGreaterThanOrEqual(order.indexOf(railRoom(width, text + 1)));
      }
    }
  });
});

describe('nameParts', () => {
  it('breaks a name where it is already divided, near its middle', () => {
    expect(nameParts('standardbeagle-tools')).toEqual(['standardbeagle-', 'tools']);
    expect(nameParts('standardbeagle-tasks')).toEqual(['standardbeagle-', 'tasks']);
    expect(nameParts('customer-billing-service')).toEqual(['customer-', 'billing-service']);
    expect(nameParts('checkoutService')).toEqual(['checkout', 'Service']);
  });

  it('keeps the words of a short name whole, far from its middle too', () => {
    expect(nameParts('Desktop 1')).toEqual(['Desktop ', '1']);
    expect(nameParts('Client work')).toEqual(['Client ', 'work']);
    // A word too long for a line of its own is broken instead, so that all of it can be read.
    expect(nameParts('production 1')).toEqual(['produc', 'tion 1']);
    expect(nameParts('workspace demo')).toEqual(['workspa', 'ce demo']);
  });

  it('breaks at the middle when it is not divided there, and leaves a short name whole', () => {
    expect(nameParts('documentation')).toEqual(['documen', 'tation']);
    expect(nameParts('a-documentation')).toEqual(['a-docume', 'ntation']);
    expect(nameParts('opera')).toEqual(['opera', '']);
    expect(nameParts('')).toEqual(['', '']);
    // Wide letters take twice the room, so fewer of them fit a line.
    expect(nameParts('東京開発環境甲')).toEqual(['東京開発', '環境甲']);
    expect(nameParts('東京開発環境 1')).toEqual(['東京開発', '環境 1']);
    expect(nameParts('東京')).toEqual(['東京', '']);
    // An accent stored apart takes no room and stays on its letter.
    expect(nameParts('Liberte\u0301 demo')).toEqual(['Liberte\u0301 ', 'demo']);
  });

  it('loses nothing of a name, whatever its letters', () => {
    for (const name of ['ledger-service', '日本語のプロジェクト', '\u{1F9EA}\u{1F9EA}-test-bench', '--------', '~/work/client/x']) {
      expect(nameParts(name).join('')).toBe(name);
    }
  });
});

describe('ownNameLines', () => {
  it.each([[180, 14, 1], [180, 20, 1], [180, 32, 2], [260, 32, 1]])('list %i, text %i: %i', (width, text, lines) =>
    expect(ownNameLines(width, text)).toBe(lines));
});
