/**
 * Whether the button on a lost terminal runs a command a second time. It decides the words only ("Run again" instead of
 * "Restart", and that the command was not run again); what comes back by itself is the server's decision (`returnsBy`).
 */
import { stripShellPrefix } from './command-line';
import { DEFAULT_RESUME_RULES, programName, recordArgv, restartInvocation, type Continuable, type RestartRecord } from './process-resume';
import { fallbackName } from './terminal-descriptor';

/** Options that make an agent's run a one-shot, or hand it a prompt: started again, it asks that prompt again. */
const PROMPT_OPTIONS = ['-p', '--print', '--prompt', '-i', '--prompt-interactive'];

export function pressRunsAgain(
  decision: Pick<Continuable, 'back' | 'why'> | undefined,
  rec: Pick<RestartRecord, 'command' | 'argv'>
): boolean {
  if (decision?.back === 'asked') return true;
  if (decision?.back === 'shell' || decision?.back === 'conversation') return false;
  // `none`, or a server that doesn't say: the recorded line tells a shell or a resume from a command.
  const [program, ...args] = recordArgv({ command: stripShellPrefix(rec.command), argv: rec.argv });
  if (!program) return false;
  const line = [programName(program), ...args].join(' ');
  if (fallbackName({ commandLine: line }).source === 'shell') return false;
  const resumes = restartInvocation(line, undefined, DEFAULT_RESUME_RULES).ruleId !== undefined;
  // The recorded line is the agent, and the server doesn't know its conversation: the press looks for it (`claude --continue`).
  // A script an agent ran in (`./review.sh`) has the same reason, and the press runs that script.
  if (resumes && decision?.why === 'conversation-unknown') return false;
  return !resumes || args.some((a) => PROMPT_OPTIONS.some((o) => a === o || a.startsWith(o + '=')));
}
