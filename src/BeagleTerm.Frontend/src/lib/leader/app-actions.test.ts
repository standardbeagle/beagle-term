/**
 * Every command of the leader tree does something in the window: App.svelte answers it in
 * `runLeaderAction` or `handleKeybindingAction`. A command added to the tree without its act would be
 * a key that silently does nothing.
 */
import { describe, expect, it } from 'vitest';
import { LEADER_GROUPS, ROOT_FIXED } from './tree';

const app = (import.meta.glob<string>('/src/App.svelte', { query: '?raw', import: 'default', eager: true }))['/src/App.svelte'];

describe('the leader tree and the window', () => {
  it('answers every command', () => {
    const ids = [...LEADER_GROUPS.flatMap((g) => g.items.map((i) => i.id)), ...ROOT_FIXED.map((f) => f.id)];
    const unanswered = ids.filter((id) =>
      !app.includes(`case '${id}':`) && !(id.startsWith('desktop:switch-') && app.includes("startsWith('desktop:switch-')")));
    expect(unanswered).toEqual([]);
  });
});
