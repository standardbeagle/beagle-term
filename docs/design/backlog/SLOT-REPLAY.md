# What the slots of only-waiting agents cost

Rule: [DESIGN.md](DESIGN.md) §5.2, "An agent that is known to only wait". Measured with `scripts/slot-replay.py` on the host that runs
most backlog agents, over 2026-12-24 01:46 to 2026-12-29 04:12 UTC: 141 items, 228.6 slot hours.

| Day (UTC) | Slot hours held | only waiting: sure | only waiting: most | left by the 1-minute grace: sure | most | Held with the rule |
|---|---|---|---|---|---|---|
| 2026-12-24 | 5.8 | 4.3 | 4.4 | 0.2 | 0.2 | 1.4–1.5 |
| 2026-12-25 | 5.1 | 0.5 | 2.7 | 0.1 | 0.4 | 2.4–4.6 |
| 2026-12-26 | 14.3 | 2.9 | 5.5 | 0.7 | 1.2 | 8.8–11.4 |
| 2026-12-27 | 47.3 | 8.3 | 14.6 | 2.3 | 4.0 | 32.7–39.0 |
| 2026-12-28 | 110.6 | 9.8 | 25.4 | 1.9 | 5.1 | 85.2–100.9 |
| 2026-12-29 (4 h) | 45.5 | 6.3 | 12.3 | 1.5 | 2.9 | 33.2–39.2 |
| All | 228.6 | 32.1 | 64.9 | 6.7 | 13.7 | 163.7–196.5 |

**Before:** 32 to 65 of 229 slot hours (14 to 28 %) were held by agents that only waited. **After:** about none of them, as the slot comes
free on the next look, 5 seconds later at most.

**Most of that gain is not this rule's.** Nearly all of the recording was made with a grace of five minutes, which
became one minute on 2026-12-28 (85d8bfc12). With one minute, 7 to 14 hours (3 to 6 %) would have been left, and those are what this rule adds.
2.7 of them are waits within an open turn, which no grace ever freed.

## How it is counted

- **Held** is the daemon's own count: its log says when an item's slot came free and when it was held again.
- **Only waiting** is read from the agent's transcript: its turn is over and every background command is a wait, or its turn is open and
  every open tool call is one. `sure` counts commands of which every part waits or reads what a wait prints. `most` adds those that also
  do something else (`git push; gh pr checks --watch`). The rule sees the processes, so it frees the slot during the wait of such a command and
  not during the rest: its result lies between the two.
- The grace is taken as if everything had been quiet from the first second, so what it leaves is a lower bound.

## Limits

- A transcript has no process tree. A script that waits inside itself counts as work, here and in the rule.
- One item had no transcript and counts as working.
- The log of the first day misses part of the moves, so its 5.8 hours say little.
- Chat threads and agents outside the backlog are not in it.

## The same on a live day

Once the rule has run for a day on the host, `python3 scripts/slot-replay.py --since <when it was deployed>` gives the same table. The columns
"only waiting" must then be close to zero for `sure`. Not done yet.
