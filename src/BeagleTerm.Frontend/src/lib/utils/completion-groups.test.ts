import { describe, it, expect } from 'vitest';
import { groupCompletions, FRECENCY_KIND } from './completion-groups';
import type { CompletionItem } from '$lib/types/message-payloads';

function item(text: string, completionKind?: string, extra: Partial<CompletionItem> = {}): CompletionItem {
  return { completionText: text, listItemText: text, resultType: 'providerContainer', completionKind, ...extra } as CompletionItem;
}

describe('groupCompletions', () => {
  it("puts the smart cd's frecency matches in their own group, first, keeping each row's index", () => {
    const list = [
      item('/w/core/agnt', FRECENCY_KIND),
      item('/w/old/agnt', FRECENCY_KIND),
      item('cd agenda', 'history'),
      item('./agenda')
    ];
    const g = groupCompletions(list);
    expect(g.frecencyGroup?.items.map((c) => [c.item.completionText, c.globalIndex])).toEqual([
      ['/w/core/agnt', 0],
      ['/w/old/agnt', 1]
    ]);
    expect(g.historyGroup?.items.map((c) => c.globalIndex)).toEqual([2]);
    expect(g.nativeItems.map((c) => c.globalIndex)).toEqual([3]);
    expect(g.smartGroup).toBeNull();
  });

  it('has no frecency group when the reply has none', () => {
    const g = groupCompletions([item('Get-Process', undefined, { resultType: 'command' })]);
    expect(g.frecencyGroup).toBeNull();
    expect(g.nativeItems).toHaveLength(1);
  });

  it('keeps grouping pipeline completions under their type and kind', () => {
    const g = groupCompletions([
      item('{ $_.Name -like "*" }', 'pipelineFilter', { sourceTypeName: 'FileInfo' }),
      item('/w/agnt', FRECENCY_KIND)
    ]);
    expect(g.smartGroup).toMatchObject({ typeName: 'FileInfo', kindLabel: 'filters' });
    expect(g.frecencyGroup?.items).toHaveLength(1);
  });
});
