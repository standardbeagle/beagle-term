import { describe, expect, it } from 'vitest';
import { readdirSync, readFileSync, statSync } from 'node:fs';
import { join, relative } from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * Settings › Appearance › Interface size reaches every text in the window: a component writes its size in `em`, a
 * `--fs-*` step or `calc(12 * var(--px))` (global.css), never in fixed pixels. 351 sizes were fixed, so with the
 * interface at 20 px the headers, menus and dialogs stayed at 9 to 13 px beside text that had grown.
 *
 * WAITING lists the files that still have some, with how many at most: they had other changes open. Lower a number, or
 * drop its line, as a file is converted; never raise one.
 */
const SRC = fileURLToPath(new URL('../../', import.meta.url));

/** Not core's: it moves to a plugin, and core names nothing in it (CoreFleetBoundaryInvariantTests). */
const MOVING = ['lib', 'components', 'fleet', ''].join('/');

const WAITING: Record<string, number> = {
  'lib/components/surfaces/interview/kinds/StatechartKind.svelte': 1,  // SVG units: text inside a drawing scales with the drawing
  'lib/components/surfaces/interview/kinds/ChartKind.svelte': 1,  // SVG units: text inside a drawing scales with the drawing
  'lib/components/surfaces/SurfaceChart.svelte': 1,  // SVG units: text inside a drawing scales with the drawing
  'App.svelte': 1,
  'lib/components/ConnectionEditor.svelte': 1,
  'lib/components/ConsoleHeader.svelte': 1,
  'lib/components/ConsoleTarget.svelte': 4,
  'lib/components/DockCard.svelte': 11,
  'lib/components/DockHoverCard.svelte': 7,
  'lib/components/DockIcon.svelte': 6,
  'lib/components/DockSidebar.svelte': 9,
  'lib/components/ExecutionBlock.svelte': 6,
  'lib/components/InlinePtyTerminal.svelte': 4,
  'lib/components/LiveShelf.svelte': 1,
  'lib/components/NewDesktopPrompt.svelte': 1,
  'lib/components/PaneControls.svelte': 2,
  'lib/components/PaneCorner.svelte': 3,
  'lib/components/PaneTabs.svelte': 6,
  'lib/components/PanelHost.svelte': 5,
  'lib/components/ProcessPicker.svelte': 5,
  'lib/components/QuestionQueueDialog.svelte': 9,
  'lib/components/Terminal.svelte': 6,
  'lib/components/forms/CommandForm.svelte': 14,
  'lib/components/leader/LeaderCheatSheet.svelte': 9,
  'lib/components/leader/LeaderMenu.svelte': 7,
  'lib/components/leader/LeaderReoptimize.svelte': 4,
  'lib/components/posts/PostCard.svelte': 1,
  'lib/components/project/ProjectDockLines.svelte': 1,
  'lib/components/project/ProjectPanel.svelte': 1,
  'lib/components/rail/BacklogLens.svelte': 3,
  'lib/components/rail/DesktopRow.svelte': 1,
  'lib/components/rail/NodeRow.svelte': 3,  // two of them from the redesigned list rows, open at the same time
  'lib/components/rail/ProjectNotices.svelte': 1,
  'lib/components/rail/ProjectsLens.svelte': 1,
  'lib/components/rail/ReviewsSection.svelte': 3,
  'lib/components/widgets/ModuleMapWidget.svelte': 1,  // SVG units of a map with its own zoom, not interface text
};

function sources(dir: string, out: string[] = []): string[] {
  for (const name of readdirSync(dir)) {
    const p = join(dir, name);
    if (statSync(p).isDirectory()) sources(p, out);
    else if (/\.(svelte|css)$/.test(name)) out.push(p);
  }
  return out;
}

/** The stylesheet of a component, or the whole of a .css file. */
function styles(file: string): string {
  const text = readFileSync(file, 'utf8');
  if (file.endsWith('.css')) return text;
  const at = text.lastIndexOf('<style');
  return at < 0 ? '' : text.slice(at);
}

describe('text sizes', () => {
  it('no component fixes a text size in pixels', () => {
    const added: string[] = [];
    for (const file of [...sources(join(SRC, 'lib')), join(SRC, 'App.svelte'), join(SRC, 'styles/global.css')]) {
      const name = relative(SRC, file).replace(/\\/g, '/');
      if (name.startsWith(MOVING)) continue;
      const count = [...styles(file).matchAll(/(?<!-)font-size:\s*[\d.]+px/g)].length;
      const allowed = WAITING[name] ?? 0;
      if (count > allowed) added.push(`${name}: ${count} fixed text sizes, ${allowed} allowed. Write calc(12 * var(--px)), not 12px`);
    }
    expect(added).toEqual([]);
  });
});
