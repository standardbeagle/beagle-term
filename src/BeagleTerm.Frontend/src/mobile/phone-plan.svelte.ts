/**
 * The planning pages on the phone (`lib/components/plan`, the same ones the window shows): which hosts they can ask, and
 * what they open. Loaded with the first page, after the wire is up; from then on it follows the phone's own list of hosts, so
 * a host that drops and comes back while no page is open is read again too.
 */
import { hostRoutes, type LinkedHost } from '$lib/stores/host-routes';
import { NO_ROUND, planShell } from '$lib/stores/plan-shell';
import type { Post } from '$lib/stores/post-model';
import { planView } from '$lib/stores/plan-view.svelte';
import { projectSummaryStore } from '$lib/stores/project-summary.svelte';
import { attentionAct } from '$lib/utils/plan-overview';
import type { PlanAttentionItem } from '$lib/utils/project-plan';
import type { PromptCacheRecord } from '$lib/stores/prompt-cache.svelte';
import type { MobileTransport } from './transport';
import type { RemoteHost } from './mobile-inbox.svelte';
import type { ProjectAt } from './terminals-model';

const LOCAL = 'local';
const VIA = 'host:';

/** What the pages need of the phone around them. */
export interface PhonePlaces {
  readonly remoteHosts: readonly RemoteHost[];
  /** False when the phone lists no such terminal. */
  open(processId: string): boolean;
  promptCache(processId: string): PromptCacheRecord | undefined;
  /** The open round that asks what a backlog item's plan asks. */
  planRound(hostKey: string, itemId: string): Post | undefined;
}

let hosts: readonly RemoteHost[] = [];
let places: PhonePlaces | null = null;
/** Shows a row of the inbox (`term:<processId>`, `post:<postId>`); false when it is not there. */
let showRow: (ref: string) => boolean = () => false;
/** Shows one host's messages of a project. */
let showMessages: (at: ProjectAt) => void = () => {};
let stop: (() => void) | null = null;

const linked = new Set<(host: LinkedHost) => void>();
const gone = new Set<(hostKey: string) => void>();
const online = (key: string) => hosts.find((h) => h.connectionKey === key && h.state === 'online');
/** The computer that serves this page is asked without an id: the web host has no session of its own to name. */
const all = (): LinkedHost[] => [
  { connectionKey: LOCAL },
  ...hosts.filter((h) => h.state === 'online').map((h) => ({ sessionManagerId: h.sessionManagerId, connectionKey: h.connectionKey }))
];

hostRoutes.bind({
  reaches: (key) => key === LOCAL || online(key) !== undefined,
  idOf: (key) => online(key)?.sessionManagerId,
  // The web host stamps what a remote host pushes with that host's route, and nothing else that way.
  keyOf: (id) => (id ? (id.startsWith(VIA) ? id.slice(VIA.length) : LOCAL) : undefined),
  onLinked(handler) {
    linked.add(handler);
    for (const h of all()) handler(h);
    return () => linked.delete(handler);
  },
  onGone(handler) {
    gone.add(handler);
    return () => gone.delete(handler);
  }
});

/** Takes the list of hosts as it is now, and tells the stores which came and which went. */
function take(next: readonly RemoteHost[]): void {
  const before = new Set(all().map((h) => h.connectionKey));
  hosts = next;
  const now = all();
  const here = new Set(now.map((h) => h.connectionKey));
  for (const key of before) if (!here.has(key)) for (const h of gone) h(key);
  for (const host of now) if (!before.has(host.connectionKey)) for (const h of linked) h(host);
}

async function openTerminal(processId: string): Promise<string | null> {
  return places?.open(processId) ? null : 'This phone does not list that terminal. It may have ended, or its computer is not connected.';
}

async function openWebPage(url: string): Promise<string | null> {
  if (!/^https?:\/\//i.test(url)) return 'That is not a web address.';
  window.open(url, '_blank', 'noopener,noreferrer');
  return null;
}

async function openAttention(i: PlanAttentionItem): Promise<string | null> {
  const { act } = attentionAct(i);
  if (act === 'page') return openWebPage(i.url!);
  if (act === 'terminal') return openTerminal(i.owner!.processId);
  const refs = [i.noticeId && `post:${i.noticeId}`, i.owner && `term:${i.owner.processId}`].filter((r): r is string => !!r);
  if (refs.some((ref) => showRow(ref))) {
    planView.close();
    return null;
  }
  return i.owner ? openTerminal(i.owner.processId) : 'The inbox does not have it any more. It may have been answered already.';
}

/** In the inbox; one that was cleared there stands in its project's messages until it is answered. */
async function openPlanQuestion(hostKey: string, itemId: string): Promise<string | null> {
  const round = places?.planRound(hostKey, itemId);
  if (!round) return NO_ROUND;
  if (!showRow(`post:${round.id}`)) showMessages({ hostKey, key: round.projectKey, name: round.projectName });
  else planView.close();
  return null;
}

/** The phone lists a project's messages by host: the one with the most that are unread. */
function openNotices(projectKey: string): void {
  const [most] = [...(projectSummaryStore.byKey(projectKey)?.parts ?? [])].sort((a, b) => b.summary.counts.unreadNotices - a.summary.counts.unreadNotices);
  if (most) showMessages({ hostKey: most.hostKey, key: most.summary.key, name: most.summary.name });
}

planShell.bind({ openTerminal, openWebPage, openAttention, openPlanQuestion, openNotices, promptCache: (id) => places?.promptCache(id), leave: () => planView.close() });

/** Follows this phone's hosts until the next call; called whenever a page is opened, and again after a new pairing. */
export function followPhone(from: PhonePlaces, transport: MobileTransport, row: (ref: string) => boolean, messages: (at: ProjectAt) => void): void {
  showRow = row;
  showMessages = messages;
  if (places === from) return;
  stop?.();
  places = from;
  // After the effect: the stores it tells write state of their own.
  const offEffect = $effect.root(() => {
    $effect(() => {
      const next = from.remoteHosts;
      queueMicrotask(() => { if (places === from) take(next); });
    });
  });
  // What was pushed while the socket was down is lost: every host is listed again.
  const offLink = transport.onLink((status, reconnected) => {
    if (status === 'connected' && reconnected) for (const host of all()) for (const h of linked) h(host);
  });
  stop = () => { offEffect(); offLink(); };
}
