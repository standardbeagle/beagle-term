import { describe, it, expect } from 'vitest';
import { ANY_HOST } from './backlog';
import { choiceOnHost, matchRank, onAnyHost, pickerRows, type PickerHost, type PickerProject } from './project-picker';

const hosts: PickerHost[] = [
  { key: 'local', label: 'This PC', reachable: true },
  { key: 'dev@build:22', label: 'build', reachable: true }
];
const p = (name: string, over: Partial<PickerProject> = {}): PickerProject => ({
  hostKey: 'local', project: `repo:/w/${name}`, name, path: `/w/${name}`, pinned: false, usedAt: 0, lastActive: 0, offered: true, ...over
});
const names = (rows: ReturnType<typeof pickerRows>) => rows.map((r) => r.item.name);

describe('project picker rows', () => {
  it('lists the host\'s offered projects: last used, pinned, recently active, then by name', () => {
    const all = [p('zebra'), p('apple'), p('recent', { lastActive: 5 }), p('pin', { pinned: true }), p('older', { usedAt: 1 }),
      p('newest', { usedAt: 9 }), p('scratch', { offered: false, lastActive: 99 }), p('far', { hostKey: 'dev@build:22', usedAt: 99 })];
    expect(names(pickerRows(all, hosts, 'local', ' '))).toEqual(['newest', 'older', 'pin', 'recent', 'apple', 'zebra']);
  });

  it('puts the best match first, then other hosts, then what the daemon does not offer', () => {
    const all = [p('my-app', { usedAt: 9 }), p('app'), p('snapper'), p('site', { path: '/w/app-site' }), p('other'),
      p('app-far', { hostKey: 'dev@build:22' }), p('app-tmp', { offered: false })];
    const rows = pickerRows(all, hosts, 'local', 'APP');
    expect(names(rows)).toEqual(['app', 'my-app', 'snapper', 'site', 'app-far', 'app-tmp']);
    expect(rows.map((r) => r.elsewhere)).toEqual([null, null, null, null, 'build', null]);
    expect(rows.filter((r) => r.showPath).map((r) => r.item.name)).toEqual(['site', 'app-tmp']);
  });

  it('shows the folder when two projects on a host share a name', () => {
    const rows = pickerRows([p('app'), p('App', { project: 'repo:/x/app', path: '/x/app' }), p('web')], hosts, 'local', '');
    expect(rows.filter((r) => r.showPath).map((r) => r.item.path).sort()).toEqual(['/w/app', '/x/app']);
  });

  it('leaves out a host the caller did not list', () => {
    expect(pickerRows([p('app', { hostKey: 'gone' })], hosts, 'local', 'app')).toEqual([]);
  });

  it('ranks a name\'s start, a word\'s start, its middle and the path', () => {
    const at = (q: string) => matchRank({ name: 'beagle-term', path: '/w/bt' }, q);
    expect([at('bea'), at('term'), at('eagle'), at('/w/'), at('nope')]).toEqual([0, 1, 2, 3, null]);
  });

  it('lists a project of several hosts once while no host is chosen', () => {
    const all = onAnyHost([p('a', { project: 'origin:x/a', usedAt: 1 }), p('a', { project: 'origin:x/a', hostKey: 'dev@build:22', usedAt: 5, pinned: true }),
      p('b', { hostKey: 'dev@build:22' })]);
    const rows = pickerRows(all, [{ key: ANY_HOST, label: 'Unassigned', reachable: true }, ...hosts], ANY_HOST, '');
    expect(rows.map((r) => [r.item.name, r.item.usedAt, r.item.path, r.elsewhere])).toEqual([['a', 5, null, null], ['b', 0, '/w/b', null]]);
    expect(choiceOnHost(all, ANY_HOST, 'origin:x/a')).toEqual({ hostKey: ANY_HOST, project: 'origin:x/a' });
  });

  it('keeps the project across a change of host only when that host has it', () => {
    const all = [p('a', { project: 'origin:x/a' }), p('a', { project: 'origin:x/a', hostKey: 'dev@build:22' }), p('b')];
    expect(choiceOnHost(all, 'dev@build:22', 'origin:x/a').project).toBe('origin:x/a');
    expect(choiceOnHost(all, 'dev@build:22', 'repo:/w/b')).toEqual({ hostKey: 'dev@build:22', project: '' });
  });
});
