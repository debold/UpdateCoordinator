using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Agents;
using SUSyphos.Server.Data;

namespace SUSyphos.Server.Tests;

/// <summary>The state of a remote action as the server page and My requests name it (Marc, 2026-11-25).</summary>
public sealed class AgentActionTextTests
{
    [Theory]
    [InlineData(AgentActionKind.InstallNow)]
    [InlineData(AgentActionKind.InstallNowRestartInWindow)]
    public void InstallNow_PickedUp_IsRunning(AgentActionKind kind) =>
        Assert.Equal("Running", AgentActionText.StateLabel(kind, AgentActionState.Delivered));

    [Fact]
    public void Uninstall_PickedUp_WaitsForWindowOrLease() =>
        Assert.Equal("Waiting (window or lease)", AgentActionText.StateLabel(AgentActionKind.Uninstall, AgentActionState.Delivered));

    [Theory]
    [InlineData(AgentActionKind.SearchNow, "Delivered", "Delivered")]
    [InlineData(AgentActionKind.InstallNow, "Queued", "Queued")]
    [InlineData(AgentActionKind.InstallNow, "Succeeded", "Succeeded")]
    [InlineData(AgentActionKind.InstallNow, "Failed", "Failed")]
    public void OtherStates_KeepTheirName(AgentActionKind kind, string state, string expected) =>
        Assert.Equal(expected, AgentActionText.StateLabel(kind, Enum.Parse<AgentActionState>(state)));
}
