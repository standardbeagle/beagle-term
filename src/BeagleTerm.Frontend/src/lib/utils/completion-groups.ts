import type { CompletionItem } from '$lib/types/message-payloads';

/** One completion and its index in the reply's list (what the keyboard selection counts by). */
export interface IndexedCompletion {
  item: CompletionItem;
  globalIndex: number;
}

/** The completion dropdown's groups, in the order they are drawn. */
export interface CompletionGroups {
  /** The smart cd's frecency matches for a `cd` / `z` argument (SmartCdCompletions), drawn first. */
  frecencyGroup: { items: IndexedCompletion[] } | null;
  smartGroup: { typeName: string; kindLabel: string; items: IndexedCompletion[] } | null;
  historyGroup: { items: IndexedCompletion[] } | null;
  nativeItems: IndexedCompletion[];
}

/** The daemon's `completionKind` for the smart cd's matches. */
export const FRECENCY_KIND = 'frecency';

export function isFrecencyCompletion(item: CompletionItem): boolean {
  return item.completionKind === FRECENCY_KIND;
}

export function isPipelineCompletion(item: CompletionItem): boolean {
  return item.completionKind != null && item.completionKind.startsWith('pipeline');
}

export function isHistoryCompletion(item: CompletionItem): boolean {
  return item.completionKind === 'history';
}

export function completionKindLabel(kind: string | undefined): string {
  switch (kind) {
    case 'pipelineFilter': return 'filters';
    case 'pipelineProperty': return 'properties';
    case 'pipelineSort': return 'sort keys';
    case 'pipelineForEach': return 'transforms';
    case 'history': return 'history';
    default: return 'suggestions';
  }
}

/**
 * Groups a completion reply for drawing: frecency matches first (the daemon ranked them first, and a `cd` to a
 * directory you visit is what Tab after `cd` most often means), then smart pipeline completions, history, native.
 * Each item keeps its index in the reply; the daemon sends the groups in this order, so arrow keys step through the
 * rows as drawn.
 */
export function groupCompletions(list: CompletionItem[]): CompletionGroups {
  const frecency: IndexedCompletion[] = [];
  const smart: IndexedCompletion[] = [];
  const history: IndexedCompletion[] = [];
  const native: IndexedCompletion[] = [];
  let typeName = '';
  let completionKind: string | undefined;

  for (let i = 0; i < list.length; i++) {
    const item = list[i];
    if (isFrecencyCompletion(item)) {
      frecency.push({ item, globalIndex: i });
    } else if (isPipelineCompletion(item)) {
      smart.push({ item, globalIndex: i });
      if (!typeName && item.sourceTypeName) typeName = item.sourceTypeName;
      if (!completionKind && item.completionKind) completionKind = item.completionKind;
    } else if (isHistoryCompletion(item)) {
      history.push({ item, globalIndex: i });
    } else {
      native.push({ item, globalIndex: i });
    }
  }

  return {
    frecencyGroup: frecency.length > 0 ? { items: frecency } : null,
    smartGroup: smart.length > 0 ? { typeName: typeName || 'Pipeline', kindLabel: completionKindLabel(completionKind), items: smart } : null,
    historyGroup: history.length > 0 ? { items: history } : null,
    nativeItems: native
  };
}
