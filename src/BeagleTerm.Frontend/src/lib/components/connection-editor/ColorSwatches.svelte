<script lang="ts">
  let { color, onPick }: { color: string; onPick: (color: string) => void } = $props();

  const colorSwatches = [
    '#569cd6', '#4ec9b0', '#ce9178', '#dcdcaa',
    '#c586c0', '#d16969', '#6a9955', '#b5cea8',
    '#9cdcfe', '#d7ba7d', '#f44747', '#608b4e'
  ];
</script>

<div class="color-swatches">
  <button
    type="button"
    class="swatch none"
    class:selected={!color}
    onclick={() => { onPick(''); }}
    aria-label="No color"
  ></button>
  {#each colorSwatches as swatch}
    <button
      type="button"
      class="swatch"
      class:selected={color === swatch}
      style:background-color={swatch}
      onclick={() => { onPick(swatch); }}
      aria-label="Color {swatch}"
    ></button>
  {/each}
</div>

<style>
  .color-swatches {
    display: flex;
    gap: 4px;
    flex-wrap: wrap;
  }

  .swatch {
    width: 20px;
    height: 20px;
    border-radius: 3px;
    border: 2px solid transparent;
    cursor: pointer;
    padding: 0;
  }

  .swatch.none {
    background: var(--surface-base);
    border-color: var(--border);
    position: relative;
  }

  .swatch.none::after {
    content: '';
    position: absolute;
    inset: 2px;
    background: linear-gradient(135deg, transparent 45%, var(--text-muted) 45%, var(--text-muted) 55%, transparent 55%);
  }

  .swatch.selected {
    border-color: var(--text-primary);
  }

  .swatch:hover {
    border-color: var(--text-primary);
  }
</style>
