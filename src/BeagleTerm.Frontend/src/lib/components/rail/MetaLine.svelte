<script lang="ts" module>
  /** One phrase of a meta line. A phrase never breaks inside; it is shown whole or not at all. */
  export interface MetaPhrase {
    /** Stable key within the line. */
    key: string;
    text: string;
    /** A state word's colour (§7.3: 600, in its state text colour). */
    tone?: 'needs' | 'err' | 'warn' | 'ok';
    title?: string;
    /**
     * May end in an ellipsis when it alone is wider than the line (a branch or path that is the
     * first phrase on its line). Ages and host tags never set this, nor state
     * words, except in the narrowest list at the largest text.
     */
    elide?: boolean;
    /**
     * A slot whose text has not arrived yet (a row's place, before the daemon's listing names it): drawn as a
     * fixed-size bar so the line is already there and the text fills it instead of adding a line.
     */
    skeleton?: boolean;
  }
</script>

<script lang="ts">
  /**
   * A row's second line: a row of phrases separated by "·" (spec v11 §7.4, managed wrapping).
   *
   * Each phrase after the first carries its own separator in its 12px left padding, and the row is
   * shifted left by that padding inside an `overflow: hidden` box — so the first phrase on ANY line
   * has its separator clipped, and no line starts or ends with "·". The box is one line tall: a
   * phrase that does not fit wraps onto the hidden second line, which drops it whole, lowest
   * priority (last) first. CSS only; nothing is measured here.
   */
  import type { Snippet } from 'svelte';

  interface Props {
    phrases: MetaPhrase[];
    /** A leading phrase that is markup rather than text. Never cut. */
    lead?: Snippet;
    /**
     * A phrase after the state words that is markup rather than text — a desktop row's machine (Decision 3: `idle ·
     * buildhost2`). Placed after `phrases.slice(0, tailAt)` and before the rest, so the phrases that may be dropped when the
     * line is full (a branch, a path) go first and the machine stays.
     */
    tail?: Snippet;
    /** Where `tail` goes among `phrases`; the end when absent. */
    tailAt?: number;
  }

  let { phrases, lead, tail, tailAt }: Props = $props();
  const cut = $derived(tailAt ?? phrases.length);
</script>

{#if lead || tail || phrases.length > 0}
  <span class="m">
    <span class="sgw">
      {#if lead}<span class="sg keep">{@render lead()}</span>{/if}
      {#each phrases as p, i (p.key)}
        {#if tail && i === cut}<span class="sg keep" class:d={i > 0 || !!lead} data-testid="meta-tail">{@render tail()}</span>{/if}
        {#if p.skeleton}
          <span class="sg skel" class:d={i > 0 || !!lead} aria-hidden="true" data-testid="meta-skeleton"><span class="bar"></span></span>
        {:else}
          <span
            class="sg {p.tone ?? ''}"
            class:d={i > 0 || !!lead}
            class:elide={p.elide}
            title={p.title}
          >{p.text}</span>
        {/if}
      {/each}
      {#if tail && cut >= phrases.length}<span class="sg keep" class:d={phrases.length > 0 || !!lead} data-testid="meta-tail">{@render tail()}</span>{/if}
    </span>
  </span>
{/if}

<style>
  .m {
    display: block;
    min-width: 0;
    max-height: 1.5em;
    overflow: hidden;
    font-size: var(--fs-meta);
    line-height: 1.5;
    color: var(--text-subtle);
  }

  .sgw {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    margin-left: -12px;
    min-width: 0;
  }

  .sg {
    position: relative;
    flex: none;
    padding-left: 12px;
    white-space: nowrap;
    max-width: 100%;
    box-sizing: border-box;
  }

  .sg.elide {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .sg.keep {
    display: inline-flex;
  }

  /* The separator sits in the phrase's own left padding: clipped when the phrase starts a line. */
  .sg.d::before {
    content: '·';
    position: absolute;
    left: 0;
    width: 12px;
    text-align: center;
    color: var(--text-subtle);
  }

  /* A slot still loading: one line's height, a quiet bar where its words will be. */
  .sg.skel {
    display: inline-flex;
    align-items: center;
    height: 1.5em;
  }

  .sg.skel .bar {
    display: block;
    width: 7.5em;
    max-width: 100%;
    height: 0.7em;
    border-radius: 3px;
    background: color-mix(in srgb, var(--text-subtle) 22%, transparent);
    animation: meta-skel-pulse 1.2s ease-in-out infinite alternate;
  }

  @keyframes meta-skel-pulse {
    from { opacity: 0.55; }
    to { opacity: 1; }
  }

  @media (prefers-reduced-motion: reduce) {
    .sg.skel .bar { animation: none; }
  }

  .sg.needs { color: var(--tx-needs); font-weight: 600; }
  .sg.err { color: var(--tx-error); font-weight: 600; }
  .sg.warn { color: var(--tx-warn); font-weight: 600; }
  .sg.ok { color: var(--tx-done); }
</style>
