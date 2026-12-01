/**
 * The interview's question kinds, one component each. A new kind plugs in with two entries:
 * its component here and its `KindLogic` in `interview-model.ts` (how a draft starts, when it is
 * answered, what the recommendation sets, what goes on the wire). `interview-model.test.ts` fails
 * when the two tables disagree, and a question of a kind in neither falls back to the page
 * (`renderableNatively`), so beaglectl may add a kind before the window learns it.
 *
 * Every component takes the same three props and edits `draft` in place; the question card around it
 * owns the shared chrome (title, why, note, "You decide", "Use the recommendation", time spent).
 */
import type { Component } from 'svelte';
import type { Draft, InterviewQuestion } from '../interview-model';
import ChoiceKind from './ChoiceKind.svelte';
import TextKind from './TextKind.svelte';
import ScaleKind from './ScaleKind.svelte';
import RankKind from './RankKind.svelte';
import PickOrderKind from './PickOrderKind.svelte';
import BucketsKind from './BucketsKind.svelte';
import StatechartKind from './StatechartKind.svelte';
import TreeKind from './TreeKind.svelte';
import ChartKind from './ChartKind.svelte';
import SketchKind from './SketchKind.svelte';

export interface KindProps {
  question: InterviewQuestion;
  draft: Draft;
  locked: boolean;
}

export const KIND_COMPONENTS: Record<string, Component<KindProps>> = {
  choice: ChoiceKind,
  multi: ChoiceKind,
  confirm: ChoiceKind,
  text: TextKind,
  scale: ScaleKind,
  rank: RankKind,
  pickorder: PickOrderKind,
  buckets: BucketsKind,
  statechart: StatechartKind,
  tree: TreeKind,
  chart: ChartKind,
  sketch: SketchKind
};
