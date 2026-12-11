# Overview {#top}

The start page shows at a glance whether updates reach the servers, what is going wrong and what waits for a decision. All numbers count approved servers only; servers waiting for approval appear under [Approvals](help/approvals).

![The tiles at the top of the overview: servers reporting, pending updates, server status, compliance, AD coverage and the central server](help-images/overview-tiles.png)

The time under the title ("As of …") is when the page was built, in the time zone of the central server. The page does not refresh by itself: reload it to see new numbers.

## Global pause and blackouts {#pause}

**Refresh** in the band loads the page again with the latest numbers.

**Pause all installations** (operators and administrators, red on the right of the band) starts the global pause at once for every server. Agents start nothing new: an installation that is already running ends, but no new one starts, and no server is restarted for updates. Searches, inventory and heartbeats continue. While the pause lasts, a red banner **Paused** below the title says so, with **Resume installations** on the right; agents continue in their next maintenance window. Both are recorded in the [audit log](help/audit-log). Use the pause when a released update turns out to be harmful and you need time to stop its rollout.

A banner **Certificate** appears when servers cannot install software because they do not trust the certificate of the central server, or while it uses a self-signed certificate without the agent setting that lets WinGet trust it; see [The certificate of the central server](help/software#certificate). It is not shown while a pause or blackout banner is.

An amber banner **Blackout** appears while a blackout period from [Maintenance windows](help/maintenance-windows#blackouts) is active, with its end and reason; like the pause, it stops new installations until it ends. **Show blackouts** opens the list.

## Key figures {#figures}

Each tile has a title, the values in the middle and one line of context at the bottom; **Show ›** opens the list behind it (for most tiles the server list filtered to the servers it counts). A coloured left edge marks a tile that needs attention: red for failures or offline servers, amber for warnings.

| Tile | What it shows |
|---|---|
| **Servers reporting** | Approved servers that sent a heartbeat within the last hour, of all approved servers. A server that stays silent longer is "Offline". |
| **Updates** | **To install**: released installations not done yet (server × update); each server installs them in its next maintenance window (the footer says on how many servers). **Rolling out**: updates whose rollout is running and that are still missing somewhere, also those waiting for a later ring. **Show ›** opens the update list. |
| **Server status** | Approved servers by status as a donut (OK, Updating, Reboot for reboot pending, Warning, Failed, Offline); each entry of the legend opens the server list filtered to that status. Failed means the last installation or a pre-flight check failed (for example not enough disk space or a stopped Windows Update service). The footer names the warnings that occur: update source WSUS, Windows installs updates on its own (Automatic Updates), low disk space; "no further warnings" when there are none. |
| **Compliance** | Released installed (patch compliance): share of approved servers that have every update released for their ring installed. Fully patched: share whose update search reports no missing update at all, also none the rings still hold back. The difference is what the rings deliberately hold back. **Show ›** opens the servers that are not fully patched. |
| **Security baseline** | Servers on the newest security build of their Windows version, of all servers it can be checked for, and how many have a vulnerability Microsoft knows to be exploited (red edge then); **Show ›** opens [Operating systems](help/operating-systems). |
| **AD coverage** | Only when the directory was read: supported server accounts in Active Directory that run an agent, of all supported accounts. Opens the [AD coverage](help/coverage) list. |
| **Central server** | Up to date or Update available, with the version this central server runs; **Show ›** opens it on the [SUSyphos](help/susyphos#server) page with the download. |

## Deployment by ring {#rings}

One row per ring, in rollout order. The ring tag (number and name, outlined in the colour of the ring) opens the server list filtered to that ring.

- **Servers**: approved servers in the ring.
- **Status (server × update)**: one bar segment per installation state, counting each server once per update that is still open somewhere (updates installed everywhere drop out, so the bar shows the work left): *Installed* (green), *Ready to install* (blue), *Waiting for release* (grey-blue) and *Failed* (red); the legend explains each name in its tooltip (see [Deployment states](help/overview#states)). The line below names what is open, with the number of updates where it differs ("2 failed on 1 update, 3 to install"). Every part of the bar and every part of that line is a link: it opens the [update list](help/updates#ring-filter) with the updates of this ring in that state, for example the red part the updates that failed on at least one server of the ring. A ring with servers and nothing open shows a full green bar with *everything up to date*.
- **State**: *Healthy* (nothing open), *Waiting for release* (updates wait until the rollout reaches this ring), *Rolling out* (installations pending), *Failures* (at least one failed installation), *Awaiting approval* (a release gate waits for a person) or *Alarm* (the rollout stopped before this ring because a threshold was exceeded).

## Needs attention {#attention}

Everything that waits for a human decision or points to a problem, each with a button that leads to where it is resolved. **Notifications** (the bell in the top bar) shows the number of open topics on every page and leads here:

- **Stopped before this ring** (state of the ring, red): a rollout stopped before a ring, with the reason (for example too many failures in the previous ring). Open the update to look at the failures and decide.
- **Release gate**: an update waits for a manual release to the next ring.
- **Clone**: servers were blocked because the same agent credentials were used by two hosts in turn (a cloned virtual machine). Review them under [Approvals](help/approvals#blocked).
- **Registration**: new servers wait for approval.
- **Lease**: the installations of a group failed or expired several times in a row; the central server issues no new installation slots for the group until an operator resumes it.
- **Failed** and **Offline**: servers with a failed installation or without a heartbeat for over an hour.
- **Support**: servers without Extended Security Updates after the end of support (red, "Unsupported"), servers past the end without ESU found yet (amber, "Ended") and servers whose support ends within 180 days (amber); **Show servers** opens the server list filtered to them.
- **Security**: servers with a vulnerability Microsoft knows to be exploited (red), servers missing a security baseline released longer ago than the way through the rings takes (amber; the maximum waits of all transitions plus a week, or `Security:BehindDays`), and a share of servers behind the baseline of at least 20 % (amber, `Security:BehindPercent`); see [Operating systems](help/operating-systems).
- **Update**: a newer version of the central server is available; **Show** opens it on the [SUSyphos](help/susyphos#server) page with the download.

"Nothing waits for a human decision" means the list is empty.

**Acknowledge** (operators and administrators) hides a topic you know about, for example servers that deliberately run past their end of support. What is acknowledged is the topic, not each server: the entry shows again by itself as soon as it concerns more items than when it was acknowledged, and an acknowledgement ends when the topic is resolved, so it shows again the next time it comes up. The line **N acknowledged topics hidden** below the list opens them with who acknowledged them and when; **Show again** brings one back at once. Every acknowledgement is in the audit log.

**Debug mode** entries list servers in debug mode and the central server when it is in debug mode (see [Debug mode](help/server-detail#debug)).

## Running now {#running}

Shown only while one runs: the servers that download, install or uninstall updates or software right now, with the step (and its progress where Windows reports one), since when, and the updates and software versions they work on. The page updates itself every 15 seconds meanwhile, so a running **Install now** can be followed here without opening the server.

## Next installations {#next}

Released updates that are not installed everywhere yet, ordered by the earliest time one of the servers will install them. **Earliest installation** is the start of the next maintenance window of the first server that still needs the update, or "due now" when a window is already open. **Servers** counts the servers that still need it, **Rings** the rings they are in.

## Statistics {#statistics}

**Show** picks the statistic, **Period** the last 30, 90 or 365 days (up to 90 days one value per day, beyond that per week); with script the chart changes at once. Every mark shows its value as a tooltip, two or more series have a legend, and **Show as table** lists the same values.

- **Patch compliance and fully patched** (default): both shares per day as lines. A drop after a release is normal and closes as the servers install in their windows; a curve that stays low points to servers that never get a chance to install (no maintenance window, offline, failures).
- **Servers by status**: approved servers per day by status (OK, updating, reboot pending, warning, failed, offline) as stacked bars.
- **New updates by classification**: updates reported for the first time, stacked by classification; each classification keeps its colour.
- **Installations**: installations by SUSyphos (succeeded, failed) and outside SUSyphos from the Windows Update history (kept for 90 days).
- **Open updates: released and held back**: open server × update pairs per day, released and waiting for installation, or held back by the rings.
- **Time from release to installation**: median days from the release in a ring to the installation by SUSyphos, one line per ring.
- **Restarts**: server starts per day, those after a SUSyphos installation that needed one or a requested restart apart from the others (the activity list keeps 90 days).
- **Most frequent error codes**: the ten most frequent error codes of failed installations in the period, with their explanation.
- **Security baseline**: share of the servers on the newest security build of their Windows version per day.
- **Open vulnerabilities**: open server × CVE pairs per day, and of those exploited ones.
- **Patch day to installation by Windows version**: median days from the release of a security baseline to its installation, per version.

The central server records the daily values (status, fully patched, open updates) from version 0.7.7 on, so those charts fill from then.

## Deployment states {#states}

The same four names and colours appear in every legend, bar, donut and pill:

- **Installed** (green): The server reported the update as installed.
- **Ready to install** (blue): Released for the server; it installs in its next maintenance window, or right now with Install now.
- **Waiting for release** (grey-blue): The server needs the update, but its ring has not released it yet.
- **Failed** (red): The last installation on the server failed; the agent tries again in its next window.

Donuts add **Not needed** (grey): The server does not need the update (not applicable, or a newer one replaces it). Amber stays for what needs attention, such as a release gate or a warning.
