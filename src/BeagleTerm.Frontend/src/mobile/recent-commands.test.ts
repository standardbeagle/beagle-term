import { describe, it, expect } from 'vitest';
import { createRecentCommands, MAX_RECENT_COMMANDS, RECENT_COMMANDS_KEY } from './recent-commands.svelte';

function memory(initial?: string) {
  const kv = new Map<string, string>(initial === undefined ? [] : [[RECENT_COMMANDS_KEY, initial]]);
  return { kv, getItem: (k: string) => kv.get(k) ?? null, setItem: (k: string, v: string) => void kv.set(k, v), removeItem: (k: string) => void kv.delete(k) };
}

describe('the commands run from this phone', () => {
  it('are kept newest first, each once, bounded, and are there after a reload', () => {
    const storage = memory();
    const recent = createRecentCommands(storage);
    for (let i = 0; i < MAX_RECENT_COMMANDS + 3; i++) recent.add(`echo ${i}`);
    recent.add('echo 10 ');
    expect(recent.list).toHaveLength(MAX_RECENT_COMMANDS);
    expect(recent.list.slice(0, 2)).toEqual(['echo 10', `echo ${MAX_RECENT_COMMANDS + 2}`]);
    expect(createRecentCommands(storage).list).toEqual(recent.list);
  });

  it('leave out a command typed with a space before it, and can be forgotten', () => {
    const storage = memory();
    const recent = createRecentCommands(storage);
    recent.add(' export TOKEN=x');
    recent.add('   ');
    expect(recent.list).toEqual([]);
    recent.add('ls');
    recent.clear();
    expect(recent.list).toEqual([]);
    expect(storage.kv.size).toBe(0);
  });

  it('a damaged list is no list, and a storage that refuses still keeps them for this page', () => {
    expect(createRecentCommands(memory('{')).list).toEqual([]);
    expect(createRecentCommands(memory('[1,"ls",null]')).list).toEqual(['ls']);
    const refuses = { getItem: () => null, setItem: () => { throw new Error('full'); }, removeItem: () => {} };
    const recent = createRecentCommands(refuses);
    recent.add('ls');
    expect(recent.list).toEqual(['ls']);
  });
});
