using Microsoft.EntityFrameworkCore;

using SUSyphos.Contracts.Agents;
using SUSyphos.Server.AgentPackages;
using SUSyphos.Server.Components;
using SUSyphos.Server.Components.Pages;
using SUSyphos.Server.Data;
using SUSyphos.Server.Lifecycle;
using SUSyphos.Server.Rollouts;
using SUSyphos.Server.Security;

namespace SUSyphos.Server.Administration;

/// <summary>
/// An entry of "Needs attention". <see cref="Topic"/> names its kind, the same for every count (Marc, 2026-11-20:
/// acknowledged is the topic, e.g. "out of support", not each server); <see cref="Count"/> is how many it concerns, and
/// more than when it was acknowledged brings it back.
/// </summary>
internal sealed record AttentionItem(string Kind, string PillClass, string Title, string? Detail, string Link, string LinkText, int Count = 1)
{
    public string? TopicKey { get; init; }

    public string Topic => TopicKey ?? $"{Kind.ToLowerInvariant().Replace(' ', '-')}-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Link)))[..16]}";
}

/// <summary>The open entries of "Needs attention" and the acknowledged ones it hides.</summary>
internal sealed record AttentionList(IReadOnlyList<AttentionItem> Open, IReadOnlyList<(AttentionItem Item, AttentionAcknowledgementEntity Acknowledgement)> Acknowledged);

/// <summary>
/// "Needs attention" (docs/06-dashboard.md): what waits for a human, built once for the box on the overview and for the
/// number in the notifications of the top bar (Marc, 2026-11-25), so both always agree.
/// </summary>
internal sealed class NeedsAttention(
    ServerDbContext db,
    DeploymentStatus deployment,
    AgentPackageAdministration serverUpdates,
    SupportLifecycle support,
    SecurityBaseline baseline,
    DebugMode debug,
    AttentionAcknowledgements acknowledgements,
    NeedsAttentionCount cache,
    TimeProvider timeProvider)
{
    /// <summary>The number of open entries, as the top bar shows it on every page; kept for a short time.</summary>
    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (cache.TryGet(now, out var count))
        {
            return count;
        }

        var clients = await db.Clients.AsNoTracking().Where(c => c.State == RegistrationState.Approved).ToListAsync(cancellationToken).ConfigureAwait(false);
        var entries = await deployment.GetAsync(null, null, null, cancellationToken).ConfigureAwait(false);
        var failed = entries.Where(e => e.State == DeploymentState.Failed).Select(e => e.ClientId).ToHashSet();
        var health = clients.ToDictionary(c => c.Id, c => ServerHealth.Evaluate(c, failed.Contains(c.Id), now));
        var security = await baseline.LoadAsync(cancellationToken).ConfigureAwait(false);
        var serverUpdate = await serverUpdates.GetServerUpdateAsync(cancellationToken).ConfigureAwait(false);
        var list = await LoadAsync(clients, health, security, serverUpdate, now, cancellationToken).ConfigureAwait(false);
        cache.Set(list.Open.Count, now);
        return list.Open.Count;
    }

    /// <summary>The entries from the data the overview loaded anyway.</summary>
    public async Task<AttentionList> LoadAsync(IReadOnlyList<ClientEntity> clients, IReadOnlyDictionary<Guid, ServerHealthState> health, SecuritySnapshot security, ServerUpdate? serverUpdate, DateTime now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(security);
        var items = new List<AttentionItem>();
        var waiting = await db.RolloutRings.AsNoTracking()
            .Where(r => r.State == RingRolloutState.Alarm || r.State == RingRolloutState.AwaitingApproval)
            .Where(r => db.Rollouts.Any(o => o.UpdateId == r.UpdateId && o.Revision == r.Revision && o.State == RolloutState.Active))
            .OrderByDescending(r => r.State).ThenBy(r => r.StateChangedAtUtc)
            .Take(50)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = waiting.Select(r => r.UpdateId).Distinct().ToList();
        var updates = await db.Updates.AsNoTracking().Where(u => ids.Contains(u.UpdateId)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var rings = await db.Rings.AsNoTracking().ToDictionaryAsync(r => r.Id, r => r.Name, cancellationToken).ConfigureAwait(false);

        foreach (var ring in waiting)
        {
            var title = UpdateText.Title(updates.FirstOrDefault(u => u.UpdateId == ring.UpdateId && u.Revision == ring.Revision), ring.UpdateId);
            var ringName = rings.GetValueOrDefault(ring.RingId) ?? "?";
            items.Add(ring.State == RingRolloutState.Alarm
                ? new AttentionItem("Alarm", "fail", $"{title} stopped before ring {ringName}", ring.Reason, $"/updates/{ring.UpdateId:D}/{ring.Revision}", "Open update")
                : new AttentionItem("Release gate", "queue", $"{title} waits for manual release to ring {ringName}", $"Since {DisplayTime.Format(ring.StateChangedAtUtc)}", $"/updates/{ring.UpdateId:D}/{ring.Revision}", "Open update"));
        }

        var blocked = await db.Clients.CountAsync(c => c.State == RegistrationState.Blocked, cancellationToken).ConfigureAwait(false);
        if (blocked > 0)
        {
            items.Add(new AttentionItem("Clone", "fail", $"{DisplayNumber.Count(blocked, "server", "servers")} blocked on clone suspicion", "The same credentials were used by two hosts in turn.", "/approvals", "Review", blocked));
        }

        if (serverUpdate is not null)
        {
            items.Add(new AttentionItem("Update", "queue", $"Central server {serverUpdate.Version} is available", $"This central server runs {ServerVersion.Display}.", SusyphosPage.Route + "#server", "Show"));
        }

        var pending = await db.Clients.CountAsync(c => c.State == RegistrationState.Pending, cancellationToken).ConfigureAwait(false);
        if (pending > 0)
        {
            items.Add(new AttentionItem("Registration", "pend", pending == 1 ? "1 new server waits for approval" : $"{DisplayNumber.Format(pending)} new servers wait for approval", null, "/approvals", "Review", pending));
        }

        foreach (var group in await db.Groups.AsNoTracking().Where(g => g.LeasesHalted).ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new AttentionItem("Lease", "fail", $"Group {group.Name}: {group.ConsecutiveLeaseFailures} leases in a row failed or expired", "The central server issues no leases for this group until an operator resumes it.", "/approvals", "Review", group.ConsecutiveLeaseFailures) { TopicKey = $"lease-{group.Id}" });
        }

        // Security baseline (Marc, 2026-10-26): exploited vulnerabilities, servers behind a baseline released longer ago than
        // the absolute threshold, and a large share of servers behind (relative threshold).
        var states = clients.Select(security.Of).ToList();
        var behindDays = await baseline.BehindDaysAsync(cancellationToken).ConfigureAwait(false);
        if (states.Count(s => s.Exploited > 0) is > 0 and var exploited)
        {
            items.Add(new AttentionItem("Security", "fail", $"{DisplayNumber.Count(exploited, "server has", "servers have")} a vulnerability Microsoft knows to be exploited", "Install the security baseline on them first.", Servers.Link("security", "Exploited"), "Show servers", exploited));
        }

        if (states.Count(s => s.Missing is { } missing && now - missing.ReleasedAtUtc > TimeSpan.FromDays(behindDays)) is > 0 and var late)
        {
            items.Add(new AttentionItem("Security", "queue", $"{DisplayNumber.Count(late, "server misses", "servers miss")} a security baseline released more than {behindDays} days ago", "Longer than the way through the rings takes; check their maintenance windows and failures.", Servers.Link("security", SecuritySnapshot.Label(BaselineState.OneBehind), SecuritySnapshot.Label(BaselineState.TwoBehind)), "Show servers", late));
        }

        var known = states.Count(s => s.State != BaselineState.Unknown);
        var behind = states.Count(s => s.State is BaselineState.OneBehind or BaselineState.TwoBehind);
        if (known > 0 && DisplayNumber.Share(behind, known) is { } share && share >= baseline.BehindPercent)
        {
            items.Add(new AttentionItem("Security", "queue", $"{share} % of the servers are behind the security baseline", $"{behind} of {known} servers; the threshold is {baseline.BehindPercent} %.", "/operating-systems", "Show versions", behind));
        }

        // End of support (Marc, 2026-10-26): red without ESU after the first missed patch day, amber shortly before the end and
        // after the end while no ESU is found yet.
        var supportStates = clients.Select(c => support.Of(c, security.Of(c)).State).ToList();
        if (supportStates.Count(s => s == SupportState.OutOfSupport) is > 0 and var unsupported)
        {
            items.Add(new AttentionItem("Support", "fail", $"{DisplayNumber.Count(unsupported, "server is", "servers are")} out of support without Extended Security Updates", "Windows gets no security updates for them any more; plan an upgrade or ESU.", Servers.Link("support", SupportLifecycle.Label(SupportState.OutOfSupport)), "Show servers", unsupported));
        }

        if (supportStates.Count(s => s == SupportState.Ended) is > 0 and var ended)
        {
            items.Add(new AttentionItem("Support", "queue", $"{DisplayNumber.Count(ended, "server", "servers")} passed the end of support; no ESU found yet", "They count as without ESU once the first patch day after the end passes without their updates.", Servers.Link("support", SupportLifecycle.Label(SupportState.Ended)), "Show servers", ended));
        }

        if (supportStates.Count(s => s == SupportState.EndingSoon) is > 0 and var ending)
        {
            items.Add(new AttentionItem("Support", "queue", $"{DisplayNumber.Count(ending, "server reaches", "servers reach")} the end of support within {support.Options.WarningDays} days", null, Servers.Link("support", SupportLifecycle.Label(SupportState.EndingSoon)), "Show servers", ending));
        }

        AddServers(items, health, ServerHealthState.Failed, "Failed", "fail", "with a failed installation or pre-flight check");
        AddServers(items, health, ServerHealthState.Offline, "Offline", "fail", "without heartbeat for over an hour");

        // Debug mode (Marc, 2026-11-21): presented prominently, acknowledged like every topic.
        if (await debug.ServersAsync(cancellationToken).ConfigureAwait(false) is { Count: > 0 } debugServers)
        {
            items.Add(new AttentionItem("Debug mode", "queue", $"Debug mode is on for {DisplayNumber.Count(debugServers.Count, "server", "servers")}", string.Join(", ", debugServers.Take(5).Select(s => $"{s.HostName} until {DisplayTime.Format(s.State.UntilUtc)}")) + (debugServers.Count > 5 ? $" and {debugServers.Count - 5} more" : string.Empty), debugServers.Count == 1 ? $"/servers/{debugServers[0].ClientId:D}" : "/servers", debugServers.Count == 1 ? "Open server" : "Show servers", debugServers.Count) { TopicKey = "debug-servers" });
        }

        if (await debug.CentralAsync(cancellationToken).ConfigureAwait(false) is { } centralDebug)
        {
            items.Add(new AttentionItem("Debug mode", "queue", "The central server is in debug mode", $"Until {DisplayTime.Format(centralDebug.UntilUtc)}, switched on by {centralDebug.By}.", SusyphosPage.Route + "#debug", "Show") { TopicKey = "debug-central" });
        }

        // Marc, 2026-11-22 (Windows PowerShell 5.1 deprecated): servers whose PowerShell 7 scripts fall back to 5.1.
        var withoutPowerShell7 = await Scripts.PowerShell7Coverage.MissingAsync(db, null, cancellationToken).ConfigureAwait(false);
        if (withoutPowerShell7.Count > 0)
        {
            items.Add(new AttentionItem("PowerShell", "queue", $"{DisplayNumber.Count(withoutPowerShell7.Count, "server runs", "servers run")} PowerShell 7 scripts without PowerShell 7", $"{string.Join(", ", withoutPowerShell7.Take(5).Select(s => s.HostName))}{(withoutPowerShell7.Count > 5 ? $" and {withoutPowerShell7.Count - 5} more" : string.Empty)}: the scripts run in Windows PowerShell 5.1, which Microsoft deprecated. Assign the package Microsoft.PowerShell.", "/software#recommended", "Install PowerShell 7", withoutPowerShell7.Count) { TopicKey = "powershell7-missing" });
        }

        // Acknowledged topics stay hidden while they concern no more items than then; resolved ones lose the acknowledgement.
        var acknowledged = await acknowledgements.ListAsync(cancellationToken).ConfigureAwait(false);
        if (await acknowledgements.PruneAsync([.. items.Select(a => a.Topic)], cancellationToken).ConfigureAwait(false) > 0)
        {
            acknowledged = await acknowledgements.ListAsync(cancellationToken).ConfigureAwait(false);
        }

        var open = items.Where(a => !AttentionAcknowledgements.Hides(acknowledged, a.Topic, a.Count)).ToList();
        cache.Set(open.Count, now);
        return new AttentionList(
            open,
            [.. items.Where(a => AttentionAcknowledgements.Hides(acknowledged, a.Topic, a.Count)).Select(a => (a, acknowledged[a.Topic]))]);
    }

    private static void AddServers(List<AttentionItem> items, IReadOnlyDictionary<Guid, ServerHealthState> health, ServerHealthState state, string kind, string pill, string text)
    {
        var count = health.Values.Count(h => h == state);
        if (count > 0)
        {
            items.Add(new AttentionItem(kind, pill, $"{DisplayNumber.Count(count, "server", "servers")} {text}", null, Servers.Link("status", ServerHealth.Label(state)), "Show servers", count));
        }
    }
}

/// <summary>
/// The number of open entries of "Needs attention" for the top bar, kept for <see cref="Lifetime"/> so not every page
/// computes the whole list; the overview renews it whenever it builds the list, and an acknowledgement clears it.
/// </summary>
internal sealed class NeedsAttentionCount
{
    /// <summary>How long a counted number is used.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(30);

    private readonly Lock _lock = new();
    private (int Count, DateTime AtUtc)? _value;

    public bool TryGet(DateTime nowUtc, out int count)
    {
        lock (_lock)
        {
            if (_value is { } value && nowUtc - value.AtUtc < Lifetime && nowUtc >= value.AtUtc)
            {
                count = value.Count;
                return true;
            }

            count = 0;
            return false;
        }
    }

    public void Set(int count, DateTime nowUtc)
    {
        lock (_lock)
        {
            _value = (count, nowUtc);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _value = null;
        }
    }
}
