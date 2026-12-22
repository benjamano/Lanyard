# Lanyard UI

Lanyard's own design system. Pages built from it don't use Fluent UI at all; pages that haven't moved
yet still render Fluent components, which a bridge layer dresses in the same palette, type and radii.
See every token and component live at **`/design`** in the running app.

## Preview: two looks side by side

The new look is opt-in, per browser, until it replaces the classic one. `UiPreference` (cookie
`lanyard.look`) decides which layout `Routes.razor` uses and whether `lanyard-ui.css` is loaded at all, so
the classic look never sees any of this. Pages are shared; only these differ:

| | New look | Classic |
|---|---|---|
| Layout | `MainLayout` + `Shell/` | `ClassicLayout`, `NavMenu`, `MobileNavMenu`, `Footer` |
| Home | `StaffHome` | `ClassicStaffHome` |
| Sign in | `NewLogin`, `AuthPageShell` | `ClassicLogin`, `ClassicAuthPageShell` |

**A new page or menu item needs adding to both menus** (`Shell/AppSidebar.razor` and `NavMenu.razor`).
Until the classic look goes, shared pages must not use `Ly*` components: their styles aren't loaded there.
To retire it, delete the Classic column, `UiPreference` and the `Look.IsNew` branches.

## Principles

- **Neutral first.** Surfaces, borders and text are neutrals. The accent - the company's brand colour -
  marks one thing at a time: the primary action, the current page, focus. Never decoration.
- **Status colours mean status.** Success, warning, danger and info only ever describe state.
- **Hairlines, not shadows.** Cards are separated by 1px borders; shadows are for things that float
  (menus, the search palette, dialogs).
- **Quiet type.** Inter, 14px body, sentence case everywhere, tight tracking on headings, tabular
  figures for numbers (`.ly-num`). Titles (pages and dialogs), big numbers and the name on a badge,
  and nothing else, are in the display face, Outfit (`--ly-font-display`): `LyPageHeader`, `LyStat`
  and dialog titles use it already, any `<h1>` gets it, and `.ly-display` puts it on a title or
  figure that is none of those. Titles are 650 at -0.02em, numbers 600 at -0.015em.
- **Phone is a first-class layout,** not a squashed desktop one. Check both, in light and dark.

## Where things live

| What | Where |
|---|---|
| Tokens, base styles, component CSS, app shell, Fluent bridge | `wwwroot/css/lanyard-ui.css` |
| Components (`Ly*`) | `Components/UI/` (imported everywhere through `_Imports.razor`) |
| Icons | `LyIcons.cs`, generated from Lucide - see below |
| App shell: sidebar, top bar, search palette, phone tab bar | `Components/Layout/Staff/Shell/` |
| Typefaces | `wwwroot/lib/inter/5.3.0/` (Inter, text) and `wwwroot/lib/outfit/5.3.1/` (Outfit, titles and big numbers); both OFL |

The accent is set at runtime: `statusBarColor.js` writes `--ly-accent` and a readable `--ly-on-accent`
onto `<html>` whenever the company colour is applied. Dark mode follows `body[data-theme]` (set by the
theme service) and `html[data-app-theme]` (set before first paint by `bootCloak.js`).

## Components

| Component | Use it for |
|---|---|
| `LyButton` | Every button and button-styled link (`Href`). `Variant` Primary / Secondary / Ghost / Danger, `Size`, `Icon`, `IconEnd`, `Loading`. Icon-only buttons need `AriaLabel`. |
| `LyIcon` | A Lucide icon by name, inheriting text colour. |
| `LyCard` | A surface. `Title`, `Description`, `Actions`, `Footer`; `Flush` for lists and tables; `Href` to make the card a link. |
| `LyPageHeader` | The top of a page: `Eyebrow`, `Title`, `Description`, `Actions`. |
| `LyStat` | One number with its label and hint. |
| `LyBadge` | Short status text. `Tone`, `Dot`. |
| `LyAlert` | An inline message. `Tone`, `Title`. |
| `LyEmptyState` | What an empty list says, and what to do about it. |
| `LyTextField`, `LySelect`, `LyCheckbox` | Native form controls: they post with plain HTML forms and autofill. `LyCheckbox Switch="true"` for toggles. |
| `LySegmented` | A small set of mutually exclusive options (Week / Day / List). |
| `LyAvatar`, `LyKbd` | Initials on a stable colour; a keyboard key. |
| `LyUndoToast` | "Deleted. Undo", once, in the shell. Pages never render it: they call `_undoService` (see below). |

CSS-only patterns: `.ly-list` / `.ly-list-row` (rows in a card), `.ly-table`, `.ly-grid--2/3/4`,
`.ly-stack`, `.ly-row`, `.ly-skeleton`, `.ly-progress`, `.ly-count`, `.ly-container` (max-width page body).

## Undo instead of "Are you sure?"

Taking one small thing off a list (an announcement, a song from a playlist, a holiday) doesn't ask
first. The row leaves the screen, the toast says what happened and offers **Undo** for eight seconds
(Ctrl+Z presses it too), and the change is only saved when the toast goes. Nothing is saved and nobody
is told in between, so Undo never has anything to reverse: the action simply doesn't happen.

| Undo toast | Dialog first |
|---|---|
| One row, and nothing else goes with it | It takes other things with it (a course and its assignments, a playlist, a user) |
| Someone could add it again in a minute | It can't be got back (files, accounts, passkeys, messages erased for everyone) |
| | It starts something or tells people (publish the rota, copy a week) |
| | The dialog explains a consequence instead of only asking |

Nothing inside a dialog can use it: a modal dialog switches off everything behind it, the toast
included. Close the dialog with a result and let the page do it, as `AddEditMusicDaypartDialog` does.

The recipe (`RotaHolidays.razor` is the shortest real one):

```csharp
if (_undoService.IsAvailable)   // false in the classic look and on kiosk and clock-in screens
{
    if (!_undoService.Hold(
        $"Removed {holiday.Name}",                                         // what the toast says
        UndoKey.For<RotaHoliday>(holiday.Id),                              // marks the row as on its way out
        () => _holidayService.RemoveHolidayAsync(scope, holiday.Id, userId), // runs when the toast goes
        $"Couldn't remove {holiday.Name}",                                 // shown with the service's reason if that fails
        EventCallback.Factory.Create(this, LoadAsync)))                    // after Undo, or a failure: load the list again
    {
        return;                                                            // a double-click: see rule 4
    }

    holidays.Remove(holiday);                                              // off the screen now
    return;
}

// ...then whatever the classic look has always done: a dialog, or asking on the row.
```

Four rules keep it honest:

1. **Loads leave held rows out**, or a reload inside the eight seconds brings the row back:
   `.Where(x => !_undoService.IsHeld(UndoKey.For<RotaHoliday>(x.Id)))`.
2. **Flush before anything else changes the same list**: `await _undoService.FlushAsync();` at the top
   of the add, edit, move and bulk handlers. Until it is saved the row still exists, so it would
   count towards an order, a clash check or a limit.
3. **The held call only touches services**, with everything it needs captured beforehand. It can run
   after the page has gone: leaving the page, closing the tab and stopping the server all carry it
   out instead of dropping it.
4. **When `Hold` returns false, leave the row where it is.** It does for one click or key press
   landing twice: the row is already on its way out, or this is a second removal within half a second
   of the last (`UndoService.RepeatGuard`). The list has moved up by then, so the second click of a
   double-click lands on the next row, and taking it would save the first removal for good.

A page whose tabs read the same rows flushes when the tab changes, as `TrainingDashboard.razor` does:
changing tab isn't a navigation, so nothing else would.

If the service can refuse for a reason the page can already see (a voice preset announcements still
use), check that first and take the dialog path, so the refusal isn't news eight seconds later.

Resting the pointer or the keyboard on the toast stops its clock, and so does anything that covers it
(an open dialog), for a minute at most in all (`UndoService.LongestPause`). `LyLeaveGuard` tells the
toast while it is asking "Leave without saving?", so choosing Stay keeps Undo. `UndoService.Window`
and `--ly-undo-window` in `lanyard-ui.css` have to match. The toast lifts itself above a save bar and above the Music page's small player; anything else
that sits along the bottom of a page needs a line beside those two in the CSS.

## Moving a page off Fluent

1. Replace `FluentCard`, `FluentButton`, `FluentText`, `FluentStack`, `FluentBadge`, `FluentMessageBar`
   with the `Ly*` equivalents and plain elements with the layout classes above.
2. Wrap the page in `<div class="ly-container">` and start it with `LyPageHeader`.
3. Check it at 390px and 1440px, in light and dark.
4. When nothing renders a Fluent component any more, delete its lines from the bridge (section 4 of
   `lanyard-ui.css`).

Dialogs, toasts (all but the Undo toast), the data grid and the date picker still come from Fluent; the bridge styles them.

## Icons

`LyIcons.cs` is generated from the `lucide-static` npm package (ISC licence) so icons render inline
with no extra requests. To add one, find its name at https://lucide.dev/icons, add it to the list in
`tools/generate-icons.mjs`, then:

```bash
npm pack lucide-static@1.86.0 && tar -xzf lucide-static-1.86.0.tgz
node Components/UI/tools/generate-icons.mjs package/icon-nodes.json Components/UI/LyIcons.cs
```
