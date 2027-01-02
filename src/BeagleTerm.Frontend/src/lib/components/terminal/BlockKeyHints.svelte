<!-- Floating key hints while the history cursor is active; it vanishes when focus leaves. -->
<div class="block-hints" aria-hidden="true">
  <span><kbd>↑</kbd><kbd>↓</kbd> move</span>
  <span><kbd>Enter</kbd> fold</span>
  <span><kbd>n</kbd><kbd>p</kbd> running</span>
  <span><kbd>x</kbd> stop</span>
  <span><kbd>d</kbd> dock</span>
  <span><kbd>Esc</kbd> input</span>
  <span><kbd>?</kbd> help</span>
</div>

<style>
  .block-hints {
    position: absolute;
    left: var(--spacing-md);
    right: var(--spacing-md);
    bottom: 56px;
    z-index: 4;
    display: flex;
    flex-wrap: wrap;
    gap: 4px 14px;
    padding: 4px 10px;
    border: 1px solid var(--border-color);
    border-radius: 6px;
    background: color-mix(in srgb, var(--bg-tertiary) 94%, transparent);
    color: var(--fg-muted);
    font-family: var(--font-mono);
    font-size: 0.75em;
    pointer-events: none;
  }

  .block-hints kbd {
    padding: 0 5px;
    margin-right: 2px;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    background: var(--bg-secondary);
    color: var(--fg-secondary);
  }
</style>
