# Lanyard UI

Lanyard's own design system. Pages built from it don't use Fluent UI at all; pages that haven't moved
yet still render Fluent components, which a bridge layer dresses in the same palette, type and radii.
See every token and component live at **`/design`** in the running app.

## Two looks side by side

The new look is the default. A browser can still choose the classic one (cookie value `classic`) until it is removed; pages a kiosk opens by itself (`/kiosk`, `/video-publisher`) stay classic unless the cookie says `new`. `UiPreference` (cookie
`lanyard.look`) decides which layout `Routes.razor` uses and whether `lanyard-ui.css` is loaded at all, so
the classic look never sees any of this. Pages are shared; only these differ:

| | New look | Classic |
|---|---|---|
| Layout | `MainLayout` + `Shell/` | `ClassicLayout`, `NavMenu`, `MobileNavMenu`, `Footer` |
| Home | `StaffHome` | `ClassicStaffHome` |
| Sign in | `NewLogin`, `AuthPageShell` | `ClassicLogin`, `ClassicAuthPageShell` |

**A new page or menu item needs adding to both menus** (`Shell/AppSidebar.razor` and `NavMenu.razor`).
A Rota, Bookings or People page that is set up once goes in `Shell/SetUpPages.cs` instead of `AppSidebar.razor`, which puts it on
that area's Settings page. Never one that carries a count.
Until the classic look goes, shared pages must not use `Ly*` components: their styles aren't loaded there.
The exception is `LyWidget`, the frame for dashboard widgets. Its styles are in `css/dashboard-widgets.css`, which every
page loads, kiosk pages included. Inside it, only `LyBadge` and `LyIcon` are styled as well.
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
| `LyPageHeader` | The top of a page: `Title`, `Description`, `Actions`, and `Context` (a back link, or the page name when the title is data). |
| `LyPageBar` | The top of a manager's page in one row: dates or title, filters (`View`), a "..." menu of `LyBarItem`s with Help last, and one main button. The filters open as a sheet on a phone and sit in the row from 1100px. |
| `LyPendingBar` | One thing waiting to be finished ("37 unpublished changes", Publish), above the tab bar. Below 1100px only: on a wide screen put the same button in `LyPageBar`'s `Extra`. |
| `LyStat` | One number with its label and hint. |
| `LyBadge` | Short status text. `Tone`, `Dot`. |
| `LyAlert` | An inline message. `Tone`, `Title`. |
| `LyEmptyState` | What an empty list says, and what to do about it. |
| `LyTextField`, `LySelect`, `LyCheckbox` | Native form controls: they post with plain HTML forms and autofill. `LyCheckbox Switch="true"` for toggles. |
| `LySegmented` | A small set of mutually exclusive options (Week / Day / List). `Fill` makes it a page's own sections: equal widths, 44px tall on a phone, three at most so the row never has to scroll (My shifts). `CountFor` puts a number on one. `Outlined` is a view switch (List / Calendar) for a page that already has a `Fill` row: bordered, and icons only on a phone. |
| `LyAvatar`, `LyKbd` | Initials on a stable colour; a keyboard key. |
| `LyUndoToast` | "Deleted. Undo", once, in the shell. Pages never render it: they call `_undoService` (see below). |
| `LyMessages` | "Shift added.", "Couldn't save the shift": every ordinary message, once, in the shell. Pages never render it: they call `_toastService.ShowSuccess`, `ShowError`, `ShowWarning` or `ShowInfo`. It uses the Undo toast's pill and stacks above it, a save bar, the small music player and the bars pages keep along the bottom (`BARS` in `lyMessages.js`; a new one needs `data-ly-bottom-bar`), and moves into a dialog while one is open so it can still be closed. Errors stay until they are closed. The classic look keeps Fluent's toast. |
| `LySections`, `LySection` | The sections of a long dialog or page, one open at a time: a list down the side on a wide screen, and below 1100px a button naming the open section that opens the list from the bottom of the screen. `Across` puts the list along the top on a wide screen (tables); `Height` for a dialog; `Deferred` on a section draws it only while it's open. In the classic look it's Fluent's tabs. On a page, `Query="section"` keeps the open one in the address, so Back goes through them and a link opens the same one (`IdPrefix` for what the ids start with that the address leaves out); a page that opens a section itself calls `OpenAsync`. Use it for four or more sections, or names that don't fit side by side on a phone. |
| `LySectionNav` | The same button and list for jumping down one long form. Hidden from 1100px. |
| `LySkeleton` | What is on its way while a page, a card or a dialog loads, as flat blocks in its shape. `Shape` Rows / Table / Fields / Lines / Tiles, `Count`, `Leading` (rows with an avatar or icon), `Card` (draws the card too). See Motion. |
| `LyLoading` | The same, in a component both looks share: the skeleton in the new look, its own content (the classic spinner) in the classic one. |
| `LyRoll` | A number that rolls to its next value when it changes. `Pop` for a count that isn't always there. See Motion. |
| `LyReconnect` | "Reconnecting…" along the top when the connection drops. Once, in `App.razor`. |

CSS-only patterns: `.ly-list` / `.ly-list-row` (rows in a card), `.ly-table`, `.ly-grid--2/3/4`,
`.ly-stack`, `.ly-row`, `.ly-skeleton` (one block of a skeleton), `.ly-progress`, `.ly-count`,
`.ly-container` (max-width page body).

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
another tab of the same page leaves the toast alone, so nothing else would.

If the service can refuse for a reason the page can already see (a voice preset announcements still
use), check that first and take the dialog path, so the refusal isn't news eight seconds later.

Resting the pointer or the keyboard on the toast stops its clock, and so does anything that covers it
(an open dialog), for a minute at most in all (`UndoService.LongestPause`). `LyLeaveGuard` tells the
toast while it is asking "Leave without saving?", so choosing Stay keeps Undo. `UndoService.Window`
and `--ly-undo-window` in `lanyard-ui.css` have to match. The toast lifts itself above a save bar and above the Music page's small player; anything else
that sits along the bottom of a page needs a line beside those two in the CSS.

## Tabs in the address

A page's tabs go in its address: `Query` on `LySections`, or a `SectionMoves` where the tabs are anything
else (`GoTo("view", key)`, and `IsOlder` when the address changes, as in `OperationsAlerts.razor`). The page then has its parameters set again each time one is
chosen, so `OnParametersSetAsync` must load only when what it loads by (the location, the dates) has changed, or
it puts back what somebody has typed. `LyLeaveGuard` doesn't ask about a move between `section`, `tab` or `topic`
on the same page. Filters stay out of the address unless the page already had them there.

## Motion

Blazor changes a page in one step: a row is there, then it isn't. `lanyardShell.js` shows the step
instead, so a page only marks what should move. All of it stands still when the device asks for
reduced motion. `/design` has each one to try.

**Rows slide.** `data-ly-flow` on a list's container and `@key` on each row:

```razor
<ul class="ly-list" data-ly-flow>
    @foreach (RotaHoliday holiday in holidays)
    {
        <li @key="holiday.Id" class="ly-list-row">...</li>
    }
</ul>
```

When a row leaves, arrives or changes place, the rows that are still there slide to where they now
belong, a new row fades in, and the list's height follows, so whatever is under the list moves with
it. Three things to know:

- **No `@key`, no slide.** Without one Blazor reuses the first rows for the contents of the next
  ones, and nothing in the page says which row moved. The key is the thing's id, never its index.
- **The rows are the container's own children.** A wrapper between the list and its rows hides them.
- **Not on** a virtualized list, a list filtered as you type (every keystroke would shuffle it), a
  `FluentDataGrid`, or a page's outer container (it would animate every load).

The keyboard goes with it. If the row that left had the focus, the button that does the same thing
on the row that moved up gets it. It is found by what it shows (its words and its icon), not by
counting, because rows don't all have the same buttons; if that row has no such button, the
keyboard is left where the browser puts it rather than on a button that does something else. A row
that is moved keeps the focus, also when its buttons were switched off while the move was saved.
A held Enter or Space presses a button in one of these lists once. Focus that was put down with a
click stays down.

**Counts roll.** `<LyRoll>@count</LyRoll>` around a number that changes while the page is open: it
rolls up when it rose and down when it fell. Inside a pill that comes and goes, `Pop="true"` makes
the pill arrive with a small pop: `<span class="ly-count"><LyRoll Pop="true">@count</LyRoll></span>`.
A number that only changes when the page is loaded again has nothing to roll.

**Loading is the shape of what's coming.** A page, card or dialog that is waiting for its data shows
`LySkeleton`, not a spinner: `Rows` for a list, `Table` for a grid, `Fields` for a form, `Tiles` for
cards, `Lines` for anything else. It holds back for 140ms, so a load that is quick never shows it.
In markup the classic look also draws, wrap the classic spinner in `LyLoading` with the same
parameters. A spinner is still right inside a button that is busy (`LyButton Loading`).

**The page says when it is cut off.** `LyReconnect` (once, in `App.razor`) is the framework's
reconnect dialog drawn as a strip along the top: "Reconnecting…" after three seconds without the
server, then "Couldn't reconnect" with Retry. An error the page can't carry on from shows
"Something went wrong" with Reload in the same place (`#blazor-error-ui`).

## The phone

Four things only a phone has, all in `lanyardShell.js` under "The phone". None is the only way to
do anything.

**The bar says a thing once.** Below desktop width, a page with a `.ly-page-title` (every
`LyPageHeader`) has the company in the top bar instead of the page's name; when the title scrolls
off the top, its text is written into the bar and a tap on it scrolls back up. A page without a
title keeps its menu name in the bar. A page behind a Settings page has a link back to it in the
company's place. Nothing to do per page.

**Pull to refresh.** Pulling the content down from its top brings the badge down on its cord
(`.ly-pull` in `MainLayout`); letting go past the mark calls `MainLayout.Refresh`, which navigates
to the page it is on (so `LyLeaveGuard` gets to ask) and then re-keys the page so it starts again.
Anything that scrolls by itself or takes drags is left alone; mark something else that needs the
drag with `data-ly-no-pull`.

**Swipe a row.** Put what each side says on the row and mark the buttons it stands for:

```razor
<section class="request-card" data-ly-swipe-right="Approve" data-ly-swipe-left="Reject">
    …
    <LyButton OnClick="Approve" data-ly-swipe-go="right">Approve</LyButton>
    <LyButton OnClick="Reject" data-ly-swipe-go="left">Reject</LyButton>
</section>
```

A swipe past the mark presses that button, so it does exactly what the button does, questions
included. A side whose button isn't there (or is disabled) doesn't swipe. Use it only where the
button asks first or can be undone. When the rows are inside a card, put `data-ly-swipe-within`
on the card so a sliding row is cut off at its edge.

**The tab bar's tabs** are `PhoneTabs` (the usual four, or the ones in the `lanyard.tabs` cookie,
chosen in Menu > Change tabs). A chosen page that isn't in the person's menu gives its place to one of the usual four.

## App touches

Three things only the iPhone and Android apps (`src/Lanyard.Mobile`) can do, in `lanyardShell.js`
under "App touches". Each asks a Capacitor plugin, and does nothing in a browser or in an app
installed before the plugin went in, so none of it may be the only sign that something happened.

**A tick.** `buzz('tick')` when a pull or a swipe reaches its mark, `buzz('done')` when the Undo
toast appears. Add one only where a finger has just done something; never for something that
arrives by itself.

**The number on the icon** is `AppTouches.BadgeCount`: every count in the person's menu, added up.
`MainLayout` sends it whenever the menu changes. An iPhone needs notifications allowed before it
shows a number, and the script never asks for that (the Notifications card does, inside a tap). An
installed web app gets the same number through `navigator.setAppBadge`. It is only as fresh as the
last time the app was open; a count in the push message itself would be the next step.

**Shortcuts under the icon** are `AppTouches.Shortcuts`: the phone's tabs without Home. A shortcut's
id is its page's address, and `lanyardMobile.js` opens the one tapped (on any page, in either look).
Each wears its menu icon: an SF Symbol on iPhone, named in `AppTouches.IosIcons`, and a drawable in
the Android app, drawn from `LyIcons` by `npm run shortcut-icons` in `src/Lanyard.Mobile`. A new menu
icon needs both, and `AppTouchesTests` fails until it has them.

Signing out clears the number and the shortcuts (`PushSignOut`); a session that timed out loses
only the number. The number also goes when the classic look is switched on (`lanyardSetLook`, since
nothing would keep it up to date) and whenever the app is on the sign-in page (`lanyardMobile.js`).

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
