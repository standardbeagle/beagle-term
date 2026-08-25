/**
 * Matching and grouping for two-stage `provider/model` identifiers.
 *
 * Extracted from the picker so the ranking is testable on its own: whether "glm47" finds
 * "glm-4.7" is a property of this function, and it is the property that decides whether the
 * control feels usable against a real provider list.
 */

export interface ProviderModelChoice {
  value: string;
  name?: string | null;
}

/** Splits at the FIRST slash: a model id may contain further slashes, a provider may not. */
export function splitProviderModel(value: string): { provider: string; model: string } {
  const i = value.indexOf('/');
  return i < 0 ? { provider: '', model: value } : { provider: value.slice(0, i), model: value.slice(i + 1) };
}

/** Every needle character appears in haystack, in order. */
export function subsequence(haystack: string, needle: string): boolean {
  if (!needle) return true;
  let i = 0;
  for (const ch of haystack) {
    if (ch === needle[i]) i++;
    if (i === needle.length) return true;
  }
  return false;
}

/**
 * Lower is better; null means no match.
 *
 * A query containing "/" scopes to a provider the way a path does. Otherwise the MODEL half is
 * ranked ahead of the provider half, because the model is what a user remembers and types — a
 * plain prefix search over the whole string would rank it last, behind every provider name.
 */
export function scoreChoice(choice: ProviderModelChoice, rawQuery: string): number | null {
  const q = rawQuery.trim().toLowerCase();
  if (!q) return 0;

  const value = choice.value.toLowerCase();
  const display = (choice.name ?? '').toLowerCase();
  const { provider, model } = splitProviderModel(value);

  const slash = q.indexOf('/');
  if (slash > 0) {
    const qProvider = q.slice(0, slash);
    const qModel = q.slice(slash + 1);
    if (!provider.includes(qProvider)) return null;
    return subsequence(model, qModel) ? (model.startsWith(qModel) ? 0 : 1) : null;
  }

  if (model.startsWith(q)) return 0;
  if (model.includes(q)) return 1;
  if (provider.includes(q)) return 2;
  if (display.includes(q)) return 3;
  return subsequence(value.replace(/[^a-z0-9]/g, ''), q.replace(/[^a-z0-9]/g, '')) ? 4 : null;
}

/**
 * Ranked matches, best first, stable within a rank.
 *
 * Deduplicated by value: an agent that advertises the same model twice is describing one
 * choice, and rendering it twice would give the picker's keyed list duplicate keys — the same
 * fault that made the group headings crash. The first occurrence wins, so the better-ranked
 * copy is the one kept.
 */
export function filterChoices<T extends ProviderModelChoice>(choices: T[], query: string): T[] {
  const seen = new Set<string>();
  return choices
    .map((choice) => ({ choice, rank: scoreChoice(choice, query) }))
    .filter((r): r is { choice: T; rank: number } => r.rank !== null)
    .sort((a, b) => a.rank - b.rank)
    .map((r) => r.choice)
    .filter((choice) => !seen.has(choice.value) && seen.add(choice.value));
}

/**
 * Consecutive runs of the same provider, for headings.
 *
 * Runs, NOT a grouping: the input is rank-ordered, and merging a provider's later matches into
 * its first heading would drag worse matches above better ones from another provider. The cost
 * is that one provider can legitimately appear more than once, so anything keying off these
 * groups must include the position — see the each block in ProviderModelSelect.
 */
export function groupByProvider<T extends ProviderModelChoice>(choices: T[]): { provider: string; items: T[] }[] {
  const out: { provider: string; items: T[] }[] = [];
  for (const choice of choices) {
    const { provider } = splitProviderModel(choice.value);
    const last = out[out.length - 1];
    if (last && last.provider === provider) last.items.push(choice);
    else out.push({ provider, items: [choice] });
  }
  return out;
}

/**
 * True when a setting's values warrant the combobox rather than a select: a `provider/model`
 * shape, or simply too many to scan. Both are properties of the DATA — an agent may call the
 * setting anything, so keying off the name would miss every agent that names it differently.
 */
export function isTwoStageSetting(choices: ProviderModelChoice[] | undefined | null): boolean {
  const values = choices ?? [];
  return values.length > 8 || values.some((c) => c.value.includes('/'));
}
