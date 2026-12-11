using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Data;

namespace SUSyphos.Server.Agents;

/// <summary>How remote actions are named and coloured in the dashboard; shared by the server page and the Approvals page.</summary>
internal static class AgentActionText
{
    /// <summary>Name of the action in lists and tasks.</summary>
    public static string Label(AgentActionKind kind) => kind switch
    {
        AgentActionKind.SearchNow => "Search for updates",
        AgentActionKind.FullResync => "Sync inventory",
        AgentActionKind.RestartService => "Restart agent service",
        AgentActionKind.RestartServer => "Restart server now",
        AgentActionKind.UploadLogs => "Request logs",
        AgentActionKind.RestartServerInWindow => "Restart server in maintenance window",
        AgentActionKind.CancelRestart => "Cancel restart",
        AgentActionKind.InstallNow => "Install now, restart right after",
        AgentActionKind.InstallNowRestartInWindow => "Install now, restart in maintenance window",
        AgentActionKind.Uninstall => "Uninstall, restart right after",
        AgentActionKind.UninstallRestartInWindow => "Uninstall, restart in maintenance window",
        AgentActionKind.UninstallInWindow => "Uninstall in maintenance window",
        AgentActionKind.UninstallAgent => "Uninstall agent (removal)",
        _ => kind.ToString(),
    };

    /// <summary>Name of the action with what "install now" installs, where it is not everything.</summary>
    public static string Label(AgentActionKind kind, InstallScope? scope) => scope switch
    {
        InstallScope.WindowsUpdates => $"{Label(kind)} (Windows updates only)",
        InstallScope.Software => $"{Label(kind)} (software only)",
        _ => Label(kind),
    };

    /// <summary>
    /// The state of a remote action as the dashboard names it (server page and My requests, Marc 2026-11-25): an uninstallation
    /// the agent fetched waits for its window or the lease of its group, "Install now" runs until its result comes.
    /// </summary>
    public static string StateLabel(AgentActionKind kind, AgentActionState state) =>
        state != AgentActionState.Delivered ? state.ToString()
        : AgentActionService.IsHeld(kind) ? "Waiting (window or lease)"
        : AgentActionService.IsAnsweredWhenDone(kind) ? "Running"
        : state.ToString();

    /// <summary>CSS class of the state pill.</summary>
    public static string StateClass(AgentActionState state) => state switch
    {
        AgentActionState.Succeeded => "ok",
        AgentActionState.Queued or AgentActionState.Delivered => "pend",
        AgentActionState.Failed or AgentActionState.Rejected or AgentActionState.Expired => "fail",
        _ => "neutral",
    };
}
