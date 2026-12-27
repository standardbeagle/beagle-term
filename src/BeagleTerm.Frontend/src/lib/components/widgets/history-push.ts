/** The words of Push in the rebase preview. */
import { count, type RemoteCopy } from './git-history';

export function pushText(c: RemoteCopy): string {
  const here = c.adds ? `Your branch has ${count(c.adds, 'commit')} that ${c.name} does not have.` : '';
  const there = c.replaces ? `${c.name} still has ${count(c.replaces, 'commit')} that your branch does not have now.` : '';
  return [here, there].filter(Boolean).join(' ');
}

/** A push that takes commits off the remote branch says so on the button. */
export const pushLabel = (c: RemoteCopy): string => (c.replaces ? `Push, and replace ${count(c.replaces, 'commit')} on ${c.name}` : `Push to ${c.name}`);

/** What has to be answered before the push, or null when the commits it replaces are only the user's earlier ones. */
export function pushConfirm(c: RemoteCopy): string | null {
  if (!c.replaces) return null;
  const unseen = c.unseen ? `${c.unseen === 1 ? '1 of the commits was' : `${c.unseen} of the commits were`} never in your branch here. Someone else may have pushed ${c.unseen === 1 ? 'it' : 'them'}, and the push takes ${c.unseen === 1 ? 'it' : 'them'} off ${c.name}.` : '';
  const main = c.isDefault ? `${c.name} is the main branch of this project. Everyone who has its commits will have to sort out their copy.` : '';
  return [unseen, main].filter(Boolean).join(' ') || null;
}

export function pushRefusalText(refusal: string, name: string): string {
  switch (refusal) {
    case 'branch-moved': return 'Nothing was pushed: your branch has changed since. Look at it again.';
    case 'remote-moved': return `Nothing was pushed: ${name} is not where you saw it. Fetch to see what is new there.`;
    case 'outcome-unknown': return 'git was stopped before it said whether it was pushed. Fetch to see.';
    default: return 'Nothing was pushed. git said:';
  }
}
