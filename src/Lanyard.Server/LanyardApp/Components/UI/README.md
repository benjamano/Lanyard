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
Until the classic look goes, shared pages must not use `Ly*` components: their styles aren't loaded there.
To retire it, delete the Classic column, `UiPreference` and the `Look.IsNew` branches.

## Principles

- **Neutral first.** Surfaces, borders and text are neutrals. The accent - the company's brand colour -
  marks one thing at a time: the primary action, the current page, focus. Never decoration.
- **Status colours mean status.** Success, warning, danger and info only ever describe state.
- **Hairlines, not shadows.** Cards are separated by 1px borders; shadows are for things that float
  (menus, the search palette, dialogs).
- **Quiet type.** Inter, 14px body, sentence case everywhere, tight tracking on headings, tabular
  figures for numbers (`.ly-num`). Page titles and big numbers, and nothing else, are in the display
  face, Outfit (`--ly-font-display`): `LyPageHeader` and `LyStat` use it already, any `<h1>` gets it,
  and `.ly-display` puts it on a title or figure that is neither.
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
| `LyStat` | One number with its label and hint. |
| `LyBadge` | Short status text. `Tone`, `Dot`. |
| `LyAlert` | An inline message. `Tone`, `Title`. |
| `LyEmptyState` | What an empty list says, and what to do about it. |
| `LyTextField`, `LySelect`, `LyCheckbox` | Native form controls: they post with plain HTML forms and autofill. `LyCheckbox Switch="true"` for toggles. |
| `LySegmented` | A small set of mutually exclusive options (Week / Day / List). |
| `LyAvatar`, `LyKbd` | Initials on a stable colour; a keyboard key. |

CSS-only patterns: `.ly-list` / `.ly-list-row` (rows in a card), `.ly-table`, `.ly-grid--2/3/4`,
`.ly-stack`, `.ly-row`, `.ly-skeleton`, `.ly-progress`, `.ly-count`, `.ly-container` (max-width page body).

## Moving a page off Fluent

1. Replace `FluentCard`, `FluentButton`, `FluentText`, `FluentStack`, `FluentBadge`, `FluentMessageBar`
   with the `Ly*` equivalents and plain elements with the layout classes above.
2. Wrap the page in `<div class="ly-container">` and start it with `LyPageHeader`.
3. Check it at 390px and 1440px, in light and dark.
4. When nothing renders a Fluent component any more, delete its lines from the bridge (section 4 of
   `lanyard-ui.css`).

Dialogs, toasts, the data grid and the date picker still come from Fluent; the bridge styles them.

## Icons

`LyIcons.cs` is generated from the `lucide-static` npm package (ISC licence) so icons render inline
with no extra requests. To add one, find its name at https://lucide.dev/icons, add it to the list in
`tools/generate-icons.mjs`, then:

```bash
npm pack lucide-static@1.86.0 && tar -xzf lucide-static-1.86.0.tgz
node Components/UI/tools/generate-icons.mjs package/icon-nodes.json Components/UI/LyIcons.cs
```
