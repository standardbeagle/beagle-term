<script lang="ts">
  /** Beside a question or field that can be left empty: the one mark for it, so nothing optional reads as required. */
</script>

<span class="optional" data-testid="optional-mark" title="You can leave this empty">Optional</span>

<style>
  .optional {
    font-size: calc(11 * var(--px, 1px));
    font-weight: 400;
    border: 1px solid var(--border-color);
    border-radius: 8px;
    padding: 0 6px;
    color: var(--fg-muted);
    white-space: nowrap;
  }
</style>
