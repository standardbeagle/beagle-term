<script lang="ts" module>
  /**
   * The rail's line icons (spec v11 §7, `mockup.html`'s symbol set), drawn inline so they take
   * `currentColor` from wherever they sit. 12-unit glyphs for rows, 16-unit for the header and
   * footer. Shapes, not markup strings: nothing here is ever `{@html}`.
   */
  type Shape =
    | { p: string; w?: number }
    | { r: [x: number, y: number, w: number, h: number, rx: number] }
    | { c: [cx: number, cy: number, r: number] };

  interface Glyph {
    box: 12 | 16;
    shapes: Shape[];
  }

  export const RAIL_ICONS = {
    shell: { box: 12, shapes: [{ p: 'M2.5 3.5 5.5 6l-3 2.5M6.75 9h3' }] },
    tty: { box: 12, shapes: [{ r: [1.5, 2, 9, 8, 1.5] }, { p: 'M3.75 4.75 5.25 6l-1.5 1.25' }] },
    agent: { box: 12, shapes: [{ p: 'M6 1.5 7.2 4.8 10.5 6 7.2 7.2 6 10.5 4.8 7.2 1.5 6l3.3-1.2z' }] },
    ssh: { box: 12, shapes: [{ r: [2, 2, 8, 3.25, 1] }, { r: [2, 6.75, 8, 3.25, 1] }] },
    wsl: { box: 12, shapes: [{ p: 'M6 1.5 10 3.75v4.5L6 10.5 2 8.25v-4.5zM2 3.75 6 6l4-2.25M6 6v4.5' }] },
    local: { box: 12, shapes: [{ r: [1.5, 2, 9, 6.5, 1] }, { p: 'M4.5 10.5h3' }] },
    chev: { box: 12, shapes: [{ p: 'M4.5 3 7.5 6l-3 3' }] },
    task: { box: 12, shapes: [{ r: [2, 2, 8, 8, 1.5] }, { p: 'M4.25 6.1 5.5 7.35l2.4-2.6' }] },
    plus: { box: 12, shapes: [{ p: 'M6 2.5v7M2.5 6h7' }] },
    x: { box: 12, shapes: [{ p: 'm3.25 3.25 5.5 5.5M8.75 3.25l-5.5 5.5' }] },
    more: { box: 12, shapes: [{ p: 'M2.75 6h.01M6 6h.01M9.25 6h.01', w: 1.9 }] },
    clock: { box: 12, shapes: [{ c: [6, 6, 4.5] }, { p: 'M6 3.5V6l1.75 1.25' }] },
    retry: { box: 12, shapes: [{ p: 'M10 6a4 4 0 1 1-1.3-2.95M10 2.25V5H7.25' }] },
    search: { box: 12, shapes: [{ c: [5.25, 5.25, 3.25] }, { p: 'M7.75 7.75 10 10' }] },
    sessions: { box: 16, shapes: [{ r: [2, 3, 12, 10, 1.5] }, { p: 'M4.75 6.5 6.75 8l-2 1.5M8.25 10h3' }] },
    collapse: { box: 16, shapes: [{ r: [2.5, 3, 11, 10, 1.5] }, { p: 'M6 3v10M11 6.5 9.5 8 11 9.5' }] },
    expand: { box: 16, shapes: [{ r: [2.5, 3, 11, 10, 1.5] }, { p: 'M6 3v10M9.5 6.5 11 8 9.5 9.5' }] }
  } satisfies Record<string, Glyph>;

  export type RailIconName = keyof typeof RAIL_ICONS;
</script>

<script lang="ts">
  interface Props {
    name: RailIconName;
    /** Rendered size in px; defaults to the glyph's own grid (12 for rows, 16 for chrome). */
    size?: number;
    class?: string;
  }

  let { name, size, class: className = '' }: Props = $props();

  const glyph = $derived(RAIL_ICONS[name] as Glyph);
  const px = $derived(size ?? glyph.box);
</script>

<svg
  class="rail-icon {className}"
  width={px}
  height={px}
  viewBox="0 0 {glyph.box} {glyph.box}"
  aria-hidden="true"
  focusable="false"
  stroke-width={glyph.box === 16 ? 1.4 : 1.25}
>
  {#each glyph.shapes as s, i (i)}
    {#if 'p' in s}
      <path d={s.p} stroke-width={s.w} />
    {:else if 'r' in s}
      <rect x={s.r[0]} y={s.r[1]} width={s.r[2]} height={s.r[3]} rx={s.r[4]} />
    {:else}
      <circle cx={s.c[0]} cy={s.c[1]} r={s.c[2]} />
    {/if}
  {/each}
</svg>

<style>
  .rail-icon {
    flex: none;
    fill: none;
    stroke: currentColor;
    stroke-linecap: round;
    stroke-linejoin: round;
  }
</style>
