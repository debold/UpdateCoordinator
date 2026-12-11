# Dashboard and Administration Concept

> See `04-central-server.md` for data and rules, `03-communication-protocol.md` for the action queue.
> Access: web interface of the central server with the roles Reader / Operator / Admin.

## 1. Navigation (overview)

Since 0.9.0-rc.9 every page sits in the frame of an admin center (Marc, 2026-11-24, mockup https://claude.ai/artifact/3rdFVJ1KoM9NeKmPREhL2K, `Components/Layout/MainLayout.razor`):

- **Top bar** (dark, `#151B24`): the mark opens the overview; a central **search** (GET `/search`: pages by navigation name, servers by host or domain, updates by title or KB, packages by name or ID, help topics; at most 20 per kind, a single server, update or package opens directly; LIKE with escaped wildcards); icons on the right: **My requests** (count of open own remote actions), **Notifications** (bell: Approvals decisions for operators and administrators, central debug mode, a newer central server, link to Needs attention), **Settings** (administrators: the SUSyphos page), **Help** (new tab), **Account** (initials: name, role, version, sign-out).
- **Rail**: Overview, Servers, Updates, Software and Rollout (administrators) plus **Hide navigation** / **Show navigation**. The choice is a cookie `susyphos-nav` (`/dashboard/navigation?hidden=1|0&return=…`, local return paths only), so it works without script; the script toggles in place. Without a choice the navigation folds away below 1400 pixels (CSS), so tables keep their room.
- **Navigation**: Overview (without its own "Needs attention" link since rc.10, Marc 2026-11-25: the bell and the overview box lead there), then groups as disclosures: Devices (Servers, Server groups, Operating systems), Updates & software (Updates, Software), Rollout (Release rules, Maintenance windows, Assignment rules, Approvals with its count), Reports (AD coverage), Administration (SUSyphos, Agent settings, Identity, Notifications, TLS certificate, Backup, Audit log). **Find a page** filters the links while typing (script) and searches on Enter; closed groups are remembered in local storage, the group of the current page always opens. Page names stay as before (no renames from the mockup).
- **Content**: one white surface on the grey ground; boxes and tiles inside it have a thin border and no shadow; action bands are Fluent command bars (flat buttons with blue icons, primary blue, destructive red on the right). Font Segoe UI, else Inter where installed (no web fonts: CSP).
- On narrow screens (≤ 900 px) the rail goes and a menu button jumps to the navigation (`#main-nav`, `:target`), also without script. The help (open before sign-in) has the same top bar with a help search; signed in, the main navigation folds away there because the help brings its own list of topics.

The overview of pending manual approvals and overrides stays a separate navigation item (in Rollout, with its count) and also shows in the bell, because these are cases actively waiting for a human decision (e.g. ring transitions with a mandatory release such as pilot → production).
## 2. Main overview

- **Urgent items at the top** (prioritized): states that require manual intervention and do not resolve themselves, e.g. stuck ring transitions with a poor success rate, expired group leases, repeatedly failing agent self-updates.
- **Deployment status and overall health per ring.**
- Number of **pending client updates** and **active warnings**, further metrics on distribution status and environment health.
- **Coverage rate** from the AD comparison (target: computer objects via LDAP, filtered to servers; actual: registered/reporting agents) with delta. Requires an AD-joined central server.
- **Patch compliance trend line** over time (similar to security dashboards).
  Implemented (2026-10-23): a "Fully patched" tile (no update missing at all, released or held back) next to patch compliance, and a "Statistics" box replacing the trend line: a drop-down picks patch compliance and fully patched, servers by status, new updates by classification, installations (by SUSyphos and outside it), open updates (released and held back), time from release to installation per ring, restarts or the most frequent error codes, over 30, 90 or 365 days (weekly beyond 90). The daily snapshot keeps the extra values; charts are SVG drawn on the server with tooltips, legend and a table view.
- Visibility of updates installed outside our own maintenance.
Implemented (2026-10-18): "Needs attention" (alarms, release gates, servers waiting for approval, servers with a failed installation or pre-flight check, servers without heartbeat for over an hour), key figures (agents reporting, pending client updates, warnings for WSUS source, disk space and reboot pending, patch compliance), deployment by ring as a stacked bar, the global pause switch (Operator) and the patch compliance trend from a daily snapshot. AD coverage and stopped coordinated groups were added on 2026-10-19. Not yet: installations outside our own maintenance and agent update failures.

## 3. Rings

- **No ring pages** (Marc, 2026-10-25): rings appear as ring tags (number and name, outlined in one colour per ring) wherever they are named. The former ring pages are removed; what they showed lives where it is used:
  - **Server list:** a strip above the list with the rings in rollout order, their number of servers, the wait between two rings and manual gates; each ring tag switches that ring on or off in the ring filter of the list (several at once). "Assign ▼" moves the selected servers to a ring by hand (the former "Add servers" dialog).
  - **Update list:** a "Rings" column with the stage of the update in each ring and a filter by stage.
  - **Update page:** progress per ring (state, release time, feedback and success rate, server states); a ring tag opens the servers of the update filtered to that ring.
  - **Overview:** deployment by ring as a stacked bar; a ring tag opens the server list filtered to that ring.
- **Per-update view:** several updates (monthly, out-of-band) can be at different stages in the same ring at the same time; each has its own progress, feedback and success rate, wait and release status (the release logic applies per update). Since servers in the same ring have different maintenance windows, an update can already be installed on some servers and still pending on others.
- States of server × update: successful (green), pending (blue), queued (amber), failed (red), and not needed (grey: every server that needs no installation of a released update, 2026-10-20).

### Update detail view

Implemented (2026-10-18): one page per update (reached from the update list, server details and "Needs attention") with the rollout state, a donut over all servers, progress per ring (state, release time, feedback and success rate, server states), a timeline from the ring states and the audit log, and the servers with ring, status, earliest installation and result, filterable by status. Operators start, stop, resume, override and approve gates there.

### Software (0.9)

Implemented 2026-11-09: the page **Software** lists the packages of the catalog (name and WinGet ID, publisher, installed on how many servers and which versions, newest version and how many servers run an older one, rollout state of the newest version, from the inventory or added by whom); administrators add packages from a search of the community index and start the check for new versions. The **package page** shows the manifest data, the agreements (accepted once by an Admin), the versions (each an update with its own update page) with rollout, virus scan and cache state, and the servers that have it installed. The server page got the tab **Software** with the installed programs and their state (up to date, newer version available, not managed). The package page also lists the **assignments** for new installations (group or server, newest or fixed version) with "Assign package…" and "Remove assignment…" (Admin); with the option "Uninstall when the assignment is removed": removing such an assignment queues the remote action "uninstall in the next maintenance window" with the package for every server it covered that has the package and no other assignment of it.

Software uninstallation (Marc, 2026-11-14, concept https://claude.ai/artifact/KCPadv76SuRStXCbqW1UFB, stage 1: WinGet only): the server's Software tab has ⋯ **Uninstall…** for programs matched to a WinGet package on servers where WinGet works (greyed with the reason otherwise, never for SUSyphos itself); the package page has **Uninstall from servers…** (red, right of the band) with Where (all, rings, groups, one server, shared component UninstallWhere with the update page), When (software window, shared UninstallTiming), **End the assignments** (on) and a confirmation for more than one server, and an **Uninstall** line in the Rollout box; **Remove assignment** asks keep or uninstall, preselected from the assignment, with counts; **Remove from catalog** is allowed while installed and can also uninstall (off). Administrators only, audited.


Ring bar links (Marc, 2026-11-17, mockup https://claude.ai/artifact/1UnpVC3i3ZcN1c7gpY1NpJ): every part of the ring bar in "Deployment by ring" on the overview and every part of the line below it link to the update list filtered to the ring and that state (`/updates?ring=Pilot&ring-state=failed`, shared `RingLink`); the line names the updates where they differ from the server × update pairs ("2 failed on 1 update"). The update list then shows the chips "Ring" and "In <ring>" and its **Status** column, now a bar over the servers concerned instead of a donut on every list, counts only the servers of the ring.
Selection on the server page (Marc, 2026-11-16, concept https://claude.ai/artifact/DoHHWfdw78hgqK1zmv1Bc2): the Updates tab lists **Missing updates** (Windows updates and software) and **Installed updates** (removable Windows updates and programs WinGet knows) with a checkbox per row and a selection bar above each list (shared CSS `.selection-bar`, counting and waiting for a selection with the script, plain GET forms without it). Missing: **Install now…** (Admin; an update not released for the ring yet is released for this server alone), **Hold…** and **End hold…** (Operator and Admin, holds of this server). Installed: **Hold…** and **Uninstall…** (Admin; optionally hold the updates). Each action opens a short confirmation (shared component SelectionSummary) that lists what it applies to and what it skips with the reason; the selection itself is never chosen a second time. The Updates menu keeps **Install all released now…**; "Uninstall update…" left the menu, the ⋯ of the histories and of the Software tab open the same uninstall dialog with one row. The Software tab shows only programs known to WinGet by default (views Known to WinGet, Newer version available, All programs).

After the first lab test (Marc, 2026-11-10): a banner **Certificate** (shared component `SoftwareTrustBanner`) on the overview, the Software page and the package pages warns while the central server uses a self-signed certificate and the agent setting "Trust the central server's own certificate for WinGet" is off, and names in red the servers whose last software installation failed because they do not trust the certificate (also on the server page), with a link to the agent settings; the setting stays off by default. Start rules are for one kind, Windows updates or software: **New** offers both, the dialog shows only the conditions of its kind, and "Create release rule…" on a software version opens a software rule with its package ID. The page of a software version names "Software", the package and its version in its header.

Adding software (Marc, 2026-11-13): the dialog pages the search results (10 per page) and shows errors inside itself; after **Add** the package page opens. The list and the dialog search name, ID, publisher and tags. The package page is where a package is managed: the box **Rollout** shows as status rows the start rule that starts its new versions (or that they wait for a manual start) and the number of assignments, and the action band offers administrators **Create release rule…** (a software rule with the package ID).

## 4. Server detail view

- Health status, agent version, build number/OS level
- Ring and group membership (including whether rule-based or manual)
- **Update history** with status and **source** (our solution or external, e.g. installed manually)
- Next maintenance window and the installations planned in it
  (implemented 2026-10-20: box "Planned for the next maintenance window")
- Live status with progress
- **Agent logs for troubleshooting** (rarely needed). Mechanism: request via the action queue, the agent delivers the data. A live retrieval with a direct request to the agent is not planned because of the communication model (the agent always initiates).
- **Remote actions:** restart client service, immediate update search with report, restart server, ask the agent to check in/look for an agent update. Shows queue state and execution progress per action.
- **Troubleshooting information** on failed updates (event log excerpt, optionally CBS.log), HResult in plain text.
Implemented (2026-10-18): health (offline, failed, reboot pending, warning, OK), pre-flight checks, last search error, missing updates with release state, assignment and effective windows, and the update history with plain-text results. The server list filters by name or domain, ring and health. Remote actions, agent logs, time zone and the next window as a date were added on 2026-10-19. Live status (2026-10-20): a box with step, progress, updates and start time while the agent works (page reloads every 10 seconds), status "Updating" during download and installation, and why a pending reboot waits. Server facts show the uptime and the last update search with its result; a "Recent activity" list shows registration, approval, inventory, update searches, installations, remote action results, restarts and agent updates (no heartbeats, kept 90 days; 2026-10-20). Not yet: troubleshooting excerpts. Agent versions appear in short form (major.minor.patch) and link to the server list filtered by agent version (2026-10-20).

## 5. Administration

### Servers and assignment

- **Ring assignment** in three levels: final ring as fallback → rule-based → manual override.
- **Grouping** with the same logic, with shipped standard rules for role detection (domain controller, Exchange, SQL, cluster, Hyper-V).
- **Remove server:** soft delete (history is kept) or hard delete (all data is deleted).
- **Exclusion** of individual servers or groups from the update process, **global pause**.
- **Approval of new clients** (manual with IP, name and basic information, or rule-based, see `03-communication-protocol.md`).

### Maintenance windows

Three levels: system default (Mon–Fri 19:00–05:00, Sat/Sun all day) → group → individual server. In addition, blackout times as a time filter on top of the ring release. One-time windows (2026-10-27) for all servers, a ring, a group or a server add dates on top of the weekly windows; "Next 30 days" shows weekly windows, one-time windows and blackouts of each level (system, ring, group, server) as one bar per day in a dialog.

Implemented pages (Admin role): Administration → Maintenance windows (system default), Server groups (create, delete, group windows), Assignment rules (create, delete). Servers and server detail (Reader role) show ring, groups and effective windows; administrators change the manual ring, manual groups and server windows on the server detail page.

### Release rules

Ring transitions (time-/success-based), rates, minimum/maximum wait times, manual gates, each also per update type/category.

Implemented: Updates page (rollout state per ring, queued updates, start/stop/override for Operators), ring transitions and gates under Pending approvals, Administration → Release rules (Admin) for transition rules and start rules. Rules per update category follow.

### Registration

Management of the approval rules for new agents (rule-based approval, e.g. domain member, verified by the central server against AD and DNS). Manual approvals run through the "Pending approvals / overrides" item. In addition: display of clone suspicions (same GUID from two sources) and of the central server certificate: uploading and approving a new TLS certificate (signed with the trust anchor, see `03-communication-protocol.md` 3.2), showing which agents already use the current binding, and showing local trust resets via the registry override.

### Users and roles

Local user accounts with Reader/Operator/Admin, and sign-in with Windows (Kerberos/NTLM, decided by Marc on 2026-10-21): AD groups are mapped to roles in the dashboard (stored by SID, the highest role wins), the account is linked to the user's SID and gets its role at every sign-in; the mapped group that gave the role and the time are stored with the account as a user claim (`susyphos:role-source`) at every sign-in and named in the account list (state of the last sign-in); the last local administrator always remains. Details: `docs/admin/README.md`, section 18.

### Audit and SIEM

View of the immutable audit log, configuration of the SIEM export (target endpoint and format, initially without filters).

### Backup

Configuration and triggering of the central server's backup function.

Implemented (2026-10-22): box "Move to a new server" announces the address of a central server restored from the backup; agents switch after checking the trust anchor (docs/03-communication-protocol.md, 3.4); the box lists agents that could not move.

### Agent settings

Implemented (2026-10-22): page Administration → Agent settings with the system defaults of the central agent settings (intervals, logging, resources, pre-flight, search, restart notice). Server groups and single servers override them in a collapsed "Agent settings" section of their forms that shows the applied value and its source; nothing is overridden by default. Layout (Marc, 2026-10-26): one box, sections with a small heading and a thin line, one row per setting with the label left, a field of fixed width with the unit inside and the range or source right; an inherited value has a dashed, greyed field, a value set here a solid one. The same layout in the group dialog and the server's Configuration tab, where a setting the agent applies differently is marked ("not applied yet", "server: …"); the former dialog of applied settings is gone.

### Agent rollout

Visibility of agent versions, state of the internal agent rollout, minimum version.

Implemented (2026-10-20): page Agents (role Operator; Admin for checking and releasing) with the agent versions the central server holds (source, release state per ring as tags, servers per version), release actions, "Check for new versions now", the installer download with address and anchor fingerprint in the file name, the agent versions reported by the servers and failed self-updates. The server detail shows the agent update state. Since 2026-10-31 the page is called SUSyphos and sits under Administration (`/administration/susyphos`, /agents leads there): version tiles for agent and central server, a donut of the servers by agent version with AD accounts without agent and unsupported ones, release notes per version, a narrow central server box and the installer.

### Integrated help

Requested by Marc (2026-10-21): every switch, input and relevant display is explained in a help built into the dashboard, reachable with one click from where it is used; dialogs and controls not visible on the page (modal dialogs, filter drop-downs) are shown with screenshots of sample data.

Implemented (2026-10-21): help pages under `/help` (index) and `/help/<page>`, written in Markdown (`src/SUSyphos.Server/Help/Topics`, compiled into the assembly, raw HTML disabled, file name prefix sets the order) and rendered with Markdig. Headings carry explicit ids (`## Column filter {#filter}`). A small "?" (`HelpLink`) after the page title and each box and dialog title (one per page, section and dialog, not per control; Marc 2026-10-21) opens the matching section in a new tab, so a half-filled form stays. Shared components point to their own sections without a visible link (`data-help` on table tools, column filters and the maintenance window editor). The help is open without sign-in (it contains no data of the installation). Screenshots under `wwwroot/help-images` are taken by the browser tests from the demo lab (`build/Update-HelpScreenshots.ps1`). The browser test `HelpCoverageTests` fails the build when a page or one of its dialogs has a visible field, button or switch whose help (nearest box, dialog or page link, or `data-help`) is missing, points to a missing section, or whose section does not mention the control by its label.

Layout (Marc, 2026-11-13, variant C): three columns. Left a slim list with the search, a link to the start page and the pages grouped into six areas (Getting started, Servers, Updates & software, Rollout & rules, Windows & security, Administration; `HelpCatalog.Areas`, a page not named there goes to Administration); in the middle the page at full width with a breadcrumb naming its area; right **On this page** with its level-2 sections, marked by the script while reading (progressive enhancement). Both side lists are sticky; on narrow windows they move above the page. The search (`/help?q=…`, GET, at most 100 characters and 8 words) looks for sections that contain every word, scores hits in the page title over the heading over the text and shows the words around the first hit with the hit marked; results are rendered as text (no HTML from the query).

## 6. Permissions (sketch)

| Area | Reader | Operator | Admin |
|---|---|---|---|
| Read dashboards, histories, logs | yes | yes | yes |
| Remote actions, approvals, overrides, pause | no | yes | yes |
| Administration, users, registration, SIEM, backup | no | no | yes |

> The assignment of individual functions to Operator/Admin is a sketch and not yet agreed.

## 7. Open points

- Exact permission assignment per function
- Escalation of notifications (reminders, further recipients) when nobody reacts; the channels themselves (e-mail, webhook) are implemented (decided by Marc on 2026-10-19, `docs/admin/README.md` section 20)
- Visualization details beyond the ideas listed

## 8. Design patterns (binding for every page)

Decided by Marc on 2026-10-25. New and changed pages use these patterns; existing pages are brought in line. Each pattern is one shared component, not markup repeated per page.

### Tiles

Key figures at the top of a page (overview, server details, AD coverage, agents, and wherever a page leads with numbers).

- **Header:** a short title in small type; optionally a link on the right, always named "Show ›".
- **Main part:** exactly one or two values, large and bold, centred horizontally and vertically. Two values take two equal halves, split by a thin vertical line in the middle, each centred in its half with a small caption below. A state is a pill (e.g. "Failed", "up to date"), not plain text. A distribution of states is a small donut with a legend (e.g. servers by status, AD coverage). Never more than two values; anything else goes to the footer.
- **Footer:** one line of small text below a thin separator, always at the bottom (unit, context, time reference); longer text is cut with "…" and shown in full as tooltip.
- **Edge:** a tile whose state needs attention gets a coloured left edge (red failure, amber warning); the edge never carries information the text does not say.
- All tiles of a row have the same height. Version numbers carry a "v" prefix (v0.7.7).
- **Rows:** the tiles of a row spread over equally full rows (Marc, 2026-10-31): seven tiles stand in one row where there is room, else 4 + 3, 3 + 2 + 2, then in two columns; a tile never stands alone in a row while others are wider. Pure CSS, from the number of tiles and the width of the page (`build/New-TileLayout.ps1` writes the rules), for every row of tiles.
- **Versions** (agent, central server; Marc, 2026-10-31): a pill for the state (Up to date, Update available, Rolling out, Update failed) above the version; an available update shows both, "v0.7.13 → v0.7.14". Nothing else in the main part; what to do or when it was checked goes to the footer.

### Action bands

The band of actions below the page title.

- One row of the regular dashboard buttons (bordered, icon from the Lucide set plus text).
- Actions of one topic with more than one entry form a drop-down button with ▼ (e.g. "Updates ▼", "Server ▼", "Rollout ▼", "Assign ▼", "New ▼"). A topic with a single action stays a plain button. Inside a drop-down, related actions are separated by a thin line; there are no sub-headings.
- The main group or action of the page is blue and first. Plain page actions (Refresh) are single buttons.
- Dangerous actions are red and stand on the right, grouped the same way (e.g. "Remove ▼" with Remove and Delete, "Block ▼"). Opposite actions (approve / reject) stay separate buttons.
- An action that does not fit the current state is greyed out with the reason as tooltip, not hidden.
- Views are not actions: what a list shows is chosen in its View menu (see "Table tools and views"), not in the band.
- Menus open without script (like the column filters); with script they close on a click elsewhere or Esc.

### Tabs

Pages with much content are split into tabs (Marc, 2026-10-25): server details (Overview, Updates, History, Configuration, System, Activity), update details (Overview, Servers, Timeline), Notifications (Channels, Events) and Release rules (Start rules, Rings).

- Title, action band and tiles stay above the tabs on every tab; the tabs hold the boxes below.
- The first tab is an overview of what matters now and links to the details in the other tabs.
- Tabs are plain links with the tab in the address (`?tab=…`): they work without script, survive a reload and can be linked to; "Show ›" on a tile opens the matching tab.
- A tab shows a count or a coloured badge when something waits there (e.g. missing updates, a failed check, "3 to do" or "1 failed" on the update page), so nobody has to open every tab.
- **Folder tabs** (Marc, 2026-11-06, mockup https://claude.ai/artifact/KjvTwGC3qBG5SRKwvUrsJ1): the tabs stand like index cards on a surface that encloses the boxes of the current tab; the current tab merges with the surface and carries an accent line on top, the others sit slightly darker behind it. The boxes on the surface have no shadow. On narrow windows the tabs wrap to a second row (a scrolling row showed a scroll bar on some systems, Marc 2026-11-08).
- One shared component for every page (`TabBar` with the content of the tab inside).

### Tables

Every list (Marc, 2026-10-25), built on the shared list components.

- **Box:** the table sits in a box with title, "?" and a short hint on the right.
- **Toolbar** above the header, laid out as in "Table tools" below: wide search on the left, View and Group menus on the right, active filters as chips on a line below. The toolbar stays visible when a view hides every row, so the view can be changed back.
- **Header:** sortable columns show ▲/▼ on the sorted column; filterable columns have a filter symbol, blue while the filter is active. A column filter opens below its header with a search in the values, the count per value, All and Apply; a checked value is shown, so without a filter every value is checked.
- **Columns:** fixed widths per list (no jumping while paging or filtering); numbers right-aligned; long text cut with "…" and shown in full as tooltip; tags (ring) and pills (state) follow the status pattern.
- **Selection:** a checkbox per row and "Select all" in the header (all, none or some). While rows are selected a bar appears above the header with the count, the actions for the selection (action band pattern) and "Clear selection"; selected rows are tinted.
- **Row actions:** last column, fixed width: at most one icon for the most common action plus "⋯" for the rest; the menu shows an icon per entry, dangerous entries red at the bottom behind a separator. A row that expands shows ▾ there instead.
- **Expanded row:** the details open right below the row, indented and lightly shaded, the row stays tinted. A table inside works like every table, compact: sorting, filters (as chips), and above 10 rows a search and pages of 10, with a note how many the filter hides. Outer and inner state both live in the address.
- **Grouping:** a group row with the value and the count above each group; columns stay aligned. One shared implementation for every list that offers the Group menu (`TablePaging.Groups`, `GroupRow`); a list may be grouped by default (accounts by source), and "No grouping" stays chosen in the address.
- **Pop-ups** (row menus "⋯", drop-down buttons, column filters and multi-selects) float above the page while open, so the scroll container of the table never cuts them off; near the bottom of the window they open upwards.
- **Footer:** count ("1–10 of 48 servers"), rows per page (10, 25, 50, 100) and pages.
- **Empty states:** "nothing there yet" explains what belongs here and offers the action to add it; "nothing matches" says how many entries search and filters hide and offers to clear them.

### Table tools and views

The bar above a table and the fixed views of a table (Marc, 2026-10-30, mockup https://claude.ai/artifact/3UzxJ1Cv3KHxRZEv6SkxPY), one shared component (`TableTools`, `TableView`, `TableFilter`). There are no separate switches that show or hide entries next to the search.

- **Layout:** on the left a wide search field (growing up to about 24rem) with a magnifier inside; Enter searches, there is no visible Apply button (a visually hidden one stays for assistive technology). On the right, as compact drop-down menus like the action bands: **View** (only where the table has views) and **Group** (only where it can be grouped). Below, on a line of its own: every active filter as a chip, and "Reset to <default view>" when the view is not the default. Chips from a link that are no column filter (e.g. "Assignment rule 3" on the server list) sit there too.
- **Icons in the default state:** while the default view applies, View shows only its icon; tooltip and hidden text name the view ("View: Open updates (default)"). Otherwise it reads "View: Needs attention 4 ▾", or "View: Custom" in amber. Group shows only its icon while nothing is grouped, and "Group: Severity" in the accent colour while grouped; its menu lists "No grouping" and the columns.
- **A view is a fixed set of column filters**, defined in code: no views of one's own, none saved, and the page does not remember the last view; every page opens with its default view, the first in the list. Search, sort, grouping and page size stay independent of the view.
- **The name follows the filters:** when the filters in effect match a view exactly (compared among the values that occur), the menu shows that view, however the filters were set. Otherwise the table shows "Custom", and the menu adds "Custom: filters changed from <default>" and "Reset to <default>".
- **A checked filter value is shown.** Without a filter every value is checked. A filter that keeps more than half of the values is written as an exclusion (`f.rollout=!Superseded`), so "everything except" stays right when new values appear.
- **Chips show every active filter**, also those a view sets (dashed outline while the filters match a view). × removes the filter of that column, which usually turns the view into Custom. An exclusion reads "Rollout: not Superseded, Completed, +3"; the tooltip lists every value.
- **The menu** lists each view with its row count (without search), a one-line description and a "default" tag on the default view; the current view is ticked.
- **Address, no script needed:** `view=<key>` selects a view; without it the default view applies, so "all rows" needs a view of its own (`view=all`). Changing a filter writes every filter in effect as `f.*` and drops `view`; the page then works out the view name itself. `view=custom` stands for "no filter" where an empty address would mean the default view; filter forms always send it.
- **When a table gets views:** only for real, recurring questions ("what needs attention", "what failed", "what is done"), always with one view without filter. Small tables and tables already split by purpose get none (groups, rules, approvals, AD coverage, timelines, missing updates, recent activity, Windows versions).

### Dialogs

Every modal dialog (Marc, 2026-10-25), built on the shared dialog component.

- **Two widths only:** narrow for short forms and confirmations, wide for long forms and dialogs with a preview.
- **Header:** title, "?" (help section of the dialog) and × to close. **Footer:** right-aligned, Cancel then the main action, named after what it does ("Create user", "Restart", never "OK"); an optional note on the left of the footer (e.g. when a change takes effect). The body scrolls, header and footer stay.
- **Fields:** stacked, label above, help below; two short fields may share a row. Long forms are split into sections with a small heading and a thin line.
- **Errors:** a refused save keeps the dialog open with everything typed; a short summary at the top ("2 fields need a change"), the specific message right at each field, the field outlined in red.
- **Dangerous actions:** the title is a question, the body says in plain words what happens and lists what is affected, the main button is red with the exact verb ("Delete with history"). An irreversible action needs a ticked "I understand …" first.
- **Choosing between options:** selectable options, each with a one-line explanation, and a single main button; the usual option is preselected. No dialog shows one button per option.
- **Preview:** where the setting affects servers (assignment rules, groups, agent settings), the wide dialog shows on the right what would change; it updates while typing with script and on "Preview" without.
- Dialogs open from the address (`?dialog=…`), so they work without script and survive a reload; they close with ×, Cancel or Esc, and focus starts in the first field.

### Forms and fields

Every form, in dialogs and on pages (Marc, 2026-10-25).

- **Field anatomy:** label above (small, bold), "optional" next to the label of a field that may stay empty, help text below. Units sit inside the field on the right ("30 seconds"); several values are chips in one field.
- **Selection fields** look like text fields (same height, full width of their column) with a chevron icon at the right edge, whatever the text length. Drop-down *buttons* (action bands, row menus) are buttons: as wide as their text, the caret beside the label.
- **States:** focus with a blue ring; error with a red outline and the message below; disabled greyed with the reason as help; read-only (no right to change) as plain text, not as a locked field.
- **Inherit:** every setting that can come from a level above (ring, reboots, Automatic Updates, Microsoft Update, maintenance windows, agent settings) has an "Inherit" switch at its label. While on, the field shows the inherited value dashed and greyed with its source below; switched off, the field is editable.
- **Switches and checkboxes:** a switch turns a feature on or off (channel, schedule, coordination); its fields hang below it, indented with a thin line, greyed while it is off. Plain options inside a form are checkboxes.
- **Adding to a list:** below the list a lightly tinted block holds all fields of the new entry and "+ Add" in one row, the button aligned with the fields; help and warnings sit right below the block, never below a single field (a layout test checks that the fields of every add row end on one line).
- **Dates and times** (Marc, 2026-10-27): one shared date field everywhere: the date as YYYY-MM-DD in a text field with a small calendar (script) and the time from the 24-hour list, in the time zone of the central server; no browser date or time pickers, which follow the browser's language (US dates, AM/PM). A UI test fails on any such input.
- **Settings pages:** one form across all boxes with Save (and Discard changes) in the action band at the top; with script "Unsaved changes" appears as soon as something changes, and leaving the page asks first.

### Status indicators

How states are shown everywhere (Marc, 2026-10-25).

- **Five status colours with fixed meanings**, never used for anything else (rings and charts use the categorical palette): green = good (done, healthy, up to date, succeeded, released); blue = in progress (running, pending, updating, waiting for the window); amber = attention (warning, reboot pending, waiting for approval, update available); red = problem (failed, offline, alarm, blocked, withdrawn); grey = neutral (not needed, queued, superseded, expected, off). Colour is never alone: a word or an icon always goes with it.
- **One form per job:**
  - *Pill* (coloured background, colour and text only, no dot since Marc 2026-11-25): the state of a thing; large in tiles.
  - *Tag* (filled grey, square corners): a category or origin, not a state (classification, "manual", "rule", "SUSyphos", "Installation").
  - *Pill with a detail* (Marc, 2026-11-06, mockup https://claude.ai/artifact/Brf5riMxPZLx7wF2wm61E2, variant E): a detail of a state (time, error code, source) never stands as text next to the pill; it sits behind a tinted "i" segment at the right end of the pill, whose card opens on hover and stays open on click, floating above the page so no table clips it. Rows keep their height. Shared component `StatusTag` with `Detail`.
  - *Category tag* (a pill tinted in the categorical palette, one line, short name with the full name as tooltip where names are long; shared component `CategoryTag`, Marc 2026-10-26, pill shape 2026-11-08): where a column tells kinds apart, each kind gets its own fixed colour (account source: "Active Directory", "Local"; role: Admin, Operator, Reader; classification of an update: security and critical updates, definition updates and drivers in their own colour, the rest grey, shared component `ClassificationTag`; Marc 2026-11-06). Never a status colour, so it does not read as good or bad.
  - *Optical middle:* the text of pills, tags and tab counts is centred by the font's own metrics (CSS `text-box: trim-both cap alphabetic`), never by pixel offsets that fit one font only; `PillAlignmentTests` checks it with Segoe UI Variable, Segoe UI and Arial (Marc, 2026-11-08).
  - *Ring tag*: outlined in the ring's colour with the ring number ("1 Pilot"); one fixed colour per ring.
  - *Ring stage* (Marc, 2026-11-08, variant A of https://claude.ai/artifact/L64dBN9sUoMq6tn9XrzfKM): the state of a rollout in each ring as a box with the ring number in the ring's colour: dashed and faded while the ring is not reached, filled once released, a small badge for done (green check), failures (red "!") and a waiting gate (amber dot), hatched while held.
  - *Dot*: a small indicator next to a value, explained in its tooltip (e.g. heartbeat freshness).
  - *Icon mark*: a state in front of a value (agent version: ✓ current, ↑ update available, – failed).
  - *Edge*: a tile or box that needs attention.
- **Alignment:** an indicator and its text form one line box, centred vertically, with fixed sizes (dot 8 px, icon mark 16 px, pill and tag 20 px high) and a fixed 6 px gap; table rows have one fixed height, so rows with different indicators line up.
- **Severity** of notifications, banners and messages: Critical = red, Warning = amber, Info = blue, as the same pill everywhere.
- **One vocabulary:** a state has one word everywhere ("Failed", not "Error"; "Reboot pending", not "restart pending"; "Offline"; "Up to date"). Words and colours come from one shared table in the code.

### Switched-off features

A feature an administrator switched off (so far: software management with WinGet, Marc 2026-11-09) keeps its pages reachable, but their content is blurred and cannot be used; a notice box in front names the feature, says what is switched off and offers the switch to administrators (shared component `FeatureOff`). Nothing of the feature's data is deleted.

### Messages

How the dashboard tells what happened and what lasts (Marc, 2026-10-25).

- **Result of an action:** one line with an icon right below the page header; green when done, red when refused (with what to change). The text says what happened ("The restart of LABSQL01 is queued; …"), never just "Success". Success fades after 10 seconds, an error stays until closed.
- **Toast:** when the page keeps its scroll position after an action, the same message also appears at the top right, with a thin line while a success fades. Without script the line at the top is enough.
- **Lasting banners:** a state of the page's object that lasts (restart planned, installations paused, blackout, update blocked or withdrawn) is a banner below the header in its severity colour, with one sentence on when and why and, on the right, the action that ends it ("Cancel restart", "Resume"). It stays as long as the state; at most two at a time, the more severe first.
- **Notes in boxes and forms:** explanations grey with an "i"; a warning about the current input amber with a "!", right where it applies; no coloured background inside boxes.

### Page header and boxes

- **Page header:** breadcrumb on every page below the top level, icon, title and "?", one subtitle line with the key facts only (explanations belong in the help).
- **Order of a page,** always: messages and banners, action band, tiles, tabs, boxes.
- **Boxes:** title with "?", a short hint on the right (one line, about 60 characters at most), optionally a state pill or switch in the header. A box with its own form has a footer: Save (and further box actions) on the right, an optional note on the left. Tables fill the box edge to edge.
- **Layouts:** one column, two equal columns, or main and side column (2 : 1).

### Detail views: Status and Details (Marc, 2026-11-13, mockup https://claude.ai/artifact/XD3F44t8Zo5K41uuHFD1Dm, variant C)

Text-heavy detail boxes have up to two parts, each with a small uppercase label. The former two-column fact list (`dl.facts`) is gone.

- **Status** (`StatusList`): one row per state, like the pre-flight checks: pill in a fixed column, name (semibold), short value, then the muted explanation after " · " (never in the same sentence), and links or KB chips at the right edge. Text links end with "→"; no links in parentheses. Rows that need attention come first: fail, then queue and pend, then ok and neutral. Only rows with a state belong here. In a narrow box (below about 46rem) pill and name share the first line, value and link go below in the second column.
- **Details** (`FactGrid` with `Fact`): facts without a state in a calm grid on `--surface-2`, label above value, optional muted second line; columns `repeat(auto-fill, minmax(13rem, 1fr))`, long values span the row. Roles, groups and tags as tags; monospace only for builds, versions, IDs and thumbprints; missing values are "–". A box without states holds only this part; in an expanded table row the grid is embedded.
- **Security baseline** additionally shows the baseline track above the status: one segment per monthly baseline (the last four), "installed" or "missing since", the server build marked, one sentence below with the KB that closes the gap.
- When to use what: a state an administrator may have to act on is a status row; everything else is a fact. Pills never stand inside a fact or a sentence. CSS only, no script; no horizontal scrolling down to 1024 px.

Places: server tabs Security, System and Configuration (read-only assignment), the expanded row of the update list, the package page ("About this package" with the agreements as a status row), the certificate in use and the expanded certificate row ("not usable" as a status row), the central server on the SUSyphos page and the start rule of an update.

### Charts

- Donut sizes: 40 px in table cells, 64 px in tiles, 120 px in boxes (with the total in the middle). Bars are thin.
- Donut legends (all donuts with a legend, in tiles and boxes; shared component `DonutLegend`, Marc 2026-10-26): parts sorted by count, the largest first, and the donut segments in the same order; parts with a count of zero are left out; one line per part that never wraps, the count right-aligned; at most four lines, from a fifth part on three lines and "+N more" with the sum and the hidden parts as tooltip, so tiles in a row keep their height.
- Status colours for states, the categorical palette for categories (rings, classifications), assigned in a fixed order.
- A legend from two series on, a tooltip on every mark, and "Show as table" below larger charts.

### Texts and formats

One way to write each kind of value, produced by shared helpers in the code.

- **Date and time:** "2026-10-25 14:23", server time, 24 hours; relative times ("in 9 hours") only as an addition.
- **Durations:** "5 minutes", "1–2 days".
- **Numbers and percentages:** digit grouping and decimal separator come from the regional settings of the central server's operating system (never hard-coded); a percentage is the number, a space and "%" ("75 %").
- **Versions and updates:** "v0.7.7", "KB5066791".
- **Buttons:** verb first, sentence case, "…" only when a dialog follows ("Restart server…"); never "OK".
- **Titles and labels:** sentence case, no full stop. **Notes and messages:** full sentences with a full stop that say what happened.

Restart pending and refused restarts (2026-11-13, LABVEX01): an update installed by SUSyphos that the server still reports missing while a restart is pending shows **Restart pending** (pill pend) in the open updates of the server and on the update page, not Successful, and does not count as missing again; a restart Windows refused shows as a red status row **Restart** on the server page (tab System) with the exit code of the shutdown tool in words.


Group page (Marc, 2026-11-13, mockup https://claude.ai/artifact/3RNg9cd3m8TKXYxVnJm8mh): /administration/groups/{id} replaces the edit dialog of a group: tiles (members, coordination with a red edge while stopped, lease holder, windows), members with ring, how they joined and their lease, then maintenance windows, reboots and Windows Update, coordination (with Resume group) and agent settings, each a form of its own. **New group** is a short dialog (name, description, coordinated) that opens the page. The group list has a State column (stopped / lease holder) and Resume group in its ⋯ menu; the server page names its groups with links below the title, warns while a coordinated group is stopped and says in Tasks who holds the lease it waits for. Lease holders come from GroupLeaseStatus (one query path for list, page and server). The assignment rule dialog warns when a rule for a coordinated group would put servers into a second coordinated group.


Software windows (Marc, 2026-11-13, mockup https://claude.ai/artifact/QzSWQjB1LZY82rpyJieLWb, variant A): the window box of the maintenance windows page and of the group page has the tabs **Windows updates** and **Software** (shared components WindowTabs and SoftwareWindowsBox; software in violet #6B4FBB); the server page has a Software windows box below the assignment. **Next 30 days** draws the software windows as a second, thinner violet line per day. The week grid of each tab draws the other kind as a thin, paler line below each day (green maintenance windows on the Software tab, violet software windows on the updates tab) with a legend; without software windows of their own there is no second line.

Scripts of WinGet packages (Marc, 2026-11-13/14, concept https://claude.ai/artifact/D4zqEgR9uWNiUsG4D8TynE): a **Scripts** box and a status line on the package page; a script page per phase (`/software/{package}/scripts/{phase}`) with status, details of the approved revision, content, parameters and revisions, action band **Approve and sign…**, **Save draft**, **Discard draft**, **Delete script…**; **Script values…** per assignment; the switch **Scripts for software** with the key under Agent settings; a **Script runs** box on the server's History tab and the page **Script output** (`/servers/{id}/script-runs/{run}`) with result, counts, filter by stream and .log download. Every role reads scripts and outputs; administrators change them.
