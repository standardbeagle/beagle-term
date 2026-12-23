import { describe, it, expect } from 'vitest';
import { desktopProjectLead, nameLeadsWithProject, splitAfterProject } from './desktop-project-lead';
import type { TerminalPlace } from '$lib/stores/terminal-places.svelte';

const inProject = (key: string, name: string, extra: Partial<TerminalPlace> = {}): TerminalPlace =>
  ({ project: { key, name, branch: 'main' }, folder: null, ...extra });
const inFolder = (folder: string): TerminalPlace => ({ project: null, folder });

describe('desktopProjectLead — the project a desktop row leads with', () => {
  it("names the foreground terminal's project, wherever it sits in the list", () => {
    expect(desktopProjectLead([
      { place: inProject('k:dev', 'dev-setup') },
      { place: inProject('k:agnt', 'agnt'), foreground: true }
    ])?.text).toBe('agnt +1');
  });

  it('counts the other projects once each, and names them all in the tooltip', () => {
    const lead = desktopProjectLead([
      { place: inProject('k:agnt', 'agnt'), foreground: true },
      { place: inProject('k:agnt', 'agnt') },
      { place: inProject('k:track', 'track') },
      { place: inProject('k:bt', 'beagle-term') }
    ]);
    expect(lead).toEqual({ text: 'agnt +2', title: 'agnt, track, beagle-term', kind: 'project', name: 'agnt', more: 2 });
  });

  it("takes another terminal's project when the foreground is in none (a shell in its home folder beside a claude)", () => {
    expect(desktopProjectLead([
      { place: inFolder('dev'), foreground: true },
      { place: inProject('k:dev', 'dev-setup') }
    ])?.text).toBe('dev-setup');
  });

  it('files a terminal where the Projects tree does while a move is held', () => {
    expect(desktopProjectLead([
      { place: inProject('k:new', 'new-one', { filed: { key: 'k:old', name: 'old-one', branch: null }, moving: true }), foreground: true }
    ])?.text).toBe('old-one');
  });

  it('falls back to a folder when no terminal is in a project', () => {
    expect(desktopProjectLead([{ place: inFolder('scratch'), foreground: true }]))
      .toEqual({ text: 'scratch', title: 'scratch', kind: 'folder', name: 'scratch', more: 0 });
  });

  it('never dresses a host up as a project: a folder that only repeats the host or the desktop name is no lead', () => {
    expect(desktopProjectLead([{ place: inFolder('basebox'), foreground: true }], ['basebox'])).toBeNull();
    expect(desktopProjectLead([{ place: inFolder('Buildhost2') }], [undefined, 'buildhost2'])).toBeNull();
  });

  it('says nothing when nothing is known', () => {
    expect(desktopProjectLead([])).toBeNull();
    expect(desktopProjectLead([{ place: undefined, foreground: true }])).toBeNull();
  });
});

describe('nameLeadsWithProject — a desktop named for its project says it already', () => {
  it.each([
    ['mapkit', 'mapkit', true], ['Mapkit labels', 'mapkit', true], ['Beagle Term', 'beagle-term', true], ['beagle_term: release', 'beagle-term', true],
    // Buried in the name is not leading with it, and part of a word is not the word.
    ['Labels in mapkit', 'mapkit', false], ['mapkits', 'mapkit', false], ['term', 'beagle-term', false], ['Desktop 1', 'mapkit', false],
    ['', 'mapkit', false], ['mapkit', '', false]
  ])('%j over %j: %j', (name, project, says) => expect(nameLeadsWithProject(name, project)).toBe(says));
});

describe('splitAfterProject — the project, and what the desktop adds to it', () => {
  it.each([
    ['standardbeagle-tools releases', 'standardbeagle-tools', ['standardbeagle-tools', 'releases']],
    ['Beagle Term: release 2', 'beagle-term', ['Beagle Term:', 'release 2']], ['agnt #2', 'agnt', ['agnt', '#2']],
    ['agnt .env', 'agnt', ['agnt', '.env']], ['agnt env', 'agnt', ['agnt', 'env']], ['agnt - env', 'agnt', ['agnt -', 'env']],
    ['mapkit-labels', 'mapkit', ['mapkit-', 'labels']], ['Mapkit', 'mapkit', ['Mapkit', '']], ['mapkit!', 'mapkit', ['mapkit!', '']]
  ])('%j over %j: %j', (name, project, parts) => expect(splitAfterProject(name, project)).toEqual(parts));
});
