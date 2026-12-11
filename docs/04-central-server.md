# Central Server: Functions, Data Storage, Security, Operation

> See `01-architecture.md` for the overall context and `03-communication-protocol.md` for the interface.
> A worked-out table schema is still pending. This document describes the domain entities and rules it will be derived from.

## 1. Data storage

- **SQLite**, no separate SQL Server installation. Portable and usable at customers without existing database infrastructure.
- Deliberately relational (rather than LiteDB), because the dashboard needs statistics via SQL aggregation (failure rates, timelines, compliance trend).
- No real high availability (multi-master). Protection through the backup function.

### Backup

- Created by the central server service itself as one ZIP archive: a consistent copy of the database (SQLite online backup, no pause of the service needed), the encrypted trust anchor and a manifest. Implemented as an on-demand download in the dashboard (Admin); since 2026-10-20 also a daily scheduled backup into a local folder or share with a number of archives to keep; its password is stored DPAPI-protected on the central server and is not part of any backup.
- The backup contains the private **trust anchor** of the central server (file `Trust:AnchorPath`, default `%ProgramData%\SUSyphos\Server\trust-anchor.key`, see `03-communication-protocol.md` 3.2). Without it, all agents lose trust after a restore. In the archive it is encrypted with a backup password chosen at download (PKCS#8, AES-256-CBC, PBKDF2-SHA256 with 600,000 iterations, at least 12 characters; decided by Marc on 2026-10-19, lowered from 16 on 2026-10-26).
- Restore by command line (`SUSyphos.Server.exe restore <zip>`, service stopped): everything is validated before anything is replaced. The key is staged machine-protected and re-protected for the service account on the next start, since DPAPI ties it to an account.
- No automatic external transfer needed. The servers are backed up externally anyway and include the local image.
- Litestream was deliberately rejected (disaster recovery only with manual failover, no real HA).

### Update lifecycle

- An update is archived (hidden from the lists, history kept) when no approved server has reported it as missing for 90 days and no server still has to install a release of it. Reported as missing again, it returns. One year after archiving it is deleted with its rollout, releases and installation history. Both times are configurable (`Updates:*`). Decided by Marc on 2026-10-19.
- Updates replaced by Microsoft drop out of the search results of the agents and are archived by the same rule; Windows Update does not report the replacement, so a faster archive of replaced updates would need the agent to report superseded update IDs (not implemented).

### Deployment

- Classic Windows installer that installs and starts the service with a default configuration.
- On updates the existing configuration is preserved. Changes to configuration or database schema (migration) are detected and applied automatically by the installer or the next service start.
- On breaking changes, a central server version always ships with the matching agent version.

## 2. Domain entities (draft)

| Entity | Main contents |
|---|---|
| **Server/client** | **Client GUID** (issued centrally, unchanged across renames and domain rejoins), registration state (pending/approved/deleted/blocked on clone suspicion), name, IP, domain membership, OS version, build/UBR (updated on every sync), agent version, detected roles, ring, groups, update source (WU/WSUS), heartbeat time |
| **Update (catalog)** | Unique update ID with revision, KB, title, category/type (e.g. security, feature), aggregated from agent reports |
| **Ring** | Name, order, transition rules; the final ring (by default Production) is also the fallback ring. Administrators add rings before the final ring and delete rings without servers and rules; the final ring always stays (Marc, 2026-10-19) |
| **Ring update state** | Per update **and** ring: feedback rate, success rate, minimum/maximum wait time, transition state, release gate |
| **Group** | Members (rule-based/manual), coordinated group yes/no (leases), maintenance window |
| **Assignment rule** | Attribute/AD conditions for ring and group assignment, priority, manual overrides |
| **Maintenance window** | System default, group override, server override |
| **Installation/history** | Per server and update: update ID + revision, ResultCode, HResult, reboot required/performed, start/end, **source** (our solution or external/manual) |
| **Remote action (queue)** | Per client: action, order, status, progress in % |
| **Lease** | Per coordinated group: holder, expiry, result |
| **User** | Local accounts, role |
| **Audit log** | Immutable, separate from regular reporting |
| **Approval rule (registration)** | Rules for rule-based approval of new agents (e.g. domain member, verified by the central server against AD and DNS), state of pending manual approvals |
| **Agent release** | Version, rollout ring membership, minimum version |
| **Software package** (0.9) | WinGet package ID, name, publisher, links, logo, agreements accepted by whom; its versions are entries of the update catalog (section 7c) |
| **Installed software** (0.9) | Per server: uninstall key or MSIX package, name, version, publisher, matched WinGet package and version |
| **Package assignment** (0.9) | Package to a group or a server, install or uninstall, newest or fixed version, uninstall when removed |
| **Software uninstallation** (0.9, Marc 2026-11-14) | A remote action with `PackageId` per server; `AgentActions.BatchId` groups the actions of one "Uninstall from servers…" for the progress on the package page. Done when the action succeeded and the next inventory no longer lists the package; the server history shows it as operation "Uninstallation" from the action (no row in `Installations`). |

## 3. Ring logic

### Transition types

- **Time-based:** the ring starts at a fixed time.
- **Success-based:** the next ring starts only when the previous one has a sufficient success rate.

### Rates

- **Feedback rate** (how many servers reported at all) and **success rate** (successes among the received reports) are evaluated separately, so offline servers do not distort the success rate.
- **Minimum wait time** before the transition. **Maximum wait time:** when it is reached and the success rate of the reports so far is above the threshold (even if the feedback rate was missed), the rollout proceeds. If the success rate is poor, it does **not** roll on automatically; instead an **alarm** is raised for a human.

### Reference: per update

The entire release logic (rates, wait times, transition) applies **per concrete update within a ring**, not to the ring as a whole. Several updates pass through the same ring independently and in parallel.

### Additional rules

- Optional **manual release gate** per ring transition (e.g. mandatory for pilot → production). Notification channel and escalation for an outstanding release are still to be worked out.
- Release rules (wait times, rates) can additionally be defined **per update type/category** (e.g. security vs. feature).
- **Global pause:** while active, agents start no new installations. Health check, search and reporting continue normally. Implemented: switched by an Operator on the overview page; `Installation:GlobalPause` in the configuration forces it on.
- **Manual override per update:** bypasses ring logic, rates and wait times and puts the update into the next possible installation window (e.g. critical security updates).
- **Exclusion** of individual servers or entire groups from the update process, in addition to the global pause.
- **Blackout/installation time windows** (black/white list) act as a time filter on top of the ring release.
- **Staggering/offset** of installation times within a ring (e.g. so not all domain controllers install at the same time).
- Optional **random delay** for ungrouped servers.

### Implemented (2026-10-18)

- **Start rules** decide how an update enters the rings when an approved server first reports it as missing: the matching rule with the lowest priority number applies; conditions are classification, MSRC severity and title pattern, and since 0.9 the kind (Windows update or software) with package ID pattern and publisher for software (all set conditions must match). "Automatic" starts the rollout with an optional delay (0–720 hours) before servers of the first ring may install it; the transition wait time starts after the delay. "Manual" keeps the update **queued** until an Operator starts it; so does the absence of a matching rule. Default (decided 2026-10-18): one rule without conditions, automatic, no delay, so every update starts automatically. A start rule may release the update in further rings at once (e.g. definition updates in every ring); rings in between follow their transition rules (Marc, 2026-10-19).
- **Transitions:** Pilot → Test and Test → Production each have a minimum and maximum wait time, a minimum feedback rate and a minimum success rate, and a manual gate. Defaults: Pilot → Test 2–7 days, Test → Production 3–10 days, each 80 % feedback and 95 % success; the manual gate is on for Test → Production only. Wait times run from the release in the source ring. Only success-based transitions are implemented; fixed start times are not.
- **Rates** are computed from the servers currently in the source ring: targeted = servers the update was released to or that reported a result; the last result per server counts, so a successful retry replaces a failure. If no server of the ring needs the update, the transition passes after the minimum wait time.
- **Decision:** rule met → next ring released, or "awaiting approval" with a manual gate; feedback met but success poor, or nothing reported at the maximum wait time, or poor success at the maximum wait time → **alarm**. Gates and alarms are decided by an Operator (approve, release anyway, or stop the rollout). An alarm clears itself when the rule is met again (Marc, 2026-11-13; e.g. a server that failed has the update installed by now): the transition then goes on as it would have, to the gate or to the release, recorded in the audit log as "Rollout.AlarmCleared". Until then it stays.
- **Override** releases the update to every ring at once; **stop** withdraws all releases of the update that are not installed yet; a stopped rollout can be resumed.
- **Releases:** an approved server gets an update when it is released for its ring and the server reported it as missing; the release stays until the inventory reports the update as installed. A ring change moves the releases. The earliest installation time is the release time of the ring.
- The central server evaluates rollouts every `Rollout:EvaluationInterval` (default 1 minute).
- Security note: only approved agents report updates, so only they can start a rollout by a start rule. A rollout of an update ID that a single agent invented reaches only servers that report the same update as missing themselves, and the agent installs only updates its own Windows Update search returns.
- Implemented 2026-10-20: **blackout periods** (UTC time spans with a reason in which no installation starts anywhere, delivered like the global pause; Administration → Maintenance windows) and a **spread per ring** (0 to 168 hours; each server gets a fixed offset derived from server and update for the earliest installation, so a ring does not install all at once; applies to new releases). Leases for coordinated groups exist since 2026-10-19. Implemented 2026-10-27 (decided by Marc, schema approved): **holds** per update (ID and revision) for a ring, a group or a server with an optional end (table `UpdateHolds`; the release planner withholds the update there, a held ring blocks the transition to the next ring, ended holds are deleted by the rollout worker) and **one-time maintenance windows** for all servers, a ring, a group or a server (table `OneTimeWindows`, UTC, at most 7 days, valid for every update, kept 30 days after their end; adding or removing one increases the release version of the servers concerned). A 30-day preview combines weekly windows, one-time windows and blackouts per level. Also 2026-10-27: a deployment that succeeded and whose update a later search reports again (uninstalled) counts as pending again and is released again; removing a server can wait for its agent to uninstall itself (pending removals and the remembered removed hosts are kept in the settings table, no schema change), and a removed host is never approved by a rule again; results of manual remote actions are listed on the Approvals page until acknowledged (acknowledgements in the settings table). Not yet implemented: transition rules per update category and exclusions (proposal to Marc: start rule mode "Never").

### Ring and group assignment (three levels)

1. **Fallback:** servers without an assignment are in the final ring, by default Production (deployed last; decided 2026-10-18, no separate Default ring).
2. **Rule-based** by attributes (values reported by the client, AD attributes, AD group memberships).
3. **Manual assignment** of a server or group, overriding the rules.

Grouping uses the same logic. In addition, predefined standard rules for automatic **role detection** are shipped (see `05-agent-design.md`).

Implemented (2026-10-18): the rings `Pilot`, `Test` and `Production` are fixed. An assignment rule has a priority, a target (ring or group) and up to three conditions that must all match: detected role, DNS domain and host name pattern (`*` and `?`). Ring: manual assignment, else the matching ring rule with the lowest priority number, else `Production`. Groups: every matching group rule adds the group; manual memberships are kept independently. Assignment is recalculated on registration, after every inventory, after every administrative change and on start. Conditions on AD attributes and AD group memberships are not implemented yet.

**Derived flow on first registration** (from the registration flow in `03-communication-protocol.md`, not yet explicitly confirmed): since the inventory (including detected roles) is available before approval, group and ring rules can apply immediately on approval without first landing in the fallback ring.

### Group coordination (leases)

- For coordinated groups (e.g. domain controllers) where not all members may install/reboot at the same time, coordination runs **centrally in the central server** (not server to server). No single hanging server may block the group (lease with expiry).
- **Quality gate:** if several leases in a row fail or expire without feedback, the central server stops issuing leases for this group.
- Leases apply only to explicitly coordinated groups. All other servers install on their own.
- Implemented (2026-10-19): a group is marked as coordinated with a share in percent and a maximum (default 25 %, at most 5; Marc: percent plus absolute, at least 1 so small groups still progress). Members learn from the release list (`requiresLease`) that they need a lease before installing or rebooting (`POST /api/v1/agents/lease`; a member of several coordinated groups gets leases in all of them or none). A lease lasts 2 hours. The agent releases it with the outcome (`POST /api/v1/agents/lease/release`) right after the installation, or after the server has restarted if the agent itself restarts it; without reboot permission the lease is released right away. Failed or expired leases in a row stop the group after 2 (or as many as the group has members, if fewer); a success resets the count. An Operator resumes a stopped group under Pending approvals; the overview lists it under Needs attention.

## 4. Maintenance windows

**Weeks of the month (Marc, 2026-10-20):** a window can apply only in some occurrences of its weekday in the month (1st to 4th, last) or in all except some of them, e.g. "2nd Tuesday 22:00–02:00" or "every Saturday except the last". The occurrence of the day the window starts counts. Stored as `weeks`/`exceptWeeks` in the window; agents from 0.7.1 evaluate it (shared `MaintenanceSchedule`). Older agents are not handled specially before the first production release (Marc, 2026-10-20).

Three levels following the same pattern: **system default** (Mon–Fri 19:00–05:00, Sat/Sun all day, changeable in the dashboard) → **group level** → **individual server**.

Implemented (2026-10-18): the most specific level with windows wins. Server windows replace everything else; otherwise the windows of all groups of the server apply together (union); otherwise the system default. The central server stores the resulting effective windows per client and delivers them with the release list; a change increases the release version so the agent fetches it. Windows are entered as text, one per line, e.g. `Mon-Fri 19:00-05:00` or `Sat,Sun 00:00-24:00`, at most 14 per level.
Reboot policy (implemented 2026-10-18) follows the same three levels: server setting, otherwise the groups of the server (if any group says "Never", it wins), otherwise the system default ("Never" unless changed). The effective policy is delivered with the release list; a change increases the release version.

## 5. Agent updates (agent rollout)

- Its own **fixed, predefined** ring structure, not the admin-configurable Windows update logic (agent risk is lower, admins usually patch servers only monthly). Example idea: random 10 % / 30 % / 60 %. Same quality standards, but independent and on a faster cadence.
- Two sources: breaking-change coupling to the central server installation **and** a regular search by the central server for separately published agent patches (e.g. GitHub Releases).
- The central server has visibility of the installed agent version per server.

**Implemented (2026-10-20), deliberately different from the first idea above:** Marc agreed on 2026-10-20 to roll agent versions out through the existing update rings instead of a separate fixed structure, released by an administrator click (no automatic release, because the packages are not code-signed yet). Details:

- Packages: the agent MSI shipped with the central server installer, and newer versions found by a daily (and manual, "Check for new versions now") check of the GitHub releases (`release/vX.Y.Z`, verified against `SHA256SUMS.txt`). Entity `AgentPackage` (version, source, file, SHA-256, size, released through ring order). The same check notes a newer central server release (`SUSyphos.Server-X.Y.Z.msi`, setting `ServerUpdate.Available`): shown on the page SUSyphos (formerly Agents), on the overview and next to the version in the navigation, and notified once per version; the central server never installs itself (Marc, 2026-10-21).
- Release: ring by ring ("Release to <ring>") or "Release to all rings now"; "Withdraw" stops further updates. An agent gets the newest version released for its ring that is newer than its own (never a downgrade), announced in the heartbeat (`agentUpdate`: version, SHA-256, size) and downloaded from `GET /api/v1/agents/package/{version}` (only that version, only approved agents).
- Visibility: agent versions per server and failed self-updates (`agentUpdateError` in the heartbeat) on the dashboard page SUSyphos (formerly Agents) and the server detail; notifications for a version waiting for release and for failed updates.
- Minimum agent version (implemented 2026-10-20): built in 0.4.0 (the first version that updates itself), raised by `AgentPackages:MinimumVersion` for breaking changes. An agent below it also gets the package shipped with the central server without a release, because it may no longer understand the protocol; GitHub packages still need a release. The SUSyphos page and the server detail mark such agents.

## 6. Security of administration

### Access to the web interface

- Initially simple user name/password login with local accounts.
- Later extensible with Windows authentication, LDAP/AD or other mechanisms.

### Role model (hierarchical, independent of the login method)

| Role | Permissions |
|---|---|
| Reader | Read |
| Operator | Reader + operational actions |
| Admin | Operator + Reader + administration |

### Audit log

- All security-relevant admin actions are stored **immutably** and **separately from regular reporting**.
- Optional export to an external SIEM in a common, compatible format. Initially only **target endpoint and format** are configurable, no filtering by action type (can be added later).

### Removing servers

Two options: **soft delete** (marked as retired/deactivated, history is kept) or **hard delete** (all data is removed from the database).

## 7. AD comparison

If the central server is AD-joined, it reads the computer objects (filtered to servers) via LDAP as the **target** and compares them with the registered/reporting agents as the **actual** state. This yields a coverage rate with delta.
Implemented (2026-10-19): every `Coverage:Interval` (default 6 hours) the central server reads the enabled computer accounts with a Windows Server operating system from its own domain (or `Coverage:Domain`) over signed and sealed LDAP with paging. Only supported versions count (Windows Server 2016 or newer, build 14393 from `operatingSystemVersion`; Marc, 2026-10-19); older servers are listed separately. An account is covered when an approved or pending agent has its DNS name or host name. The overview shows the coverage rate, the page AD coverage lists servers without agent and unsupported servers. If AD is unreachable the previous list stays.

## 7a. End of support (lifecycle)

Decided by Marc on 2026-10-26: the end of support per Windows version comes from a table shipped with every release (`src/SUSyphos.Server/Lifecycle/lifecycle.json`: build, server or client, editions, end of mainstream support, last day of updates; source: Microsoft release health and lifecycle pages). The first entry matching build, server or client (edition `Server*`, else product name, else the build of a Windows Server version) and edition wins. From it come the support state per server, the column and filter in the server list, the System box, "Needs attention" and the notification "Support ending". The target platform is Windows Server; Windows 10 and 11 are in the table because they cost nothing extra. Phases (Marc, 2026-10-26; tags named after the Microsoft lifecycle, Marc 2026-10-27): Mainstream (Mainstream Support), Extended (Extended Support), End of support soon (within the warning days), ESU (key, Azure or inferred from security updates installed after the end, the source in the tooltip; a running Azure Arc agent alone does not count, Marc 2026-10-26), End of support (no ESU found yet) and Out of support (red, after the first patch day after the end). The server list shows only the phases that need attention. The agent reports a licensed ESU key, a running Azure Arc agent and an Azure virtual machine.

## 7b. Security baseline (MSRC)

Decided by Marc on 2026-10-26: the central server reads the last monthly documents of the Microsoft Security Update Guide (CVRF API, JSON) and keeps per Windows Server version the security baseline (newest build with security fixes, KB, patch day) and per vulnerability severity, CVSS, impact, exploited, disclosed and the fixing build per version (tables SecurityBaselines, SecurityVulnerabilities, SecurityFixes, each monthly document replaced as a whole). A server is current, 1 behind or 2+ behind by comparing its build and update revision with the baselines; open vulnerabilities are those fixed in a later revision. Refreshing the end-of-support table online from the release health pages is not built: the dates change rarely and come with every release.

## 7c. Software (WinGet)

Decided by Marc on 2026-11-08 (concept https://claude.ai/artifact/V3Qyj25rMCKYfWtQ4DXT4m, schema approved the same day): a software version is an entry of the update catalog (`Updates.Kind` = 1, `PackageId`, `PackageVersion`; update ID = name-based UUID version 5 of "winget:<package id in lower case>:<version>", revision 1, title "<name> <version>"), so rollouts, holds, start rules, installation reports, leases and uninstall work without a second code path. New tables: `Packages` (catalog: ID, name, publisher, descriptions, links, logo file, agreements and who accepted them, added by, last check), `PackageVersions` (per version: update ID, release date, manifest for the WinGet REST source, cached installer with SHA-256, size, virus scan state; since 0.9.0-rc.10 `PackagedVersions`: the versions of the MSIX packages in the cached installer, space separated, read from `AppxBundleManifest.xml` or `AppxManifest.xml`, to translate the version a packaged app reports into the WinGet version, lab 2026-11-25: PowerShell 7.7.0.0 is provisioned as the bundle 2026.1110.418.0, its x64 package is 7.7.0.0), `ClientSoftware` (installed programs per server: registry view and key, name, version, publisher, matched package and version, how it was matched) and `PackageAssignments` (package to exactly one group or server, install or uninstall, fixed version, uninstall when removed). Package IDs are compared without case like WinGet does. Start rules got the condition **kind** (Windows updates, software or both) and, for software, a package ID pattern and the publisher; existing rules apply to Windows updates, and a new installation creates one rule for software with a manual start once (`Rollout:CreateSoftwareRule`). A package with agreements never starts automatically until an Admin accepted them. What a server needs is derived by the release planner from the installed software (older version installed) and the assignments (assigned, not installed); no separate table. The catalog is fed without the WinGet engine (the central server also runs on 2016 and Server Core): the central server downloads the package index of the community source daily (`source2.msix` from the Microsoft CDN, schema 2: package ID, name, short name, newest version, tags, product codes, package family names; replaced only by a download that opens as an index), matches installed programs WinGet did not know by a unique product code (uninstall keys) or package family name (packaged apps the agent reports from the provisioned list; also right when the inventory arrives), adds every package installed on a server and reads the manifests of the newest version from github.com/microsoft/winget-pkgs (texts cleaned, only https links kept). Central switch (Marc, 2026-11-09): setting `Software.Enabled` in the settings table, on when missing; switched off, the catalog and cache workers do nothing, the REST source answers 404, no software version starts automatically, the release list tells the agents (`softwareDisabled`) not to run WinGet, and the dashboard blurs the software pages. A version is downloaded only when its rollout starts: its installers go to a staging folder, must match the SHA-256 of the manifest and pass the AMSI scan (shared library `SUSyphos.Amsi`, from GraphMailer; mode Enforce/Audit/Off; since 0.9.0-rc.8 the whole file through a memory-mapped view up to `Software:MaxScanMegabytes`, 2048 MB by default, only a product finding counts as a threat; an Admin discards a wrong result with "Scan again" on the version's update page, audit `Package.ScanAgain`), and only then move into the cache the REST source serves (`/winget/api/`, protocols 1.1 and 1.4 (1.4 since 2026-11-20 for ZIP and portable packages), anonymous and read only, installer addresses built from the address of the request; route code shared with the lab tool in `SUSyphos.WinGet.Catalog`). The newest two cached versions per package stay, plus every version with a running rollout. Each inventory replaces the installed programs of a server but keeps the package of the same program (registry view and key) where the agent did not match it this time: a product-code match always, a WinGet match when WinGet did not run or failed (support state not "supported"). A software version is released to servers only once its `PackageVersions` row has `CachedAtUtc` (offered by the source); the cache worker syncs the releases when it offers a version. Install results are accepted for updates released to the client now or released for its ring (`RolloutRings.ReleasedAtUtc`), so a run whose release ended meanwhile is still recorded. The dashboard warns (banner "Certificate") while the TLS certificate is self-signed and the system agent setting `trust-central-certificate` is off, and names the approved servers whose last software installation failed with 0x800B0109 or 0x8A15003B (Marc, 2026-11-10). The cache keeps the x86 installers of a version too while an approved server reports the package in the 32-bit registry view (an upgrade keeps the architecture); an offered version without them is cached again once (2026-11-13). `Installations.InstallerExitCode` holds the exit code of a failed installer (software). Remote actions got the column `Scope` (Windows updates, software or both) for "install now" (2026-11-10). Selection on the server page (Marc, 2026-11-16, concept https://claude.ai/artifact/DoHHWfdw78hgqK1zmv1Bc2, migration `UpdateSelection`): `AgentActionItems` (action, update ID, revision) names the updates an "install now" of a selection installs; `ServerReleases` (server, update ID, revision, created by and at) releases an update for one server ahead of its ring: the release planner treats it as released for that server from its creation, without the spread of the ring, holds still win, and deletes it once the server has the update or no longer misses it (also when the server is deleted).

Since 0.9.0-rc.7: package assignments can target all servers (`PackageAssignments.TargetKind` 2, neither group nor server; also servers approved later). Since 0.9.0-rc.9 an assignment without a fixed version needs the newest version of the catalog the server can install (else the newest, which shows as not supported). Versions a server cannot install are not needed there (minimum Windows version, portable packages below 10.0.18362, `elevationProhibited`, only Store installers, MSIX installers below 10.0.19041, installers for one user (`Scope: user`); read from the stored manifest). Per server, package and architecture only the highest installed version counts (an uninstall entry an upgrade left behind is no installation). The catalog adds the packages a version depends on (`Dependencies.PackageDependencies`), and the installer cache offers their newest version with every version that rolls out. The WinGet source speaks the REST schemas up to 1.28.0; a test compares them with the bundled engine.

Since 0.9.0-rc.10 (Marc, 2026-12-11): where no version of the catalog fits a server that needs the package, the catalog adds the newest older version of the community repository that fits it and is newer than its installed one (for example PowerShell 7.6 LTS as MSI for Windows Server 2019, where 7.7 comes only as MSIX). The versions come from the folder listing of the repository (GitHub contents API, `api.github.com/repos/microsoft/winget-pkgs/contents/manifests/...`), at most 10 manifests are read per package, and the same package and Windows versions are looked up at most once a day; the daily check and an hourly check of the catalog worker do it. A software installation that reported success while an inventory afterwards (and after a restart it asked for) still lists the older version is *No effect*: that version is no longer needed on the server, so it is not installed again in every window (no schema change; derived from `Installations` and `ClientSoftware`).

### Debug mode and acknowledgements (0.9.0-rc.7)

`Clients.DebugUntilUtc` and `DebugBy` hold the debug mode of a server (sent with the heartbeat); the debug mode of the central server is stored in `Settings` (`Debug.Until`, `Debug.By`) and switches the file log level at runtime. `AttentionAcknowledgements` (key `Topic`, `AffectedCount`, `AcknowledgedBy`, `AcknowledgedAtUtc`) holds acknowledged topics of "Needs attention"; a row is deleted when its topic is resolved. `PackageScripts.DraftPowerShell` and `PackageScriptRevisions.PowerShell` hold the PowerShell of a script. Marc left the schema to the implementation on 2026-11-21.

0.9.0-rc.8 (migration `Rc8ScriptFilesPowerShell7`, schema decided by the implementation as Marc asked on 2026-11-21): `ScriptFiles` (key `Sha256`, the ZIP as `Content`, sizes, file count, `FilesJson` with path, size and SHA-256 of every file, original file name, scan state and detail, uploaded at and by) holds the files of scripts once per content, inside the database and therefore in every backup; `PackageScripts.DraftFilesSha256` (set null when the row goes) and `PackageScriptRevisions.FilesSha256` (restrict) refer to it, and rows nothing refers to are deleted. `Clients.PowerShell7Version` holds the PowerShell 7 version of the last inventory. The migration also resets versions the Windows check for downloaded files of rc.7 marked as threats ("removed the file while scanning") to not scanned, so the cache scans them again through AMSI.

## 8. Open points

- Concrete table schema (to be derived from section 2)
- Notification/escalation for outstanding manual releases

**Software windows (Marc, 2026-11-13, variant A):** besides the maintenance windows, the system default (setting SoftwareWindows.SystemDefault), every group (Groups.SoftwareWindowsJson) and every server (Clients.SoftwareWindowsJson) can set windows for installing software. The effective software windows (Clients.EffectiveSoftwareWindowsJson) are the server's own, else the union of its groups', else the system default's, else none: then software installs in the maintenance windows. They are sent with the release list (`softwareWindows`); restarts always wait for a maintenance window; one-time windows and blackouts count for both. Changes are audited (SoftwareWindows.Changed).

### Scripts of WinGet packages (0.9, schema approved by Marc on 2026-11-14)

`ScriptKeys` (key ID, public key, certificate by the anchor, created, retired; the private key lives in `script-key.key` next to the anchor, DPAPI-protected, and goes into the backup encrypted with the backup password as `script-key.p8`), `PackageScripts` (one per package and phase with the draft and the approved revision), `PackageScriptRevisions` (immutable signed revisions with AMSI scan result), `PackageAssignmentScriptValues` (values per assignment; secrets DPAPI-protected only) and `ScriptRuns` (one per run with the complete output, at most 1 MB, secrets masked, kept with the server). Setting `Scripts.Enabled` (off by default). Approval: one administrator, "I have read the whole script", AMSI scan (Enforce refuses a finding), signature, announcement to the agents through their release version. Audit: `Script.Changed` (line counts), `Script.Approved` (SHA-256, key), `Script.Deleted`, `Script.DraftDiscarded`, `Script.ValuesChanged` (names only), `Script.KeyCreated`, `Script.Enabled`/`Script.Disabled`, `Script.ScanRefused`. Not built in this step: compare with the previous revision in the dashboard (the approve dialog shows the line counts), postponing a run whose timeouts do not fit the rest of the window.
