import { describe, expect, it } from 'vitest';
import { NO_MOVE, isFromBefore, step, type MoveEvent, type MoveRequest, type PlanMove } from './plan-move';
import { LOCAL, SECOND, UNDO, previewOf, scenes } from '$lib/components/plan/plan-fixtures';

const line = scenes.normal().backlog[0].result!;
const move = { id: 'b-digest', beforeId: 'b-load' };
const seen = previewOf(line, move);

function run(events: MoveEvent[], from: PlanMove = NO_MOVE) {
  const requests: MoveRequest[] = [];
  const state = events.reduce((s, e) => { const r = step(s, e); if (r.request) requests.push(r.request); return r.state; }, from);
  return { state, requests };
}
const want: MoveEvent = { is: 'want', hostKey: LOCAL, move };
const previewed = run([want, { is: 'answered', asked: 1, plan: seen }]).state;
const applied = run([{ is: 'apply' }, { is: 'applied', undo: UNDO }], previewed);

describe('a move', () => {
  it('is looked at first, and goes out with the order it was looked at on', () => {
    expect(previewed).toMatchObject({ phase: 'previewed', preview: { items: seen.items } });
    expect(run([{ is: 'apply' }], previewed).requests).toEqual([{ do: 'move', hostKey: LOCAL, move, order: 'order-1' }]);
    expect(run([want, { is: 'apply' }]).requests.map((r) => r.do)).toEqual(['preview']);
  });

  it('does not look at the answer to an earlier question', () => {
    const twice = run([want, { is: 'want', hostKey: LOCAL, move: { id: 'b-guide', position: 'top' } }, { is: 'answered', asked: 1, plan: seen }]).state;
    expect(twice).toMatchObject({ phase: 'asking', preview: null, move: { id: 'b-guide' } });
    expect(run([want, { is: 'cancel' }, { is: 'answered', asked: 1, plan: seen }]).state.phase).toBe('idle');
  });

  it('keeps what is on screen while the same item is moved on', () => {
    expect(run([{ is: 'want', hostKey: LOCAL, move: { id: 'b-digest', position: 'bottom' } }], previewed).state.preview).toBe(seen);
  });

  it('is looked at again once the line is another, and only for its own host', () => {
    expect(run([{ is: 'line', hostKey: LOCAL, order: 'order-1' }, { is: 'line', hostKey: SECOND, order: 'other' }], previewed).state).toBe(previewed);
    const again = run([{ is: 'line', hostKey: LOCAL, order: 'order-2' }], previewed);
    expect(again.state.phase).toBe('asking');
    expect(again.requests).toEqual([{ do: 'preview', asked: 2, hostKey: LOCAL, move }]);
  });

  it('stays on screen, without its effects, until the line was read again', () => {
    expect(applied.requests.map((r) => r.do)).toEqual(['move', 'read']);
    expect(applied.state).toMatchObject({ phase: 'settling', undo: { hostKey: LOCAL, title: 'Weekly digest e-mail', undo: UNDO } });
    expect(applied.state.preview!.items.every((i) => i.effect === null)).toBe(true);
    expect(isFromBefore(applied.state, previewed.changes)).toBe(true);
    expect(run([{ is: 'line', hostKey: LOCAL, order: 'order-2' }], applied.state).state).toMatchObject({ phase: 'idle', preview: null, undo: { undo: UNDO } });
  });

  it('says why it was refused and reads the line again', () => {
    const r = run([{ is: 'apply' }, { is: 'refused', text: 'The queue has changed since', sure: true }], previewed);
    expect(r.state).toMatchObject({ phase: 'idle', preview: null, told: 'The queue has changed since', undo: null });
    expect(r.requests.at(-1)).toEqual({ do: 'read' });
    expect(run([want, { is: 'unanswered', asked: 1, text: 'No answer' }]).state).toMatchObject({ phase: 'idle', told: 'No answer' });
  });

  it('does nothing else while a change is on its way', () => {
    const busy = run([{ is: 'apply' }], previewed).state;
    expect(run([want, { is: 'cancel' }, { is: 'apply' }, { is: 'undo' }], busy)).toEqual({ state: busy, requests: [] });
  });
});

describe('an undo', () => {
  it('sends back what the daemon gave', () => {
    const r = run([{ is: 'undo' }, { is: 'applied', undo: null }], applied.state);
    expect(r.requests).toEqual([{ do: 'undo', hostKey: LOCAL, undo: UNDO }, { do: 'read' }]);
    expect(r.state).toMatchObject({ phase: 'idle', undo: null });
  });

  it('is gone once it was refused, and can be asked for again when nobody answered', () => {
    expect(run([{ is: 'undo' }, { is: 'refused', text: 'x', sure: true }], applied.state).state.undo).toBeNull();
    expect(run([{ is: 'undo' }, { is: 'refused', text: 'x', sure: false }], applied.state).state.undo).not.toBeNull();
  });

  it('stays when it reached nobody', () => {
    const r = run([{ is: 'undo' }, { is: 'refused', text: 'Not connected', sure: true, again: true }], applied.state);
    expect(r.state).toMatchObject({ phase: 'idle', told: 'Not connected', undo: { undo: UNDO } });
    expect(run([{ is: 'undo' }], r.state).requests).toEqual([{ do: 'undo', hostKey: LOCAL, undo: UNDO }]);
  });
});
