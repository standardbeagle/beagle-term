/**
 * A phone card's identity facts, from what the phone holds about a terminal: its daemon's listing row
 * (`process:listActivity` — project, branch, folder, agent, pane, start) and the desktop that shows it (`desktop:list`).
 * The rule that turns them into a card's lines is the shared one (`$lib/utils/card-identity.ts`); this only gathers.
 */
import { cardIdentity, disambiguators, type CardFacts, type CardIdentity } from '$lib/utils/card-identity';
import type { TerminalActivity } from './inbox-model';

/** Where a desktop shows a terminal: what it calls it, the user's own name for it when they gave one, the desktop. */
export interface CardPlace {
  name: string | null;
  given?: string | null;
  desktop: string;
}

export function cardFactsOf(a: TerminalActivity, place: CardPlace | undefined, host: string): CardFacts {
  return {
    project: a.project?.name ?? null,
    branch: a.project?.branch ?? null,
    folder: a.folder ?? null,
    agent: a.agent,
    program: a.program ?? null,
    host,
    desktop: place?.desktop ?? null,
    given: place?.given ?? null,
    pane: a.pane ?? null,
    startedAt: a.startedAt ?? null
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
  const cards = activity.map((a) => {
    const facts = cardFactsOf(a, place(a.processId), hostLabel(a.hostKey));
    return { id: a.processId, facts, identity: cardIdentity(facts) };
  });
  const tell = disambiguators(cards);
  return new Map(cards.map((c) => [c.id, { identity: c.identity, disambiguator: tell.get(c.id) ?? null }]));
}
