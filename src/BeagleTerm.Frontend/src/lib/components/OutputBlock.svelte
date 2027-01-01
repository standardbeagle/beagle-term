<script lang="ts">
  import type { OutputBlock as OutputBlockType, OutputStream } from '$lib/types';
  import { themeStore } from '$lib/theme/theme.svelte';

  interface Props {
    block: OutputBlockType;
  }

  let { block }: Props = $props();

  function getStreamClass(stream: OutputStream): string {
    const classes: Record<OutputStream, string> = {
      stdout: 'stream-stdout',
      stderr: 'stream-stderr',
      warning: 'stream-warning',
      verbose: 'stream-verbose',
      debug: 'stream-debug',
      information: 'stream-info'
    };
    return classes[stream] || 'stream-stdout';
  }

  // The 8 standard + 8 bright ANSI colors, sourced from the active theme so
  // ANSI-colored output stays legible in both light and dark mode.
  const ANSI_COLORS: readonly string[] = $derived.by(() => {
    const t = themeStore.current.tokens;
    return [
      t['ansi-black'], t['ansi-red'], t['ansi-green'], t['ansi-yellow'],
      t['ansi-blue'], t['ansi-magenta'], t['ansi-cyan'], t['ansi-white'],
    ];
  });

  const ANSI_BRIGHT_COLORS: readonly string[] = $derived.by(() => {
    const t = themeStore.current.tokens;
    return [
      t['ansi-bright-black'], t['ansi-bright-red'], t['ansi-bright-green'], t['ansi-bright-yellow'],
      t['ansi-bright-blue'], t['ansi-bright-magenta'], t['ansi-bright-cyan'], t['ansi-bright-white'],
    ];
  });

  function escapeHtml(text: string): string {
    return text
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  function color256(n: number): string | null {
    if (n < 0 || n > 255) return null;
    if (n < 8) return ANSI_COLORS[n];
    if (n < 16) return ANSI_BRIGHT_COLORS[n - 8];
    if (n < 232) {
      const idx = n - 16;
      const r = Math.floor(idx / 36) * 51;
      const g = (Math.floor(idx / 6) % 6) * 51;
      const b = (idx % 6) * 51;
      return `rgb(${r},${g},${b})`;
    }
    const gray = (n - 232) * 10 + 8;
    return `rgb(${gray},${gray},${gray})`;
  }

  interface AnsiStyle {
    fg: string | null;
    bg: string | null;
    bold: boolean;
    dim: boolean;
    italic: boolean;
    underline: boolean;
    strikethrough: boolean;
    inverse: boolean;
  }

  function emptyStyle(): AnsiStyle {
    return { fg: null, bg: null, bold: false, dim: false, italic: false, underline: false, strikethrough: false, inverse: false };
  }

  function styleHasAttributes(s: AnsiStyle): boolean {
    return s.fg !== null || s.bg !== null || s.bold || s.dim || s.italic || s.underline || s.strikethrough || s.inverse;
  }

  function buildStyleAttr(s: AnsiStyle): string {
    const parts: string[] = [];
    const fg = s.inverse ? s.bg : s.fg;
    const bg = s.inverse ? s.fg : s.bg;
    if (fg) parts.push(`color:${fg}`);
    if (bg) parts.push(`background-color:${bg}`);
    if (s.bold) parts.push('font-weight:bold');
    if (s.dim) parts.push('opacity:0.5');
    if (s.italic) parts.push('font-style:italic');
    const decorations: string[] = [];
    if (s.underline) decorations.push('underline');
    if (s.strikethrough) decorations.push('line-through');
    if (decorations.length > 0) parts.push(`text-decoration:${decorations.join(' ')}`);
    return parts.join(';');
  }

  function parseExtendedColor(codes: number[], i: number): { color: string | null; consumed: number } {
    if (i >= codes.length) return { color: null, consumed: 0 };
    const mode = codes[i];
    if (mode === 5 && i + 1 < codes.length) {
      return { color: color256(codes[i + 1]), consumed: 2 };
    }
    if (mode === 2 && i + 2 < codes.length) {
      const r = codes[i + 1], g = codes[i + 2], b = i + 3 < codes.length ? codes[i + 3] : 0;
      // Some terminals send 38;2;r;g;b (5 params total), others 38;2;id;r;g;b (6 params).
      // We handle the common 38;2;r;g;b form: consume 4 values after the 2.
      return { color: `rgb(${r & 255},${g & 255},${b & 255})`, consumed: i + 3 < codes.length ? 4 : 3 };
    }
    return { color: null, consumed: 0 };
  }

  function applySgrCodes(style: AnsiStyle, codes: number[]): void {
    let i = 0;
    while (i < codes.length) {
      const c = codes[i];
      if (c === 0) { Object.assign(style, emptyStyle()); }
      else if (c === 1) { style.bold = true; }
      else if (c === 2) { style.dim = true; }
      else if (c === 3) { style.italic = true; }
      else if (c === 4) { style.underline = true; }
      else if (c === 7) { style.inverse = true; }
      else if (c === 9) { style.strikethrough = true; }
      else if (c === 21 || c === 22) { style.bold = false; style.dim = false; }
      else if (c === 23) { style.italic = false; }
      else if (c === 24) { style.underline = false; }
      else if (c === 27) { style.inverse = false; }
      else if (c === 29) { style.strikethrough = false; }
      else if (c >= 30 && c <= 37) { style.fg = ANSI_COLORS[c - 30]; }
      else if (c === 38) { const ext = parseExtendedColor(codes, i + 1); style.fg = ext.color; i += ext.consumed; }
      else if (c === 39) { style.fg = null; }
      else if (c >= 40 && c <= 47) { style.bg = ANSI_COLORS[c - 40]; }
      else if (c === 48) { const ext = parseExtendedColor(codes, i + 1); style.bg = ext.color; i += ext.consumed; }
      else if (c === 49) { style.bg = null; }
      else if (c >= 90 && c <= 97) { style.fg = ANSI_BRIGHT_COLORS[c - 90]; }
      else if (c >= 100 && c <= 107) { style.bg = ANSI_BRIGHT_COLORS[c - 100]; }
      i++;
    }
  }

  function parseAnsi(text: string): string {
    const sgrPattern = /\x1b\[([0-9;]*)m/g;
    const style = emptyStyle();
    let result = '';
    let spanOpen = false;
    let lastIndex = 0;
    let match: RegExpExecArray | null;

    while ((match = sgrPattern.exec(text)) !== null) {
      const before = text.slice(lastIndex, match.index);
      if (before) result += escapeHtml(before);

      const codes = match[1] === '' ? [0] : match[1].split(';').map(Number);
      applySgrCodes(style, codes);

      if (spanOpen) { result += '</span>'; spanOpen = false; }
      if (styleHasAttributes(style)) {
        result += `<span style="${buildStyleAttr(style)}">`;
        spanOpen = true;
      }

      lastIndex = sgrPattern.lastIndex;
    }

    const tail = text.slice(lastIndex);
    if (tail) result += escapeHtml(tail);
    if (spanOpen) result += '</span>';

    return result;
  }
</script>

<div class="output-block {getStreamClass(block.stream)}">
  <pre>{@html parseAnsi(block.content ?? '')}</pre>
</div>

<style>
  .output-block {
    margin: 0;
    padding: 0;
  }

  pre {
    margin: 0;
    font-family: var(--font-mono);
    font-size: var(--font-size);
    white-space: pre-wrap;
    word-break: break-word;
  }

  .stream-stdout pre {
    color: var(--stdout);
  }

  .stream-stderr pre {
    color: var(--stderr);
  }

  .stream-warning pre {
    color: var(--warning);
  }

  .stream-verbose pre {
    color: var(--verbose);
  }

  .stream-debug pre {
    color: var(--debug);
  }

  .stream-info pre {
    color: var(--info);
  }
</style>
