import { describe, expect, it } from 'vitest';
import {
  buttonLabel,
  completeMachine,
  digitJumps,
  displayLabels,
  filterMachines,
  matchMachine,
  openHosts,
  parseOneShot,
  type ConsoleMachine
} from './console-target';

const m = (label: string, number: number, hostKey = label): ConsoleMachine => ({ hostKey, number, label, home: number === 1 });

describe('parseOneShot: the @machine grammar', () => {
  it('reads a machine token only at the very start of the line', () => {
    expect(parseOneShot('ls @buildhost3 x')).toEqual({ kind: 'none' });
    expect(parseOneShot('@buildhost3 uname -a')).toEqual({ kind: 'token', name: 'buildhost3', tokenLength: 12, rest: 'uname -a' });
  });

  it('names a machine by number', () => {
    expect(parseOneShot('@2 ls')).toMatchObject({ kind: 'token', name: '2', number: 2, rest: 'ls' });
  });

  it('waits on a token with no terminator yet', () => {
    expect(parseOneShot('@bu')).toEqual({ kind: 'pending', partial: 'bu' });
    expect(parseOneShot('@')).toEqual({ kind: 'pending', partial: '' });
  });

  it('never reads PowerShell arrays, hashtables, here-strings or splatting as a machine', () => {
    expect(parseOneShot('@(1,2)')).toEqual({ kind: 'none' });
    expect(parseOneShot('@{a=1}')).toEqual({ kind: 'none' });
    expect(parseOneShot("@'\nx\n'@")).toEqual({ kind: 'none' });
    expect(parseOneShot('@"\nx\n"@')).toEqual({ kind: 'none' });
    expect(parseOneShot('@"office build"x')).toEqual({ kind: 'none' });
    expect(parseOneShot('@args|x')).toEqual({ kind: 'none' });
  });

  it('takes a quoted label with spaces when a space follows it', () => {
    expect(parseOneShot('@"office build" make')).toEqual({ kind: 'token', name: 'office build', tokenLength: 16, rest: 'make' });
  });
});

describe('matchMachine', () => {
  const mine = [m('buildhost2', 1), m('buildhost3', 2)];
  it('matches labels case-insensitively, then the other machines', () => {
    expect(matchMachine({ name: 'BUILDHOST3' }, mine)).toMatchObject({ kind: 'one', machine: { number: 2 } });
    expect(matchMachine({ name: 'tablet' }, mine, [m('tablet', 0)])).toMatchObject({ kind: 'one', machine: { label: 'tablet' } });
    expect(matchMachine({ name: 'build9' }, mine)).toEqual({ kind: 'none' });
  });
  it('asks which when two machines share the label', () => {
    expect(matchMachine({ name: 'build' }, [m('build', 1, 'a'), m('build', 2, 'b')]).kind).toBe('ambiguous');
  });
  it('matches a number only among the console machines', () => {
    expect(matchMachine({ name: '2', number: 2 }, mine)).toMatchObject({ kind: 'one', machine: { label: 'buildhost3' } });
    expect(matchMachine({ name: '7', number: 7 }, mine)).toEqual({ kind: 'none' });
  });
});

describe('labels', () => {
  it('middle-ellipsizes past 14 characters, keeping the distinguishing end', () => {
    expect(buttonLabel('buildhost3')).toBe('buildhost3');
    expect(buttonLabel('client-staging-site-b')).toBe('client-…site-b');
    expect([...buttonLabel('client-staging-site-b')].length).toBe(14);
  });
  it('qualifies two machines that would render the same with their number', () => {
    const labels = displayLabels([m('build', 1, 'a'), m('build', 2, 'b'), m('tablet', 3)]);
    expect(labels.get('a')).toBe('build · 1');
    expect(labels.get('b')).toBe('build · 2');
    expect(labels.get('tablet')).toBe('tablet');
  });
});

describe('dialog keys and completion', () => {
  it('jumps on digits only while the filter is empty', () => {
    expect(digitJumps('', '3')).toBe(true);
    expect(digitJumps('build', '3')).toBe(false);
    expect(digitJumps('', '0')).toBe(false);
  });
  it('filters by label', () => {
    expect(filterMachines([m('buildhost3', 1), m('Ubuntu-24.04', 2)], 'ubuntu-24').map((x) => x.label)).toEqual(['Ubuntu-24.04']);
  });
  it('completes from two characters', () => {
    expect(completeMachine('b', [m('buildhost3', 1)])).toBeNull();
    expect(completeMachine('bu', [m('buildhost3', 1)])).toBe('ildhost3');
  });
  it('lists open machines in number order', () => {
    expect(openHosts({ hosts: [{ hostKey: 'b', number: 3 }, { hostKey: 'x', number: 2, closed: true }, { hostKey: 'a', number: 1 }] }).map((h) => h.hostKey)).toEqual(['a', 'b']);
  });
});
