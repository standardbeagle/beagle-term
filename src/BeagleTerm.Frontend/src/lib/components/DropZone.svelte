<script lang="ts">
  interface Props {
    label: string;
  }

  let { label }: Props = $props();
</script>

<div class="drop-zone-overlay">
  <div class="drop-zone-content">
    <div class="drop-zone-icon">&#8681;</div>
    <div class="drop-zone-label">{label}</div>
  </div>
</div>

<style>
  .drop-zone-overlay {
    position: absolute;
    inset: 0;
    z-index: 100;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: color-mix(in srgb, var(--bg-primary) 85%, var(--accent-blue));
    border: 2px dashed var(--accent-blue);
    border-radius: 4px;
    pointer-events: none;
  }

  .drop-zone-content {
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: var(--spacing-sm);
  }

  .drop-zone-icon {
    font-size: 2.5rem;
    color: var(--accent-blue);
    line-height: 1;
  }

  .drop-zone-label {
    color: var(--fg-primary);
    font-size: 1rem;
    text-align: center;
    max-width: 300px;
  }
</style>
