import { describe, it, expect } from 'vitest';
import {
  splitProviderModel,
  scoreChoice,
  filterChoices,
  groupByProvider,
  isTwoStageSetting,
  isSameChoice
} from './provider-model';

/** A realistic opencode-shaped list: several providers, similar model names across them. */
const CHOICES = [
  { value: 'zai-coding-plan/glm-4.7', name: 'Z.AI Coding Plan/GLM-4.7' },
  { value: 'zai-coding-plan/glm-5-turbo', name: 'Z.AI/GLM-5-Turbo' },
  { value: 'kimi-for-coding/k3', name: 'Kimi/K3' },
  { value: 'anthropic/claude-opus-5', name: 'Claude Opus 5' },
  { value: 'anthropic/claude-sonnet-5', name: 'Claude Sonnet 5' },
  { value: 'openai/gpt-4.1', name: 'GPT-4.1' }
];

describe('provider/model matching', () => {
  it('splits at the first slash only', () => {
    // A model id may itself contain slashes; a provider may not.
    expect(splitProviderModel('openrouter/meta/llama-3')).toEqual({
      provider: 'openrouter',
      model: 'meta/llama-3'
    });
    expect(splitProviderModel('bare-model')).toEqual({ provider: '', model: 'bare-model' });
  });

  it('ranks the model half above the provider half', () => {
    // The model is what a user types. A prefix search over the whole string would rank it last,
    // behind every provider name — which is what made the flat list unusable.
    const ranked = filterChoices(CHOICES, 'claude');
    expect(ranked[0].value).toBe('anthropic/claude-opus-5');
  });

  it('finds a model through punctuation the user does not type', () => {
    const ranked = filterChoices(CHOICES, 'glm47');
    expect(ranked[0].value).toBe('zai-coding-plan/glm-4.7');
  });

  it('scopes to a provider when the query contains a slash', () => {
    const ranked = filterChoices(CHOICES, 'anthropic/');
    expect(ranked.map((c) => c.value)).toEqual([
      'anthropic/claude-opus-5',
      'anthropic/claude-sonnet-5'
    ]);
  });

  it('narrows within a provider after the slash', () => {
    const ranked = filterChoices(CHOICES, 'anthropic/son');
    expect(ranked.map((c) => c.value)).toEqual(['anthropic/claude-sonnet-5']);
  });

  it('matches on a partial provider before the slash', () => {
    // Typing the whole provider name is exactly the tedium being avoided.
    const ranked = filterChoices(CHOICES, 'zai/turbo');
    expect(ranked.map((c) => c.value)).toEqual(['zai-coding-plan/glm-5-turbo']);
  });

  it('still matches the human-readable name', () => {
    const ranked = filterChoices(CHOICES, 'gpt');
    expect(ranked[0].value).toBe('openai/gpt-4.1');
  });

  it('returns nothing for a query that matches nothing', () => {
    expect(filterChoices(CHOICES, 'zzzznope')).toEqual([]);
    expect(scoreChoice(CHOICES[0], 'zzzznope')).toBeNull();
  });

  it('returns everything for an empty query', () => {
    expect(filterChoices(CHOICES, '')).toHaveLength(CHOICES.length);
  });

  it('groups consecutive providers under one heading', () => {
    const groups = groupByProvider(filterChoices(CHOICES, 'claude'));
    expect(groups).toHaveLength(1);
    expect(groups[0].provider).toBe('anthropic');
    expect(groups[0].items).toHaveLength(2);
  });

  describe('when to use the combobox at all', () => {
    it('uses it for slash-shaped values even when there are few', () => {
      expect(isTwoStageSetting([{ value: 'anthropic/claude-opus-5' }])).toBe(true);
    });

    it('uses it for a long flat list', () => {
      expect(isTwoStageSetting(Array.from({ length: 9 }, (_, i) => ({ value: 'm' + i })))).toBe(true);
    });

    it('leaves a small flat setting as a plain select', () => {
      // opencode's `effort` is low/medium/high — a combobox there would be friction, not help.
      expect(isTwoStageSetting([{ value: 'low' }, { value: 'medium' }, { value: 'high' }])).toBe(false);
    });

    it('treats an absent option list as not two-stage', () => {
      expect(isTwoStageSetting(undefined)).toBe(false);
    });
  });
});

/**
 * The picker renders these groups in a KEYED each block, so anything that can make two groups
 * look alike is a crash, not a cosmetic problem: duplicate keys corrupt Svelte's effect linked
 * list and surface as "Cannot read properties of undefined (reading 'prev')" — which is exactly
 * what typing in the ACP model filter used to do.
 */
describe('group identity under filtering', () => {
  it('puts one provider in several runs once ranking interleaves them', () => {
    // This is the shape that broke it: two providers tie at rank 0, and the first provider also
    // has a rank-1 match, so it appears again after the other provider.
    const choices = [
      { value: 'anthropic/gpt-a' },  // model starts with 'g' -> rank 0
      { value: 'openai/gpt-b' },     // model starts with 'g' -> rank 0
      { value: 'anthropic/xg' },     // model merely contains 'g' -> rank 1
    ];

    const groups = groupByProvider(filterChoices(choices, 'g'));

    expect(groups.map((g) => g.provider)).toEqual(['anthropic', 'openai', 'anthropic']);
    // Provider alone is therefore NOT a unique key — the each block must include the position.
    expect(new Set(groups.map((g) => g.provider)).size).toBeLessThan(groups.length);
  });

  it('keeps rank order rather than merging a provider back together', () => {
    // Merging the trailing run into the first heading would drag a worse match above a better
    // one from another provider, which is the opposite of what the ranking is for.
    const choices = [
      { value: 'anthropic/gpt-a' },
      { value: 'openai/gpt-b' },
      { value: 'anthropic/xg' },
    ];
    expect(filterChoices(choices, 'g').map((c) => c.value))
      .toEqual(['anthropic/gpt-a', 'openai/gpt-b', 'anthropic/xg']);
  });

  it('drops duplicate values, keeping the better-ranked copy', () => {
    // An agent advertising the same model twice would give the inner keyed each duplicate keys
    // and crash it the same way.
    const choices = [
      { value: 'anthropic/claude', name: 'first' },
      { value: 'anthropic/claude', name: 'second' },
    ];
    const filtered = filterChoices(choices, 'claude');
    expect(filtered).toHaveLength(1);
    expect(filtered[0].name).toBe('first');
  });
});

/**
 * Typing a provider's own name must surface that provider, not bury it under another provider
 * whose MODEL names happen to contain the same letters.
 */
describe('provider-name queries', () => {
  const mixed = [
    { value: 'openrouter/anthropic-claude' },
    { value: 'openrouter/openai-gpt-5' },
    { value: 'OpenAI/gpt-5' },
    { value: 'OpenAI/gpt-5-codex' },
    { value: 'anthropic/claude-opus' },
  ];

  it('matches both halves but ranks the named provider first', () => {
    // Reported: "I entered openai and openrouter matched but the OpenAI/ entries were down at
    // the bottom." Ranking the model half ahead of the provider half did that.
    const order = filterChoices(mixed, 'openai').map((c) => c.value);
    expect(order.slice(0, 2)).toEqual(['OpenAI/gpt-5', 'OpenAI/gpt-5-codex']);
    expect(order).toContain('openrouter/openai-gpt-5');
  });

  it('ranks starts-with above contains', () => {
    const choices = [
      { value: 'a/xx-gpt' },   // model contains
      { value: 'b/gpt-xx' },   // model starts with
    ];
    expect(filterChoices(choices, 'gpt').map((c) => c.value)).toEqual(['b/gpt-xx', 'a/xx-gpt']);
  });

  it('keeps the loose subsequence match, but last', () => {
    // "openai" IS a subsequence of "openrouter/anthropic-claude"; it must not outrank a real
    // match, and it must not be dropped either — the same fallback is what finds glm-4.7.
    const order = filterChoices(mixed, 'openai').map((c) => c.value);
    expect(order[order.length - 1]).toBe('openrouter/anthropic-claude');
  });

  it('is case-insensitive in both directions', () => {
    for (const q of ['openai', 'OPENAI', 'OpenAI']) {
      expect(filterChoices(mixed, q)[0].value).toBe('OpenAI/gpt-5');
    }
  });
});

describe('isSameChoice', () => {
  it('treats a case difference as the same model', () => {
    // The agent's reported current value and its own advertised list disagree about case, and
    // an exact compare then loses the tick, the highlight, and re-sends the value on select.
    expect(isSameChoice('OpenAI/GPT-5', 'openai/gpt-5')).toBe(true);
  });

  it('is false for genuinely different ids and for missing ones', () => {
    expect(isSameChoice('openai/gpt-5', 'openai/gpt-4')).toBe(false);
    expect(isSameChoice(null, 'openai/gpt-5')).toBe(false);
    expect(isSameChoice('openai/gpt-5', undefined)).toBe(false);
  });
});

describe('deduping', () => {
  it('folds case, so one model cannot appear twice', () => {
    const dupes = [{ value: 'OpenAI/gpt-5' }, { value: 'openai/GPT-5' }];
    expect(filterChoices(dupes, 'gpt')).toHaveLength(1);
  });
});
