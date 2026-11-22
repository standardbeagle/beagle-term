/**
 * Runs `fn` inside an effect root and returns its result with the root's disposer. For tests that
 * construct a store whose `$effect`s need an owner: under happy-dom svelte is its client build, and
 * an `$effect` created outside a component or root throws `effect_orphan`.
 */
export function withEffectRoot<T>(fn: () => T): { value: T; dispose: () => void } {
  let value!: T;
  const dispose = $effect.root(() => { value = fn(); });
  return { value, dispose };
}
