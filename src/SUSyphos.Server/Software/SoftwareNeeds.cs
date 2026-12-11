using Microsoft.EntityFrameworkCore;

using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Data;
using SUSyphos.WinGet.Catalog.RestSource;

namespace SUSyphos.Server.Software;

/// <summary>A software version a server needs or has, as an entry of the update catalog.</summary>
internal readonly record struct SoftwareNeed(Guid ClientId, Guid UpdateId, int Revision, DateTime ReportedAtUtc);

/// <summary>
/// What servers need of the software catalog (docs/04-central-server.md, 7c; no table of its own): every known version
/// of an installed package that is newer than the installed one, and for a package assigned to the server or one of its
/// groups and not installed, the fixed version of the assignment or else the newest known version. A server "has" the
/// version it reports. The release planner and the deployment state treat these like the missing and installed Windows
/// updates an agent reports. Nothing is needed while software management is switched off, on servers that reported
/// that WinGet is not supported there, or of a version with a virus finding.
/// </summary>
internal static class SoftwareNeeds
{
    /// <summary>
    /// The needed and the installed software versions of the servers (all servers when <paramref name="clientIds"/> is
    /// null). Versions a server cannot install (<see cref="SoftwareApplicability"/>) are not needed there.
    /// </summary>
    public static async Task<(IReadOnlyList<SoftwareNeed> Needed, IReadOnlyList<SoftwareNeed> Installed)> LoadAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken)
    {
        var (needed, installed, _) = await LoadWithNoEffectAsync(db, clientIds, cancellationToken).ConfigureAwait(false);
        return (needed, installed);
    }

    /// <summary>Like <see cref="LoadAsync"/>, with the versions whose installation had no effect (<see cref="NoEffectAsync"/>).</summary>
    public static async Task<(IReadOnlyList<SoftwareNeed> Needed, IReadOnlyList<SoftwareNeed> Installed, IReadOnlyList<SoftwareNeed> NoEffect)> LoadWithNoEffectAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken)
    {
        var (needed, installed, noEffect) = await LoadRawAsync(db, clientIds, cancellationToken).ConfigureAwait(false);
        var (applicable, _) = await SplitByApplicabilityAsync(db, needed, cancellationToken).ConfigureAwait(false);
        return (applicable, installed, noEffect);
    }

    /// <summary>
    /// The versions servers would need but cannot install, with the reason (<see cref="SoftwareApplicability"/>): not
    /// released to them, shown instead of a failure (Marc, 2026-11-21).
    /// </summary>
    public static async Task<IReadOnlyList<(SoftwareNeed Need, string Reason)>> UnsupportedAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken)
    {
        var (needed, _, _) = await LoadRawAsync(db, clientIds, cancellationToken).ConfigureAwait(false);
        return (await SplitByApplicabilityAsync(db, needed, cancellationToken).ConfigureAwait(false)).Unsupported;
    }

    /// <summary>
    /// Versions whose installation had no effect (Marc, 2026-11-25; lab LABVMD01: OneDriveSetup /update asks Microsoft's own
    /// ring and leaves the version as it is, with exit code 0): the last installation succeeded, yet an inventory taken
    /// afterwards (and after the restart it asked for) still lists the older version. They are no longer needed, so the
    /// version is not installed again in every window; a newer version is needed as usual.
    /// </summary>
    public static async Task<IReadOnlyList<SoftwareNeed>> NoEffectAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken) =>
        (await LoadRawAsync(db, clientIds, cancellationToken).ConfigureAwait(false)).NoEffect;

    /// <summary>Needed versions (installable or not) and installed ones, as the inventory and the assignments tell.</summary>
    private static async Task<(List<SoftwareNeed> Needed, List<SoftwareNeed> Installed, List<SoftwareNeed> NoEffect)> LoadRawAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!await SoftwareFeature.IsEnabledAsync(db, cancellationToken).ConfigureAwait(false))
        {
            return ([], [], []);
        }

        var unsupported = db.Clients.Where(c => c.SoftwareState == SoftwareSupportState.NotSupported).Select(c => c.Id);
        var programs = await db.ClientSoftware.AsNoTracking()
            .Where(s => s.PackageId != null && (clientIds == null || clientIds.Contains(s.ClientId)) && !unsupported.Contains(s.ClientId))
            .Select(s => new { s.ClientId, s.PackageId, s.InstalledVersion, s.DisplayName, s.ReportedAtUtc })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var assigned = await AssignedAsync(db, clientIds, cancellationToken).ConfigureAwait(false);
        if (programs.Count == 0 && assigned.Count == 0)
        {
            return ([], [], []);
        }

        var packageIds = programs.Select(p => p.PackageId!).Concat(assigned.Select(a => a.PackageId)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var versions = (await db.PackageVersions.AsNoTracking()
                .Where(v => packageIds.Contains(v.PackageId) && v.ScanState != InstallerScanState.Detected)
                .Select(v => new { v.PackageId, v.Version, v.UpdateId })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .ToLookup(v => v.PackageId, StringComparer.OrdinalIgnoreCase);

        var needed = new List<SoftwareNeed>();
        var upgrades = new List<SoftwareNeed>();
        var installed = new List<SoftwareNeed>();
        // Per package and architecture only the highest installed version counts (an entry left behind is no installation).
        foreach (var program in EffectiveInstallations.Highest(programs.Where(p => p.InstalledVersion is not null), p => (p.ClientId, p.PackageId!, p.DisplayName), p => p.InstalledVersion))
        {
            foreach (var version in versions[program.PackageId!])
            {
                var order = VersionComparer.Instance.Compare(version.Version, program.InstalledVersion);
                if (order > 0)
                {
                    upgrades.Add(new SoftwareNeed(program.ClientId, version.UpdateId, SoftwarePackages.SoftwareRevision, program.ReportedAtUtc));
                }
                else if (order == 0)
                {
                    installed.Add(new SoftwareNeed(program.ClientId, version.UpdateId, SoftwarePackages.SoftwareRevision, program.ReportedAtUtc));
                }
            }
        }

        var noEffect = await WithoutEffectAsync(db, upgrades, cancellationToken).ConfigureAwait(false);
        needed.AddRange(upgrades.Where(u => !noEffect.Contains(u)));

        // Assigned and not installed (new installations): the fixed version, else the newest known one the server can
        // install (Marc, 2026-11-23: PowerShell 7.7 exists only as MSIX, older versions also as MSI), else the newest, so
        // the server shows why it cannot install it.
        var present = programs.Select(p => (p.ClientId, p.PackageId!.ToUpperInvariant())).ToHashSet();
        var waiting = assigned.Where(a => !present.Contains((a.ClientId, a.PackageId.ToUpperInvariant()))).ToList();
        var fits = await FitsAsync(db, waiting.Where(a => a.FixedVersion is null).Select(a => a.ClientId).Distinct().ToList(), waiting.Where(a => a.FixedVersion is null).Select(a => a.PackageId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), cancellationToken).ConfigureAwait(false);
        foreach (var assignment in waiting)
        {
            var target = assignment.FixedVersion is { } fixedVersion
                ? versions[assignment.PackageId].FirstOrDefault(v => string.Equals(v.Version, fixedVersion, StringComparison.OrdinalIgnoreCase))
                : versions[assignment.PackageId].OrderByDescending(v => v.Version, VersionComparer.Instance).FirstOrDefault(v => fits(assignment.ClientId, v.UpdateId))
                    ?? versions[assignment.PackageId].MaxBy(v => v.Version, VersionComparer.Instance);
            if (target is not null)
            {
                needed.Add(new SoftwareNeed(assignment.ClientId, target.UpdateId, SoftwarePackages.SoftwareRevision, assignment.CreatedAtUtc));
            }
        }

        return (needed.Distinct().ToList(), installed.Distinct().ToList(), [.. noEffect]);
    }

    /// <summary>The upgrades whose last installation succeeded although a later inventory still lists the older version.</summary>
    private static async Task<HashSet<SoftwareNeed>> WithoutEffectAsync(ServerDbContext db, List<SoftwareNeed> upgrades, CancellationToken cancellationToken)
    {
        if (upgrades.Count == 0)
        {
            return [];
        }

        var clientIds = upgrades.Select(u => u.ClientId).Distinct().ToList();
        var updateIds = upgrades.Select(u => u.UpdateId).Distinct().ToList();
        var last = (await db.Installations.AsNoTracking()
                .Where(i => clientIds.Contains(i.ClientId) && updateIds.Contains(i.UpdateId))
                .Select(i => new { i.Id, i.ClientId, i.UpdateId, i.ResultCode, i.HResult, i.RebootRequired, i.FinishedAtUtc })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .GroupBy(i => (i.ClientId, i.UpdateId))
            .ToDictionary(g => g.Key, g => g.MaxBy(i => i.Id)!);
        if (last.Count == 0)
        {
            return [];
        }

        var booted = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.LastBootAtUtc, cancellationToken).ConfigureAwait(false);
        return [.. upgrades.Where(u => last.TryGetValue((u.ClientId, u.UpdateId), out var result)
            && Rollouts.InstallEvidence.LeavesInstalled(result.ResultCode, result.HResult)
            && u.ReportedAtUtc > result.FinishedAtUtc
            && (!result.RebootRequired || booted.GetValueOrDefault(u.ClientId) > result.FinishedAtUtc))];
    }

    /// <summary>Whether a server can install a version, from the manifests of the packages and the Windows versions of the servers.</summary>
    private static async Task<Func<Guid, Guid, bool>> FitsAsync(ServerDbContext db, List<Guid> clientIds, List<string> packageIds, CancellationToken cancellationToken)
    {
        if (clientIds.Count == 0 || packageIds.Count == 0)
        {
            return (_, _) => true;
        }

        var manifests = await db.PackageVersions.AsNoTracking().Where(v => packageIds.Contains(v.PackageId)).Select(v => new { v.UpdateId, v.Manifest }).ToDictionaryAsync(v => v.UpdateId, v => v.Manifest, cancellationToken).ConfigureAwait(false);
        var windows = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).Select(c => new { c.Id, c.OsVersion }).ToDictionaryAsync(c => c.Id, c => c.OsVersion, cancellationToken).ConfigureAwait(false);
        return (clientId, updateId) => SoftwareApplicability.WhyNot(manifests.GetValueOrDefault(updateId), windows.GetValueOrDefault(clientId)) is null;
    }


    /// <summary>Splits needed versions into those the server can install and those it cannot (with the reason).</summary>
    private static async Task<(List<SoftwareNeed> Applicable, List<(SoftwareNeed Need, string Reason)> Unsupported)> SplitByApplicabilityAsync(ServerDbContext db, List<SoftwareNeed> needed, CancellationToken cancellationToken)
    {
        if (needed.Count == 0)
        {
            return (needed, []);
        }

        var updateIds = needed.Select(n => n.UpdateId).Distinct().ToList();
        var manifests = await db.PackageVersions.AsNoTracking().Where(v => updateIds.Contains(v.UpdateId)).Select(v => new { v.UpdateId, v.Manifest }).ToDictionaryAsync(v => v.UpdateId, v => v.Manifest, cancellationToken).ConfigureAwait(false);
        var clientIds = needed.Select(n => n.ClientId).Distinct().ToList();
        var windows = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).Select(c => new { c.Id, c.OsVersion }).ToDictionaryAsync(c => c.Id, c => c.OsVersion, cancellationToken).ConfigureAwait(false);
        var applicable = new List<SoftwareNeed>();
        var unsupported = new List<(SoftwareNeed, string)>();
        foreach (var need in needed)
        {
            if (SoftwareApplicability.WhyNot(manifests.GetValueOrDefault(need.UpdateId), windows.GetValueOrDefault(need.ClientId)) is { } reason)
            {
                unsupported.Add((need, reason));
            }
            else
            {
                applicable.Add(need);
            }
        }

        return (applicable, unsupported);
    }

    /// <summary>Install assignments resolved to servers: directly, through a group or to all approved servers, without servers that cannot run WinGet.</summary>
    private static async Task<List<(Guid ClientId, string PackageId, string? FixedVersion, DateTime CreatedAtUtc)>> AssignedAsync(ServerDbContext db, IReadOnlyCollection<Guid>? clientIds, CancellationToken cancellationToken)
    {
        var assignments = await db.PackageAssignments.AsNoTracking().Where(a => a.Mode == PackageAssignmentMode.Install).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (assignments.Count == 0)
        {
            return [];
        }

        var groupIds = assignments.Where(a => a.GroupId is not null).Select(a => a.GroupId!.Value).Distinct().ToList();
        var members = (await db.ClientGroups.AsNoTracking().Where(m => groupIds.Contains(m.GroupId)).ToListAsync(cancellationToken).ConfigureAwait(false)).ToLookup(m => m.GroupId, m => m.ClientId);
        var unsupported = (await db.Clients.AsNoTracking().Where(c => c.SoftwareState == SoftwareSupportState.NotSupported).Select(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
        var approved = assignments.Any(a => a.TargetKind == PackageAssignmentTarget.AllServers)
            ? await db.Clients.AsNoTracking().Where(c => c.State == RegistrationState.Approved).Select(c => c.Id).ToListAsync(cancellationToken).ConfigureAwait(false)
            : [];
        var resolved = new List<(Guid, string, string?, DateTime)>();
        foreach (var assignment in assignments)
        {
            IEnumerable<Guid> servers = assignment.TargetKind == PackageAssignmentTarget.AllServers ? approved
                : assignment.ClientId is { } server ? [server]
                : members[assignment.GroupId!.Value];
            resolved.AddRange(servers
                .Where(s => (clientIds is null || clientIds.Contains(s)) && !unsupported.Contains(s))
                .Select(s => (s, assignment.PackageId, assignment.FixedVersion, assignment.CreatedAtUtc)));
        }

        // A server assigned the same package twice (directly and through a group) takes the assignment with a fixed version.
        return [.. resolved.GroupBy(r => (r.Item1, r.Item2.ToUpperInvariant())).Select(g => g.OrderBy(r => r.Item3 is null).First())];
    }
}

/// <summary>
/// The installations of a package that count on a server: per package and architecture (from the program's name) only the
/// highest version. An upgrade that has to wait for a restart can leave the uninstall entry of the replaced version behind,
/// and nothing removes it later (lab, 2026-11-21: Visual C++ 2015+ x64 14.51 stayed registered next to 14.52; the old
/// bundle refused to act with 0x8007015E, "a restart is required"). Counted on its own, such an entry made the version
/// look missing forever, and every installation attempt ended with "no applicable upgrade".
/// </summary>
internal static class EffectiveInstallations
{
    /// <summary>Key of an installation: server, package and architecture (empty when the name does not tell it).</summary>
    public static (Guid ClientId, string PackageId, string Architecture) Key(Guid clientId, string packageId, string? displayName) =>
        (clientId, packageId.ToUpperInvariant(), SoftwareArchitecture.FromName(displayName) ?? string.Empty);

    /// <summary>The highest version of each key; <paramref name="version"/> gives a row's version.</summary>
    public static IEnumerable<T> Highest<T>(IEnumerable<T> rows, Func<T, (Guid ClientId, string PackageId, string? DisplayName)> identity, Func<T, string?> version) =>
        rows.GroupBy(row => { var (client, package, name) = identity(row); return Key(client, package, name); })
            .Select(group => group.MaxBy(row => version(row) ?? string.Empty, VersionComparer.Instance)!);

    /// <summary>True when the same server has a higher version of the package for the same architecture (an entry left behind).</summary>
    public static bool IsSuperseded<T>(T row, IEnumerable<T> sameServer, Func<T, (Guid ClientId, string PackageId, string? DisplayName)> identity, Func<T, string?> version)
    {
        var (client, package, name) = identity(row);
        var key = Key(client, package, name);
        return sameServer.Any(other =>
        {
            var (otherClient, otherPackage, otherName) = identity(other);
            return Key(otherClient, otherPackage, otherName) == key
                && VersionComparer.Instance.Compare(version(other) ?? string.Empty, version(row) ?? string.Empty) > 0;
        });
    }
}
