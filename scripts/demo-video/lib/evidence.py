#!/usr/bin/env python3
"""What a recording cost, for the summit review (../summit-review.sh). record.sh uses it only when the review is on.

  evidence.py sample <dir> <frontend port>   every second until stopped: processor time and memory of this run's cgroup
                                             and of its containers, into <dir>/usage.json
  evidence.py report <dir>                   prints the evidence as Markdown
  ffmpeg ... | ffprobe ... | filmcut ...     called by one of these names (record.sh's links): runs the real program
                                             and adds the call, its time and its memory to <dir>/ffmpeg.jsonl

<dir> also holds stages.tsv (start time and name of each stage, written by record.sh), engine.tsv (when the engine said
each line), filmcut.json (filmcut's own report of its cut), booking.json, and on a fleet recording fleet.json (fleet.sh).
"""
import ctypes, json, os, re, signal, subprocess, sys, time

# ---- the ffmpeg calls ------------------------------------------------------------------------------------------------

def real_program(name):
    if name == 'filmcut':
        return os.environ['BEAGLE_DEMO_FILMCUT']
    here = os.path.realpath(__file__)
    for folder in os.environ.get('PATH', '').split(os.pathsep):
        file = os.path.join(folder, name)
        if os.access(file, os.X_OK) and os.path.realpath(file) != here:
            return file
    sys.exit(f'{name}: not found')


def run_recorded(name, args):
    program, out = real_program(name), os.environ.get('BEAGLE_DEMO_EVIDENCE')
    if not out or not os.path.isdir(out):
        os.execv(program, [name, *args])
    # If this wrapper is killed outright, the program must go too.
    parent_death = lambda: ctypes.CDLL(None).prctl(1, signal.SIGKILL)
    began = time.time()
    child = subprocess.Popen([name, *args], executable=program, preexec_fn=parent_death)
    for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(sig, lambda s, _frame: child.send_signal(s))
    _, status, used = os.wait4(child.pid, 0)
    call = {'program': name, 'args': args, 'start': began, 'seconds': time.time() - began, 'cpu': used.ru_utime + used.ru_stime,
            'peakMb': used.ru_maxrss / 1024, 'exit': os.waitstatus_to_exitcode(status)}
    try:
        with open(os.path.join(out, 'ffmpeg.jsonl'), 'a') as f:
            f.write(json.dumps(call) + '\n')
    except OSError:
        pass   # a full disk fails the recording by itself, not through its evidence
    code = call['exit']
    if code < 0:   # end as the program did, so that the caller sees the same signal
        signal.signal(-code, signal.SIG_DFL)
        os.kill(os.getpid(), -code)
    sys.exit(code)


def features(call):
    """What an ffmpeg call needs: input kinds, filters, encoders, and the container it writes."""
    args, found = call['args'], {'input': set(), 'filter': set(), 'encoder': set(), 'output': set()}
    if call['program'] == 'filmcut':
        return found
    value = lambda i: args[i + 1] if i + 1 < len(args) else ''
    kind = lambda f: os.path.splitext(f)[1].lstrip('.').lower()
    for i, a in enumerate(args):
        if a == '-i':
            found['input'].add('lavfi' if 'lavfi' in args[max(0, i - 2):i] else kind(value(i)) or 'pipe')
        elif a in ('-vf', '-af', '-filter:v', '-filter:a', '-filter_complex', '-lavfi'):
            text = re.sub(r"'[^']*'", '', value(i))
            found['filter'].update(re.findall(r'(?:^|[,;\]])\s*([a-z][a-z0-9_]*)(?=[=,;\[@]|$)', text))
        elif re.match(r'-(c|codec|vcodec|acodec)(:|$)', a) and i > max([k for k, b in enumerate(args) if b == '-i'], default=-1):
            found['encoder'].add(value(i))
    if call['program'] == 'ffmpeg' and args and not args[-1].startswith('-'):
        found['output'].add(kind(args[-1]) or args[-1])
    return {k: sorted(v) for k, v in found.items()}

# ---- cores and memory ------------------------------------------------------------------------------------------------

def read(file):
    try:
        with open(file) as f:
            return f.read()
    except OSError:
        return ''


def measure(cgroup):
    cpu = re.search(r'usage_usec (\d+)', read(cgroup + '/cpu.stat'))
    # Without the file cache, which the kernel gives back when memory is short.
    stat = dict(re.findall(r'^(anon|shmem) (\d+)$', read(cgroup + '/memory.stat'), re.M))
    return (int(cpu[1]) / 1e6, sum(map(int, stat.values())) / 2**20) if cpu and stat else None


def own_cgroup():
    """This run's cgroup, when it has one of its own (a fleet run does); a whole login session is not it."""
    path = re.search(r'^0::(.+)$', read('/proc/self/cgroup'), re.M)
    return '/sys/fs/cgroup' + path[1] if path and 'FLEET_RUN_CORES' in os.environ else None


def containers(port):
    listed = subprocess.run(['docker', 'ps', '--no-trunc', '--format', '{{.ID}} {{.Names}}', '--filter', 'name=bt-demo-'],
                            capture_output=True, text=True, timeout=10).stdout
    for line in listed.splitlines():
        ident, name = line.split()
        if re.fullmatch(rf'bt-demo-(ssh-)?{port}(-.*)?', name):
            # Where docker puts it with the systemd driver, and with its own.
            yield from filter(os.path.isdir, (f'/sys/fs/cgroup/system.slice/docker-{ident}.scope', f'/sys/fs/cgroup/docker/{ident}'))


def sample(out, port):
    stopped = []
    signal.signal(signal.SIGTERM, lambda *_: stopped.append(True))
    parent, run, seen, rows, turn = os.getppid(), own_cgroup(), {}, [], 0
    first = measure(run) if run else None
    last = False
    while not last:
        last = bool(stopped) or os.getppid() != parent
        if turn % 5 == 0:
            try:
                for group in containers(port):
                    seen.setdefault(group, 0.0)
            except (OSError, subprocess.SubprocessError):
                pass   # no docker: the stack runs in this run's own cgroup
        now = measure(run) if run else None
        boxes = 0.0
        for group in seen:
            used = measure(group)
            if used:   # one that is gone keeps its last processor time
                seen[group], boxes = used[0], boxes + used[1]
        rows.append([round(time.time(), 1), round(now[0] - first[0], 2) if now and first else None, round(now[1]) if now else None,
                     round(sum(seen.values()), 2), round(boxes)])
        if turn % 5 == 0 or last:
            with open(out + '/usage.json.new', 'w') as f:
                json.dump({'columns': ['time', 'runCpuSeconds', 'runMb', 'containerCpuSeconds', 'containerMb'], 'rows': rows}, f)
            os.replace(out + '/usage.json.new', out + '/usage.json')
        turn += 1
        if not last:
            time.sleep(1)

# ---- the report ------------------------------------------------------------------------------------------------------

def load(file, otherwise):
    try:
        return json.loads(read(file) or 'null') or otherwise
    except ValueError:
        return otherwise


def short(args):
    """A call's arguments without its folders: paths differ between runs and say nothing."""
    text = ' '.join(re.sub(r'(?:/[^/\s:,\'=()]+)+/', '', a) for a in args)
    return (text if len(text) <= 420 else text[:400] + f' ... ({len(text)} characters)').replace('|', '\\|').replace('\n', ' ')


def covered(spans, a, b):
    """Seconds from a to b in which at least one of the spans ran."""
    total, at = 0.0, a
    for begin, end in sorted(spans):
        begin, end = max(begin, at), min(end, b)
        if end > begin:
            total, at = total + end - begin, end
    return total


def assemble_parts(stages, lines, calls):
    """"assemble" from its beginning to its end, as [name, begin, end]: one part follows the other, so nothing is left out.

    A part whose end left no mark is one with the next. Between two segments the stage of that name is only the moment
    until the next one begins, so the last is meant."""
    at = next((i for i in range(len(stages) - 2, -1, -1) if stages[i][1] == 'assemble'), None)
    if at is None:
        return []
    begin, end = stages[at][0], stages[at + 1][0]
    said = lambda text: next((t for t, line in lines if begin <= t <= end and text in line), None)
    cut = next((c['start'] for c in calls if c['program'] == 'filmcut' and c['args'][:1] == ['cut'] and begin <= c['start'] <= end), None)
    marks = [('before the app is told to stop', said('[demo-stack] stopping')),
             ('the stop of the app', said('[demo-stack] the container stopped') or said('[demo-stack] stopped')),
             ('takes, cards and openings', said('  timeline ')),
             ('captions and logo', cut),
             ('the cut', said('timing report')),
             ('pacing check, copies, end of the engine', end)]
    parts, names, last = [], [], begin
    for name, mark in marks:
        names.append(name)
        if mark is not None and mark >= last:
            parts.append([' + '.join(names), last, mark])
            names, last = [], mark
    return parts


def report(out):
    stages = [(float(t), name) for t, name in (l.split('\t') for l in read(out + '/stages.tsv').splitlines())]
    rows = load(out + '/usage.json', {}).get('rows', [])
    calls = [json.loads(l) for l in read(out + '/ffmpeg.jsonl').splitlines()]
    lines = [(float(t), line) for t, _, line in (l.partition('\t') for l in read(out + '/engine.tsv').split('\n') if l)]
    booking, fleet = load(out + '/booking.json', {}), load(out + '/fleet.json', {})
    figure = lambda v, unit='': '-' if v is None else f'{v:.1f}{unit}'

    print(f"# What recording \"{booking.get('film', '?')}\" cost\n")
    if stages and stages[-1][1] != 'end':   # "failed" closes the stage it failed in; a run that was killed has no such line
        print(f"**The recording failed in the stage \"{next((n for _, n in reversed(stages) if n != 'failed'), '?')}\".**\n")
    print(f"Film: {booking.get('filmSeconds') or '?'} s. Booked: {booking.get('cores') or '?'} cores, {booking.get('memMb') or '?'} MB. "
          f"The machine has {booking.get('machineCores', '?')} cores and its load was {booking.get('load', '?')} at the start. Renderer: {booking.get('renderer', '?')}, {os.path.basename(booking.get('engine', '?').removesuffix('/site/screenshots'))[:12]}.\n")
    if fleet:
        print('## Around the recording (fleet.sh)\n\n| Step | Seconds |\n|---|---|')
        for name, seconds in fleet.items():
            print(f'| {name} | {figure(seconds)} |')
        print()

    print('## Stages on the recording machine\n')
    print('"Run" is the booked part, "containers" the app under demo beside it. Memory is without the file cache, sampled once a second.\n')
    print('| Stage | Seconds | Run: cores on average | Run: peak MB | Containers: cores on average | Containers: peak MB |\n|---|---|---|---|---|---|')
    def line(name, a, b):
        within = [r for r in rows if a <= r[0] <= b]
        def cores(k):
            if len(within) < 2 or within[0][k] is None or within[-1][k] is None:
                return None
            return (within[-1][k] - within[0][k]) / (within[-1][0] - within[0][0])
        peak = lambda k: max((r[k] for r in within if r[k] is not None), default=None)
        mb = lambda v: '-' if v is None else v
        print(f'| {name} | {b - a:.1f} | {figure(cores(1))} | {mb(peak(2))} | {figure(cores(3))} | {mb(peak(4))} |')
    for (a, name), (b, _) in zip(stages, stages[1:]):
        line(name, a, b)
    if len(stages) > 1:
        line('**all**', stages[0][0], stages[-1][0])

    parts = assemble_parts(stages, lines, calls)
    if parts:
        spans = [(c['start'], c['start'] + c['seconds']) for c in calls]
        print('\n## The parts of "assemble"\n\n"In programs" is the time in which ffmpeg, ffprobe or filmcut ran; the rest is the engine, its browser or the app.\n')
        print('| Part | Seconds | In programs | The rest |\n|---|---|---|---|')
        for name, a, b in parts + [['**all**', parts[0][1], parts[-1][2]]]:
            ran = covered(spans, a, b)
            print(f'| {name} | {b - a:.1f} | {ran:.1f} | {b - a - ran:.1f} |')
    own = load(out + '/filmcut.json', {})
    if own.get('spent'):
        print('\n## filmcut\'s own report of the cut\n\nIts phases run side by side, so together they can take longer than the clock says.\n\n| Phase | Seconds |\n|---|---|')
        for name, seconds in own['spent'].items():
            print(f'| {"**by the clock**" if name == "clock" else name} | {seconds:.1f} |')
        print(f"\n{own.get('encoded', '?')} pictures encoded for {figure(own.get('seconds'), ' s')} of film, {figure(own['bytes'] / 1e6 if 'bytes' in own else None, ' MB')}; "
              f"at most {figure(own['peakMemory'] / 1e6 if own.get('peakMemory') else None, ' MB')} of memory.")

    print('\n## ffmpeg, ffprobe and filmcut\n\n| Program | Calls | Seconds | Processor seconds | Ended with an error |\n|---|---|---|---|---|')
    for program in ('ffmpeg', 'ffprobe', 'filmcut'):
        by = [c for c in calls if c['program'] == program]
        print(f"| {program} | {len(by)} | {sum(c['seconds'] for c in by):.1f} | {sum(c['cpu'] for c in by):.1f} | {sum(c['exit'] != 0 for c in by)} |")
    print('\nWhat the ffmpeg calls need:\n')
    needs = {}
    for c in calls:
        for group, names in features(c).items():
            for name in names:
                needs.setdefault(group, {}).setdefault(name, []).append(c)
    print('| Needed | Name | Calls |\n|---|---|---|')
    for group in ('input', 'filter', 'encoder', 'output'):
        for name, by in sorted(needs.get(group, {}).items(), key=lambda kv: -len(kv[1])):
            print(f"| {group} | {name} | {len(by)} |")
    print('\nIn order:\n\n| Stage | Program | Seconds | Processor seconds | Peak MB | Exit | Arguments |\n|---|---|---|---|---|---|---|')
    for c in sorted(calls, key=lambda c: c['start']):
        stage = next((name for t, name in reversed(stages) if t <= c['start']), '?')
        print(f"| {stage} | {c['program']} | {c['seconds']:.1f} | {c['cpu']:.1f} | {c['peakMb']:.0f} | {c['exit']} | `{short(c['args'])}` |")


if __name__ == '__main__':
    called = os.path.basename(sys.argv[0])
    if called in ('ffmpeg', 'ffprobe', 'filmcut'):
        run_recorded(called, sys.argv[1:])
    elif sys.argv[1:2] == ['sample'] and len(sys.argv) == 4:
        sample(*sys.argv[2:])
    elif sys.argv[1:2] == ['report'] and len(sys.argv) == 3:
        report(sys.argv[2])
    else:
        sys.exit(__doc__)
