#!/usr/bin/env python3
"""Turns the runs' evidence into what the judges get: evidence.md (all four) and labelled picture sheets (those who see).

usage: judge-evidence.py claude|agy <outdir> <run dir>...     a later run dir replaces the tasks of an earlier one

It only shortens: long answers and the lines around them, the runner's temporary paths, one line per row of small
panel labels. It adds no opinion. Read the result before it goes to anyone outside.
"""
import glob, os, re, sys
from PIL import Image, ImageDraw, ImageFont

agent, out, runs = sys.argv[1], sys.argv[2], sys.argv[3:]
ABOUT = {'claude': {'panel': '/claude', 'product': 'Claude Code', 'version': '2.1.358', 'model': 'Haiku 5.5'},
         'agy': {'panel': '/acp', 'product': 'Antigravity CLI (agy)', 'version': '1.6.6', 'model': 'Gemini 4 Neon, high'}}[agent]
here = os.path.dirname(os.path.abspath(__file__))
os.makedirs(out, exist_ok=True)
TITLES = {1: 'Fix a bug, with edits to approve', 2: 'Approve a plan', 3: 'Answer several questions', 4: 'Paste a screenshot',
          5: 'Interrupt and redirect', 6: "Pick up yesterday's session", 7: 'Follow subagents', 8: 'A very long chat',
          9: 'An expired sign-in and a limit (mocked)'}
dirs = {}
for r in runs:
    for d in glob.glob(os.path.join(r, 'task*-*')):
        m = re.fullmatch(r'task(\d)-(panel|terminal)', os.path.basename(d))
        if m: dirs[int(m[1]), m[2]] = d
missing = [k for k in ((t, s) for t in TITLES for s in ('panel', 'terminal')) if k not in dirs]
if missing: sys.exit(f'no evidence for {missing}')

def clean(s):
    s = re.sub(r'/tmp/fr\.\w+/t/(?:beagleterm-demo|claude-summit-\w+/terminal)/home', '~', s)
    s = re.sub(r'/tmp/fr\.\w+/t/beagleterm-demo/data', '<app data>', s)
    return re.sub(r'tmux focus-events off.*| · Claude (Ultra|Max|Pro)\b', '', s)

def shorten(lines, panel):
    lines = [l.rstrip()[:220] for l in lines if l.strip() and not re.fullmatch(r'[\s─▔╌]+', l)]
    if panel:   # the small labels of the panel's header, one per line in the page's text, on one line
        rows = []
        for l in lines:
            if len(l) < 28 and rows and rows[-1][1]: rows[-1][0] += ' | ' + l
            else: rows.append([l, len(l) < 28])
        lines = [r[0] for r in rows]
    if len(lines) > 46: lines = lines[:22] + [f'[... {len(lines) - 44} lines left out here to keep this file short ...]'] + lines[-22:]
    return lines

def log(d, panel):
    res, block = [], None
    for l in clean(open(os.path.join(d, 'log.md'), encoding='utf-8').read()).split('\n'):
        if l.startswith('```'):
            if block is None: block = []
            else: res += ['```text', *shorten(block, panel), '```']; block = None
        elif block is not None: block.append(l)
        elif l.strip() and not re.search(r'Turn ([2-9]|1\d|2[0-4]):|^- [\d.]+s the turn is over$', l):
            res.append(l.replace('# Task', '### Task', 1) if l.startswith('# ') else l.replace('## ', '#### ', 1) if l.startswith('## ') else l)
    # a repeated accessibility tree says nothing new about the header
    return re.sub(r'(?m)^ +- option .*\n', '', '\n'.join(res))

def read(name): return open(os.path.join(here, name), encoding='utf-8').read()
parts = [read('judge-intro.md').format(**ABOUT, notes=read(f'judge-notes-{agent}.md').rstrip())]
for t, title in TITLES.items():
    parts.append(f'\n## Task {t}: {title}\n')
    for s in ('panel', 'terminal'): parts.append(log(dirs[t, s], s == 'panel') + '\n')
text = '\n'.join(parts)
open(os.path.join(out, 'evidence.md'), 'w', encoding='utf-8').write(text)

W, H, BAR = 960, 600, 34
font = ImageFont.load_default(20)
def sheet(name, shots):
    im = Image.new('RGB', (W * 2, (H + BAR) * ((len(shots) + 1) // 2)), 'white')
    for i, (label, f) in enumerate(shots):
        x, y = (i % 2) * W, (i // 2) * (H + BAR)
        ImageDraw.Draw(im).text((x + 8, y + 5), label, fill='black', font=font)
        im.paste(Image.open(f).convert('RGB').resize((W, H), Image.LANCZOS), (x, y + BAR))
    im.save(os.path.join(out, name + '.png'))
for t, title in TITLES.items():
    p, q = (sorted(glob.glob(os.path.join(dirs[t, s], '*.png'))) for s in ('panel', 'terminal'))
    q = [f for f in q if 'trust-question' not in f]
    def pick(fs, n): return fs if len(fs) <= n else [fs[round(i * (len(fs) - 1) / (n - 1))] for i in range(n)]
    lab = lambda s, f: (f'Task {t} {s}: {os.path.basename(f)[3:-4]}', f)
    a, b = pick(p, 4), pick(q, 4); n = max(len(a), len(b)); shots = []
    for i in range(n): shots += [lab('PANEL', a[min(i, len(a) - 1)]), lab('TERMINAL', b[min(i, len(b) - 1)])]
    sheet(f'task{t}', shots)
print(f'{len(text) // 1024} KB of text, {len(TITLES)} sheets in {out}')
