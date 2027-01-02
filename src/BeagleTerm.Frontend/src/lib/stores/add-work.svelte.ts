/**
 * The Add work form, one for the whole window: the sidebar, the planning pages and the leader command all open it. It starts with
 * the project and the priority the user last chose, and with no host and no agent: a host with room takes the work, and picks the
 * agent. Closing it keeps what was typed and attached for the next time, so nothing is lost and nothing has to ask.
 *
 * Attached files are uploaded at once to the host that gets the item (this computer while no host is chosen), and again when another
 * is chosen: an upload is one session server's. The item takes them by upload id (docs/design/file-transfer.md, section 11).
 */
import { ANY_HOST, BACKLOG_AGENTS, BACKLOG_PRIORITIES, lastChosen, type BacklogAgent, type BacklogPriority, type BacklogStart } from '$lib/utils/backlog';
import type { PickerChoice } from '$lib/utils/project-picker';
import { hostRouteId } from '$lib/utils/connection';
import { hostLabelOf } from '$lib/utils/host-name';
import { backlogStore, type BacklogAddRequest } from './backlog.svelte';
import { ChatAttachments, type QuestionTarget } from './chat-attachments.svelte';
import { hostRoutes } from './host-routes';
import { notOffered } from './picker-projects';
import { projectRegistry } from './project-registry.svelte';
import { tryRequest } from './rpc';
import { wishText } from '$lib/utils/proof';
import type { ProofKind, ProofWish, ProofWishes } from '$lib/types/proof';

const shortened = (s: string) => (s.length > 60 ? `${s.slice(0, 59).trimEnd()}…` : s);

/** What the form holds. */
interface Draft {
  prompt: string;
  title: string;
  place: PickerChoice;
  /** Null: its host picks one. */
  agent: BacklogAgent | null;
  model: string | null;
  effort: string | null;
  priority: BacklogPriority;
  /** Have it planned next, and tell the user when that ended. */
  planNow: boolean;
  /** What proof this one is to bring, where it is not what its project wants. */
  proof: ProofWishes;
  /** The priority was chosen in this form: another project no longer changes it. */
  byHand: boolean;
}

const emptyDraft = (): Draft => ({
  prompt: '', title: '', place: { hostKey: 'local', project: '' }, agent: null, model: null, effort: null, priority: 'normal', planNow: false, proof: {}, byHand: false
});

/** What the uploads are for, which only `backlog:add` takes, and the way to `hostKey` whenever one is sent. Away, it is never another host. */
const uploadsTo = (hostKey: string): QuestionTarget => ({
  for: 'backlog:add',
  route: () => ({ sessionManagerId: hostRoutes.reaches(hostKey) ? hostRoutes.idOf(hostKey) : hostRouteId(hostKey) })
});

function createAddWork() {
  let isOpen = $state(false);
  const draft = $state(emptyDraft());
  let busy = $state(false);
  let error = $state<string | null>(null);
  /** What became of a piece of work the form no longer shows. */
  let told = $state<string | null>(null);

  /** The host that gets the item, and so its files. */
  const keeperOf = (hostKey: string) => (hostKey === ANY_HOST ? 'local' : hostKey);
  let filesOn = 'local';
  const files = new ChatAttachments(tryRequest, uploadsTo(filesOn));
  function setPlace(to: PickerChoice) {
    draft.place = to;
    sendFilesThere();
  }
  /** Not while an item is being added: the uploads it names must still be there when its host takes them. */
  function sendFilesThere() {
    const keeper = keeperOf(draft.place.hostKey);
    if (busy || keeper === filesOn) return;
    filesOn = keeper;
    files.retarget(uploadsTo(keeper));
  }

  function put(c: { hostKey?: string; project?: string }) {
    const last = lastChosen(backlogStore.hosts, c, notOffered);
    setPlace({ hostKey: last.hostKey, project: last.project });
    if (!draft.byHand) draft.priority = last.priority;
  }

  /** This computer keeps work without a host until one takes it. An older session server here would start it, on Claude. */
  const canBeAnywhere = $derived(!!backlogStore.host('local')?.takesUnassigned);
  const host = $derived(backlogStore.host(keeperOf(draft.place.hostKey)));
  const canPick = $derived(!!host?.takesUnassigned);
  /** The host plans work and says when it did. Without a host: one that could take it does. */
  const canPlanNow = $derived((draft.place.hostKey === ANY_HOST ? backlogStore.hosts : backlogStore.hosts.filter((h) => h.hostKey === draft.place.hostKey))
    .some((h) => h.plans?.writer && h.plans.tellsWhenPlanned));
  /** On a host that must be told one, the agent last chosen there. */
  const agent = $derived(draft.agent ?? (canPick ? null : lastChosen(backlogStore.hosts, draft.place).agent));

  /** What the chosen host can start; a model it does not know is not sent there. */
  const takes = $derived(host?.agents ?? []);
  const start = $derived.by((): BacklogStart => {
    const { model, effort } = draft;
    const its = takes.find((t) => t.agent === agent);
    return { agent, model: model && its?.models.includes(model) ? model : null, effort: effort && its?.efforts.includes(effort) ? effort : null };
  });

  /** The draft as its host gets it. */
  const request = (): BacklogAddRequest => ({
    ...place(), prompt: draft.prompt, ...start, agent, priority: draft.priority, title: draft.title.trim() || undefined,
    ...(draft.planNow && canPlanNow ? { planNow: true, notifyOnPlan: true } : {}),
    ...(host?.takesProof && wishText(draft.proof) ? { proof: wishText(draft.proof) } : {}),
    files: files.items.length ? files.uploads().map((uploadId) => ({ uploadId })) : undefined
  });
  function place(): Pick<BacklogAddRequest, 'hostKey' | 'project' | 'unassignedHost' | 'projectName'> {
    const { hostKey, project } = draft.place;
    if (hostKey !== ANY_HOST) return { hostKey, project };
    return { hostKey: 'local', project, unassignedHost: true, projectName: projectRegistry.all.find((p) => p.daemonKey === project)?.name };
  }
  /** The next piece of work is for the same project, unless `put` says otherwise; who does it and where is open again. */
  const clear = () => {
    Object.assign(draft, { ...emptyDraft(), place: draft.place, priority: draft.priority });
    files.offered = [];
  };

  return {
    get isOpen() { return isOpen; },
    get place() { return draft.place; },
    get agent() { return agent; },
    /** The host may be left open, and the agent on the chosen host. */
    get canBeAnywhere() { return canBeAnywhere; },
    get canPick() { return canPick; },
    get start() { return start; },
    get takes() { return takes; },
    get priority() { return draft.priority; },
    get busy() { return busy; },
    get error() { return error; },
    get told() { return told; },
    get prompt() { return draft.prompt; },
    set prompt(v: string) { draft.prompt = v; },
    get title() { return draft.title; },
    set title(v: string) { draft.title = v; },

    /** Whether "Plan immediately and notify" can be chosen, and is. */
    get canPlanNow() { return canPlanNow; },
    get planNow() { return draft.planNow; },
    set planNow(v: boolean) { draft.planNow = v; },

    /** Whether the work can say what proof it is to bring, and what was chosen. */
    get takesProof() { return !!host?.takesProof; },
    get proof(): Readonly<ProofWishes> { return draft.proof; },
    /** `wish` null: what its project wants. */
    setProof(kind: ProofKind, wish: ProofWish | null) { draft.proof = { ...draft.proof, [kind]: wish ?? undefined }; },

    /** What goes with the work. A list that stays the same one while the page is open. */
    get files() { return files; },
    /** The chosen host can keep files with an item. */
    get takesFiles() { return !!host?.takesFiles; },

    /** `at`: the project it was opened from; else the one last added to. */
    open(at: { hostKey?: string; project?: string } = {}) {
      if (isOpen) return;
      isOpen = true;
      const isNew = !draft.prompt.trim() && !files.items.length;
      // Nothing was typed or attached the last time: an agent or a priority chosen then was for work that never came.
      if (isNew) Object.assign(draft, { agent: null, model: null, effort: null, planNow: false, proof: {}, byHand: false });
      if (isNew || at.project) put(canBeAnywhere ? { ...at, hostKey: ANY_HOST } : at);
    },
    /** What it said was seen. A refusal that comes after this shows when it is opened again. */
    close() { [isOpen, error, told] = [false, null, null]; },
    choose(c: PickerChoice) {
      if (c.project) put(c);
      else setPlace(c);
    },
    setStart(v: BacklogStart) {
      if (v.agent !== null && !(BACKLOG_AGENTS as readonly string[]).includes(v.agent)) return;
      Object.assign(draft, { agent: v.agent, model: v.model, effort: v.effort });
    },
    setPriority(v: string) {
      if ((BACKLOG_PRIORITIES as readonly string[]).includes(v)) Object.assign(draft, { priority: v, byHand: true });
    },
    /** True once the host has it. */
    async add(): Promise<boolean> {
      if (busy) return false;
      told = null;
      error = !draft.prompt.trim() && !files.items.length ? 'Write what the agent should do, or attach files that say it.'
        : !draft.place.project ? 'Choose a project.'
        : files.items.length && !host?.takesFiles ? `BeagleTerm on ${hostLabelOf(keeperOf(draft.place.hostKey))} is older and takes no files with work. Update it, or remove them.`
        : null;
      if (error) return false;
      // Said beside the files, where it goes away by itself once they have arrived.
      if (files.blocked) { files.note = files.blocked; return false; }
      busy = true;
      const now = () => JSON.stringify([request(), draft.title, files.items.map((i) => i.id)]);
      const sent = now();
      const given = files.uploads();
      const name = `“${shortened(draft.title.trim() || draft.prompt.trim().split('\n')[0] || files.items[0].name)}”`;
      error = await backlogStore.add(request());
      busy = false;
      const isShown = now() === sent;
      if (error) {
        sendFilesThere();
        if (!isOpen || !isShown) error = `${name} was not added: ${error}`;
        return false;
      }
      files.given(given);
      sendFilesThere();
      // What was typed or chosen meanwhile stays: it may be the next piece of work, or a correction that came too late.
      if (isShown) { clear(); isOpen = false; }
      else told = `${name} was added as it was when you pressed Add. What the form says now was not.`;
      return true;
    }
  };
}

export const addWork = createAddWork();
