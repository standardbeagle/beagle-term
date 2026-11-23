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
     * first phrase on its line). State words, ages and host tags never set this: they are never cut.
     */
    elide?: boolean;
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
    /** A leading phrase that is markup rather than text — the host tag. Never cut. */
    lead?: Snippet;
  }

  let { phrases, lead }: Props = $props();
</script>

{#if lead || phrases.length > 0}
  <span class="m">
    <span class="sgw">
      {#if lead}<span class="sg keep">{@render lead()}</span>{/if}
      {#each phrases as p, i (p.key)}
        <span
          class="sg {p.tone ?? ''}"
          class:d={i > 0 || !!lead}
          class:elide={p.elide}
          title={p.title}
        >{p.text}</span>
      {/each}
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

  .sg.needs { color: var(--tx-needs); font-weight: 600; }
  .sg.err { color: var(--tx-error); font-weight: 600; }
  .sg.warn { color: var(--tx-warn); font-weight: 600; }
  .sg.ok { color: var(--tx-done); }
</style>
