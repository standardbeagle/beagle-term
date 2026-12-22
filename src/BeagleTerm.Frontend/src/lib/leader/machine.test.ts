/**
 * The reducer against tests/Statewalk/models/leader-menu.kdl: one case per action of the model, and the two
 * invariants (no key meant for the menu reaches the program; the menu never shows before a pause).
 */
import { describe, expect, it } from 'vitest';
import { IDLE, reduce, type LeaderState, type LeaderStep } from './machine';
import { layoutTree, type LeaderLayout } from './assign';
import { LEADER_GROUPS } from './tree';
import type { KeyFacts } from './keys';

const layout: LeaderLayout = layoutTree({ groups: LEADER_GROUPS });
const CHORD = "ctrl+'" as const;

function k(code: string, key: string, mods: Partial<KeyFacts> = {}) {
  return { type: 'key' as const, event: { key, code, ctrlKey: false, shiftKey: false, altKey: false, metaKey: false, ...mods } };
}
const LEADER = k('Quote', "'", { ctrlKey: true });
const HELD = { ...LEADER, event: { ...LEADER.event, repeat: true } };
const ESC = k('Escape', 'Escape');
const BACKSPACE = k('Backspace', 'Backspace');

function codeOfGroup(id: string): string {
  const e = layout.root.entries.find((x) => x.kind === 'group' && x.group.id === id)!;
  return e.code;
}
function codeOfLeaf(groupId: string | null, id: string): string {
  const level = groupId
    ? (layout.root.entries.find((x) => x.kind === 'group' && x.group.id === groupId) as { group: LeaderLayout['root'] }).group
    : layout.root;
  return level.entries.find((x) => x.kind === 'leaf' && x.leaf.id === id)!.code;
}
const keyOf = (code: string) => k(code, code.startsWith('Key') ? code.slice(3).toLowerCase() : ';');

function run(inputs: Parameters<typeof reduce>[1][], from: LeaderState = IDLE): { state: LeaderState; steps: LeaderStep[] } {
  let state = from;
  const steps: LeaderStep[] = [];
  for (const input of inputs) {
    const s = reduce(state, input, layout, CHORD);
    steps.push(s);
    state = s.state;
  }
  return { state, steps };
}

describe('leader-menu: the model\'s actions', () => {
  it('pressesLeader: armed, the key swallowed, the pause timer started, nothing shown', () => {
    const s = reduce(IDLE, LEADER, layout, CHORD);
    expect(s.state).toMatchObject({ armed: true, shown: false, path: [] });
    expect(s.outcome.kind).toBe('consume');
    expect(s.armTimer).toBe(true);
  });

  it('pressesLeaderAgain: doubled before the menu shows, the chord goes on to the program', () => {
    const { state, steps } = run([LEADER, LEADER]);
    expect(state).toEqual(IDLE);
    expect(steps[1].outcome.kind).toBe('literal');
  });

  it('pressesLeaderToClose: with the menu shown, or inside a group, the leader cancels', () => {
    expect(run([LEADER, { type: 'pause' }, LEADER]).steps[2].outcome.kind).toBe('consume');
    const inside = run([LEADER, keyOf(codeOfGroup('pane')), LEADER]);
    expect(inside.state).toEqual(IDLE);
    expect(inside.steps[2].outcome.kind).toBe('consume');
  });

  it('pauses: the level\'s menu shows only after the pause', () => {
    const { state } = run([LEADER, { type: 'pause' }]);
    expect(state.shown).toBe(true);
  });

  it('picksGroup: down a level; hidden it waits for a new pause, shown it stays shown', () => {
    const hidden = run([LEADER, keyOf(codeOfGroup('pane'))]);
    expect(hidden.state).toMatchObject({ path: ['pane'], shown: false });
    expect(hidden.steps[1].armTimer).toBe(true);
    const shown = run([LEADER, { type: 'pause' }, keyOf(codeOfGroup('pane'))]);
    expect(shown.state).toMatchObject({ path: ['pane'], shown: true });
  });

  it('picksCommand: a nested command runs and the leader is idle', () => {
    const { state, steps } = run([LEADER, keyOf(codeOfGroup('desktop')), keyOf(codeOfLeaf('desktop', 'desktop:overview'))]);
    expect(state).toEqual(IDLE);
    expect(steps[2].outcome).toEqual({ kind: 'run', id: 'desktop:overview', confirm: false });
  });

  it('picksCommand: a promoted command runs on its single key', () => {
    const { steps } = run([LEADER, keyOf(codeOfLeaf(null, 'process:new'))]);
    expect(steps[1].outcome).toEqual({ kind: 'run', id: 'process:new', confirm: false });
  });

  it('picksCommand: a fixed key (arrow, digit) runs; one that asks first says so', () => {
    expect(run([LEADER, k('ArrowLeft', 'ArrowLeft')]).steps[1].outcome).toEqual({ kind: 'run', id: 'pane:focus-left', confirm: false });
    expect(run([LEADER, k('Digit3', '3')]).steps[1].outcome).toEqual({ kind: 'run', id: 'desktop:switch-2', confirm: false });
    const kill = run([LEADER, keyOf(codeOfGroup('terminal')), keyOf(codeOfLeaf('terminal', 'process:kill'))]);
    expect(kill.steps[2].outcome).toEqual({ kind: 'run', id: 'process:kill', confirm: true });
  });

  it('picksNothing: the menu shows and names the key; the key is swallowed and the level kept', () => {
    const { state, steps } = run([LEADER, keyOf(codeOfGroup('pane')), k('KeyQ', 'q')]);
    expect(state).toMatchObject({ armed: true, path: ['pane'], shown: true, missed: 'q' });
    expect(steps[2].outcome.kind).toBe('consume');
    const ctrl = run([LEADER, k('KeyF', 'f', { ctrlKey: true })]);
    expect(ctrl.state.missed).toBe('Ctrl+f');
  });

  it('backspaces: up a level, and at the top it cancels', () => {
    const up = run([LEADER, keyOf(codeOfGroup('pane')), BACKSPACE]);
    expect(up.state).toMatchObject({ armed: true, path: [] });
    expect(run([LEADER, BACKSPACE]).state).toEqual(IDLE);
  });

  it('escapes: Esc and the menu\'s × cancel from any level', () => {
    expect(run([LEADER, keyOf(codeOfGroup('pane')), ESC]).state).toEqual(IDLE);
    expect(run([LEADER, { type: 'pause' }, { type: 'close' }]).state).toEqual(IDLE);
  });

  it('losesFocus: the window losing focus cancels', () => {
    expect(run([LEADER, { type: 'blur' }]).state).toEqual(IDLE);
  });

  it('typesToProgram: with the leader idle every key passes, Ctrl+B included', () => {
    expect(reduce(IDLE, k('KeyB', 'b', { ctrlKey: true }), layout, CHORD).outcome.kind).toBe('pass');
    expect(reduce(IDLE, k('KeyF', 'f'), layout, CHORD).outcome.kind).toBe('pass');
  });

  it('a lone modifier while armed neither selects nor cancels', () => {
    const { state } = run([LEADER, k('ShiftLeft', 'Shift', { shiftKey: true })]);
    expect(state.armed).toBe(true);
  });

  it('Space at the top runs the app menu, and no computed key can take it; inside a group it is bound to nothing', () => {
    expect(run([LEADER, k('Space', ' ')])).toMatchObject({ state: IDLE, steps: [{}, { outcome: { kind: 'run', id: 'app:menu' } }] });
    expect(run([LEADER, keyOf(codeOfGroup('pane')), k('Space', ' ')]).state).toMatchObject({ armed: true, path: ['pane'] });
  });

  it('a click on an entry is its key', () => {
    const { steps } = run([LEADER, { type: 'pause' }, { type: 'pick', code: codeOfLeaf(null, 'pane:split') }]);
    expect(steps[2].outcome).toMatchObject({ kind: 'run', id: 'pane:split' });
  });
});

describe('leader-menu: the invariants', () => {
  const SELECTORS = ['KeyF', 'KeyJ', 'KeyD', 'KeyK', 'KeyS', 'KeyL', 'KeyA', 'Semicolon', 'KeyG', 'KeyH', 'KeyQ', 'KeyZ'];
  const inputs = [
    LEADER, ESC, BACKSPACE, { type: 'pause' as const }, { type: 'blur' as const },
    k('ArrowUp', 'ArrowUp'), k('KeyB', 'b', { ctrlKey: true }),
    ...SELECTORS.map((c) => keyOf(c)),
  ];

  it('no-stray-key: while armed, nothing but the doubled leader reaches the program (every sequence of 4)', () => {
    const walk = (state: LeaderState, depth: number) => {
      if (depth === 0) return;
      for (const input of inputs) {
        const s = reduce(state, input, layout, CHORD);
        if (state.armed && input.type === 'key' && !['Shift', 'Control'].includes(input.event.key)) {
          expect(s.outcome.kind === 'pass').toBe(false);
          if (s.outcome.kind === 'literal') expect(input).toBe(LEADER);
        }
        walk(s.state, depth - 1);
      }
    };
    walk(IDLE, 4);
  });

  it('never-flashes: a sequence typed without a pause never shows the menu (every sequence of 4)', () => {
    const typed = inputs.filter((i) => i.type === 'key');
    const walk = (state: LeaderState, depth: number, missed: boolean) => {
      // A key bound to nothing shows the menu on purpose (it says so); anything else must not.
      if (!missed) expect(state.shown).toBe(false);
      if (depth === 0) return;
      for (const input of typed) {
        const s = reduce(state, input, layout, CHORD);
        walk(s.state, depth - 1, missed || s.state.missed !== null);
      }
    };
    walk(IDLE, 4, false);
  });
});

describe('a held leader', () => {
  it('neither sends itself to the program nor cancels when the keyboard repeats it', () => {
    const { state, steps } = run([LEADER, HELD, HELD]);
    expect(steps.slice(1).map((s) => s.outcome.kind)).toEqual(['consume', 'consume']);
    expect(state.armed).toBe(true);
  });
});
