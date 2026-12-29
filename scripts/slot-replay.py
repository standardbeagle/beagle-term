#!/usr/bin/env python3
"""Hours of backlog slots held by agents that only waited, replayed over what this host recorded.

  python3 scripts/slot-replay.py [--since 2026-12-26T00:00Z] [--data DIR] [--logs DIR] [--transcripts DIR]

Before: when each running item held its slot, as the daemon counted it (its log says when a slot came free and when it was held again).
After: the same time without the stretches in which the agent's transcript shows that it only waited (docs/design/backlog/DESIGN.md §5.2):
every open tool call, or everything it left in the background, is a command that waits.

A transcript has command lines, not process trees. So there are two figures: `sure` counts a command of which every part is a known wait or
reads one, `most` also one that does something else before, after or between (`git push; gh pr checks --watch`). The rule itself
sees which part runs, so it lies between them. A slot is taken to come free LOOK seconds into a wait. `left by the grace` is what of those
hours the rule with a grace of one minute would still have held, however long the grace of the daemon that wrote the log was.
Prints numbers only, never a command.
"""
import argparse, collections, datetime as dt, glob, json, os, re, shlex, sqlite3

LOOK = 5
QUIET = 60   # the grace of `free-waits "when-quiet"`, which only runs once the turn is over
UTC = dt.timezone.utc

READS = set("tail head tee grep egrep sed awk cat tr cut jq ts echo printf test [ [[ true false : cd set export read date exit break continue "
            "wait trap shift local return unset seq basename dirname pwd kill pgrep ps ls stat wc sort uniq source .".split())
KEYWORDS = set("while until do done if then else elif fi for in ! { } time case esac function select".split())
WRAPPERS = set("timeout env nice nohup setsid stdbuf command exec".split())
TMAN = set("list ls kill clean storage status init hold release watch queue predict prio start-now probe hook help version".split())


def time_of(text):
    return dt.datetime.fromisoformat(re.sub(r"(\.\d{6})\d+", r"\1", text).replace("Z", "+00:00")).timestamp()


# ---- commands ------------------------------------------------------------------------------------------------------

def kind_of_simple(words):
    """`wait`, `reads`, `polls` (what a loop asks between two sleeps) or `other`, for one simple command."""
    words = list(words)
    if words[:1] in (["for"], ["case"], ["select"]) or words[1:2] == ["in"]:
        return "reads"
    while words and (words[0] in KEYWORDS or re.match(r"^\w+\+?=", words[0])):
        words.pop(0)
    while words and os.path.basename(words[0]) in WRAPPERS:
        words.pop(0)
        while words and (words[0].startswith("-") or re.match(r"^(\d+[smh]?|\w+=.*)$", words[0])):
            words.pop(0)
    if not words:
        return "reads"
    program = os.path.basename(words[0])
    own = words[1:words.index("--")] if "--" in words else words[1:]
    if program == "sleep" or program == "gh" and words[1:3] in (["pr", "checks"], ["run", "watch"]):
        return "wait"
    if program == "tail" and any(w in ("-f", "-F") or w.startswith("--follow") for w in words[1:]):
        return "wait"
    if program == "fleet-run" and "--" in words and "--unbooked-ok" not in own:
        return "wait"
    if program == "tman" and len(words) > 1 and not words[1].startswith("-") and words[1] not in TMAN and not {"--no-queue", "--service"} & set(own):
        return "wait"
    if program == "gh" and words[1:3] in (["pr", "view"], ["pr", "list"], ["run", "view"], ["run", "list"]) or program == "gh" and words[1:2] == ["api"] \
            or program == "git" and words[1:2] in (["fetch"], ["log"], ["rev-parse"], ["status"], ["diff"], ["ls-remote"], ["show"]) or program == "curl":
        return "polls"
    return "reads" if program in READS else "other"


def kind_of(command):
    """`sure`: nothing but waits and what reads them; `most`: a wait and something else; None: no wait."""
    text = re.sub(r"\\\n", " ", command).replace("$(", " ; ").replace("`", " ; ")
    if "<<" in text:
        text = text[:text.index("<<")]
        cut = True
    else:
        cut = False
    text = re.sub(r"\d*(>&|<&)[\d-]+|&>>?|\d*>>?\|?|(?<!<)<(?!<)", " > ", text)   # a redirection is no end of a command
    kinds = set()
    try:
        lexer = shlex.shlex(text.replace("\n", " ; "), posix=True, punctuation_chars=";|&()")
        lexer.whitespace_split = True
        lexer.commenters = ""
        simple = []
        for word in list(lexer) + [";"]:
            if word and not word.strip(";|&()"):
                kinds.add(kind_of_simple(simple))
                simple = []
            else:
                simple.append(word)
    except ValueError:
        # Quotes that only close beyond a substitution: what is certain is whether a wait is named at all.
        return "most" if re.search(r"\b(fleet-run\b.* -- |gh pr checks|gh run watch|sleep \d)", command) else None
    if "wait" not in kinds:
        return None
    if re.search(r"\b(while|until|for)\b", text) and re.search(r"\bsleep\b", text):
        kinds.discard("polls")
    return "most" if cut or kinds & {"other", "polls"} else "sure"


# ---- transcripts ---------------------------------------------------------------------------------------------------

def waits_in(path):
    """[(from, to, 'sure'|'most', 'turn'|'behind')] in which the session only waited."""
    events = []
    with open(path, encoding="utf-8", errors="replace") as lines:
        for line in lines:
            try:
                e = json.loads(line)
            except ValueError:
                continue
            if "timestamp" in e and not e.get("isSidechain") and e.get("type") in ("assistant", "user", "system", "queue-operation"):
                events.append((time_of(e["timestamp"]), e))
    events.sort(key=lambda x: x[0])
    turn, wake = False, False
    tools, behind, commands = {}, {}, {}   # tool_use id -> kind; the same for what runs in the background
    names = {}                             # background task id -> tool_use id
    out, last, state = [], None, None

    def now():
        if turn:
            open_now = list(tools.values())
            where = "turn"
        else:
            open_now = list(behind.values()) or (["sure"] if wake else [])
            where = "behind"
        if not open_now or any(k not in ("sure", "most") for k in open_now) or "agent" in behind.values():
            return None
        return ("most" if "most" in open_now else "sure"), where

    def ended(text):
        for note in re.findall(r"<task-notification>.*?</task-notification>", text, re.S):
            if not re.search(r"<status>\s*(completed|failed|killed|stopped)", note):
                continue
            use, task = re.search(r"<tool-use-id>(.*?)<", note), re.search(r"<task-id>(.*?)<", note)
            behind.pop(use and use.group(1), None)
            behind.pop(names.get(task and task.group(1)), None)

    for at, e in events:
        if state and last is not None and at > last:
            out.append((last, at, *state))
        last = at
        content = (e.get("message") or {}).get("content") if e["type"] in ("assistant", "user") else None
        if e["type"] == "assistant":
            turn = True
            for part in content if isinstance(content, list) else []:
                if part.get("type") != "tool_use":
                    continue
                name, given = part.get("name"), part.get("input") or {}
                kind = kind_of(given.get("command", "")) if name in ("Bash", "Monitor") else None
                commands[part["id"]] = "agent" if name in ("Agent", "Task") else kind or "other"
                tools[part["id"]] = kind if name == "Bash" and kind else "other"
                if name == "ScheduleWakeup":
                    wake = True
                if name == "TaskStop":
                    behind.pop(names.get(given.get("task_id") or given.get("shell_id")), None)
        elif e["type"] == "user":
            results = [p for p in content if isinstance(p, dict) and p.get("type") == "tool_result"] if isinstance(content, list) else []
            for part in results:
                use = part.get("tool_use_id")
                tools.pop(use, None)
                said = e.get("toolUseResult")
                if isinstance(said, dict):
                    task = said.get("backgroundTaskId") or said.get("taskId") or (said.get("agentId") if said.get("isAsync") else None)
                    if task and use in commands and (said.get("backgroundTaskId") or said.get("isAsync") or "persistent" in said or "timeoutMs" in said):
                        behind[use], names[task] = commands[use], use
            if not results:
                text = content if isinstance(content, str) else json.dumps(content)
                ended(text)
                stopped = "[Request interrupted" in text
                turn, wake = not stopped, False
                tools.clear()
        elif e["type"] == "queue-operation":
            ended(str(e.get("content") or ""))
        elif e.get("subtype") in ("turn_duration", "stop_hook_summary"):
            turn = False
            tools.clear()
        state = now()
    return out


# ---- the daemon's log ----------------------------------------------------------------------------------------------

def read_log(folder):
    """({item: [(at, 'free'|'held')]}, [starts of a daemon], first, last)."""
    files = sorted(glob.glob(os.path.join(folder, "server.log*")), key=os.path.getmtime)
    lines = []
    for f in files:
        with open(f, encoding="utf-8", errors="replace") as text:
            lines += [l for l in text if "slot" in l or "session-server started" in l or "moved to server.log.1" in l or "live-upgrade: serving" in l]
    day, clock, moves, starts, first = None, None, collections.defaultdict(list), [], None
    for line in lines:
        if dated := re.search(r"(20\d\d-\d\d-\d\dT[\d:.]+Z)", line[:80]):
            at = time_of(dated.group(1))
            day, clock = dt.datetime.fromtimestamp(at, UTC).replace(hour=0, minute=0, second=0, microsecond=0).timestamp(), at
        elif (short := re.match(r"\[(\d\d):(\d\d):(\d\d)\.(\d+)\]", line)) and day is not None:
            h, m, s, ms = short.groups()
            at = day + int(h) * 3600 + int(m) * 60 + int(s) + float("0." + ms)
            if at < clock - 3600:   # past midnight
                day += 86400
                at += 86400
            clock = max(clock, at)
        else:
            continue
        first = first or at
        if "session-server started" in line or "live-upgrade: serving" in line:
            starts.append(at)
        elif move := re.search(r"backlog: (bl_\w+)'s agent .*?(its slot is free|holds a slot again)", line):
            moves[move.group(1)].append((at, "free" if "free" in move.group(2) else "held"))
    return moves, starts, first, clock


def held_times(start, end, moves, starts):
    """When an item held its slot. A daemon that takes over counts everybody again, and says only when the slot is free anew."""
    out, since = [], start
    for at, move in moves:
        if at < start or at > end:
            continue
        if move == "free":
            if since is None:
                again = [s for s in starts if freed < s < at]
                since = again[-1] if again else at
            out.append((since, at))
            since, freed = None, at
        elif since is None:
            since = at
    if since is not None:
        out.append((since, end))
    return [(a, b) for a, b in out if b > a]


# ---- together ------------------------------------------------------------------------------------------------------

def transcripts_of(item, root):
    tree = (item.get("worktree") or {}).get("path")
    folder = tree or item.get("cwd")
    if not folder:
        return []
    files = glob.glob(os.path.join(root, re.sub(r"[^A-Za-z0-9]", "-", folder), "*.jsonl"))
    if tree:
        return files
    began = time_of(item["startedAt"])
    near = []
    for f in files:
        with open(f, encoding="utf-8", errors="replace") as lines:
            for line in lines:
                if stamp := re.search(r'"timestamp":"([^"]+)"', line):
                    if 0 <= time_of(stamp.group(1)) - began < 90:
                        near.append(f)
                    break
    return near if len(near) == 1 else []


def by_day(spans):
    for a, b, *more in spans:
        while a < b:
            midnight = (a // 86400 + 1) * 86400
            yield dt.datetime.fromtimestamp(a, UTC).strftime("%Y-%m-%d"), (min(b, midnight) - a) / 3600, *more
            a = midnight


def main():
    home = os.path.expanduser("~")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--data", default=f"{home}/.config/beagleterm")
    ap.add_argument("--logs", default=f"{home}/.beagle-term")
    ap.add_argument("--transcripts", default=f"{home}/.claude/projects")
    ap.add_argument("--since", type=time_of, default=None)
    args = ap.parse_args()

    moves, starts, first, last = read_log(args.logs)
    first = max(first, args.since or 0)
    db = sqlite3.connect(f"file:{args.data}/backlog.db?mode=ro", uri=True)
    items = [json.loads(row[0]) for row in db.execute("select item_json from items")]
    held, waits, graced, seen, blind = [], [], [], 0, 0
    for item in items:
        if not item.get("startedAt"):
            continue
        a, b = max(first, time_of(item["startedAt"])), min(last, time_of(item["endedAt"]) if item.get("endedAt") else last)
        spans = [(max(x, first), y) for x, y in held_times(time_of(item["startedAt"]), b, moves.get(item["id"], []), starts) if y > first]
        if b <= a or not spans:
            continue
        files = transcripts_of(item, args.transcripts)
        seen, blind = seen + 1, blind + (not files)
        held += spans
        # Looks merge what follows on without a gap: a slot free since the first of them stays free.
        for f in files:
            runs = []
            for x, y, kind, where in waits_in(f):
                if runs and runs[-1][1] == x and runs[-1][3] == where:
                    runs[-1] = [runs[-1][0], y, "most" if "most" in (runs[-1][2], kind) else "sure", where]
                else:
                    runs.append([x, y, kind, where])
            for x, y, kind, where in runs:
                for p, q in spans:
                    lo, hi = max(x + LOOK, p), min(y, q)
                    if hi > lo:
                        waits.append((lo, hi, kind, where))
                        if where == "turn" or lo < x + LOOK + QUIET:
                            graced.append((lo, hi if where == "turn" else min(hi, x + LOOK + QUIET), kind))

    days = collections.defaultdict(collections.Counter)
    for day, hours in by_day(held):
        days[day]["held"] += hours
    for day, hours, kind, where in by_day(waits):
        days[day][kind] += hours
        days[day][where] += hours
    for day, hours, kind in by_day(graced):
        days[day]["graced " + kind] += hours
    say = lambda t: dt.datetime.fromtimestamp(t, UTC).strftime("%Y-%m-%d %H:%M")
    print(f"{say(first)} to {say(last)} UTC, {seen} items, {blind} of them without a transcript (they count as working)\n")
    print("| Day (UTC) | Slot hours held | of them only waiting: sure | most | in a turn | behind a turn | left by the grace: sure | most | Held after: at most | at least |")
    print("|---|---|---|---|---|---|---|---|---|---|")
    total = collections.Counter()
    for c in days.values():
        total.update(c)
    for day, c in [*sorted(days.items()), ("All", total)]:
        most = c["sure"] + c["most"]
        cells = (c["held"], c["sure"], most, c["turn"], c["behind"], c["graced sure"], c["graced sure"] + c["graced most"], c["held"] - c["sure"], c["held"] - most)
        print(f"| {day} | " + " | ".join(f"{v:.1f}" for v in cells) + " |")


if __name__ == "__main__":
    main()
