# Left rail — design record

`SPEC.md` is the **spec v11** that the rail code cites (`spec v11 §2.3`, `§6`, …): the three lenses
(Inbox, Desktops, Projects), the node model, keyboard and screen-reader contract, visual design,
backend work (B1–B11) and the phase plan (§12). `IMPL-NOTES.md` holds the round-11 review notes to
apply while implementing.

`CHANGES-v11.md` maps every round-10 finding to a change; `mockup.html` renders the `mockup-*.png`
files; `NVDA-1c-ii.md` is the screen-reader walk for phase 1c-ii; `research-t3code.md` is what §10 took
from T3 Code. The earlier revisions (`CHANGES-v2.md` … `CHANGES-v10.md`), every review round under
`reviews/` and the review harness were removed once v11 folded them in; `git log -- docs/design/left-rail`
recovers them.

The lens the spec calls **Sessions** is labelled **Desktops** in the app since 2026-12-22: it lists desktops. Its id stays
`sessions` (stored setting, element ids). A desktop's row leads with the project its terminals work in, then the desktop's
own name (`DesktopRow.svelte`); the spec's §4 drawings show the name alone.

This used to live in `test-results/sidebar-design/` on one machine, which is gitignored — nothing
here was in version control until it moved.
