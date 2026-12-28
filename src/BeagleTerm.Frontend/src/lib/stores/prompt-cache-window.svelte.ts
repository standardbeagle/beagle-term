/** The window's own copy of what each linked host says of its paused agents, and each host's threshold. */
import { SvelteMap } from 'svelte/reactivity';
import { hostLinks } from './host-links.svelte';
import { on } from './messages';
import { createPromptCacheStore, type PromptCacheList } from './prompt-cache.svelte';
import { tryRequest } from './rpc';

export const promptCache = createPromptCacheStore();
/** By host: from how many tokens on it says so. A host whose session server is too old for this is not in it. */
const thresholds = new SvelteMap<string, number>();

on<PromptCacheList>('process:promptCache', promptCache.apply);
hostLinks.onLinked((link) => {
  void tryRequest<PromptCacheList>('process:promptCaches', { sessionManagerId: link.sessionManagerId }).then((r) => {
    if (!r.ok) return;
    promptCache.listed(link.connectionKey, r.value);
    if (typeof r.value.warnTokens === 'number') thresholds.set(link.connectionKey, r.value.warnTokens);
  });
});
hostLinks.onGone((hostKey) => {
  promptCache.forgetHost(hostKey);
  thresholds.delete(hostKey);
});

export const promptCacheThresholds = {
  /** Reactive: each linked host's own. */
  get all(): { hostKey: string; tokens: number }[] {
    return [...thresholds].map(([hostKey, tokens]) => ({ hostKey, tokens }));
  },
  /** Null, or why the host did not take it. */
  async set(hostKey: string, tokens: number): Promise<string | null> {
    const r = await tryRequest<{ warnTokens: number }>('process:setPromptCacheWarning', { sessionManagerId: hostLinks.routeTo(hostKey), tokens });
    if (!r.ok) return r.error.message;
    thresholds.set(hostKey, r.value.warnTokens);
    return null;
  }
};
