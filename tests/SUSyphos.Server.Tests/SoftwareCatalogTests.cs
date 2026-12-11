using System.Text.Json.Nodes;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using SUSyphos.Contracts.Agents;
using SUSyphos.Server.Administration;
using SUSyphos.Server.Data;
using SUSyphos.Server.Rollouts;
using SUSyphos.Server.Software;
using SUSyphos.TestSupport;

namespace SUSyphos.Server.Tests;

/// <summary>The software catalog of the central server: packages from the inventory or an administrator, new versions from the index.</summary>
public sealed class SoftwareCatalogTests : IAsyncDisposable
{
    private const string ZipCode = "{23170F69-40C1-2702-2600-000001000000}";

    private const string ZipFamily = "SevenZip.Packaged_1a2b3c4d5e6f7";

    private readonly ServerFactory _factory = new();
    private readonly FakeSoftwareSource _source;

    public SoftwareCatalogTests()
    {
        _source = new FakeSoftwareSource(Path.Combine(Path.GetTempPath(), "SUSyphos.Tests", "catalog-" + Guid.NewGuid().ToString("N")));
        _source.SetIndex(
            new TestIndexPackage("7zip.7zip", "7-Zip", "26.06", "7zip", ProductCodes: [ZipCode], PackageFamilyNames: [ZipFamily]),
            new TestIndexPackage("Vendor.Shared1", "Shared One", "1.0", ProductCodes: ["{11111111-1111-1111-1111-111111111111}"]),
            new TestIndexPackage("Vendor.Shared2", "Shared Two", "1.0", ProductCodes: ["{11111111-1111-1111-1111-111111111111}"]),
            new TestIndexPackage("Vendor.Licensed", "Licensed Tool", "3.1"));
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        _source.Dispose();
    }

    private async Task<T> WithCatalogAsync<T>(Func<SoftwareCatalog, Task<T>> action)
    {
        _factory.StartServer();
        await using var scope = _factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var catalog = new SoftwareCatalog(
            services.GetRequiredService<ServerDbContext>(),
            _source,
            services.GetRequiredService<AuditLog>(),
            Options.Create(new SoftwareOptions { CheckEnabled = false }),
            TimeProvider.System,
            NullLogger<SoftwareCatalog>.Instance);
        return await action(catalog);
    }

    private async Task<Guid> AddServerWithSoftwareAsync(params ClientSoftwareEntity[] programs)
    {
        using var http = _factory.CreateClient();
        var credentials = await RegisterTests.RegisterAsync(http);
        await _factory.WithDbAsync(async db =>
        {
            foreach (var program in programs)
            {
                program.ClientId = credentials.ClientId;
                db.ClientSoftware.Add(program);
            }

            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            return true;
        });
        return credentials.ClientId;
    }

    private static ClientSoftwareEntity Program(string key, string? packageId = null, string? version = "26.06") => new()
    {
        View = SoftwareView.Machine64,
        KeyName = key,
        DisplayName = key,
        DisplayVersion = version,
        PackageId = packageId,
        InstalledVersion = packageId is null ? null : version,
        MatchKind = packageId is null ? SoftwareMatch.None : SoftwareMatch.WinGet,
        ReportedAtUtc = DateTime.UtcNow,
    };

    [Fact]
    public async Task PackageInstalledSomewhere_IsAdded_WithItsNewestVersionAsSoftwareUpdate()
    {
        await AddServerWithSoftwareAsync(Program("7-Zip", "7zip.7zip"));

        var (matched, added, failures) = await WithCatalogAsync(c => c.MatchInventoryAsync(CancellationToken.None));

        Assert.Equal((0, 1, 0), (matched, added, failures));
        var package = await _factory.WithDbAsync(db => db.Packages.SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(("7zip.7zip", "7-Zip", "Igor Pavlov", "inventory"), (package.PackageId, package.Name, package.Publisher, package.AddedBy));
        Assert.Equal("https://www.7-zip.org/", package.PackageUrl);
        Assert.Null(package.LicenseUrl);
        Assert.False(package.HasAgreements);
        var version = await _factory.WithDbAsync(db => db.PackageVersions.SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal(SoftwarePackages.SoftwareUpdateId("7zip.7zip", "26.06"), version.UpdateId);
        Assert.Equal(new DateOnly(2026, 11, 1), version.ReleaseDate);
        Assert.Contains("\"InstallerSha256\"", version.Manifest, StringComparison.Ordinal);
        var update = await _factory.WithDbAsync(db => db.Updates.SingleAsync(u => u.UpdateId == version.UpdateId, TestContext.Current.CancellationToken));
        Assert.Equal((UpdateKind.Software, "7zip.7zip", "26.06", "7-Zip 26.06", 1), (update.Kind, update.PackageId, update.PackageVersion, update.Title, update.Revision));
        Assert.True(await _factory.WithDbAsync(db => db.AuditEntries.AnyAsync(a => a.Action == "Package.Added" && a.Target == "7zip.7zip", TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task ProgramWithAKnownProductCode_IsMatched_AmbiguousCodesAreNot()
    {
        var client = await AddServerWithSoftwareAsync(Program(ZipCode.ToLowerInvariant()), Program("{11111111-1111-1111-1111-111111111111}"), Program("NotAProductCode"));

        var (matched, added, _) = await WithCatalogAsync(c => c.MatchInventoryAsync(CancellationToken.None));

        Assert.Equal((1, 1), (matched, added));
        var programs = await _factory.WithDbAsync(db => db.ClientSoftware.Where(s => s.ClientId == client).ToListAsync(TestContext.Current.CancellationToken));
        var zip = programs.Single(p => p.PackageId != null);
        Assert.Equal(("7zip.7zip", "26.06", SoftwareMatch.Catalog), (zip.PackageId, zip.InstalledVersion, zip.MatchKind));
        Assert.Equal(2, programs.Count(p => p.PackageId is null));
    }

    [Fact]
    public async Task ProvisionedPackagedApp_IsMatchedByItsPackageFamilyName_OnlyAsPackagedApp()
    {
        var packaged = Program(ZipFamily.ToUpperInvariant(), version: "26.6.0.0");
        packaged.View = SoftwareView.Msix;
        var unknown = Program("Other.App_8wekyb3d8bbwe", version: "1.0.0.0");
        unknown.View = SoftwareView.Msix;
        var client = await AddServerWithSoftwareAsync(packaged, unknown, Program(ZipFamily));

        var (matched, added, _) = await WithCatalogAsync(c => c.MatchInventoryAsync(CancellationToken.None));

        Assert.Equal((1, 1), (matched, added));
        var programs = await _factory.WithDbAsync(db => db.ClientSoftware.Where(s => s.ClientId == client).ToListAsync(TestContext.Current.CancellationToken));
        var zip = programs.Single(p => p.PackageId != null);
        Assert.Equal((SoftwareView.Msix, "7zip.7zip", "26.6.0.0", SoftwareMatch.Catalog), (zip.View, zip.PackageId, zip.InstalledVersion, zip.MatchKind));
        Assert.Equal(2, programs.Count(p => p.PackageId is null));
    }

    [Fact]
    public async Task NewVersionInTheIndex_IsAdded_Once()
    {
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("7zip.7zip", "admin", CancellationToken.None))).Succeeded);
        _source.SetIndex(new TestIndexPackage("7zip.7zip", "7-Zip", "26.07"));

        var first = await WithCatalogAsync(c => c.CheckVersionsAsync(CancellationToken.None));
        var second = await WithCatalogAsync(c => c.CheckVersionsAsync(CancellationToken.None));

        Assert.Equal((1, 0), first);
        Assert.Equal((0, 0), second);
        Assert.Equal(["26.06", "26.07"], await _factory.WithDbAsync(db => db.PackageVersions.Select(v => v.Version).OrderBy(v => v).ToListAsync(TestContext.Current.CancellationToken)));
        Assert.Equal(2, await _factory.WithDbAsync(db => db.Updates.CountAsync(u => u.Kind == UpdateKind.Software, TestContext.Current.CancellationToken)));
        Assert.NotNull(await _factory.WithDbAsync(db => db.Packages.Select(p => p.CheckedAtUtc).SingleAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task PackageAddedByHand_CanBeRemoved_WithItsVersions()
    {
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("7zip.7zip", "admin", CancellationToken.None))).Succeeded);

        Assert.True((await WithCatalogAsync(c => c.RemovePackageAsync("7zip.7zip", "admin", CancellationToken.None))).Succeeded);

        Assert.False(await _factory.WithDbAsync(db => db.Packages.AnyAsync(TestContext.Current.CancellationToken)));
        Assert.False(await _factory.WithDbAsync(db => db.PackageVersions.AnyAsync(TestContext.Current.CancellationToken)));
        Assert.False(await _factory.WithDbAsync(db => db.Updates.AnyAsync(u => u.Kind == UpdateKind.Software, TestContext.Current.CancellationToken)));
        Assert.True(await _factory.WithDbAsync(db => db.AuditEntries.AnyAsync(e => e.Action == "Package.Removed", TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task PackageFromTheInventory_OrAssigned_IsNotRemoved()
    {
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("7zip.7zip", SoftwareCatalog.InventoryActor, CancellationToken.None))).Succeeded);
        var fromInventory = await WithCatalogAsync(c => c.RemovePackageAsync("7zip.7zip", "admin", CancellationToken.None));
        Assert.Contains("inventory", fromInventory.Error, StringComparison.Ordinal);

        await _factory.WithDbAsync(async db =>
        {
            (await db.Packages.SingleAsync(TestContext.Current.CancellationToken)).AddedBy = "admin";
            var group = new GroupEntity { Name = "Web" };
            db.Groups.Add(group);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            db.PackageAssignments.Add(new PackageAssignmentEntity { PackageId = "7zip.7zip", GroupId = group.Id, CreatedBy = "admin" });
            return await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        var assigned = await WithCatalogAsync(c => c.RemovePackageAsync("7zip.7zip", "admin", CancellationToken.None));
        Assert.Contains("assignments", assigned.Error, StringComparison.Ordinal);
        Assert.False((await WithCatalogAsync(c => c.RemovePackageAsync("Nope.Nope", "admin", CancellationToken.None))).Succeeded);
    }

    [Fact]
    public async Task PackageWithAgreements_IsMarked_AndANewAgreementNeedsANewAcceptance()
    {
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("Vendor.Licensed", "admin", CancellationToken.None))).Succeeded);
        Assert.True(await _factory.WithDbAsync(db => db.Packages.Select(p => p.HasAgreements).SingleAsync(TestContext.Current.CancellationToken)));

        var package = new PackageEntity { PackageId = "A.B", Name = "A", AddedBy = "admin", AgreementsAcceptedAtUtc = DateTime.UtcNow, AgreementsAcceptedBy = "admin" };
        SoftwareCatalog.Describe(package, new JsonObject { ["PackageName"] = "A", ["Agreements"] = new JsonArray(new JsonObject { ["Agreement"] = "terms" }) });

        Assert.True(package.HasAgreements);
        Assert.Null(package.AgreementsAcceptedAtUtc);
        Assert.Null(package.AgreementsAcceptedBy);
    }

    [Fact]
    public void Describe_KeepsOnlyCleanTextAndHttpsLinks()
    {
        var package = new PackageEntity { PackageId = "A.B", Name = "Old", AddedBy = "admin" };

        SoftwareCatalog.Describe(package, new JsonObject
        {
            ["PackageName"] = "New\u0000Name",
            ["Publisher"] = new string('p', 300),
            ["Description"] = "Line one\nLine two\u0007",
            ["PackageUrl"] = "javascript:alert(1)",
            ["PublisherUrl"] = "http://example.com/",
            ["LicenseUrl"] = "https://example.com/license",
            ["Tags"] = new JsonArray("a", "b"),
        });

        Assert.Equal("NewName", package.Name);
        Assert.Equal(PackageEntity.MaxNameLength, package.Publisher!.Length);
        Assert.Equal("Line one\nLine two", package.Description);
        Assert.Null(package.PackageUrl);
        Assert.Null(package.PublisherUrl);
        Assert.Equal("https://example.com/license", package.LicenseUrl);
        Assert.Equal("a, b", package.Tags);
    }

    public static readonly TheoryData<string?, string> InvalidAdds = new()
    {
        { null, "WinGet ID" },
        { "nodots", "WinGet ID" },
        { "a.b'); DROP TABLE Packages;--", "WinGet ID" },
        { "Unknown.Package", "has no package" },
        { "Vendor.Shared1", "could not be read" },
    };

    [Theory]
    [MemberData(nameof(InvalidAdds))]
    public async Task AddingAnInvalidOrUnknownPackage_IsRefused(string? packageId, string error)
    {
        var outcome = await WithCatalogAsync(c => c.AddPackageAsync(packageId, "admin", CancellationToken.None));

        Assert.False(outcome.Succeeded);
        Assert.Contains(error, outcome.Error, StringComparison.Ordinal);
        Assert.False(await _factory.WithDbAsync(db => db.Packages.AnyAsync(TestContext.Current.CancellationToken)));
        Assert.False(await _factory.WithDbAsync(db => db.Updates.AnyAsync(u => u.Kind == UpdateKind.Software, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task WithoutIndex_NothingIsAdded()
    {
        _source.ClearIndex();
        await AddServerWithSoftwareAsync(Program("7-Zip", "7zip.7zip"));

        var outcome = await WithCatalogAsync(c => c.AddPackageAsync("7zip.7zip", "admin", CancellationToken.None));
        var versions = await WithCatalogAsync(c => c.CheckVersionsAsync(CancellationToken.None));

        Assert.Contains("not been loaded", outcome.Error, StringComparison.Ordinal);
        Assert.Equal((0, 0), versions);
    }

    [Fact]
    public async Task SoftwareVersions_AreNeverArchivedLikeWindowsUpdates()
    {
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("7zip.7zip", "admin", CancellationToken.None))).Succeeded);
        await _factory.WithDbAsync(db => db.Updates.ExecuteUpdateAsync(s => s.SetProperty(u => u.FirstSeenAtUtc, DateTime.UtcNow.AddYears(-1)), TestContext.Current.CancellationToken));

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<UpdateArchive>().RunAsync(CancellationToken.None);
        }

        Assert.Null(await _factory.WithDbAsync(db => db.Updates.Where(u => u.Kind == UpdateKind.Software).Select(u => u.ArchivedAtUtc).SingleAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task PackageWithADependency_AddsTheDependencyToo()
    {
        // Manifest audit, 2026-11-21: the ODBC driver 17 needs Microsoft.VCRedist.2015+.x86 from the same source.
        _source.SetIndex(new TestIndexPackage("Microsoft.msodbcsql.17", "ODBC Driver 17", "17.11.1.1"), new TestIndexPackage("Microsoft.VCRedist.2015+.x86", "VC++ x86", "14.52.37029.0"));
        _source.DeclaredDependencies["Microsoft.msodbcsql.17"] = ["Microsoft.VCRedist.2015+.x86"];

        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("Microsoft.msodbcsql.17", "admin", CancellationToken.None))).Succeeded);

        var packages = await _factory.WithDbAsync(db => db.Packages.OrderBy(p => p.PackageId).Select(p => new { p.PackageId, p.AddedBy }).ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(["Microsoft.msodbcsql.17", "Microsoft.VCRedist.2015+.x86"], packages.Select(p => p.PackageId));
        Assert.Equal("dependency of Microsoft.msodbcsql.17", packages[1].AddedBy);
        var manifest = await _factory.WithDbAsync(db => db.PackageVersions.Where(v => v.PackageId == "Microsoft.msodbcsql.17").Select(v => v.Manifest).SingleAsync(TestContext.Current.CancellationToken));
        Assert.Equal([new SoftwareDependency("Microsoft.VCRedist.2015+.x86", "14.0")], SoftwareDependencies.Of(manifest));
    }

    [Fact]
    public async Task DependencyTheSourceDoesNotHave_LeavesThePackage()
    {
        _source.SetIndex(new TestIndexPackage("Microsoft.msodbcsql.17", "ODBC Driver 17", "17.11.1.1"));
        _source.DeclaredDependencies["Microsoft.msodbcsql.17"] = ["Vendor.Missing"];

        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("Microsoft.msodbcsql.17", "admin", CancellationToken.None))).Succeeded);
        Assert.Equal(["Microsoft.msodbcsql.17"], await _factory.WithDbAsync(db => db.Packages.Select(p => p.PackageId).ToListAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task DependenciesOfLoopingPackages_EndWithoutRecursion()
    {
        _source.SetIndex(new TestIndexPackage("Vendor.A", "A", "1.0"), new TestIndexPackage("Vendor.B", "B", "1.0"));
        _source.DeclaredDependencies["Vendor.A"] = ["Vendor.B"];
        _source.DeclaredDependencies["Vendor.B"] = ["Vendor.A"];

        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync("Vendor.A", "admin", CancellationToken.None))).Succeeded);
        Assert.Equal(2, await _factory.WithDbAsync(db => db.Packages.CountAsync(TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"Installers\":[{\"Dependencies\":{\"PackageDependencies\":[{\"PackageIdentifier\":\"not an id!\"}]}}]}")]
    public void NoOrInvalidDependencies_AreNone(string? manifest) => Assert.Empty(SoftwareDependencies.Of(manifest));

    private const string PowerShell = "Microsoft.PowerShell";

    /// <summary>PowerShell 7.7 only as MSIX in the catalog, assigned to a Windows Server 2019 (10.0.17763).</summary>
    private async Task<Guid> ArrangePowerShellAsync(string? installed = null)
    {
        _source.SetIndex(new TestIndexPackage(PowerShell, "PowerShell", "7.7.0.0"));
        _source.InstallerTypes["7.7.0.0"] = "msix";
        _source.InstallerTypes["7.6.12.0"] = "msix";
        _source.Versions[PowerShell] = ["7.5.4.0", "7.6.11.0", "7.6.12.0", "7.6.9.0", "7.7.0.0"];
        Assert.True((await WithCatalogAsync(c => c.AddPackageAsync(PowerShell, "admin", CancellationToken.None))).Succeeded);
        var server = installed is null ? await AddServerWithSoftwareAsync() : await AddServerWithSoftwareAsync(Program("PowerShell 7-x64", PowerShell, installed));
        await _factory.WithDbAsync(async db =>
        {
            await db.Clients.Where(c => c.Id == server).ExecuteUpdateAsync(s => s.SetProperty(c => c.OsVersion, "10.0.17763.8000"), TestContext.Current.CancellationToken);
            db.PackageAssignments.Add(new PackageAssignmentEntity { PackageId = PowerShell, TargetKind = PackageAssignmentTarget.Server, ClientId = server, Mode = PackageAssignmentMode.Install, CreatedAtUtc = DateTime.UtcNow, CreatedBy = "admin" });
            return await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        return server;
    }

    private Task<List<string>> CatalogVersionsAsync() =>
        _factory.WithDbAsync(db => db.PackageVersions.Where(v => v.PackageId == PowerShell).Select(v => v.Version).OrderBy(v => v).ToListAsync(TestContext.Current.CancellationToken));

    /// <summary>Marc, 2026-12-11: a server that cannot install the newest version gets the newest older one that fits (PowerShell 7.6 LTS).</summary>
    [Fact]
    public async Task OlderVersionThatFits_IsAdded_WhenNoVersionOfTheCatalogFitsAServer()
    {
        var server = await ArrangePowerShellAsync();

        var (added, again) = await WithCatalogAsync(async c => (await c.AddFittingVersionsAsync(CancellationToken.None), await c.AddFittingVersionsAsync(CancellationToken.None)));

        Assert.Equal((1, 0), (added, again));
        Assert.Equal(["7.6.11.0", "7.7.0.0"], await CatalogVersionsAsync());
        var needed = await _factory.WithDbAsync(async db => (await SoftwareNeeds.LoadAsync(db, [server], CancellationToken.None)).Needed);
        Assert.Equal([SoftwarePackages.SoftwareUpdateId(PowerShell, "7.6.11.0")], needed.Select(n => n.UpdateId));
    }

    [Fact]
    public async Task NoOlderVersion_IsAdded_WhenTheServerHasItAlready()
    {
        await ArrangePowerShellAsync(installed: "7.6.11.0");

        Assert.Equal(0, await WithCatalogAsync(c => c.AddFittingVersionsAsync(CancellationToken.None)));
        Assert.Equal(["7.7.0.0"], await CatalogVersionsAsync());
    }

    [Fact]
    public async Task NoOlderVersion_IsLookedFor_WhileTheNewestFits()
    {
        await ArrangePowerShellAsync();
        await _factory.WithDbAsync(db => db.Clients.ExecuteUpdateAsync(s => s.SetProperty(c => c.OsVersion, "10.0.26100.1000"), TestContext.Current.CancellationToken));
        var reads = _source.ManifestReads;

        Assert.Equal(0, await WithCatalogAsync(c => c.AddFittingVersionsAsync(CancellationToken.None)));
        Assert.Equal(reads, _source.ManifestReads);
        Assert.Equal(["7.7.0.0"], await CatalogVersionsAsync());
    }
}
