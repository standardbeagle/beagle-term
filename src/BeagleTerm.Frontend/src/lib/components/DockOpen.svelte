<script lang="ts">
  /**
   * What a dock card is to the keyboard and to a screen reader: one button, with the card's name, that does what a click on
   * the card does. It lies over the whole card and takes no pointer, so the card keeps its own click, drag and hover, and
   * the card's other controls (its menu, its marks) are beside this button. A control inside a button is not announced.
   *
   * It holds the focus for its card: the dock's roving tab stop and its keys (dock-keys.svelte.ts) are here; the card draws the ring.
   * The card has tabindex -1 only so that a press on it lands somewhere: the dock passes that focus on to this button.
   */
  interface Props {
    label: string;
    tabIndex: number;
    describedBy?: string;
    el?: HTMLButtonElement;
  }
  let { label, tabIndex, describedBy, el = $bindable() }: Props = $props();
</script>

<!-- Its click reaches the card, which is the one place that acts on it. -->
<button type="button" class="dock-open" data-testid="dock-open" tabindex={tabIndex} aria-label={label}
  aria-describedby={describedBy} bind:this={el}></button>

<style>
  .dock-open {
    position: absolute;
    inset: 0;
    box-sizing: border-box;
    width: 100%; /* a button may shrink to its text between insets, and this one has none */
    height: 100%;
    margin: 0;
    padding: 0;
    border: 0;
    border-radius: inherit;
    background: none;
    pointer-events: none;
  }

  /* The card draws the focus ring, around itself. */
  .dock-open:focus { outline: none; }

  /* A contrast theme drops the card's ring (a shadow) and outlines this button instead: inside it, as the card clips what is outside. */
  @media (forced-colors: active) {
    .dock-open:focus-visible { outline-offset: -3px !important; }
  }
</style>
