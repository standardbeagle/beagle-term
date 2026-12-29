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
    // A bare prompt sign is the console's alone (ConsoleIcon): a shell is a boxed one.
    shell: { box: 12, shapes: [{ r: [1.5, 2, 9, 8, 1.5] }, { p: 'M3.5 4.5 5 6 3.5 7.5M6.25 7.75h2' }] },
    tty: { box: 12, shapes: [{ r: [1.5, 2, 9, 8, 1.5] }, { p: 'M3.75 4.75 5.25 6l-1.5 1.25' }] },
    agent: { box: 12, shapes: [{ p: 'M6 1.5 7.2 4.8 10.5 6 7.2 7.2 6 10.5 4.8 7.2 1.5 6l3.3-1.2z' }] },
    ssh: { box: 12, shapes: [{ r: [2, 2, 8, 3.25, 1] }, { r: [2, 6.75, 8, 3.25, 1] }] },
    wsl: { box: 12, shapes: [{ p: 'M6 1.5 10 3.75v4.5L6 10.5 2 8.25v-4.5zM2 3.75 6 6l4-2.25M6 6v4.5' }] },
    local: { box: 12, shapes: [{ r: [1.5, 2, 9, 6.5, 1] }, { p: 'M4.5 10.5h3' }] },
    chev: { box: 12, shapes: [{ p: 'M4.5 3 7.5 6l-3 3' }] },
    key: { box: 12, shapes: [{ c: [4, 6, 2.25] }, { p: 'M6.25 6h4.25M8.75 6v1.75M10.5 6v1.25' }] },
    server: { box: 12, shapes: [{ r: [2, 2, 8, 3.25, 1] }, { r: [2, 6.75, 8, 3.25, 1] }, { p: 'M3.75 3.6h.01M3.75 8.4h.01', w: 1.6 }] },
    task: { box: 12, shapes: [{ r: [2, 2, 8, 8, 1.5] }, { p: 'M4.25 6.1 5.5 7.35l2.4-2.6' }] },
    plus: { box: 12, shapes: [{ p: 'M6 2.5v7M2.5 6h7' }] },
    pencil: { box: 12, shapes: [{ p: 'M7.75 2.75 9.25 4.25 4.5 9H3V7.5z' }] },
    x: { box: 12, shapes: [{ p: 'm3.25 3.25 5.5 5.5M8.75 3.25l-5.5 5.5' }] },
    more: { box: 12, shapes: [{ p: 'M2.75 6h.01M6 6h.01M9.25 6h.01', w: 1.9 }] },
    clock: { box: 12, shapes: [{ c: [6, 6, 4.5] }, { p: 'M6 3.5V6l1.75 1.25' }] },
    retry: { box: 12, shapes: [{ p: 'M10 6a4 4 0 1 1-1.3-2.95M10 2.25V5H7.25' }] },
    search: { box: 12, shapes: [{ c: [5.25, 5.25, 3.25] }, { p: 'M7.75 7.75 10 10' }] },
    check: { box: 12, shapes: [{ p: 'M2.75 6.25 5 8.5l4.25-5' }] },
    open: { box: 12, shapes: [{ p: 'M4.5 3h4.5v4.5M9 3 3.5 8.5' }] },
    build: { box: 12, shapes: [{ p: 'M2.25 9.75 6.5 5.5M5 2.5h3.5l1.25 1.5L8.25 5.5 6 3.75z' }] },
    test: { box: 12, shapes: [{ p: 'M4.5 1.75h3M5 1.75v3L2.4 9.4a.75.75 0 0 0 .65 1.1h5.9a.75.75 0 0 0 .65-1.1L7 4.75v-3M3.6 7.5h4.8' }] },
    lint: { box: 12, shapes: [{ p: 'M2.5 3.25h7M2.5 6h5M2.5 8.75h3' }] },
    ci: { box: 12, shapes: [{ p: 'M9.5 4.75A3.75 3.75 0 0 0 2.6 4.5M2.5 2.25V4.75H5M2.5 7.25a3.75 3.75 0 0 0 6.9.25M9.5 9.75V7.25H7' }] },
    folder: { box: 12, shapes: [{ p: 'M1.75 3.25h3l1 1.25h4.5v5H1.75z' }] },
    pin: { box: 12, shapes: [{ p: 'M4.5 1.75h3M5 1.75v3.5L3.25 7h5.5L7 5.25v-3.5M6 7v3.25' }] },
    branch: { box: 12, shapes: [{ c: [3.5, 2.75, 1.25] }, { c: [3.5, 9.25, 1.25] }, { c: [8.5, 4.25, 1.25] }, { p: 'M3.5 4v4M8.5 5.5c0 2-5 1.5-5 2.5' }] },
    up: { box: 12, shapes: [{ p: 'M6 9.5v-7M3.25 5.25 6 2.5l2.75 2.75' }] },
    down: { box: 12, shapes: [{ p: 'M6 2.5v7M3.25 6.75 6 9.5l2.75-2.75' }] },
    pause: { box: 12, shapes: [{ p: 'M4.25 3v6M7.75 3v6' }] },
    play: { box: 12, shapes: [{ p: 'M4 2.75v6.5L9.25 6z' }] },
    inbox: { box: 16, shapes: [{ p: 'M2.5 9 4.25 3.5h7.5L13.5 9v3.5h-11zM2.5 9h3.25l.75 1.5h3l.75-1.5h3.25' }] },
    projects: { box: 16, shapes: [{ p: 'M2.5 4h4l1.25 1.5h5.75v7h-11z' }, { p: 'M5.5 8.5h5' }] },
    fleet: { box: 16, shapes: [{ r: [2, 2.5, 12, 4, 1] }, { r: [2, 9.5, 12, 4, 1] }, { p: 'M4.5 4.5h.01M4.5 11.5h.01' }] },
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
