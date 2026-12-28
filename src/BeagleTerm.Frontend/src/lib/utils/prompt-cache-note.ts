import { formatTokens } from '$lib/stores/agent-stats.svelte';
import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
import { count, time } from './formats.svelte';

/** "45 min", "3 h", "2 days": how long an agent rested, in the largest whole unit. */
export function restedText(ms: number): string {
  const minutes = Math.max(1, Math.floor(ms / 60_000));
  if (minutes < 60) return `${count(minutes)} min`;
  const hours = Math.floor(minutes / 60);
  return hours < 48 ? `${count(hours)} h` : `${count(Math.floor(hours / 24))} days`;
}

/** The line beside an answer. What the agent does not report is left out. */
export function promptCacheText(r: PromptCacheRecord, now: number): string {
  const tokens = r.contextTokens === null ? null : formatTokens(r.contextTokens);
  if (r.state === 'lapsing' && r.warmUntil !== null && tokens !== null)
    return `Answering is cheap until ${time(r.warmUntil)}. After that it re-reads about ${tokens} tokens.`;
  const rested = `Paused ${restedText(now - r.repliedAt)}`;
  return tokens === null ? `${rested}, its cache has probably lapsed.` : `${rested}. Answering re-reads about ${tokens} tokens.`;
}
