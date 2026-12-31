/**
 * Walks a state model (tests/Statewalk/models/<folder>/<name>.kdl) by hand: for a test that turns a recording
 * of a real program into steps and wants to know whether the model allows them. The steps and what they mean are the test's.
 *
 * It reads the part of the language the window's models use: states, moves, effects, `requires` and invariants over states. Anything
 * else (fields, params, cases, machine-wide effects) is refused when the model is loaded, never passed over. Whether a model is
 * sound, and whether the window does what it says, is for statewalk itself (tests/Statewalk/README.md).
 */
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

const MODELS = resolve(process.cwd(), '../../tests/Statewalk/models');

export interface Node { name: string; args: string[]; props: Record<string, string>; children: Node[] }
interface Effect { instance: string; from: string; to: string }
interface Action { machine: string; name: string; moves: { from: string; to: string; effects: Effect[] }[]; requires: Test[]; effects: Effect[] }
interface World { of: Map<string, string>; machineOf: Map<string, string> }
type Test = (world: World, self?: string) => boolean;

const NODE_TOKEN = /\/\/[^\n]*|"((?:[^"\\]|\\.)*)"|([{}=;])|(\n)|([^\s{}=;"]+)|[^\S\n]+/gy;

/** The KDL these models are written in: strings, bare words, properties and children. */
export function readKdl(text: string): Node[] {
  const root: Node = { name: '', args: [], props: {}, children: [] };
  const open = [root];
  let node: Node | null = null;
  let key: string | null = null;
  for (const [, quoted, sign, line, word] of text.matchAll(NODE_TOKEN)) {
    const value = quoted !== undefined ? quoted.replace(/\\(.)/g, '$1') : word;
    if (sign === '{') { open.push(node!); node = null; }
    else if (sign === '}') { open.pop(); node = null; }
    else if (sign === ';' || line) node = null;
    else if (sign === '=') key = node!.args.pop()!;
    else if (value === undefined) continue;
    else if (key !== null) { node!.props[key] = value; key = null; }
    else if (node) node.args.push(value);
    else open.at(-1)!.children.push(node = { name: value, args: [], props: {}, children: [] });
  }
  if (open.length !== 1) throw new Error('the braces do not match');
  return root.children;
}

/** `x is S`, `x in (S, T)`, `count(M, S, T) == 1`, with not, and, or, => and parentheses. */
function readTest(text: string): Test {
  const tokens = text.match(/=>|==|!=|<=|>=|[<>(),]|\w+/g) ?? [];
  let at = 0;
  const take = (wanted?: string) => {
    const token = tokens[at++];
    if (token === undefined || (wanted && token !== wanted)) throw new Error(`'${text}': ${wanted ?? 'more'} expected, not ${token ?? 'its end'}`);
    return token;
  };
  const next = (word: string) => tokens[at] === word && !!++at;
  const implies = (): Test => {
    const left = or();
    if (!next('=>')) return left;
    const right = implies();
    return (w, s) => !left(w, s) || right(w, s);
  };
  const or = (): Test => {
    let left = and();
    while (next('or')) { const a = left, b = and(); left = (w, s) => a(w, s) || b(w, s); }
    return left;
  };
  const and = (): Test => {
    let left = not();
    while (next('and')) { const a = left, b = not(); left = (w, s) => a(w, s) && b(w, s); }
    return left;
  };
  const not = (): Test => {
    if (!next('not')) return atom();
    const inner = not();
    return (w, s) => !inner(w, s);
  };
  const names = (): string[] => {
    take('(');
    const all = [take()];
    while (next(',')) all.push(take());
    take(')');
    return all;
  };
  const atom = (): Test => {
    if (next('(')) { const inner = implies(); take(')'); return inner; }
    const name = take();
    if (name === 'count') {
      const [machine, ...states] = names();
      const sign = take(), limit = Number(take());
      return (w) => {
        const n = [...w.of].filter(([i, s]) => w.machineOf.get(i) === machine && states.includes(s)).length;
        return { '==': n === limit, '!=': n !== limit, '<=': n <= limit, '>=': n >= limit, '<': n < limit, '>': n > limit }[sign]!;
      };
    }
    const word = take();
    if (word !== 'is' && word !== 'in' && word !== '==' && word !== '!=') throw new Error(`'${text}': cannot read '${name} ${word}'`);
    const wanted = word === 'in' ? names() : [take()];
    return (w, self) => {
      const instance = name === 'self' ? self! : name;
      if (word === '==' || word === '!=') return (instance === wanted[0]) === (word === '==');
      const state = w.of.get(instance);
      if (state === undefined) throw new Error(`'${text}' names '${instance}', which is no instance`);
      return wanted.includes(state) || (name === 'self' && wanted.includes(instance));
    };
  };
  const test = implies();
  if (at !== tokens.length) throw new Error(`'${text}': cannot read from '${tokens[at]}' on`);
  return test;
}

export interface Walk {
  /** Takes the step, or throws and says why the model has no such step here. */
  do(action: string, instance: string): void;
  can(action: string, instance: string): boolean;
  stateOf(instance: string): string;
  /** The instances that are in no state a run may end in. Empty at a proper end. */
  unfinished(): string[];
  /** The steps taken so far, as `action instance`. */
  readonly steps: readonly string[];
}

/** The model's text, by its folder and name: `window/agent-chat-attach`. */
export function modelText(name: string): string {
  return readFileSync(resolve(MODELS, `${name}.kdl`), 'utf8');
}

/** A walk from the model's start. `text` is a model, as `modelText` reads one. */
export function startWalk(text: string): Walk {
  const world: World = { of: new Map(), machineOf: new Map() };
  const actions: Action[] = [];
  const rules: { name: string; holds: Test }[] = [];
  const steps: string[] = [];
  const ends = new Set<string>();

  const only = (node: Node, allowed: string[]) => {
    for (const child of node.children)
      if (!allowed.includes(child.name)) throw new Error(`this walker does not read '${child.name}' in ${node.name} '${node.args[0]}'`);
  };
  const effectsOf = (node: Node): Effect[] => node.children.filter((c) => c.name === 'effect').map(({ props }) => {
    if (!props.instance || !props.from || !props.to) throw new Error(`this walker reads an effect only with instance, from and to (${node.args[0]})`);
    return { instance: props.instance, from: props.from, to: props.to };
  });

  for (const node of readKdl(text)) {
    if (node.name === 'invariant') rules.push({ name: node.args[0], holds: readTest(node.args[1]) });
    if (node.name !== 'machine') continue;
    only(node, ['state', 'instance', 'action']);
    const states = node.children.filter((c) => c.name === 'state');
    const initial = states.find((s) => s.props.initial)?.args[0];
    for (const s of states) if (s.props.terminal) ends.add(`${node.args[0]} ${s.args[0]}`);
    if (!initial) throw new Error(`${node.args[0]} has no initial state`);
    for (const child of node.children) {
      if (child.name === 'instance') { world.of.set(child.args[0], initial); world.machineOf.set(child.args[0], node.args[0]); }
      if (child.name !== 'action') continue;
      only(child, ['move', 'roles', 'requires', 'effect']);
      actions.push({
        machine: node.args[0], name: child.args[0], effects: effectsOf(child),
        moves: child.children.filter((c) => c.name === 'move').map((m) => ({ from: m.props.from, to: m.props.to, effects: effectsOf(m) })),
        requires: child.children.filter((c) => c.name === 'requires').map((r) => readTest(r.args[0]))
      });
    }
  }

  /** The world after the step, or why there is none. */
  function after(name: string, instance: string): World['of'] | string {
    const machine = world.machineOf.get(instance);
    if (!machine) return `there is no instance '${instance}'`;
    const action = actions.find((a) => a.name === name && a.machine === machine);
    if (!action) return `${machine} has no action '${name}'`;
    const move = action.moves.find((m) => m.from === world.of.get(instance));
    if (!move) return `it has no move from ${world.of.get(instance)}`;
    if (!action.requires.every((r) => r(world, instance))) return 'what it requires does not hold';
    const next = new Map(world.of).set(instance, move.to);
    for (const e of [...action.effects, ...move.effects]) if (world.of.get(e.instance) === e.from) next.set(e.instance, e.to);
    return next;
  }

  const shown = () => [...world.of].map(([i, s]) => `${i} is ${s}`).join(', ');
  return {
    do(action, instance) {
      const next = after(action, instance);
      if (typeof next === 'string')
        throw new Error(`the model does not allow '${action}' on ${instance}: ${next}\n  here: ${shown()}\n  after: ${steps.join(' → ') || 'the start'}`);
      world.of = next;
      steps.push(`${action} ${instance}`);
      const broken = rules.filter((r) => !r.holds(world)).map((r) => r.name);
      if (broken.length) throw new Error(`'${action}' on ${instance} breaks ${broken.join(', ')}\n  here: ${shown()}`);
    },
    can: (action, instance) => typeof after(action, instance) !== 'string',
    stateOf(instance) {
      const state = world.of.get(instance);
      if (state === undefined) throw new Error(`there is no instance '${instance}'`);
      return state;
    },
    unfinished: () => [...world.of].filter(([i, s]) => !ends.has(`${world.machineOf.get(i)} ${s}`)).map(([i]) => i),
    steps
  };
}
