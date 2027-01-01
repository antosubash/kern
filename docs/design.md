# Page Design

This is the foundation for every page that Kern ships: the pages of a new app, official `kern-contrib` modules (`Kern.Contrib.Admin`, `Teams`, `Monitor`, `Analytics`, `Content`, `Pages`), error pages, and samples. Build new pages on it, and move older pages onto it when working on them.

## Principles

When a rule below does not cover a case, decide by these principles in order:

1. **Easy to use comes before nice to look at.** Everyone can read it, reach it, and undo it — with a thumb, mouse, keyboard, or screen reader, in bright sun and in the dark.
2. **The phone comes first.** Write base styles for a phone, then add to them for larger screens. A page that only shrinks is not finished.
3. **The app's brand wins.** Kern ships a calm, WCAG-AA default (`KernBrand` / `KernThemeTokens`), not a rigid framework identity. An app that sets its accent, radius, and logo should look like that app on every page.
4. **One thing stands out.** Each screen has one primary action. What needs attention comes before what is only good to know.
5. **Calm by default.** Space, size, and order do the work. Color, lines, and motion are used only where they say something.
6. **No weight for looks.** Device system fonts, zero client JS required for navigation or charts, and small focused stylesheets layered on `/_kern/theme.css`.

## Rules

Every new page that Kern or `kern-contrib` ships follows these 22 rules.

**Color**

1. Take every color from a `--kern-*` token served by `/_kern/theme.css`. Never hardcode color values in a page, Razor component, or module CSS.
2. Use each token for its job (`--kern-danger` is for errors and destructive actions, never for a red brand accent).
3. Text has a contrast of at least **4.5:1**, and field borders, meaningful icons, and focus outlines at least **3:1**, in both light and dark modes (verified via `KernContrast.FindProblems(tokens)`).
4. Never show a state by color alone. Add a word or an icon.
5. Use `--kern-accent-deep` only for arrival panels (welcome, login, sign-up), and at most one per screen.

**Layout**

6. Write base styles for a phone and use only `min-width` media queries at **`640px` (`40rem`)** and **`1024px` (`64rem`)**.
7. Nothing makes the page scroll sideways at `320px`. Long words wrap (`overflow-wrap: anywhere`), and wide tables or code blocks scroll inside their own `.scroll` box.
8. Keep everything clear of the notch and rounded screen corners with `env(safe-area-inset-*)`, including landscape orientation.
9. Fixed bars (such as the phone bottom navigation bar) never cover keyboard focus, flash messages, or the end of the page.
10. Use logical CSS properties (`inline-start`, `inline-end`, `block-start`, `block-end`) instead of `left`/`right` so RTL languages work everywhere.

**Controls and forms**

11. Interactive tap targets are at least **44px** high (`48px` for inputs and primary buttons on phones).
12. One primary button per screen in `--kern-accent`. Secondary actions use `.quiet`; destructive actions use `.danger`.
13. Every field has a visible `<label>`. Errors sit next to their field, explain how to fix it, keep typed input, and bind `aria-invalid="true"` + `aria-describedby`.
14. Input text is **`16px` (`1rem`)** or larger on phones so iOS Safari does not auto-zoom.
15. Buttons say what happens (e.g., `"Retry failed job"`), never `"OK"`.

**Access**

16. Everything works with the keyboard alone, in visual order, with a focus outline at least `2px` wide (`3px solid var(--kern-focus)` by default).
17. Every page has one `<h1>`, one `<main>`, and a skip link (`.skip`) when navigation precedes `<main>`. Decorative icons use `aria-hidden="true"`.
18. Respect `prefers-reduced-motion: reduce`.

**Words**

19. Write short sentences in plain words and leave room for translations (which are often a third longer).
20. An empty state explains what will appear there and how to create or trigger the first item.

**Verification**

21. Verify every page at `320×640`, `390×844`, `844×390`, `820×1180`, and `1280×800`, in both light and dark modes, and with long names.
22. Test brand contrast with `KernContrast.FindProblems(brand.Tokens)` and layout invariants with Playwright / `Kern.Verify`.

## The Kolam Arrival Motif

Kern generates a deterministic SVG kolam (`/_kern/kolam.svg?v=<digest>`) from `KernBrand.Name` and exposes it as `var(--kern-kolam)`:

```css
.kolam {
  aspect-ratio: 1;
  background: color-mix(in oklab, var(--kern-accent-deep) 40%, var(--kern-on-accent-deep));
  mask: var(--kern-kolam, linear-gradient(#0000, #0000)) center / contain no-repeat;
}
```

Use it only on arrival panels (welcome, login, sign-up) on `--kern-accent-deep`, never behind text or data tables, with `aria-hidden="true"`.

## Responsive Frame (`kern-frame.css` & `kern-parts.css`)

| Surface | Phone (`< 640px`) | Tablet (`>= 640px`) | Desktop (`>= 1024px`) |
| --- | --- | --- | --- |
| **Navigation** | Fixed bottom bar (max 4 items); **"More"** opens native HTML `popover` full menu | Left icon rail (`5.75rem`) with labels | Grouped sidebar (`15.5rem`) |
| **Stats** | 2-up segmented `.stats` strip | Single-row `.stats` strip | Single-row `.stats` strip |
| **Forms** | Single column with sticky bottom `.save-bar` | Single column | Two-column layout |
| **Page margin** | `16px` + safe area | `28px` + safe area | `40px` + safe area |

## Shared Endpoints & Assets

- `GET /_kern/theme.css?v=<digest>` — pre-rendered CSP-safe `--kern-*` tokens using CSS `light-dark()` and `color-mix()`.
- `GET /_kern/kolam.svg?v=<digest>` — deterministic SVG arrival motif for `KernBrand.Name`.
- `GET /vendor/kern-ui/kern-frame.css` — phone-first navigation shell.
- `GET /vendor/kern-ui/kern-parts.css` — shared controls, forms, notices, cards, tables, `.stats`, and zero-JS SVG charts.
- `KernThemePreference` (`kern_theme` cookie) — zero-FOUC server-rendered `<html data-theme="light|dark">` with `Vary: Cookie`.
