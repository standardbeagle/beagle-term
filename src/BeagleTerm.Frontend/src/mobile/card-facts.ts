/**
 * A phone card's identity facts, from what the phone holds about a terminal: its daemon's listing row
 * (`process:listActivity` — project, branch, folder, agent, pane, start) and the desktop that shows it (`desktop:list`).
 * The rule that turns them into a card's lines is the shared one (`$lib/utils/card-identity.ts`); this only gathers.
 */
import { cardIdentity, disambiguators, hostWorthShowing, type CardFacts, type CardIdentity } from '$lib/utils/card-identity';
import { hostLabelOf } from '$lib/utils/host-name';
import { computerNameOf } from '$lib/stores/host-identity.svelte';
import type { TerminalActivity } from './inbox-model';
import { phoneCardModel, terminalDescriptor, type PhoneCardModel } from '$lib/utils/terminal-descriptor';

/** Where a desktop shows a terminal: what it calls it, the user's own name for it when they gave one, the desktop. */
export interface CardPlace {
  name: string | null;
  given?: string | null;
  desktop: string;
  /** It is that desktop's console: the connection key of the machine its next command runs on, null for its own. */
  console?: { target: string | null };
}

export function cardFactsOf(a: TerminalActivity, place: CardPlace | undefined, host: string | null): CardFacts {
  return {
    hostName: computerNameOf(a.hostKey) ?? null,
    project: a.project?.name ?? null,
    branch: a.project?.branch ?? null,
    folder: a.folder ?? null,
    agent: a.agent,
    program: a.commandLine ?? a.program ?? null,
    host,
    desktop: place?.desktop ?? null,
    ...(place?.console ? { consoleOn: hostLabelOf(place.console.target ?? a.hostKey) } : {}),
    given: place?.given ?? null,
    pane: a.pane ?? null,
    startedAt: a.startedAt ?? null,
    name: a.name ?? null,
    nameSource: a.nameSource ?? null,
    title: a.title
  };
}

export interface CardLook {
  identity: CardIdentity;
  /** What tells it apart from a card that reads the same, when one does. */
  disambiguator: string | null;
}

/** Every terminal's card identity, with a disambiguator where two would read the same. */
export function cardLooks(
  activity: readonly TerminalActivity[],
  place: (processId: string) => CardPlace | undefined,
  hostLabel: (hostKey: string) => string
): Map<string, CardLook> {
  // The host is said only when it tells the user something (hostWorthShowing): never on every card of one host.
  const shows = hostWorthShowing(activity.map((a) => a.hostKey));
  const cards = activity.map((a) => {
    const facts = cardFactsOf(a, place(a.processId), shows(a.hostKey) ? hostLabel(a.hostKey) : null);
    return { id: a.processId, facts, identity: cardIdentity(facts) };
  });
  const tell = disambiguators(cards);
  return new Map(cards.map((c) => [c.id, { identity: c.identity, disambiguator: tell.get(c.id) ?? null }]));
}

/**
 * A phone card's line under its state, from the same descriptor the window's Inbox card is built from
 * (`phoneCardModel`): the agent's own words for what it is doing, else how long it has been on its task, else the
 * work it holds — the compact subset of the desktop card's activity, on-task and work lines.
 */
export function phoneCardOf(a: TerminalActivity, host: string, stateLabel: string, now: number): PhoneCardModel {
  return phoneCardModel(terminalDescriptor({
    name: a.name,
    nameSource: a.nameSource,
    commandLine: a.commandLine ?? a.program ?? null,
    agent: a.agent,
    title: a.title,
    project: a.project ? { name: a.project.name, branch: a.project.branch ?? null } : null,
    folder: a.folder ?? null,
    host,
    stateLabel,
    stateSince: a.since,
    turnStartedAt: a.turnStartedAt ?? null,
    status: a.status ?? null,
    evidence: a.evidence
  }, now));
}
