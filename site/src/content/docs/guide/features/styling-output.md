---
title: Styling your output
description: How to highlight rows and cells in BeagleTerm's object results with Strata CSS without changing your scripts.
---

When a command returns structured objects instead of plain text, BeagleTerm can style the rows and cells with a stylesheet you keep in settings. It uses a CSS dialect called **Strata CSS**. Because the rules live in BeagleTerm instead of your scripts, you can highlight what matters without touching the tools you run.

Only object results, the ones with the **Grid** / **Styled** / **Text** switch above the output, can be styled. Plain text printed by a program doesn't have that switch.

If you'd rather try styling before writing a script, open the app menu (`≡`), go to **Settings** > **Object styles**, and click **Insert an example** while the **Stylesheet** box is empty. That loads five starter rules (for processes, services, files, and a bold first column). Close **Settings**, run `Get-Process` in the command bar, and click **Styled**. Busy processes over 100 CPU seconds turn bold and red.

## Highlighting a failed deploy

Say you're checking recent deploys from a script. One service failed and another ran slowly, yet every row looks the same in a plain table. Save this PowerShell script as `deploys.ps1` so you can style that output. Each object sets `PSTypeName = 'Deploy'` to give it a custom type name your rules can match.

```powershell
@(
  @{ Service = 'accounts'; Status = 'ok';     Seconds = 31 }
  @{ Service = 'payments'; Status = 'failed'; Seconds = 37 }
  @{ Service = 'reports';  Status = 'ok';     Seconds = 96 }
  @{ Service = 'search';   Status = 'ok';     Seconds = 41 }
) | ForEach-Object {
  [pscustomobject]@{
    PSTypeName = 'Deploy'
    Service    = $_.Service
    Status     = $_.Status
    Seconds    = $_.Seconds
  }
}
```

1. Run `./deploys.ps1` in the command bar (where you type commands). You'll get a four-row table.
2. Click **Styled** in the **Grid** / **Styled** / **Text** switch above the result. The rows still look plain because no rules match `Deploy` yet.
3. Open the app menu (`≡`) > **Settings** > **Object styles**, and add this rule in the **Stylesheet** box so the failed row stands out:

   ```css
   Deploy[Status="failed"] { color: red; font-weight: bold; }
   ```

   BeagleTerm checks the stylesheet as you type. Below the box it shows `No problems.` when your rules are valid, or the line and column of a mistake: for example, `4:10 Unknown property 'colr' — the declaration was ignored`. Valid rules still apply when another line has an error, and the result itself shows a notice like `1 stylesheet error`.
4. Close **Settings**. The `payments` row is already bold and red on screen because BeagleTerm applies the rule live without running `./deploys.ps1` again.
5. Next, color healthy statuses green and flag deploys slower than 60 seconds by reopening **Settings** > **Object styles** and adding two cell-level rules:

   ```css
   Deploy[Status="ok"] Cell.Status { color: green; }
   Deploy[Seconds > 60] Cell.Seconds { color: black; background: yellow; }
   ```

![BeagleTerm applying CSS to show the failed payments row in bold red and times over 60 seconds in yellow](film:your-own-look)

## Open a type styled every time

If you don't want to click **Styled** each time you run `./deploys.ps1`, open **Settings** > **Object styles**, go to **View per type**, and add `Deploy` set to **Styled**. Future `Deploy` results will open styled automatically. Above that list, **Show results as** sets the default view for all object results and starts on **Grid** when you install BeagleTerm.

**View per type** expects an object's full type name. A built-in type has a long one, like `System.Diagnostics.Process`, while a custom type your script names with `PSTypeName`, like `Deploy`, is already its full name. If you aren't sure what a command returns, switch the result to **Grid** and click the `i` button on a row to open its details and read the full type name.

## How rules and type names work

A Strata CSS rule matches an object by its type name, filters on its properties in brackets, and optionally targets one column's cell:

- The element name (`Deploy`, `Process`, or `FileInfo`) is the object's type name. Unlike **View per type**, a rule only needs the last part, so `Process` matches `System.Diagnostics.Process`. (If you need to check a type name, switch the result to **Grid** and click the `i` button on a row.)
- Bracketed attributes match property values: `=` checks exact text or numbers (such as `Deploy[Status="failed"]` or `Deploy[Seconds=41]`), while `>` and `<` compare numbers (such as `Deploy[Seconds > 60]`).
- `Cell.Seconds` targets the cell in the `Seconds` column, and `Cell:first-child` targets the first column.
- When two rules of the same kind set the same property, the one further down in the stylesheet wins.

You can try a rule on a built-in type without saving a script. Run `Get-Process` and add this rule to flag processes over 100 CPU seconds (processor seconds used since they started):

```css
Process[CPU > 100] { color: red; }
```

## Supported properties and colors

Named colors like `red`, `green`, and `yellow` use your terminal theme's own palette, so they adapt when you switch themes. You can also write hex colors like `#ff8800`. Strata CSS only styles command results. If you want to change the look of the BeagleTerm window or pick a terminal theme, open **Settings** > **Appearance**.

Strata CSS supports `color`, `background`, `font-weight`, `font-style`, `text-decoration`, `text-align`, `wrap`, `overflow`, `padding`, `border`, `width` (along with `min-width` and `max-width`), and `display: none` to hide a column or row. A few values worth knowing:

- `border: solid` draws a line around the cell.
- `wrap: nowrap` keeps a value on one line.
- `padding: 1` also adds a line above and below, so the row gets taller.

Any other property is ignored and named below the **Stylesheet** box.

## Changing or removing a rule

Edit or delete a rule in **Settings** > **Object styles** whenever you want to adjust or drop a style. BeagleTerm updates results already on screen without re-running the command. You can also click **Grid** or **Text** above a result to switch out of styled view.

If a rule isn't matching or changing a row, check three things:

- **Syntax or property errors:** Look below the **Stylesheet** box for a line-and-column error. Other valid rules still apply, and the result itself shows a notice like `1 stylesheet error`.
- **A later rule overriding it:** When two rules of the same kind set the same property, the one further down wins.
- **Type name or filter syntax:** Switch the result to **Grid**, click the `i` button on a row to check its type name, and compare your rule against [How rules and type names work](#how-rules-and-type-names-work).

## Styled view versus Grid

**Grid** and **Styled** serve different jobs. **Grid** gives you filtering, sorting, checkboxes, and row buttons (see [Live output](../../features/live-output/)), while **Styled** is built for reading.

## Limits and ended sessions

Stylesheets and styled results have fixed size limits:

- A stylesheet can be at most 49,152 characters long.
- Script objects show at most 16 columns (the first 16 properties; the `i` row details in **Grid** still list all of them).
- A styled result shows at most 2,000 rows (larger results say `showing the first 2000`), 64 columns, and 512 characters per cell.

A styled result also depends on the shell session that made it. If that session is gone, BeagleTerm tells you which rows it no longer has, and you can switch to **Grid** or **Text** instead.
