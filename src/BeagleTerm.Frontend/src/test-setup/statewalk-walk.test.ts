import { readdirSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import { modelText, readKdl, startWalk } from './statewalk-walk';

const REPO = resolve(process.cwd(), '../..');
const WINDOW_MODELS = readdirSync(resolve(REPO, 'tests/Statewalk/models/window')).filter((f) => f.endsWith('.kdl')).map((f) => f.slice(0, -4));

/** Every state the walker reaches, by trying every action on every instance from each. */
function statesOf(text: string): number {
  const machines = readKdl(text).filter((n) => n.name === 'machine');
  const instances = machines.flatMap((m) => m.children.filter((c) => c.name === 'instance').map((c) => c.args[0]));
  const steps = machines.flatMap((m) => m.children.filter((c) => c.name === 'action')
    .flatMap((a) => m.children.filter((c) => c.name === 'instance').map((i) => [a.args[0], i.args[0]] as const)));
  const seen = new Set<string>();
  const waiting: (readonly [string, string])[][] = [[]];
  for (let path = waiting.pop(); path; path = waiting.pop()) {
    const walk = startWalk(text);
    for (const [action, instance] of path) walk.do(action, instance);
    const here = instances.map((i) => walk.stateOf(i)).join();
    if (seen.has(here)) continue;
    seen.add(here);
    for (const step of steps) if (walk.can(...step)) waiting.push([...path, step]);
  }
  return seen.size;
}

const LAMP = `
machine "Lamp" {
    state "Off" initial=#true terminal=#true
    state "On"
    instance "left"; instance "right"
    action "press" { move from="Off" to="On"; move from="On" to="On"; requires "fuse is Whole"; }
    action "surge" { move from="On" to="Off"; effect instance="fuse" from="Whole" to="Blown"; }
}
machine "Fuse" { state "Whole" initial=#true; state "Blown" terminal=#true; instance "fuse"; }
invariant "one-lit" "count(Lamp, On) <= 1"
`;

describe('startWalk', () => {
  // The page's count is statewalk's own search: a guard, an effect or a rule read differently gives another number.
  it.each(WINDOW_MODELS)('reaches as many states of %s as statewalk does', (name) => {
    const page = readFileSync(resolve(REPO, 'docs/states', `${name}.md`), 'utf8');
    expect(statesOf(modelText(`window/${name}`))).toBe(Number(page.match(/([\d,]+) states/)![1].replace(',', '')));
  });

  it('takes a step with its effects, and says why it cannot take another', () => {
    const walk = startWalk(LAMP);
    walk.do('press', 'left');
    walk.do('press', 'left');
    expect(walk.unfinished()).toEqual(['left', 'fuse']);
    walk.do('surge', 'left');
    expect(walk.stateOf('fuse')).toBe('Blown');
    expect(() => walk.do('press', 'right')).toThrow(/'press' on right: what it requires does not hold\n {2}here: left is Off, right is Off, fuse is Blown/);
    expect(() => walk.do('surge', 'left')).toThrow('it has no move from Off');
    expect(walk.unfinished()).toEqual([]);
    expect(walk.steps).toEqual(['press left', 'press left', 'surge left']);
  });

  it('reports the rule that a step breaks', () => {
    const walk = startWalk(LAMP);
    walk.do('press', 'left');
    expect(() => walk.do('press', 'right')).toThrow("'press' on right breaks one-lit");
  });

  it('refuses a model it does not fully read', () => {
    expect(() => startWalk(LAMP.replace('requires "fuse is Whole"', 'clock by="PT1M"'))).toThrow("does not read 'clock'");
    expect(() => startWalk(LAMP.replace('fuse is Whole', 'fuse exceeds 3'))).toThrow("cannot read 'fuse exceeds'");
  });
});
