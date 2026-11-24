# NVDA checklist — phase 1c-ii (Open desktops tree, child rows, rail keys)

Manual pass with NVDA (latest) + the installed app or the dev build in Edge/WebView2. Mark each
line pass/fail and note what NVDA actually said. Setup: two desktops; desktop 1 has two shells,
one running `Start-Sleep 600`; desktop 2 is open (active). Speech viewer on (NVDA menu > Tools).

## Entering the rail

- [ ] From the command input, Ctrl+Shift+B. NVDA switches to focus mode and says the tree:
      "Open desktops, tree" then the open desktop's row: "<name>, Enter to open, Delete to close,
      selected, collapsed (or no state when it has no children), 2 of 2, level 1".
- [ ] Tab from the command input backwards (Shift+Tab until the rail) lands on the SAME row
      (one tab stop, roving), not the first row.
- [ ] Nothing inside a row is announced as a separate focus stop (no "button" for close/more).

## Moving

- [ ] Up/Down move one row and announce each; Home/End go to first/last row.
- [ ] On desktop 1 (has children): "collapsed". Right: "expanded". Right again: first child,
      "build, shell, ..., Enter to open., 1 of 2, level 2".
- [ ] The running shell's child says "working" in its name, and its age ("4m") when over a minute.
- [ ] Left on a child returns to its desktop row ("level 1"). Left again: "collapsed".
- [ ] Space on a desktop row toggles expanded/collapsed and NVDA announces the new state.
- [ ] Desktop 1's row name includes its counts ("1 working") and does NOT repeat "working" twice.

## Opening

- [ ] Enter on desktop 1: the desktop switches and focus lands in its command input (NVDA says
      the edit field). Ctrl+Shift+B returns to desktop 1's row, not the top of the tree.
- [ ] Ctrl+Enter on a row opens the desktop and focus stays on the row (NVDA re-reads the row,
      now "selected").
- [ ] Enter on a child of a background desktop switches to that desktop and focuses its input.
- [ ] Esc on any row returns to where Ctrl+Shift+B came from.

## Destructive keys (Rule 1)

- [ ] Ctrl+W on a CHILD row: nothing closes. NVDA reads the notice once: "Ctrl+W closes a
      desktop. Focus a desktop row to do that." A second Ctrl+W says nothing.
- [ ] Delete on a child: same, its own one-time notice.
- [ ] Ctrl+Left/Right/Up/Down on a row: nothing happens, no desktop switch, nothing announced.
- [ ] Delete on a BACKGROUND desktop row closes that desktop (not the open one). NVDA reads the
      toast once from the live region: 'Closed "<name>". 1 terminal keeps working.' Focus moves
      to the next surviving desktop row and NVDA announces it.
- [ ] Ctrl+Z on a row brings the last closed desktop back (the toast's Undo).

## Rename (Rule 2)

- [ ] F2 on a desktop row opens the rename field; NVDA says "edit". Left/Right/Home/End,
      Ctrl+Left/Right (word), Delete, Backspace edit text and are NOT taken by the rail.
- [ ] Ctrl+W in the rename field does nothing (no desktop closes, no browser close).
- [ ] Enter commits, Esc cancels; focus returns to the row.
- [ ] F2 on a child row does nothing.

## Live region

- [ ] The toast text is spoken once, politely (does not interrupt typing).
- [ ] The Undo button in the toast is reachable by mouse; keyboard users have Ctrl+Z (by design,
      the toast is not a focus stop). Confirm NVDA does not announce the toast twice.

## Collapsed rail

- [ ] Ctrl+B to collapse. The tree still has the rows; no "expanded/collapsed" is announced and
      no children are reachable. Expand again: previous expansion is back.

## Help

- [ ] F1 (keybindings help) lists a "Rail" section with "Ctrl+Shift+B to enter".
