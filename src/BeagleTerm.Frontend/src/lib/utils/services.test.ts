import { describe, it, expect } from 'vitest';
import { inTrouble, lastStartWords, parseServices, recycleWords, serviceActions, serviceId, servicesLine, serviceWords, sortServices, type ServiceRow } from './services';

const NOW = Date.parse('2026-01-01T12:00:00Z');
const row = (over: object = {}): ServiceRow =>
  parseServices([{ name: 'feed', command: 'feed --watch', state: 'running', enabled: true, supervisedBy: 'beagleterm', ...over }])[0];

describe('services', () => {
  it('reads what is a service here and drops the rest', () => {
    expect(parseServices(undefined)).toEqual([]);
    expect(parseServices([null, { name: 'x' }, { name: 'far', state: 'other-host' }])).toEqual([]);
    expect(row({ supervisedBy: 'outside' }).outside).toBe(true);
  });

  it('counts a program that only stays on, which can be stopped and not restarted, and tells two of one name apart', () => {
    const loose = row({ supervisedBy: 'nobody', processId: 'p1' });
    expect(servicesLine([row(), loose])).toBe('Background · 2 running');
    expect(serviceActions(loose)).toEqual(['stop']);
    expect(new Set([row(), loose, row({ supervisedBy: 'nobody', processId: 'p2' })].map(serviceId)).size).toBe(3);
  });

  it('says the state, or what the program itself said while it runs', () => {
    expect(serviceWords(row())).toBe('Running');
    expect(serviceWords(row({ says: { state: 'idle', msg: 'waiting for a task' } }))).toBe('waiting for a task');
    expect(serviceWords(row({ says: { state: 'blocked' } }))).toBe('Waiting for you');
    // What the copy before it said is not how a crashed one is doing.
    expect(serviceWords(row({ state: 'crash-loop', says: { state: 'working', msg: 'busy' } }))).toBe('Stopped: keeps crashing');
    expect(serviceWords(row({ state: 'backoff', retryAt: '2026-01-01T12:00:30Z' }), NOW)).toBe('Crashed, restarting in 30 s');
  });

  it('says when this copy started, and that it is a restart only after a failure', () => {
    const at = { processId: 'p', startedAt: '2026-01-01T10:00:00Z' };
    expect(lastStartWords(row(at), NOW)).toBe('Started 2 h ago');
    expect(lastStartWords(row({ ...at, restarted: true }), NOW)).toBe('Restarted 2 h ago');
    expect(lastStartWords(row({ state: 'stopped', startedAt: at.startedAt }), NOW)).toBeNull();
  });

  it('says when it was recycled, that it leaks, and that nothing recycles it', () => {
    const last = { at: '2026-01-01T10:00:00Z', reason: 'memory' };
    expect(recycleWords(row(), NOW)).toBeNull();
    expect(recycleWords(row({ recycling: { state: 'on', count: 0, last: null, leak: null } }), NOW)).toBeNull();
    expect(recycleWords(row({ recycling: { state: 'on', count: 3, last, leak: { at: last.at } } }), NOW)).toBe('Recycled 2 h ago for its memory · seems to leak memory');
    expect(recycleWords(row({ recycling: { state: 'on', count: 1, last: { ...last, reason: 'unknown' } } }), NOW)).toBe('Recycled 2 h ago');
    expect(recycleWords(row({ recycling: { state: 'needs-tman' } }), NOW)).toBe('not recycled: needs tman');
    expect(recycleWords(row({ recycling: { state: 'next-start' } }), NOW)).toBe('recycled only after a restart');
  });

  it('offers only what can be done', () => {
    expect(serviceActions(row())).toEqual(['restart', 'stop']);
    expect(serviceActions(row({ state: 'stopped', enabled: false }))).toEqual(['start']);
    expect(serviceActions(row({ supervisedBy: 'outside' }))).toEqual([]);
  });

  it('lists trouble first and counts what runs', () => {
    const rows = sortServices([row({ name: 'a' }), row({ name: 'z', state: 'crash-loop' }), row({ name: 'b', says: { state: 'idle' } })]);
    expect(rows.map((r) => r.name)).toEqual(['z', 'a', 'b']);
    expect(rows.map(inTrouble)).toEqual([true, false, false]);
    expect(servicesLine(rows)).toBe('Background · 2 running');
    expect(servicesLine([row({ state: 'stopped', enabled: false })])).toBe('Background · none running');
  });
});
