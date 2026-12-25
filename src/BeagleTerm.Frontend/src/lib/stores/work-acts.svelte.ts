/**
 * What the user does with items of the backlog from the planning pages, the sidebar and the leader commands: one place that
 * asks where work would be lost, holds an item's buttons while its host answers, and says what was refused.
 */
import { hostInText, hostLabelOf } from '$lib/utils/host-name';
import type { BacklogItem, BacklogPriority, ReorderTarget } from '$lib/utils/backlog';
import type { WorkAct, WorkRow } from '$lib/utils/work-list';
import { backlogStore } from './backlog.svelte';
import { planShell } from './plan-shell';
import { tryRequest } from './rpc';

/** Four steps on two hosts, each with its own time (ConnectedHosts.PerHostBudget). */
const REHOST_TIMEOUT_MS = 80_000;

function createWorkActs() {
  let busy = $state<Record<string, true>>({});
  let refused = $state<string | null>(null);
  /** Answers being written, by item and the plan they answer. They outlive the detail: its host can go away for a moment. */
  let drafts = $state.raw<Record<string, { hostKey: string; id: string; revision: number; answers: Record<string, string> }>>({});

  async function run(r: Pick<WorkRow, 'key' | 'hostKey' | 'item'>, what: string, act: () => Promise<string | null>): Promise<boolean> {
    if (busy[r.key]) return false;
    busy = { ...busy, [r.key]: true };
    refused = null;
    const why = await act();
    const { [r.key]: _done, ...rest } = busy;
    busy = rest;
    if (why) refused = `Couldn't ${what} "${r.item.title}" on ${hostInText(hostLabelOf(r.hostKey))}: ${why.replace(/\.$/, '')}.`;
    return why === null;
  }
  async function onHost(hostKey: string, what: string, act: Promise<string | null>) {
    refused = null;
    const why = await act;
    if (why) refused = `Couldn't ${what} on ${hostInText(hostLabelOf(hostKey))}: ${why.replace(/\.$/, '')}.`;
  }
  const revision = (i: BacklogItem) => i.planning?.revision ?? 0;
  const draftOf = (r: WorkRow) => (drafts[r.key]?.revision === revision(r.item) ? drafts[r.key].answers : {});

  return {
    isBusy: (key: string): boolean => busy[key] === true,
    get refused() { return refused; },
    putAway() { refused = null; },
    /** Tests only: forgets what is asked, refused and written. */
    reset() { busy = {}; refused = null; drafts = {}; },
    /** What is written of the answers to the plan that is shown, by question. */
    draftOf,
    /** An answer is half written that can still be sent, or whose host is away. */
    get hasDrafts() {
      return Object.values(drafts).some((d) => {
        const host = backlogStore.host(d.hostKey);
        return (!host || host.items[d.id]?.planning?.revision === d.revision) && Object.values(d.answers).some((a) => a.trim());
      });
    },
    write(r: WorkRow, question: string, answer: string) {
      drafts = { ...drafts, [r.key]: { hostKey: r.hostKey, id: r.item.id, revision: revision(r.item), answers: { ...draftOf(r), [question]: answer } } };
    },

    async terminal(r: WorkRow) { refused = r.item.processId ? await planShell.openTerminal(r.item.processId) : `"${r.item.title}" has no terminal.`; },
    start: (r: WorkRow) => run(r, 'start', () => backlogStore.startNow(r.hostKey, r.item.id, revision(r.item))),
    plan: (r: WorkRow) => run(r, 'plan', () => backlogStore.planNow(r.hostKey, r.item.id)),
    hold: (r: WorkRow, held: boolean) => run(r, held ? 'put back' : 'let go on', () => backlogStore.hold(r.hostKey, r.item.id, held)),
    async answer(r: WorkRow, answers: { question: string; answer: string }[]): Promise<boolean> {
      const answered = revision(r.item);
      if (!await run(r, 'answer for', () => backlogStore.answerPlan(r.hostKey, r.item.id, answered, answers))) return false;
      if (drafts[r.key]?.revision === answered) {
        const { [r.key]: _sent, ...rest } = drafts;
        drafts = rest;
      }
      return true;
    },
    /** Among the items of its project that have no time a preview could show. */
    reorder: (r: WorkRow, to: ReorderTarget) => run(r, 'move', () => backlogStore.reorder(r.hostKey, r.item.id, to)),
    settle: (r: WorkRow, landed: boolean) => run(r, 'change', () => backlogStore.settle(r.hostKey, r.item.id, landed)),
    retry: (r: WorkRow) => run(r, 'try again', () => backlogStore.retry(r.hostKey, r.item.id)),
    setPriority: (r: WorkRow, to: BacklogPriority) => (to === r.item.priority ? Promise.resolve(true) : run(r, 'change the priority of', () => backlogStore.setPriority(r.hostKey, r.item.id, to))),
    /** Gives it to another host, which plans it again. True once that host has it. */
    rehost: (r: WorkRow, to: string) => run(r, 'move', async () => {
      const a = await tryRequest('plan:rehost', { hostKey: r.hostKey, id: r.item.id, to }, { timeoutMs: REHOST_TIMEOUT_MS });
      return a.ok ? null : a.error.message;
    }),
    /** True once it is gone. */
    async remove(r: WorkRow): Promise<boolean> {
      // What was asked for exists nowhere else; a started one's terminal is not touched.
      const note = r.item.state === 'running' ? ' Its terminal keeps running.' : '';
      if (!confirm(`Remove "${r.item.title}" from the backlog?${note}`)) return false;
      return run(r, 'remove', () => backlogStore.remove(r.hostKey, r.item.id));
    },
    pause(hostKey: string, paused: boolean, project?: string, name = 'the backlog') {
      return onHost(hostKey, `${paused ? 'resume' : 'pause'} ${name}`, paused ? backlogStore.resume(hostKey, project) : backlogStore.pause(hostKey, project));
    },
    clearEnded: (hostKey: string, project?: string) => onHost(hostKey, 'clear the finished items', backlogStore.clearEnded(hostKey, project)),
    /** Every act a row offers. `see-plan` and `answer` open its detail, which is the page's. */
    act(r: WorkRow, act: WorkAct, open: (r: WorkRow) => void): void {
      if (act === 'see-plan' || act === 'answer') open(r);
      else if (act === 'go-on') void this.hold(r, false);
      else void this[act](r);
    }
  };
}

export const workActs = createWorkActs();
