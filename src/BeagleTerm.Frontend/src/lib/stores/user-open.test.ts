import { describe, it, expect, beforeEach } from 'vitest';
import { connectOptions, heardDisconnect, openedWith, resetHeardDisconnects, userOpened } from './user-open';

beforeEach(() => resetHeardDisconnects());

describe('the fact a user\'s own open carries', () => {
  it('says the user pressed it while no host was disconnected', () => {
    expect(userOpened()).toEqual({ userOpened: { seenDisconnects: [] } });
  });

  it('names the last disconnect heard of on each host', () => {
    heardDisconnect('a', 'a1');
    heardDisconnect('b', 'b1');
    heardDisconnect('a', 'a2');
    expect(userOpened().userOpened!.seenDisconnects.sort()).toEqual(['a2', 'b1']);
  });

  it('stays within what the backend accepts, dropping the oldest', () => {
    for (let i = 0; i < 200; i++) heardDisconnect(`h${i}`, `d${i}`);
    const seen = userOpened().userOpened!.seenDisconnects;
    expect(seen).toHaveLength(128);
    expect(seen).toContain('d199');
    expect(seen).not.toContain('d0');
  });

  it('is kept as it was at the press: a disconnect after it is not named', () => {
    heardDisconnect('a', 'a1');
    const init = { ...userOpened() };
    heardDisconnect('a', 'a2');
    expect(openedWith(init)).toEqual({ userOpened: { seenDisconnects: ['a1'] } });
    expect(openedWith({})).toEqual({});
    expect(openedWith(null)).toEqual({});
  });

  it('adds no connect option when there is nothing to say', () => {
    expect(connectOptions()).toEqual([]);
    expect(connectOptions('p', true)).toEqual([{ profileId: 'p', byUser: true }]);
  });
});
