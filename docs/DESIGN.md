# STYRIMP design

STYRIMP is a work tool for partner staff and customer IT. People open it to find a device,
check a subscription or file a request. The interface keeps the data in view.
It belongs to the IMP family and shares its shell, Overview, sign-in, surfaces and account menu with VERNIMP;
the product colour is Azure blue.
Autopilot is the reference implementation for work pages. Licenses follows the same header, tabs and
table pattern.

## Principles

1. **Content first.** Open on the work, usually a table. Avoid decoration above it.
2. **Say it once.** Each fact and warning appears in one place.
3. **One accent.** Azure blue is reserved for the primary filled button, active navigation marker, selected tab underline,
   focus rings, links, enabled switches and the logo. Content surfaces, tags and other selection cues are neutral. Both sidebars
   stay graphite in both themes, with a trace of blue; the customer portal carries more of it.
   Original brand artwork retains its colours. Green, amber and red mean status.
4. **Flat and bordered.** Separate surfaces with hairlines. Avoid nested panels; reserve shadows for floating layers.
5. **Plain words.** Write as an experienced colleague would. No slogans or selling.

## Shared console 0.1.0

The accepted values live in `tools/console-reference.json`. STYRIMP uses Azure blue with white labels and
Services as the first group after Overview. Other products keep their own colours and section names.
Map values locally in `platform-frontend/app/globals.css`. The app never loads the reference.
Canvas, surface, text and secondary text map to `--background`, `--card`, `--foreground` and
`--muted-foreground`. Accent and its label use `--primary` and `--primary-foreground`.

For a new revision, review the value changes and replace the entire reference in a dedicated pull request.
Update the SHA-256 in `scripts/check-console.mjs`, local mappings and this guide together. Run
`npm test` and `npm run check:console` in the frontend with Google Chrome installed. Compare Overview, a list,
the account menu and a dialog in both themes at the breakpoints below. Record the owner, reason and
comparison images for any exception before accepting it. The browser check uses fictional previews only.

## Tokens

`platform-frontend/app/globals.css` is the source of truth. Use variables, never colour literals in components.
These are the exact operational colour tokens; aliases support the existing components.
`light-dark()` follows the system theme. The appearance control (Light, Dark, System) in the account menu and on the
sign-in page saves the choice in `localStorage` under `styrimp-theme`. Before paint, the script imports any previous
choice if this key is missing. It sets `data-theme` for Light or Dark and removes it for System.

| Token | Light | Dark |
| --- | --- | --- |
| `--background` | `#e7ecf0` | `#0b0e12` |
| `--foreground` | `#293540` | `#eceff2` |
| `--card` | `#ffffff` | `#12161b` |
| `--card-foreground` | `#293540` | `#eceff2` |
| `--muted-foreground` | `#596875` | `#98a2ad` |
| `--muted-surface` | `#e9eef3` | `#1a2027` |
| `--primary` | `#0078d4` | `#0078d4` |
| `--primary-hover` | `#106ebe` | `#106ebe` |
| `--primary-strong` | `#0067b8` | `#8ec5f7` |
| `--primary-foreground` | `#ffffff` | `#ffffff` |
| `--secondary` | `#e9eef3` | `#1a2027` |
| `--accent` | `#0067b8` | `#8ec5f7` |
| `--destructive` | `#b42336` | `#ff8f8f` |
| `--destructive-fill` | `#b42336` | `#b42336` |
| `--destructive-foreground` | `#ffffff` | `#ffffff` |
| `--border` | `#b9c9d6` | `#394757` |
| `--input` | `#7b8793` | `#626e7c` |
| `--ring` | `#0078d4` | `#93c0ff` |
| `--table-header-background` | `#f6f8fa` | `#191f26` |
| `--table-header-foreground` | `#596875` | `#98a2ad` |
| `--table-row-background` | `#ffffff` | `#12161b` |
| `--table-row-border` | `#d6dfe6` | `#28313b` |
| `--table-row-hover` | `#f7f9fb` | `#171c22` |
| `--table-sort-indicator` | `#596875` | `#98a2ad` |
| `--surface-selected` | `#e9eef3` | `#1a2027` |
| `--success-soft` | `#e6f4ec` | `#13291e` |
| `--success-foreground` | `#16713e` | `#51e286` |
| `--pending-soft` | `#fdf3dc` | `#2d2412` |
| `--pending-foreground` | `#8a5900` | `#ffc32c` |
| `--importing-soft` | `#e9eef3` | `#1a2027` |
| `--importing-foreground` | `#596875` | `#98a2ad` |
| `--destructive-soft` | `#fbe9ec` | `#2a1517` |
| `--neutral-soft` | `#e9eef3` | `#1a2027` |
| `--neutral-foreground` | `#596875` | `#98a2ad` |
| `--coming-soon-background` | `#e9eef3` | `#1a2027` |
| `--coming-soon-foreground` | `#596875` | `#98a2ad` |
| `--console-sidebar-start` | `#0f2033` | `#060c11` |
| `--console-sidebar-middle` | `#0c141d` | `#0c141d` |
| `--console-sidebar-end` | `#060c11` | `#0f2033` |
| `--console-sidebar-line` | `#202d39` | `#1c2833` |
| `--console-sidebar-foreground` | `#f5f7fa` | `#f5f7fa` |
| `--console-sidebar-muted` | `#a9b9c7` | `#a9b9c7` |
| `--console-sidebar-active` | `rgba(255, 255, 255, 0.08)` | `rgba(255, 255, 255, 0.08)` |
| `--console-sidebar-hover` | `rgba(255, 255, 255, 0.05)` | `rgba(255, 255, 255, 0.05)` |
| `--customer-sidebar-start` | `#0f2c47` | `#060c11` |
| `--customer-sidebar-middle` | `#0c1a29` | `#0c1a29` |
| `--customer-sidebar-end` | `#060c11` | `#0f2c47` |
| `--customer-sidebar-line` | `#202d39` | `#1c2833` |
| `--customer-sidebar-foreground` | `#f5f7fa` | `#f5f7fa` |
| `--customer-sidebar-muted` | `#a9b9c7` | `#a9b9c7` |
| `--customer-sidebar-active` | `rgba(255, 255, 255, 0.08)` | `rgba(255, 255, 255, 0.08)` |
| `--customer-sidebar-hover` | `rgba(255, 255, 255, 0.05)` | `rgba(255, 255, 255, 0.05)` |
| `--console-warning-surface` | `#fdf3dc` | `#2d2412` |
| `--console-warning-border` | `#d6ad58` | `#806425` |
| `--console-warning-foreground` | `#8a5900` | `#ffc32c` |
| `--sidebar-heading` | `#f5f7fa` | `#f5f7fa` |
| `--brand-accent` | `#0078d4` | `#0078d4` |
| `--brand-graphite` | `#080f14` | `#080f14` |
| `--brand-white` | `#f5f7fa` | `#f5f7fa` |
| `--brand-microsoft-red` | `#f25022` | `#f25022` |
| `--brand-microsoft-green` | `#7fba00` | `#7fba00` |
| `--brand-microsoft-blue` | `#00a4ef` | `#00a4ef` |
| `--brand-microsoft-yellow` | `#ffb900` | `#ffb900` |
| `--group-tag-surface` | `#e9eef3` | `#1a2027` |
| `--group-tag-foreground` | `#596875` | `#98a2ad` |

Inputs deliberately use stronger borders than surface hairlines. Text is at least 4.5:1
and input borders at least 3:1 on the supported operational surfaces, checked by
`scripts/design-tokens.test.mjs`. Secondary text also passes on the neutral selected and muted backgrounds. Filled primary buttons keep blue
in both themes; links use `--primary-strong`. Destructive buttons use `--destructive-fill`
so white labels stay readable in dark mode. Customer context uses a Building2 icon on `--muted-surface` with `--muted-foreground` text.
User avatars retain initials with the same neutral tokens. Informational tags use neutral colours;
only status tags use green, amber or red. License products use original 30px line symbols in `--muted-foreground`.
Keep the product name beside the icon. The Microsoft sign-in logo uses its four original colours.

The sidebar gradient runs at 165 degrees through three stops with explicit sRGB interpolation. The
tint sits at the bottom in the dark theme and at the top in the light one. Links are `--console-sidebar-muted`, the
current page is `--sidebar-heading` on an 8% white fill with a 3px `--brand-accent` mark on the sidebar edge; hover uses
5% white. Keyboard focus uses a white outline. `scripts/design-tokens.test.mjs` checks text at 4.5:1 over the whole
gradient and every state, and the Azure blue mark at 3:1 at every stop. Do not use `--brand-accent` for small text on
the sidebar.

Dialogs use `--console-overlay` and `--console-shadow`; menus use a smaller shadow with the same
`--console-shadow-color`. Skeletons use `--skeleton-start` and `--skeleton-middle`. Panels have a hairline border and,
in the dark theme, a faint light on their top edge (`--panel-shadow`).

## Type, spacing and shape

The interface uses `--font-ui` (Segoe UI Variable, Segoe UI, system-ui, sans-serif).
The wordmark retains its brand lettering. The regular, medium and semibold weight tokens are 400, 500 and 600.
The `--font-size-*` tokens use rem units relative to a 14px body at default browser settings.
IBM Plex Mono loads locally at 400 and 500 for serials, IDs and GUIDs,
with system monospace fallbacks. The files are unchanged from IBM (SIL Open Font License),
so neither a build nor a browser contacts a font service.
Use regular text and semibold headings with medium-weight buttons.

| Role | Size | Weight |
| --- | --- | --- |
| Page title, `.page-heading` | 26px, line height 1.3 | 600 |
| Dialog title | 20px | 600 |
| Section title | 16px | 600 |
| Body | 14px, line height 1.5 | 400 |
| Buttons | 14px | 500 |
| Table cells | 14px | 400 |
| Table headers | 14px, sentence case | 400 |
| Secondary text, identifiers | 13px | 400 |
| Captions, tags, area label | 12px | 400 |

Use 4px spacing steps. The variables `--space-1/2/3/4/5/6/8/12` are
4/8/12/16/20/24/32/48px. Controls and panels have a 6px radius (`--radius`), dialogs 8px. Default controls are 36–40px high; compact buttons are 32px.
Sections have a 16px gap. Phone content uses 16px vertical and 12px horizontal padding.
Desktop content has 32px side padding and uses the full width beside the sidebar, without a
content maximum-width. Table rows are about 48px high; multiple lines can expand a row.

## Shell

`PortalShell` has a 232px sidebar and a 56px top bar. The sidebar is defined once, in `lib/navigation.ts`; a page only
says which entry is active.

- **Sidebar:** logo, Overview, then Services, Operations and Administration, and the version at the bottom. A role sees
  only pages it can open. Modules that are not built yet stay visible with “Soon” and have no link.
- **Top bar, left:** “Search or run an action” (Ctrl K) lists pages, actions the role may run and, for partners,
  customers. Beside it, show the selected customer in the portal and the customer switcher on scoped partner pages.
  Settings and Billing’s Azure sync show “MSP settings · All customers”. Keep the chosen customer in navigation links.
- **Top bar, right:** the bell opens a right-hand panel with the same attention rules as Overview. It counts
  visible conditions once. In All customers, group by customer and put the most urgent remaining alert first
  within each group and across groups. Show the scope, read time, recovery links and any unavailable data.
  Partner admins reach Settings under Administration. The account menu holds the name, role, Microsoft Entra,
  appearance control and Sign out.
- **Partner console and customer portal** differ in the sidebar tint, the customer context and the entries.
- Partner links carry `customerId`, so the chosen customer stays when the page changes.
- The logo is `components/Brand.tsx`, 28px high. Never redraw it or put it in a box.
- Gradients are allowed only for the sidebar, never for content, buttons or tables.
- Each page has one header with its title, stats and actions, in the page content.
- Above 1000px use 232px, at 901–1000px use 224px, at 701–900px use the labelled 88px rail.
  The corresponding variables are `--nav-desktop`, `--nav-compact` and `--nav-rail`. At 700px and below
  the menu opens in a modal drawer. Navigation rows are at least 40px, or 44px on touch screens.
- At 901px and above the collapse button switches to the rail. The startup script applies `styrimp-nav=rail`
  before paint. Open tabs follow changes. Narrower layouts leave the preference intact.
  Escape and link selection close the drawer and focus its button. When resizing hides the button,
  focus moves to the current link, falling back to the brand link.
- The active link uses `aria-current="page"`. The Lucide map in `components/nav-icons.ts` uses LayoutDashboard,
  History and Settings. Search, Bell, Sun, Moon, Monitor (System), Menu and X complete the shared set.
  These use a 24-unit view box, `--icon-size` (20px) and `--icon-stroke` (2). Domain icons keep their own sizing.
- Keep the skip link, visible keyboard focus and accessible navigation labels.

## Page patterns

Sign-in is the family split: a 44% panel on `--background` with the logo (28px), “Your inbox isn't a service portal.”, a mapped
error if there is one, one white “Sign in with Microsoft” button with the four-colour Microsoft logo, and two short support
lines. The artwork fills the right side; the appearance control sits at the top right. Below 800px the artwork is not shown.
Role-required is one centered 400px card with the logo, “No role assigned”, the reason, and a full-width outline
“Back to sign in” link. Both keep the existing authentication behavior.

Overview (`OverviewView`, data in `lib/overview.ts`) is the same page for customers (`/dashboard`) and, per customer, for
partners (`/msp/overview`): title and “New order...”; one strip with Licenses, Azure, Autopilot and Orders; “Needs your
attention”; Your services and Recent activity; Quick actions. It shows only what was loaded. Green means loaded completely
and in order. Failed data says “Unavailable” and an incomplete inventory says how many devices were loaded, never a total.
Show urgent failures first and include software issues in the alerts. For a single customer, list upcoming deadlines separately.
Date license alerts in Vienna time. After six hours or a failed read, label saved conditions “Based on data from
[date], not confirmed since.” Without a usable date say “License inventory not checked.” Show the automatic sync
setting separately to staff only. A page that ages past six hours offers a reload. Keep return deadlines in their usual position
until they pass. Link unconfirmed deadlines to the customer’s sync controls. Silencing a sync warning leaves other alerts visible.
If a device sync fails, show the last known total and how many customers are out of date. Without a saved count for
each eligible customer the total is unavailable.
Orders are “recorded”, never placed or delivered, while provider writes are off.

Autopilot: header → customer context → tabs → toolbar → inventory table.
The header contains one title, inline device/Device Group/assigned counts and last refresh,
with actions on the right. No eyebrow, metric tiles or repeated description.
The counts describe the loaded inventory; filters affect the table and category counts.

On customer-scoped partner pages, choose the customer in the top bar. It keeps the open page and tab.
Activity and Orders also offer “All customers”. No page adds a second customer select.
The customer page (`/msp/customer`) holds everything set for one customer: portal access, request mode, country and
markup, both syncs, users and suspension. Customers and Settings > Markup compare customers and link to it.
Alerts can be silenced per user across devices until they change, for 1 day or for 7 days, and shown again.
The sidebar can be collapsed to icons with short labels; the choice is kept per browser.

Devices and Device Groups use underline tabs with arrow/Home/End navigation.
Tables have sentence-case headers on a subtle muted row, hairline dividers and one rounded surface.
A header word never breaks. `InventoryTable` measures each header with the font in use and keeps its column at least as wide
as the longest word, the sort arrow and the padding. The resize handle is 24px wide, or 44px on touch screens, and lies fully inside its header cell.
All, Assigned, Hardware hash or product ID, and Serial, manufacturer and model count devices matching the filters.
Add filter offers Device Group, Manufacturer and Model. Show serials in mono with the model and
manufacturer below. Keep Device Groups as small neutral tags with a muted surface, secondary text
and a hairline border. Keep Saved copy visible even when the user removes the Source column.
Registration is one dot and one label: green for hardware hash or Windows product ID,
amber for OEM tuple alone, muted when identity was not returned. Assignment is counted in the header.
Do not repeat provider group IDs under every device row; expose them through the tag title.

Create Device Group uses the same form with “New Device Group...” selected and a name field below it.
Register device opens a top-to-bottom form: full-width Device Group select, compact Add control
(Single device / CSV file), then the selected method. Single device uses native radio rows for
Hardware hash, Windows product ID or Serial number, manufacturer and model, with a short hint
per option. Only the chosen fields appear, with sentence-case labels, placeholders and inline
required-field feedback after blur. The CSV drop area offers Choose file, the CSV / 10 MB /
5,000 rows limits, selected filename and size, and Download template. Partner Center requirements
sit in a collapsed link-style disclosure. Cancel and Add device / Upload devices stay in the footer;
a helper explains any disabled action. The form scrolls inside the dialog at 390px, keeping the
footer visible. The two header actions open the matching mode. Role and capability restrictions
remain in force; controls for false capabilities, including move and rename, are absent.

Orders (`/msp/orders`, `/orders`): one list of license and Azure requests, open ones first. Partners see one customer
or all customers. The row offers the next step only: approve or reject, mark completed, or withdraw. The details drawer
offers every permitted action. All customers loads 50 requests at a time and exports up to 10,000 matching
requests in the chosen column order. Customers with either service see Orders. Approval means the partner
still needs to order or make the change. The drawer shows the recorded request and latest decision.
Older Licenses links with a requests or history tab lead here.

Licenses: one header with subscription counts and last sync, then Catalogue and Subscriptions tabs. The request-only
rule appears once beneath the stats. Sync now and CSV export sit in the header; request mode and sync settings are on
the customer page.
Catalogue loads 50 SKUs at a time as the document scrolls, with search, category, sort and Show trials controls.
Without request permission the table uses the full width and omits the request column and cart.
Trials start hidden. The term defaults to one year billed monthly where available, and seats
start at one. Different terms or billing plans for one SKU have separate cart lines.
Each row ends with a neutral star button (`aria-pressed`, labelled “Add {license} to favourites”) that changes at once and is
undone with a plain message when saving fails. The Favourites switch beside Show trials shows its count and keeps the normal order.
If the list cannot be read, the stars and the switch are hidden and one message says so. Nothing is stored in the browser.
Catalogue and Subscriptions pair the product table with a sticky 360px Request cart on the right
at 1440px and wider. At smaller widths the cart follows the table. The cart shows its item count,
product icon, name, selected term or subscription change type, editable seat stepper and Remove.
An empty cart says “Add a product or subscription change.” Review and submit opens a modal with
per-line notes and Azure subscription name where needed, retaining Submit for approval / Submit
requests for the commerce mode. Drafts keep their existing audience/tenant localStorage key.
Adding an item updates the cart without a toast. The subscription status filter defaults to Active and offers Suspended, Deleted
and All. Deleted rows appear only for Deleted or All; other ended records appear only for All.
Clear filters restores Active. Header counts exclude deleted records and include suspended records.
All enabled switches use the blue primary fill and white thumb in both themes.

Settings > Integrations > FLYTIMP lists all customers by connection status. The inventory
drawer tests the credential and shows the matching customer and tenant before saving.
Changing the inputs clears the match. Suspended customers allow inspection and unlinking only.
The customer page has one Software deployment switch in Portal access. It shares status with
the linked report panel at `#software`. Unknown access shows “Unknown”. A blocked switch links
to setup, and an enabled switch always allows turning access off.

## Inventory lists

Customers in the partner console and Devices, Licenses > Subscriptions, Orders, Azure subscriptions and
Azure requests in both portals use the shared inventory table. On Customers, filter by ordering, sync
or portal access. The details drawer holds both billing switches. Open customer goes to the full page.
Azure subscriptions appear together across plans. With multiple plans, Add filter offers Plan.
Plans with no subscriptions remain visible below the list.
Customers can carry partner-only tags. Show them as small neutral labels in an optional Tags column and
in the details drawer with Edit tags. Add filter offers Tag as a list of checkboxes (any of the chosen
tags, plus No tags). The tag editor suggests tags in use, never lists them in the customer portal and
adds nothing for customers anywhere. The export bar sits above the table and exports all matches.
The Subscriptions tab defaults to Active.
The All, Active, Suspended and Deleted or unlisted counts reflect the search and renewal filter.
Use Add filter for renewal dates. In the partner console the same filter offers Return window open. It says until when, in Vienna time, and never a number of seats. Without a recent sync the list is empty and says that a sync is needed. An open page follows the server's time: a row leaves the list and its counts when its window closes, and its open drawer closes with it. Other lists say "Cancellation deadline out of date" when the subscription was last seen more than 48 hours ago. Remove individual filters with their chips or use Clear filters.

Columns changes the order, visible fields and row height (48, 56 or 64px). Drag a divider or use
the arrow keys to resize a column. Double-click to reset its width. The browser remembers the layout
per user and table. The first column stays visible. Fields that do not fit appear below the name.
Headers stay in view as the document scrolls. A row opens its details on the right. Escape returns
to the name. Seats / units shows the purchased quantity only.

The table displays 50 more rows at a time from the filtered inventory. Offer checkboxes only when users can act on
the selection. For subscriptions in the partner console, Export CSV covers all matching rows for this customer or all
customers, regardless of how far the user has scrolled.

Device selection survives filters and sorting. The selection bar counts devices outside the view.
Show selected includes them. Move selected and Remove selected apply to the entire selection.
Export CSV offers all filtered devices or all selected devices in the current sort order, with
source and snapshot information and spreadsheet formula protection.

Activity keeps its server filters and day groups. It loads older events near the bottom and announces
the loaded count and “End of results” after the last page. Keyboard users can also focus Load older events. After a failure, Try again resumes
at the same cursor.

## Components

| Classes | Use |
| --- | --- |
| `.ui-button`, `.ui-button-default/outline/ghost/destructive` | Actions; one primary action per view |
| `.ui-input`, `.ui-textarea`, `.field-label`, `.field-helper-text`, `.field-error-text` | Labelled form controls and feedback |
| `.ui-badge-success/pending/info/destructive/neutral` | Status, never decoration |
| `.autopilot-page-header`, `.autopilot-stats` | Title, inline stats and actions |
| `.autopilot-control-strip`, `.autopilot-context-avatar`, `.detail-mono` | Customer context and identifiers |
| `.autopilot-workspace-tabs`, `.is-active` | Page sections and selection |
| `InventoryTable` | Search, filters, columns, selection and details |
| `.table-wrap`, `.autopilot-table-wrap`, `.ui-table` | Scrollable data surface |
| `.autopilot-serial`, `.autopilot-group-tag`, `.autopilot-registration-status`, `.autopilot-status-dot` | Device row presentation |
| `.table-pagination-row` | Paging for lists with numbered pages |
| `.notice-banner` with `-info/success/error/warning` | One page-level message |
| `.empty-panel`, `.ui-skeleton` | Empty/error and loading states |
| `.modal-backdrop`, `.modal-card`, `.autopilot-modal-card` | Dialogs with focus containment, Escape and focus return |

## States and copy

- **Loading:** skeleton rows matching the content, or a sentence naming what loads (“Loading devices...”).
  Never a bare “Loading...”. Inline progress is appropriate for an action.
- **Empty:** explain what is missing and what to do. “No Device Groups yet. Create one to register devices.”
  A filtered empty state offers “Clear filters”.
- **Error:** say what happened and what to do next. Keep data that did load visible.
  “Partner Center did not respond. Try again in a few minutes.”
- **Stale or partial data:** one warning identifies the missing or stale data; saved copies identify
  their source and snapshot time. Do not present unavailable counts as confirmed zero.
- **Disabled actions:** retain a temporarily unavailable action when a user can satisfy its prerequisites.
  Permanently unsupported capabilities have no control.

Write professional, direct, sentence-case copy. Buttons use a verb and noun (“Upload CSV”,
“Refresh devices”, “Change customer”). Errors explain a next step; never “Oops” or a bare
“Something went wrong”. State the license request-only rule once per page. Never expose raw
provider errors, secrets or stack traces. “Device Group” names the Partner Center concept.

## Never

For work pages:
- Marketing heroes, slogans (the tagline belongs to sign-in only), feature lists, oversized headings, eyebrow labels or metric tiles. The Overview strip is the one summary.
- Cards inside cards, glass effects, blur, glow, decorative shadows or hover lift.
- Gradients on content surfaces, buttons or tables. Only the sidebar may use a gradient;
  original product artwork retains its own colours and gradients.
- Decorative status badges or icons in coloured containers. Brand icons are unboxed; customer icons and user initials use neutral surfaces.
- The same fact or warning in several places.
- Colour literals outside tokens, inline colour styles, `!important`, cyan or more than two weights on a surface.
- Hidden coming-soon modules, blank empty states or identical partner and customer chrome.
- Controls for unavailable move/rename capabilities, invented provider data or enabled license provider writes.

## References and preview

Use GitHub settings for restrained forms and navigation, Microsoft 365 admin center for
customer context and dense tables, Linear for hierarchy, and Vercel dashboard for quiet surfaces.

In `platform-frontend`, set `STYRIMP_PREVIEW_FIXTURES=1` and placeholder values for
`AZURE_AD_TENANT_ID`, `AZURE_AD_CLIENT_ID`, `AZURE_AD_CLIENT_SECRET`, then run `npm run dev`.
Open `/preview/admin-devices` or `/preview/customer-devices` and use the tabs/upload controls.
Other routes: `/preview/flytimp`, `/preview/dashboard` and `/preview/admin-overview` (with `?state=calm|empty|partial|error`), `/preview/customers`, `/preview/admin-licenses`,
`/preview/customer-licenses`, `/preview/login`, `/preview/role-required`.
License previews also accept `?mode=view_only|approval_required|self_service` and `?basket=mixed`.
Fixtures are synthetic, all writes stay local and production disables preview routes.
Use the appearance control to check all three choices.
Keep review screenshots in the ignored `.review/` folder.

Run `npm run build`, `npm run lint`, `npm run typecheck`, `npm run check:css` and `npm test`.
