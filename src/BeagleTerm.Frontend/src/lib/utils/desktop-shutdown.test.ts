import { describe, expect, it } from 'vitest';
import {
  clearOutDesktops, confirmShutdownDesktop, workWords,
  type ShutdownActs, type ShutdownOptions, type ShutdownPhase, type ShutdownPreview, type ShutdownQuestion,
  type ShutdownResult, type WorkRecord
} from './desktop-shutdown';

const BOX = { key: 'me@beagle-x:22', label: 'beagle-x' };
const term = (id: string, host: WorkRecord['host'] = null): WorkRecord => ({ id, kind: 'terminal', host });
const look = (over: Partial<ShutdownPreview> = {}): ShutdownPreview => ({ known: true, detached: true, work: [], editors: 0, ...over });
const refused = (...failures: (WorkRecord & { unreachable: boolean })[]): ShutdownResult =>
  ({ ok: false, code: 'work-running', message: 'Could not stop all desktop work. The desktop was kept.', failures });

interface World {
  previews?: Record<string, ShutdownPreview | string>;
  results?: Record<string, ShutdownResult[]>;
  answers?: boolean[];
  down?: string[];
  owner?: string | null;
  names?: Record<string, { name: string; detail: string }>;
}

function acts(world: World) {
  const asked: ShutdownQuestion[] = [];
  const sent: { id: string; options: ShutdownOptions }[] = [];
  const phases: Record<string, (ShutdownPhase | null)[]> = {};
  const a: ShutdownActs = {
    preview: async (t) => {
      const p = world.previews?.[t.id] ?? look();
      return typeof p === 'string' ? { ok: false, code: 'owner-unreachable', message: p } : { ok: true, value: p };
    },
    shutdown: async (id, options) => {
      sent.push({ id, options });
      return world.results?.[id]?.shift() ?? { ok: true };
    },
    ask: async (q) => { asked.push(q); return world.answers?.shift() ?? false; },
    isDown: (key) => world.down?.includes(key) ?? false,
    hostLabel: (h) => h.label,
    describe: (r) => world.names?.[r.id] ?? null,
    ownerLabel: () => world.owner ?? null,
    report: (t, phase) => { (phases[t.id] ??= []).push(phase); }
  };
  return { a, asked, sent, phases };
}

const demo = { id: 'd', name: 'demo' };

describe('workWords', () => {
  it('counts terminals and agent chats apart', () => {
    expect(workWords([])).toBeNull();
    expect(workWords([term('a')])).toBe('1 terminal');
    expect(workWords([term('a'), term('b'), { kind: 'chat' }])).toBe('2 terminals and 1 agent chat');
  });
});

describe('confirmShutdownDesktop', () => {
  it('asks nothing for a desktop with nothing on it', async () => {
    const w = acts({});
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(true);
    expect(w.asked).toEqual([]);
    expect(w.sent).toEqual([{ id: 'd', options: { seen: [] } }]);
    expect(w.phases.d.at(-1)).toEqual({ phase: 'done' });
  });

  it('asks once, naming what it ends, and sends what was shown', async () => {
    const w = acts({ previews: { d: look({ work: [term('a'), term('b')] }) }, answers: [true] });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(true);
    expect(w.asked).toHaveLength(1);
    expect(w.asked[0].lines.join(' ')).toContain('This ends 2 terminals.');
    expect(w.asked[0].forgets).toBeUndefined();
    expect(w.sent[0].options).toEqual({ seen: ['a', 'b'] });
  });

  // "This ends 3 terminals" said nothing about which three.
  it('names each thing it ends and what it is doing; one it cannot name is called what it is', async () => {
    const w = acts({
      previews: { d: look({ work: [term('a'), term('b', BOX), { id: 'c', kind: 'chat', host: null }] }) },
      names: { a: { name: 'Fix the login flow · Claude Code', detail: 'Needs you · Proceed?' } }
    });
    await confirmShutdownDesktop(demo, w.a);
    expect(w.asked[0].lines[0]).toBe('This ends 2 terminals and 1 agent chat. It cannot be undone.');
    expect(w.asked[0].work).toEqual([
      { id: 'a', name: 'Fix the login flow · Claude Code', detail: 'Needs you · Proceed?' },
      { id: 'b', name: 'Terminal', detail: 'on beagle-x' },
      { id: 'c', name: 'Agent chat', detail: '' }
    ]);
  });

  it('lists nothing when nothing has a name, and never what it cannot end', async () => {
    const plain = acts({ previews: { d: look({ work: [term('a')] }) } });
    await confirmShutdownDesktop(demo, plain.a);
    expect(plain.asked[0].work).toBeUndefined();
    const far = acts({
      previews: { d: look({ work: [term('here'), term('far', BOX)] }) }, down: [BOX.key],
      names: { here: { name: 'htop', detail: '' }, far: { name: 'vim', detail: '' } }
    });
    await confirmShutdownDesktop(demo, far.a);
    expect(far.asked[0].work?.map((r) => r.name)).toEqual(['htop']);
  });

  it('stops there when declined, and leaves no note on the row', async () => {
    const w = acts({ previews: { d: look({ work: [term('a')] }) }, answers: [false] });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(false);
    expect(w.sent).toEqual([]);
    expect(w.phases.d.at(-1)).toBeNull();
  });

  it('asks about an open editor, whose unsaved text would go', async () => {
    const w = acts({ previews: { d: look({ editors: 1 }) }, answers: [false] });
    await confirmShutdownDesktop(demo, w.a);
    expect(w.asked[0].lines).toEqual(['1 file editor on it closes; unsaved changes are lost.']);
  });

  it('names a host it already knows is down, in the one question, and forgets only what is there', async () => {
    const w = acts({ previews: { d: look({ work: [term('here'), term('far', BOX)] }) }, down: [BOX.key], answers: [true] });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(true);
    expect(w.asked).toHaveLength(1);
    expect(w.asked[0].lines).toContain("beagle-x can't be reached, so 1 terminal there can't be stopped.");
    expect(w.asked[0].lines[0]).toContain('This ends 1 terminal.');
    expect(w.asked[0]).toMatchObject({ confirmLabel: 'Forget it anyway', forgets: true });
    expect(w.sent).toEqual([{ id: 'd', options: { seen: ['here', 'far'], forget: ['far'] } }]);
  });

  it('asks again only when the host turns out to be unreachable, and Keep says why on the row', async () => {
    const w = acts({
      previews: { d: look({ work: [term('far', BOX)] }) },
      results: { d: [refused({ ...term('far', BOX), unreachable: true })] },
      answers: [true, false]
    });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(false);
    expect(w.asked[1].lines[0]).toBe("beagle-x can't be reached, so 1 terminal there can't be stopped.");
    expect(w.sent).toHaveLength(1);
    expect(w.phases.d.at(-1)).toEqual({ phase: 'kept', quiet: true, message: "beagle-x can't be reached, so 1 terminal there can't be stopped." });
  });

  it('never offers to forget over any other refusal', async () => {
    const changed: ShutdownResult = { ok: false, code: 'changed', message: 'The desktop gained work since you were asked. It was kept.', failures: [] };
    const w = acts({ previews: { d: look({ work: [term('a')] }) }, results: { d: [changed] }, answers: [true] });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(false);
    expect(w.asked).toHaveLength(1);
    expect(w.phases.d.at(-1)).toEqual({ phase: 'kept', message: changed.message });
  });

  it('does not ask for ever when what was forgotten fails again', async () => {
    const far = refused({ ...term('far', BOX), unreachable: true });
    const w = acts({ previews: { d: look({ work: [term('far', BOX)] }) }, results: { d: [far, far] }, answers: [true, true, true] });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(false);
    expect(w.asked).toHaveLength(2);
  });

  it('names the owner when the desktop itself cannot be asked about, with no question', async () => {
    const w = acts({ previews: { d: 'That host could not be reached' }, owner: 'beagle-x' });
    expect(await confirmShutdownDesktop(demo, w.a)).toBe(false);
    expect(w.asked).toEqual([]);
    expect(w.phases.d.at(-1)).toEqual({ phase: 'kept', message: "beagle-x can't be reached, so “demo” can't be shut down now." });
  });
});

describe('clearOutDesktops', () => {
  const targets = ['a', 'b', 'c'].map((id) => ({ id, name: id }));

  it('asks once for all of them, listing each with what it would end', async () => {
    const w = acts({ previews: { a: look({ work: [term('1'), term('2')] }), b: look({ work: [term('3')] }) }, answers: [true] });
    const r = await clearOutDesktops(targets, w.a);
    expect(w.asked).toHaveLength(1);
    expect(w.asked[0].desktops?.map((d) => d.detail)).toEqual(['2 terminals', '1 terminal', 'nothing running']);
    expect(r).toEqual({ shutDown: ['a', 'b', 'c'], kept: [] });
  });

  it('tries every one whatever the others do, and says which were kept and why', async () => {
    const w = acts({
      previews: { b: look({ work: [term('far', BOX)] }) },
      results: { b: [refused({ ...term('far', BOX), unreachable: true })] },
      answers: [true]
    });
    const r = await clearOutDesktops(targets, w.a);
    expect(r.shutDown).toEqual(['a', 'c']);
    expect(r.kept).toEqual([{ name: 'b', why: "beagle-x can't be reached, so 1 terminal there can't be stopped." }]);
    // Forgetting is asked about one desktop at a time.
    expect(w.asked).toHaveLength(1);
    expect(w.sent.every((s) => s.options.forget === undefined)).toBe(true);
  });

  it('leaves out one that is open somewhere with work on it, whatever the listing said', async () => {
    const w = acts({ previews: { b: look({ detached: false, work: [term('1')] }), c: look({ detached: false }) }, answers: [true] });
    const r = await clearOutDesktops(targets, w.a);
    expect(r.shutDown).toEqual(['a', 'c']);
    expect(w.sent.map((s) => s.id)).not.toContain('b');
  });

  it('keeps one with work on a host known to be down, and says so before it asks', async () => {
    const w = acts({ previews: { a: look({ work: [term('far', BOX)] }) }, down: [BOX.key], answers: [true] });
    const r = await clearOutDesktops(targets, w.a);
    expect(w.asked[0].lines.join(' ')).toContain("“a” is kept. beagle-x can't be reached");
    expect(r.shutDown).toEqual(['b', 'c']);
  });

  it('ends nothing when declined', async () => {
    const w = acts({ answers: [false] });
    expect(await clearOutDesktops(targets, w.a)).toMatchObject({ shutDown: [], declined: true });
    expect(w.sent).toEqual([]);
  });
});
