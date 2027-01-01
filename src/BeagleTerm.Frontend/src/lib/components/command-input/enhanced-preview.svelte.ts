/** What the typed line would open, asked of its host while it is typed (docs/features/enhanced-commands.md). */
import { flushSync } from 'svelte';
import { consoleStore } from '$lib/stores/console.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { fetchEnhancedPreview, type EnhancedPreview } from '$lib/stores/enhanced-commands';
import { settingsStore } from '$lib/stores/settings.svelte';
import { parseOneShot } from '$lib/utils/console-target';
import { HELP_DEBOUNCE_MS } from './help.svelte';
import type { PromptTarget } from './prompt-target.svelte';
import type { Entry } from './entry.svelte';

export function createEnhancedPreviews(prompt: PromptTarget, entry: Entry) {
  /** The line as its host will read it: an `@machine` in front names the host and is not part of the command. */
  function enhanceQuestion(line: string) {
    const token = prompt.isCli ? parseOneShot(line) : null;
    return {
      sessionManagerId: prompt.promptSmId,
      command: token?.kind === 'token' && prompt.oneShot ? token.rest : line,
      bashMode: consoleStore.shellOf(prompt.cli) === 'ps-bash'
    };
  }

  /** What the typed line would open, for the hint in the bar: only ever shown beside the line it was asked for. */
  let previewed = $state<{ line: string; match: EnhancedPreview | null } | null>(null);
  $effect(() => {
    const line = desktopStore.inputBuffer;
    // The rules it is judged by: an edit in Settings asks again.
    void settingsStore.enhancedCommands;
    previewed = null;
    if (!entry.inputFocused || !line.trim() || !desktopStore.isSessionReady) return;
    const ask = enhanceQuestion(line);
    const request = new AbortController();
    const timer = setTimeout(async () => {
      const match = await fetchEnhancedPreview(ask.sessionManagerId, ask.command, ask.bashMode, { signal: request.signal });
      if (!request.signal.aborted) flushSync(() => { previewed = { line, match }; });
    }, HELP_DEBOUNCE_MS);
    return () => { clearTimeout(timer); request.abort(); };
  });
  const enhancedHint = $derived.by(() => {
    const match = previewed?.line === desktopStore.inputBuffer ? previewed.match : null;
    if (!match || match.unavailable) return null;
    const does = (choice: 'enhanced' | 'standard') => (choice === 'enhanced' ? match.title : 'standard');
    return { enter: does(match.enter), other: match.other === match.enter ? null : does(match.other) };
  });

  return {
    get previewed() { return previewed; },
    get enhancedHint() { return enhancedHint; },
    enhanceQuestion
  };
}

export type EnhancedPreviews = ReturnType<typeof createEnhancedPreviews>;
