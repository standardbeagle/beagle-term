/**
 * Copy-on-write update of a plain-data tree: `produce(base, recipe)` hands the recipe a draft it
 * may mutate freely, and returns a new tree in which ONLY the objects and arrays on the path to a
 * write are copied — everything the recipe did not change keeps its identity. With no write at
 * all the base itself comes back.
 *
 * Why: the desktop store's process updates (`updateProcessState`) used to `$state.snapshot` the
 * whole tab — every execution with every one of its up-to-10k outputs, deep — on every exec
 * event, and then re-render every block because every execution had a new identity. A
 * per-call-site rewrite to hand-copied immutable updates (what `appendOutputToExecution` does)
 * would touch some thirty updaters that mutate in place; this keeps them as they are.
 *
 * Only plain objects (prototype `Object.prototype` or null) and arrays are drafted. Anything else
 * — a `Date`, a `Map`, a class instance — is a leaf: replaced, never mutated through.
 *
 * A write copies a record, so its object identity says "this version", not "this record".
 * `recordOf` answers the second: every version of one record has the same token.
 */

const records = new WeakMap<object, object>();

/**
 * The record `value` is a version of: the same token for a record and every copy `produce` made of
 * it. Use it, never the object, for anything that must outlive a write (a list key). A new token
 * object rather than the first version, which would be kept alive as long as the last one.
 */
export function recordOf(value: object): object {
  let record = records.get(value);
  if (!record) {
    record = {};
    records.set(value, record);
  }
  return record;
}

const DRAFT_STATE = Symbol('copy-on-write draft');

interface DraftState {
  base: Record<PropertyKey, unknown>;
  copy: Record<PropertyKey, unknown> | null;
  parent: DraftState | null;
  modified: boolean;
  isArray: boolean;
  /** The base's own values, built on first need: what may still be drafted after a reshuffle. */
  baseValues: Set<unknown> | null;
}

function isDraftable(value: unknown): value is object {
  if (value === null || typeof value !== 'object') return false;
  if (Array.isArray(value)) return true;
  const proto = Object.getPrototypeOf(value);
  return proto === Object.prototype || proto === null;
}

function stateOf(value: unknown): DraftState | undefined {
  return value !== null && typeof value === 'object'
    ? (value as Record<PropertyKey, unknown>)[DRAFT_STATE] as DraftState | undefined
    : undefined;
}

function latest(state: DraftState): Record<PropertyKey, unknown> {
  return state.copy ?? state.base;
}

function prepareCopy(state: DraftState) {
  if (state.copy) return;
  state.copy = state.isArray
    ? (state.base as unknown as unknown[]).slice() as unknown as Record<PropertyKey, unknown>
    : Object.assign(Object.create(Object.getPrototypeOf(state.base)), state.base);
}

function markModified(state: DraftState) {
  for (let s: DraftState | null = state; s && !s.modified; s = s.parent) s.modified = true;
}

const handler: ProxyHandler<object> = {
  get(target, prop) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    if (prop === DRAFT_STATE) return state;
    const source = latest(state);
    const value = source[prop];
    if (!isDraftable(value) || stateOf(value)) return value;
    // An untouched child of the base: drafted on first read, kept in the parent's copy so every
    // later read (and any identity comparison inside the recipe) sees the same draft. A base
    // child an earlier write moved (`shift`, `splice`) is one too — writing through it raw would
    // mutate the base. A value the recipe itself put here is its own, and is returned as is.
    if (value !== state.base[prop]) {
      state.baseValues ??= new Set(Object.values(state.base));
      if (!state.baseValues.has(value)) return value;
    }
    prepareCopy(state);
    const child = createDraft(value as Record<PropertyKey, unknown>, state);
    state.copy![prop] = child;
    return child;
  },
  set(target, prop, value) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    const source = latest(state);
    if (!state.modified && Object.prototype.hasOwnProperty.call(source, prop) && source[prop] === value) {
      return true;
    }
    prepareCopy(state);
    markModified(state);
    state.copy![prop] = value;
    return true;
  },
  deleteProperty(target, prop) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    prepareCopy(state);
    markModified(state);
    delete state.copy![prop];
    return true;
  },
  has(target, prop) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    return prop === DRAFT_STATE || prop in latest(state);
  },
  ownKeys(target) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    return Reflect.ownKeys(latest(state));
  },
  getOwnPropertyDescriptor(target, prop) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    const owner = latest(state);
    const desc = Reflect.getOwnPropertyDescriptor(owner, prop);
    if (!desc) return desc;
    return {
      writable: true,
      // A proxied array's `length` must stay non-configurable, as it is on the proxy's target.
      configurable: !state.isArray || prop !== 'length',
      enumerable: desc.enumerable,
      value: (handler.get as (t: object, p: PropertyKey) => unknown)(target, prop)
    };
  },
  defineProperty() {
    throw new Error('copy-on-write drafts do not support defineProperty');
  },
  getPrototypeOf(target) {
    const state = (target as { s: DraftState }).s ?? (target as unknown as [DraftState])[0];
    return Object.getPrototypeOf(state.base);
  }
};

function createDraft(base: Record<PropertyKey, unknown>, parent: DraftState | null): unknown {
  const isArray = Array.isArray(base);
  const state: DraftState = { base, copy: null, parent, modified: false, isArray, baseValues: null };
  // An array target keeps `Array.isArray(draft)` true; the state rides in slot 0 / field `s`.
  const target = isArray ? [state] : { s: state };
  return new Proxy(target, handler);
}

/**
 * Replaces every draft in `value` with its outcome. A non-draft container may hold drafts (the
 * recipe built a new array out of draft elements, or pushed a new object), so it is walked —
 * but a draft that was never written is its base, and nothing below it is visited.
 */
function finalize(value: unknown, seen: Set<object>): unknown {
  const state = stateOf(value);
  if (state) {
    if (!state.modified) return state.base;
    const copy = state.copy!;
    for (const key of Reflect.ownKeys(copy)) copy[key] = finalize(copy[key], seen);
    if (!state.isArray) records.set(copy, recordOf(state.base));
    return copy;
  }
  if (!isDraftable(value) || seen.has(value)) return value;
  seen.add(value);
  const record = value as Record<PropertyKey, unknown>;
  for (const key of Reflect.ownKeys(record)) {
    const child = record[key];
    if (stateOf(child) || isDraftable(child)) {
      const done = finalize(child, seen);
      if (done !== child) record[key] = done;
    }
  }
  return value;
}

export function produce<T extends object>(base: T, recipe: (draft: T) => void): T {
  const draft = createDraft(base as unknown as Record<PropertyKey, unknown>, null) as T;
  recipe(draft);
  return finalize(draft, new Set()) as T;
}
