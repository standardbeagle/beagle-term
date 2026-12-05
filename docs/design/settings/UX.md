# Settings screen: one way to show, change, add and delete

Every page of Settings is built from the kit in
`src/BeagleTerm.Frontend/src/lib/components/settings/kit/`. A new page or a new setting
uses these parts; it does not style its own buttons or invent its own add/edit flow.

## Two kinds of setting

**Scalar settings** (a position, a policy, a font, a switch) apply as soon as they change.
They have no Save button. Each one is a `SettingRow`:

- the label on the left names the control (`aria-labelledby`), and the description
  describes it (`aria-describedby`); the row passes both ids to the control;
- a setting changed from its default shows the accent rule and **↺ Reset**, with the
  default in the tooltip. Built-in and contributed settings behave the same way, so
  "what did I change?" has one answer;
- controls are chosen by shape:
  - on/off is a `Switch`, never an "Off | On" pair;
  - 2–5 short options are `Segmented` (one tab stop, arrow keys move and select);
  - options that each need a sentence are a `RadioList`;
  - more options than that are a `<select>`;
  - free text is committed on change, not on every keystroke.

**Collections** (secrets, imported colour schemes, and later connections, resume rules
and similar) use `CollectionEditor`, which owns create, read, update and delete:

| Concern | Rule |
| --- | --- |
| Add | The primary button sits at the top of the list, and the new-item editor opens directly under it. |
| Edit | Opens in place of the row, never at the bottom of the page. One editor is open at a time. |
| Validation | Format problems show as you type. "Required" problems wait for the first Save. Save stays enabled, says how many fields need attention, and focuses the first one. |
| Server refusal | Shown next to Save. The editor stays open. Sensitive input (a secret value) is cleared. |
| Delete | Asks in place, names the item, says what cannot be undone, and puts focus on **Keep**. A list that can restore an item deletes at once and offers **Undo** instead. |
| Escape | Cancels the editor or the confirmation it is in, never the whole screen. |
| Unsaved changes | Closing Settings (× or Escape) or switching page with typed changes asks first (`unsaved`). An untouched editor just closes. A click on the backdrop does nothing: it never closes a screen that holds typed input. |
| Search | Appears once a list is long enough to need it (6 items). |
| Feedback | "Saved X" / "Deleted X" is announced on a polite live region, and focus returns to where the user was. |

## Look

`settings-kit.css` holds the shared classes:

- `sk-btn` is the default button. `sk-btn-primary` marks the one thing a view is for (Add, Save). `sk-btn-danger` is used only at the moment of confirming a delete. `sk-btn-quiet` is for row actions.
- `sk-input` and `sk-select` are the form controls.
- `sk-error`, `sk-warn` and `sk-hint` are the message styles.
- `sk-chip` and `sk-badge` are the small labels.

Rows switch to one column when the dialog is narrow, through a container query on the page body.

## What this replaced

The pages had grown one at a time and had drifted apart. These were the problems:

- Every button had the same weight, so Save, Edit and Delete looked identical.
- A row's edit form opened at the bottom of the page, away from the row.
- Escape or a backdrop click closed Settings and silently threw away a half-typed secret.
- An invalid form disabled Save without saying why.
- The value field used its placeholder as its instructions.
- A typed host was stored exactly as written. `wsl:Ubuntu` (the old placeholder) and `user@host` with no port never match a connection key, so the secret silently reached nothing. Hosts are now normalized (`normalizeHostKey`), and a host BeagleTerm has never connected to gets a warning.
- On/off settings were segmented pairs. Segmented groups were one tab stop per button and ignored the arrow keys.
- Only contributed settings had reset-to-default.
- `secrets` was not a category `settingsDialog.open` could open at.
