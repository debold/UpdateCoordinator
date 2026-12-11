using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Data;
using SUSyphos.Server.Rollouts;
using SUSyphos.Server.Software;

namespace SUSyphos.Server.Tests;

/// <summary>
/// An installer that reports success without changing the version (Marc, 2026-11-25; lab: OneDriveSetup /update leaves
/// the version as Microsoft's own ring decides) shows "No effect" and is not installed again in every window.
/// </summary>
public sealed class SoftwareNoEffectTests
{
    private const string OneDrive = "Microsoft.OneDrive";

    private static readonly Guid Target = SoftwarePackages.SoftwareUpdateId(OneDrive, "26.212.1");

    private static readonly Guid Newer = SoftwarePackages.SoftwareUpdateId(OneDrive, "26.300.1");

    [Fact]
    public async Task SucceededInstallation_WithTheOldVersionReportedAfterwards_HasNoEffect_AndIsNoLongerNeeded()
    {
        await using var scenario = await RolloutScenario.CreateAsync();
        var client = await ArrangeAsync(scenario, installedAt: DateTime.UtcNow.AddHours(-1), result: InstallResultCode.Succeeded, inventoryAt: DateTime.UtcNow);

        var (needed, _, noEffect) = await LoadAsync(scenario, client);
        var entry = Assert.Single(await scenario.WithServiceAsync<DeploymentStatus, IReadOnlyList<DeploymentEntry>>(d => d.GetAsync(null, client, [Target], CancellationToken.None)));

        Assert.DoesNotContain(Target, needed.Select(n => n.UpdateId));
        Assert.Equal([Target], noEffect.Select(n => n.UpdateId));
        Assert.True(entry.NoEffect);
        Assert.Equal((DeploymentText.NoEffectLabel, "queue"), (DeploymentText.Label(entry), DeploymentText.PillClass(entry)));
        Assert.Contains("did not change", DeploymentText.Result(entry), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NewerVersion_IsStillNeeded_AfterAnInstallationWithoutEffect()
    {
        await using var scenario = await RolloutScenario.CreateAsync();
        var client = await ArrangeAsync(scenario, installedAt: DateTime.UtcNow.AddHours(-1), result: InstallResultCode.Succeeded, inventoryAt: DateTime.UtcNow, newer: true);

        var (needed, _, noEffect) = await LoadAsync(scenario, client);

        Assert.Equal([Newer], needed.Select(n => n.UpdateId));
        Assert.Equal([Target], noEffect.Select(n => n.UpdateId));
    }

    [Fact]
    public async Task InventoryFromBeforeTheInstallation_KeepsTheVersionNeeded()
    {
        await using var scenario = await RolloutScenario.CreateAsync();
        var client = await ArrangeAsync(scenario, installedAt: DateTime.UtcNow, result: InstallResultCode.Succeeded, inventoryAt: DateTime.UtcNow.AddHours(-1));

        var (needed, _, noEffect) = await LoadAsync(scenario, client);

        Assert.Equal([Target], needed.Select(n => n.UpdateId));
        Assert.Empty(noEffect);
    }

    [Fact]
    public async Task FailedInstallation_KeepsTheVersionNeeded()
    {
        await using var scenario = await RolloutScenario.CreateAsync();
        var client = await ArrangeAsync(scenario, installedAt: DateTime.UtcNow.AddHours(-1), result: InstallResultCode.Failed, inventoryAt: DateTime.UtcNow);

        var (needed, _, noEffect) = await LoadAsync(scenario, client);

        Assert.Equal([Target], needed.Select(n => n.UpdateId));
        Assert.Empty(noEffect);
    }

    [Fact]
    public async Task RestartStillPending_KeepsTheVersionNeeded()
    {
        await using var scenario = await RolloutScenario.CreateAsync();
        var client = await ArrangeAsync(scenario, installedAt: DateTime.UtcNow.AddHours(-1), result: InstallResultCode.Succeeded, inventoryAt: DateTime.UtcNow, rebootRequired: true);

        var (_, _, noEffect) = await LoadAsync(scenario, client);

        Assert.Empty(noEffect);
    }

    private static Task<(IReadOnlyList<SoftwareNeed> Needed, IReadOnlyList<SoftwareNeed> Installed, IReadOnlyList<SoftwareNeed> NoEffect)> LoadAsync(RolloutScenario scenario, Guid client) =>
        scenario.WithServiceAsync<ServerDbContext, (IReadOnlyList<SoftwareNeed>, IReadOnlyList<SoftwareNeed>, IReadOnlyList<SoftwareNeed>)>(db => SoftwareNeeds.LoadWithNoEffectAsync(db, [client], CancellationToken.None));

    private static async Task<Guid> ArrangeAsync(RolloutScenario scenario, DateTime installedAt, InstallResultCode result, DateTime inventoryAt, bool rebootRequired = false, bool newer = false)
    {
        var client = await scenario.AddClientAsync("APP01", RingEntity.PilotId);
        await scenario.Factory.WithDbAsync(async db =>
        {
            db.Packages.Add(new PackageEntity { PackageId = OneDrive, Name = "Microsoft OneDrive", AddedBy = "inventory" });
            foreach (var (id, version) in newer ? [(Target, "26.212.1"), (Newer, "26.300.1")] : new[] { (Target, "26.212.1") })
            {
                db.Updates.Add(new UpdateEntity { UpdateId = id, Revision = SoftwarePackages.SoftwareRevision, Title = $"Microsoft OneDrive {version}", Kind = UpdateKind.Software, PackageId = OneDrive, PackageVersion = version });
                db.PackageVersions.Add(new PackageVersionEntity { PackageId = OneDrive, Version = version, UpdateId = id, CachedAtUtc = DateTime.UtcNow });
            }

            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            db.ClientSoftware.Add(new ClientSoftwareEntity { ClientId = client.ClientId, View = SoftwareView.Machine64, KeyName = "OneDriveSetup.exe", DisplayName = "Microsoft OneDrive", PackageId = OneDrive, InstalledVersion = "25.100.1", MatchKind = SoftwareMatch.WinGet, ReportedAtUtc = inventoryAt });
            db.Installations.Add(new InstallationEntity { ClientId = client.ClientId, RunId = Guid.NewGuid(), UpdateId = Target, Revision = SoftwarePackages.SoftwareRevision, ResultCode = (int)result, HResult = result == InstallResultCode.Succeeded ? 0 : unchecked((int)0x80004005), RebootRequired = rebootRequired, StartedAtUtc = installedAt.AddMinutes(-1), FinishedAtUtc = installedAt, Source = "SUSyphos" });
            return await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        return client.ClientId;
    }
}
