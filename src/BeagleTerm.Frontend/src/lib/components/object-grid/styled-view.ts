/**
 * Result views — grid, Strata-styled HTML, plain text — and the pure pieces behind them: which view a result opens
 * in, the per-type choices as stored, the plain-text table, and the request for a styled render. The render itself
 * is the daemon's (`sm:grid-styled` → StrataHtmlRenderer): it reads the live objects, so it runs where they are.
 */
import { tryRequest } from '$lib/stores/rpc';
import type { ColumnDef, ObjectData } from '$lib/types';
import type { ObjectView } from '$lib/stores/object-preferences.svelte';
import { cellText } from './grid-view';

export const OBJECT_VIEWS: readonly { value: ObjectView; label: string; title: string }[] = [
  { value: 'grid', label: 'Grid', title: 'Sortable, filterable rows' },
  { value: 'styled', label: 'Styled', title: 'Drawn through your object stylesheet' },
  { value: 'text', label: 'Text', title: 'Plain aligned columns' },
];

function isView(v: unknown): v is ObjectView {
  return v === 'grid' || v === 'styled' || v === 'text';
}

/** The stored per-type choices; anything malformed reads as none, never as an error in every result. */
export function parseTypeViews(json: string): Record<string, ObjectView> {
  try {
    const parsed: unknown = JSON.parse(json || '{}');
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return {};
    const out: Record<string, ObjectView> = {};
    for (const [k, v] of Object.entries(parsed as Record<string, unknown>)) if (k && isView(v)) out[k] = v;
    return out;
  } catch {
    return {};
  }
}

export function serializeTypeViews(views: Record<string, ObjectView>): string {
  const sorted = Object.fromEntries(Object.entries(views).sort(([a], [b]) => a.localeCompare(b)));
  return JSON.stringify(sorted);
}

/** The view a result opens in: the user's pick for this result, else its type's, else the default. */
export function initialView(
  objects: readonly ObjectData[], typeViews: Record<string, ObjectView>, fallback: ObjectView, picked?: ObjectView
): ObjectView {
  if (picked) return picked;
  const typeName = objects[0]?.typeName;
  return (typeName && typeViews[typeName]) || fallback;
}

/** The user's pick per result (by view key) for this page's life: a re-render keeps it. */
const picks = new Map<string, ObjectView>();
const MAX_PICKS = 500;

export function pickedView(viewKey: string | undefined): ObjectView | undefined {
  return viewKey ? picks.get(viewKey) : undefined;
}

export function rememberView(viewKey: string | undefined, view: ObjectView): void {
  if (!viewKey) return;
  picks.delete(viewKey);
  picks.set(viewKey, view);
  if (picks.size > MAX_PICKS) picks.delete(picks.keys().next().value as string);
}

/** Aligned plain text of the rows, header first; the same cells the grid shows. */
export function plainTextTable(objects: readonly ObjectData[], columns: readonly ColumnDef[]): string {
  if (columns.length === 0) return objects.map(o => o.displayName).join('\n');
  const header = columns.map(c => c.label || c.name);
  const rows = objects.map(o => columns.map(c => cellText(o, c).replace(/\s+/g, ' ')));
  const widths = header.map((h, i) => Math.min(60, Math.max(h.length, ...rows.map(r => r[i].length))));
  const fit = (s: string, w: number) => (s.length > w ? s.slice(0, w - 1) + '…' : s.padEnd(w));
  const line = (cells: string[]) => cells.map((c, i) => fit(c, widths[i])).join('  ').trimEnd();
  return [line(header), line(widths.map(w => '-'.repeat(w))), ...rows.map(line)].join('\n');
}

export interface StyleDiagnostic {
  line: number;
  column: number;
  length?: number;
  severity: 'error' | 'warning';
  message: string;
  recovery?: string | null;
}

export interface StyledRender {
  html: string;
  rows: number;
  truncated: boolean;
  missing: string[];
  diagnostics: StyleDiagnostic[];
}

export type StyledOutcome = { ok: true; value: StyledRender } | { ok: false; error: string };

/** Asks the session's daemon to draw `rowIds` through `stylesheet`. */
export async function renderStyled(
  sessionManagerId: string | undefined, rowIds: string[], columns: string[], stylesheet: string, signal?: AbortSignal
): Promise<StyledOutcome> {
  if (!sessionManagerId) return { ok: false, error: 'This result has no session to draw it' };
  const outcome = await tryRequest<Partial<StyledRender>>(
    'sm:grid-styled', { sessionManagerId, rowIds, columns, stylesheet }, { signal }
  );
  if (!outcome.ok) return { ok: false, error: outcome.error?.message ?? 'The styled view could not be drawn' };
  const v = outcome.value ?? {};
  return {
    ok: true,
    value: {
      html: typeof v.html === 'string' ? v.html : '',
      rows: typeof v.rows === 'number' ? v.rows : 0,
      truncated: v.truncated === true,
      missing: Array.isArray(v.missing) ? v.missing : [],
      diagnostics: Array.isArray(v.diagnostics) ? v.diagnostics : [],
    },
  };
}

/** Checks a stylesheet without a session (Settings): the same parser the daemon renders with. */
export async function checkStylesheet(stylesheet: string, signal?: AbortSignal): Promise<StyleDiagnostic[] | null> {
  const outcome = await tryRequest<{ diagnostics?: StyleDiagnostic[] }>('objects:style-check', { stylesheet }, { signal });
  if (!outcome.ok) return null;
  return Array.isArray(outcome.value?.diagnostics) ? outcome.value.diagnostics : [];
}

const STYLED_TAGS = new Set(['TABLE', 'THEAD', 'TBODY', 'TR', 'TH', 'TD']);
const STYLED_ATTRS = ['style', 'class', 'hidden'] as const;

/**
 * Defense in depth over HTML the daemon built from typed values. The result is REBUILT, not filtered: only the table
 * elements the daemon writes are copied, with only `style`, `class` and `hidden`, and text as text. Any other element
 * is dropped with everything inside it, so nothing that loads or runs can survive however the input nests it.
 * DOMPurify runs over the result as well (it is lazy, and in the markdown chunk already).
 */
export async function sanitizeStyledHtml(html: string): Promise<string> {
  const doc = new DOMParser().parseFromString(`<!doctype html><body>${html}`, 'text/html');
  const out = document.createElement('div');
  const copy = (from: Node, to: Node) => {
    for (const child of Array.from(from.childNodes)) {
      if (child.nodeType === Node.TEXT_NODE) {
        to.appendChild(document.createTextNode(child.textContent ?? ''));
      } else if (child.nodeType === Node.ELEMENT_NODE && STYLED_TAGS.has((child as Element).tagName.toUpperCase())) {
        const el = document.createElement((child as Element).tagName.toLowerCase());
        for (const name of STYLED_ATTRS) {
          const value = (child as Element).getAttribute(name);
          if (value !== null) el.setAttribute(name, value);
        }
        copy(child, el);
        to.appendChild(el);
      }
    }
  };
  copy(doc.body, out);
  const { default: DOMPurify } = await import('dompurify');
  return DOMPurify.sanitize(out.innerHTML, {
    ALLOWED_TAGS: ['table', 'thead', 'tbody', 'tr', 'th', 'td'],
    ALLOWED_ATTR: ['style', 'class', 'hidden'],
  }) as unknown as string;
}
