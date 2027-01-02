import { tick } from 'svelte';
import { type Plan, stepOf, type Edit } from './history-edit';
import { moveInto, pieceKey, splitOff, type ChangedFile } from './history-split';
import { count } from './git-history';

/** Taking a commit of the draft apart: into two, or some of its changes into another commit. */
export function createCommitSplitter(history: {
  readonly canEdit: boolean;
  readonly plan: Plan;
  /** Every commit by its name, newest first. */
  readonly order: string[];
  /** The host can split, and there is a draft to do it in. */
  readonly allowed: boolean;
  /** A message is being written. */
  readonly writing: boolean;
  quoted: (hash: string) => string;
  onStart: (hash: string) => void;
  onPickPlace: () => void;
  focusPanel: () => void;
  /** The line of a commit, on the given side or the one it is on. */
  focusCommit: (hash: string, side?: 'after') => void;
  onSplit: (made: Edit, hash: string) => void;
}) {
  /** The commit being taken apart. It stays, whatever else is selected, until it is split or left. */
  let splitting = $state<string | null>(null);
  let splittingAs = $state('');
  const canSplit = (hash: string): boolean =>
    history.allowed && history.order.includes(hash) && stepOf(history.plan, hash) >= 0;
  const splittingNow = $derived(splitting !== null && canSplit(splitting) && pieceKey(history.plan, splitting) === splittingAs ? splitting : null);
  let splitChosen = $state.raw<ReadonlySet<string>>(new Set());
  let splitMessage = $state('');
  /** What was chosen there, while the commit it goes into is being chosen. */
  let moving = $state.raw<{ files: ChangedFile[]; changes: ReadonlySet<string> } | null>(null);
  const movingNow = $derived(history.canEdit && splittingNow ? moving : null);
  // Not to come back with a Redo, when a click on a commit is only meant to look at it.
  $effect(() => { if (!splittingNow) moving = null; });

  async function startSplit(hash: string): Promise<void> {
    if (!history.canEdit || history.writing || !canSplit(hash)) return;
    // One at a time: what is chosen already is not thrown away for another commit.
    if (!splittingNow || (splittingNow !== hash && !splitChosen.size && !splitMessage.trim())) {
      splitting = hash;
      splittingAs = pieceKey(history.plan, hash);
      history.onStart(hash);
      splitChosen = new Set();
      splitMessage = '';
      moving = null;
    }
    await toSplit();
  }

  async function toSplit(): Promise<void> {
    await tick();
    history.focusPanel();
  }

  function pickPlace(files: ChangedFile[], changes: ReadonlySet<string>): void {
    if (!history.canEdit || !splittingNow) return;
    history.onPickPlace();
    moving = { files, changes };
    history.focusCommit(splittingNow, 'after');
  }

  function moveTo(target: string): void {
    const made = movingNow && moveInto(history.plan, splittingNow!, movingNow.files, movingNow.changes, target);
    // The commit they are in, or one that is dropped: still choosing.
    if (!made) return;
    const [from, into] = [history.quoted(splittingNow!), history.quoted(history.plan.steps[stepOf(history.plan, target)][0])];
    const name = `Moved ${count(movingNow!.changes.size, 'change')} from ${from} into ${from === into ? 'another part of it' : into}`;
    splitting = moving = null;
    history.onSplit({ name, plan: made.plan }, made.into);
  }

  function stopSplit(): void {
    const hash = splitting;
    splitting = moving = null;
    if (hash) history.focusCommit(hash);
  }

  function split(files: ChangedFile[], changes: ReadonlySet<string>, message: string): void {
    const made = splitting !== null && history.canEdit && splitOff(history.plan, splitting, files, changes, message);
    if (!made) return;
    const name = `Split ${history.quoted(splitting!)}`;
    splitting = null;
    history.onSplit({ name, plan: made.plan }, made.made);
  }

  return {
    get splitting() { return splitting; },
    get splittingNow() { return splittingNow; },
    get splitChosen() { return splitChosen; },
    set splitChosen(value) { splitChosen = value; },
    get splitMessage() { return splitMessage; },
    set splitMessage(value) { splitMessage = value; },
    get moving() { return moving; },
    set moving(value) { moving = value; },
    get movingNow() { return movingNow; },
    canSplit, startSplit, toSplit, pickPlace, moveTo, stopSplit, split
  };
}
