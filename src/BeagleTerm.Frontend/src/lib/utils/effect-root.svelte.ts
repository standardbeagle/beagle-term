/**
 * Runs `fn` inside an effect root and returns its result with the root's disposer. For a store of the whole window that is
 * made on first use: what it derives belongs to whoever runs then, and Svelte stops updating it once that component is gone
 * (`derived_inert`). In a root of its own it lives as long as the page. Also for tests that
 * construct a store whose `$effect`s need an owner: under happy-dom svelte is its client build, and
 * an `$effect` created outside a component or root throws `effect_orphan`.
 */
export function withEffectRoot<T>(fn: () => T): { value: T; dispose: () => void } {
  let value!: T;
  let ran = false;
  const dispose = $effect.root(() => { value = fn(); ran = true; });
  // Svelte's server build (the unit tests without a DOM) leaves roots out: nothing there is ever stopped either.
  if (!ran) value = fn();
  return { value, dispose };
}
