using System.Globalization;

using Microsoft.EntityFrameworkCore;

using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Agents;
using SUSyphos.Server.Data;

namespace SUSyphos.Server.Rollouts;

/// <summary>Deployment state of one update on one server, as the dashboard shows it (docs/06-dashboard.md, section 3).</summary>
internal enum DeploymentState
{
    /// <summary>The server reported the update as missing, but it is not released for the server yet.</summary>
    Queued,

    /// <summary>Released and waiting for the server's maintenance window or installing.</summary>
    Pending,

    /// <summary>The last installation succeeded.</summary>
    Successful,

    /// <summary>The last installation failed.</summary>
    Failed,
}

/// <summary>One server × update pair.</summary>
internal sealed record DeploymentEntry(
    Guid ClientId,
    int? RingId,
    Guid UpdateId,
    int Revision,
    DeploymentState State,
    DateTime? EarliestInstallAtUtc,
    DateTime? LastResultAtUtc,
    int? HResult,
    bool MissingAgain = false,
    int? InstallerExitCode = null,
    bool RestartPending = false,
    bool NoEffect = false);

/// <summary>Counts per deployment state, e.g. for a ring or an update.</summary>
/// <param name="Queued">Reported as missing, not released yet.</param>
/// <param name="Pending">Released, not installed yet.</param>
/// <param name="Successful">Last installation succeeded.</param>
/// <param name="Failed">Last installation failed.</param>
/// <param name="NotNeeded">Servers that need no installation (installed otherwise or not applicable); only counted where a page knows the servers in scope.</param>
public sealed record DeploymentCounts(int Queued, int Pending, int Successful, int Failed, int NotNeeded = 0)
{
    public static DeploymentCounts Empty { get; } = new(0, 0, 0, 0);

    public int Total => Queued + Pending + Successful + Failed + NotNeeded;

    public static DeploymentCounts operator +(DeploymentCounts left, DeploymentCounts right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new(left.Queued + right.Queued, left.Pending + right.Pending, left.Successful + right.Successful, left.Failed + right.Failed, left.NotNeeded + right.NotNeeded);
    }

    /// <summary>Counts of one update over <paramref name="servers"/> servers: every server without an entry needs no installation.</summary>
    internal static DeploymentCounts Of(IEnumerable<DeploymentEntry> entries, int servers)
    {
        var counts = Of(entries);
        return counts with { NotNeeded = Math.Max(0, servers - counts.Total) };
    }

    internal static DeploymentCounts Of(IEnumerable<DeploymentEntry> entries)
    {
        var list = entries as IReadOnlyCollection<DeploymentEntry> ?? [.. entries];
        return new DeploymentCounts(
            list.Count(e => e.State == DeploymentState.Queued),
            list.Count(e => e.State == DeploymentState.Pending),
            list.Count(e => e.State == DeploymentState.Successful),
            list.Count(e => e.State == DeploymentState.Failed));
    }
}

/// <summary>
/// Derives the deployment state of server × update pairs of approved servers from search results, releases and the
/// installation history. A pair is relevant when the server reported the update as missing, has it released or reported
/// an installation result for it. Computed in one place so overview, ring and server pages agree.
/// </summary>
internal sealed class DeploymentStatus(ServerDbContext db)
{
    /// <summary>Returns the pairs, optionally limited to one ring, one server or a set of updates.</summary>
    public async Task<IReadOnlyList<DeploymentEntry>> GetAsync(int? ringId, Guid? clientId, IReadOnlyCollection<Guid>? updateIds, CancellationToken cancellationToken)
    {
        var clients = await db.Clients.AsNoTracking()
            .Where(c => c.State == RegistrationState.Approved)
            .Where(c => ringId == null || c.RingId == ringId)
            .Where(c => clientId == null || c.Id == clientId)
            .Select(c => new { c.Id, c.RingId, c.LastBootAtUtc, c.RebootPending })
            .ToDictionaryAsync(c => c.Id, cancellationToken)
            .ConfigureAwait(false);
        if (clients.Count == 0)
        {
            return [];
        }

        var ids = clients.Keys.ToList();
        var available = await db.ClientAvailableUpdates.AsNoTracking()
            .Where(a => ids.Contains(a.ClientId) && (updateIds == null || updateIds.Contains(a.UpdateId)))
            .Select(a => new { a.ClientId, a.UpdateId, a.Revision, a.ReportedAtUtc })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        // Software versions a server needs count as missing, like the updates of its search.
        var (software, _, withoutEffect) = await Software.SoftwareNeeds.LoadWithNoEffectAsync(db, ids, cancellationToken).ConfigureAwait(false);
        var noEffect = withoutEffect.Select(n => (n.ClientId, n.UpdateId)).ToHashSet();
        available.AddRange(software.Where(s => updateIds == null || updateIds.Contains(s.UpdateId)).Select(s => new { s.ClientId, s.UpdateId, s.Revision, s.ReportedAtUtc }));
        var releases = await db.Releases.AsNoTracking()
            .Where(r => ids.Contains(r.ClientId) && (updateIds == null || updateIds.Contains(r.UpdateId)))
            .Select(r => new { r.ClientId, r.UpdateId, r.Revision, r.EarliestInstallAtUtc })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var installations = await db.Installations.AsNoTracking()
            .Where(i => ids.Contains(i.ClientId) && (updateIds == null || updateIds.Contains(i.UpdateId)))
            .Select(i => new { i.Id, i.ClientId, i.UpdateId, i.Revision, i.ResultCode, i.HResult, i.RebootRequired, i.FinishedAtUtc, i.InstallerExitCode })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var released = releases.ToDictionary(r => (r.ClientId, r.UpdateId, r.Revision), r => r.EarliestInstallAtUtc);
        var last = installations
            .GroupBy(i => (i.ClientId, i.UpdateId, i.Revision))
            .ToDictionary(g => g.Key, g => g.MaxBy(i => i.Id)!);

        var keys = available.Select(a => (a.ClientId, a.UpdateId, a.Revision))
            .Concat(released.Keys)
            .Concat(last.Keys)
            .Distinct();

        // A failed attempt only counts while the server still misses the update (Marc, 2026-10-23): once its search no longer
        // reports it, the failure is over; installed some other way (Windows itself, by hand) it counts as installed.
        var missing = available.Select(a => (a.ClientId, a.UpdateId)).ToHashSet();
        var reportedAt = available.GroupBy(a => (a.ClientId, a.UpdateId, a.Revision)).ToDictionary(g => g.Key, g => g.Max(a => a.ReportedAtUtc));
        var settled = last.Where(l => !InstallEvidence.LeavesInstalled(l.Value.ResultCode, l.Value.HResult) && !missing.Contains((l.Key.ClientId, l.Key.UpdateId))).Select(l => l.Key).ToList();
        var installedSince = await InstallEvidence.InstalledAsync(db, settled.Select(k => k.ClientId).Distinct().ToList(), settled.Select(k => k.UpdateId).Distinct().ToList(), cancellationToken).ConfigureAwait(false);
        var settledKeys = settled.ToHashSet();

        var entries = new List<DeploymentEntry>();
        foreach (var key in keys)
        {
            var hasRelease = released.TryGetValue(key, out var earliest);
            last.TryGetValue(key, out var result);
            if (settledKeys.Contains(key) && !installedSince.Contains((key.ClientId, key.UpdateId)))
            {
                continue;
            }

            var succeeded = result is not null && (InstallEvidence.LeavesInstalled(result.ResultCode, result.HResult) || settledKeys.Contains(key));

            // Missing again after a success (uninstalled, by SUSyphos or otherwise; Marc, 2026-10-27): a search after the
            // installation reports it again, and the installation needed no restart or the server restarted since, so the
            // search is not just waiting for the restart that completes the installation. It counts as not installed.
            // Installed, but Windows still searches it as missing until the restart completes it (LABVEX01, 2026-11-13: Windows
            // refused the restart): "Restart pending", not "Successful", and not missing again either, even when a later
            // repeated installation reported no restart needed.
            var client = clients[key.ClientId];
            var restartPending = succeeded
                && missing.Contains((key.ClientId, key.UpdateId))
                && client.RebootPending
                && !(client.LastBootAtUtc > result!.FinishedAtUtc);
            var missingAgain = succeeded && !restartPending
                && reportedAt.TryGetValue(key, out var seen) && seen > result!.FinishedAtUtc
                && (!result.RebootRequired || client.LastBootAtUtc > result.FinishedAtUtc);

            // A release after a failure stays Failed until a new result arrives; a success without a new search is final.
            var state = result is null || missingAgain
                ? hasRelease ? DeploymentState.Pending : DeploymentState.Queued
                : succeeded ? DeploymentState.Successful : DeploymentState.Failed;

            entries.Add(new DeploymentEntry(
                key.ClientId,
                clients[key.ClientId].RingId,
                key.UpdateId,
                key.Revision,
                state,
                hasRelease ? earliest : null,
                result?.FinishedAtUtc,
                result is null || succeeded ? null : result.HResult,
                missingAgain,
                result is null || succeeded ? null : result.InstallerExitCode,
                state == DeploymentState.Successful && restartPending,
                state == DeploymentState.Successful && noEffect.Contains((key.ClientId, key.UpdateId))));
        }

        return entries;
    }
}

/// <summary>How deployment states are shown in the dashboard; shared by ring, update and server pages.</summary>
internal static class DeploymentText
{
    /// <summary>A software installation that succeeded without changing the version (Marc, 2026-11-25).</summary>
    public const string NoEffectLabel = "No effect";

    /// <summary>CSS class of the status pill.</summary>
    public static string PillClass(DeploymentEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.NoEffect ? "queue" : entry.RestartPending ? "pend" : PillClass(entry.State);
    }

    /// <summary>Short status of an entry, e.g. in the open updates of a server.</summary>
    public static string Label(DeploymentEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.NoEffect ? NoEffectLabel : entry.RestartPending ? "Restart pending" : DeploymentStates.Label(entry.State);
    }

    public static string PillClass(DeploymentState state) => DeploymentStates.Class(state);

    public static string Result(DeploymentEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return entry.State switch
        {
            DeploymentState.Successful when entry.NoEffect => $"The installer reported success {Format(entry.LastResultAtUtc)} UTC, but the version did not change (the installer decided not to update, for example because the publisher holds the version back for this Windows); not installed again, a newer version is offered as usual",
            DeploymentState.Successful when entry.RestartPending => $"Installed {Format(entry.LastResultAtUtc)} UTC; waits for the restart that completes it",
            DeploymentState.Successful => $"Installed {Format(entry.LastResultAtUtc)} UTC",
            DeploymentState.Failed => UpdateHistoryText.Failure(entry.HResult ?? 0, entry.InstallerExitCode),
            DeploymentState.Pending when entry.MissingAgain => $"Missing again after the installation of {Format(entry.LastResultAtUtc)} UTC (uninstalled); waiting for the maintenance window",
            DeploymentState.Pending => "Waiting for the maintenance window",
            _ => "Not released for the server's ring",
        };
    }

    public static string Format(DateTime? value) =>
        value?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "–";
}
