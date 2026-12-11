using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using SUSyphos.Server.Administration;
using SUSyphos.Server.Data;
using SUSyphos.WinGet.Catalog.RestSource;

namespace SUSyphos.Server.Software;

/// <summary>What one check of the software catalog did.</summary>
internal sealed record SoftwareCheckResult(int MatchedPrograms, int AddedPackages, int NewVersions, int Failures);

/// <summary>
/// The software catalog of the central server (docs/04-central-server.md, section 7c): packages come from the software
/// inventory of the servers (WinGet's match, else the product code in the community index) or from an administrator;
/// new versions come from the community index. Every version becomes an entry of the update catalog, so start rules,
/// rollouts and holds treat it like a Windows update.
/// </summary>
internal sealed partial class SoftwareCatalog(
    ServerDbContext db,
    ISoftwareSource source,
    AuditLog audit,
    IOptions<SoftwareOptions> options,
    TimeProvider timeProvider,
    ILogger<SoftwareCatalog> logger,
    SoftwareLogos? logos = null,
    SoftwareFittingAttempts? fittingAttempts = null)
{
    private readonly SoftwareFittingAttempts attempts = fittingAttempts ?? new();

    /// <summary>Actor of packages the catalog adds from the inventory.</summary>
    public const string InventoryActor = "inventory";

    private const int MaxManifestLength = 200_000;

    /// <summary>Refreshes the index (when enabled), matches the inventory and looks for new versions.</summary>
    public async Task<SoftwareCheckResult> CheckAsync(CancellationToken cancellationToken)
    {
        if (options.Value.CheckEnabled)
        {
            await source.RefreshIndexAsync(cancellationToken).ConfigureAwait(false);
        }

        var (matched, added, failures) = await MatchInventoryAsync(cancellationToken).ConfigureAwait(false);
        var (versions, versionFailures) = await CheckVersionsAsync(cancellationToken).ConfigureAwait(false);
        added += await AddMissingDependenciesAsync(cancellationToken).ConfigureAwait(false);
        if (options.Value.CheckEnabled)
        {
            versions += await AddFittingVersionsAsync(cancellationToken).ConfigureAwait(false);
        }

        return new SoftwareCheckResult(matched, added, versions, failures + versionFailures);
    }

    /// <summary>
    /// Matches installed programs WinGet did not know by the product code (the uninstall key of an MSI) or the package
    /// family name (MSIX) in the index, then adds every package installed somewhere to the catalog.
    /// </summary>
    public async Task<(int Matched, int Added, int Failures)> MatchInventoryAsync(CancellationToken cancellationToken)
    {
        var matched = 0;
        if (source.Index is { } index)
        {
            var unmatched = await db.ClientSoftware
                .Where(s => s.PackageId == null && EF.Functions.Like(s.KeyName, "{%"))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var program in unmatched.Where(p => ProductCodeRegex().IsMatch(p.KeyName)))
            {
                // Only a unique answer counts: a product code shared by several packages says nothing.
                if (index.ByProductCode(program.KeyName) is [var package])
                {
                    program.PackageId = package.Id;
                    program.InstalledVersion = program.DisplayVersion;
                    program.MatchKind = SoftwareMatch.Catalog;
                    matched++;
                }
            }

            // Packaged apps provisioned for the machine: WinGet does not list them under SYSTEM, so the agent reports them
            // by their package family name, which the index knows from the MSIX installers.
            var packaged = await db.ClientSoftware
                .Where(s => s.PackageId == null && s.View == SUSyphos.Contracts.Agents.SoftwareView.Msix)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var program in packaged)
            {
                if (index.ByPackageFamilyName(program.KeyName) is [var package])
                {
                    program.PackageId = package.Id;
                    program.InstalledVersion = program.DisplayVersion;
                    program.MatchKind = SoftwareMatch.Catalog;
                    matched++;
                }
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await PackagedVersions.RemapAsync(db, cancellationToken).ConfigureAwait(false);
        }

        var known = (await db.Packages.Select(p => p.PackageId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var installed = await db.ClientSoftware.Where(s => s.PackageId != null).Select(s => s.PackageId!).Distinct().ToListAsync(cancellationToken).ConfigureAwait(false);
        int added = 0, failures = 0;
        foreach (var packageId in installed.Where(id => !known.Contains(id)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var outcome = await AddPackageAsync(packageId, InventoryActor, cancellationToken).ConfigureAwait(false);
            if (outcome.Succeeded)
            {
                added++;
            }
            else
            {
                failures++;
                LogPackageFailed(packageId, outcome.Error!);
            }
        }

        return (matched, added, failures);
    }

    /// <summary>
    /// Adds a package of the community source to the catalog with its newest version. Adding a package that is there
    /// already succeeds without a change.
    /// </summary>
    public async Task<Outcome> AddPackageAsync(string? packageId, string actor, CancellationToken cancellationToken)
    {
        packageId = packageId?.Trim();
        if (!SoftwarePackages.IsValidId(packageId))
        {
            return new Outcome("The package ID must be a WinGet ID such as 7zip.7zip.");
        }

        if (await db.Packages.AnyAsync(p => p.PackageId == packageId, cancellationToken).ConfigureAwait(false))
        {
            return Outcome.Ok;
        }

        if (source.Index is not { } index)
        {
            return new Outcome("The package index of the WinGet community source has not been loaded yet.");
        }

        if (index.Find(packageId!) is not { } found)
        {
            return new Outcome($"The WinGet community source has no package {packageId}.");
        }

        CachedVersion manifest;
        try
        {
            manifest = await source.ReadManifestAsync(found.Id, found.LatestVersion, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or ArgumentException or JsonException or TaskCanceledException)
        {
            return new Outcome($"The manifest of {found.Id} {found.LatestVersion} could not be read: {exception.Message}");
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        var package = new PackageEntity { PackageId = found.Id, Name = found.Name, AddedAtUtc = now, AddedBy = actor, CheckedAtUtc = now };
        Describe(package, manifest.DefaultLocale);
        await FetchLogoAsync(package, manifest.DefaultLocale, cancellationToken).ConfigureAwait(false);
        db.Packages.Add(package);
        AddVersion(package, manifest, now);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(actor, "Package.Added", found.Id, string.Create(CultureInfo.InvariantCulture, $"{package.Name}, version {found.LatestVersion}{(package.HasAgreements ? ", has agreements" : string.Empty)}"), cancellationToken).ConfigureAwait(false);
        await AddDependenciesAsync(manifest.Installers, found.Id, actor, cancellationToken).ConfigureAwait(false);
        return Outcome.Ok;
    }

    /// <summary>
    /// Removes a package an administrator added (Marc, 2026-11-13): only one added by hand that has no assignment and no
    /// running rollout. Since 2026-11-14 also when servers have it installed: SUSyphos stops managing it, the servers keep
    /// it as an installed program unless the dialog also uninstalls it (<see cref="SoftwareUninstall"/>). Its versions,
    /// their update entries, releases, finished rollouts and their installation history go with it; the audit log keeps
    /// the removal. A package from the inventory would come back with the next inventory and cannot be removed.
    /// </summary>
    public async Task<Outcome> RemovePackageAsync(string? packageId, string actor, CancellationToken cancellationToken)
    {
        var package = await db.Packages.SingleOrDefaultAsync(p => p.PackageId == packageId, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return new Outcome("The package is not in the catalog.");
        }

        if (package.AddedBy == InventoryActor)
        {
            return new Outcome("The package comes from the software inventory of the servers and would come back with the next inventory.");
        }


        if (await db.PackageAssignments.AnyAsync(a => a.PackageId == package.PackageId, cancellationToken).ConfigureAwait(false))
        {
            return new Outcome("The package is assigned; remove its assignments first.");
        }

        var updateIds = await db.PackageVersions.Where(v => v.PackageId == package.PackageId).Select(v => v.UpdateId).ToListAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Rollouts.AnyAsync(r => updateIds.Contains(r.UpdateId) && r.State == RolloutState.Active, cancellationToken).ConfigureAwait(false))
        {
            return new Outcome("A version of the package is rolling out; stop its rollout first.");
        }

        await db.Releases.Where(r => updateIds.Contains(r.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.RolloutRings.Where(r => updateIds.Contains(r.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.Rollouts.Where(r => updateIds.Contains(r.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.UpdateHolds.Where(h => updateIds.Contains(h.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.PackageVersions.Where(v => v.PackageId == package.PackageId).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.Installations.Where(i => updateIds.Contains(i.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.ClientUpdates.Where(u => updateIds.Contains(u.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.ClientAvailableUpdates.Where(u => updateIds.Contains(u.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        await db.Updates.Where(u => updateIds.Contains(u.UpdateId)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
        db.Packages.Remove(package);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(actor, "Package.Removed", package.PackageId, package.Name, cancellationToken).ConfigureAwait(false);
        return Outcome.Ok;
    }

    private static string DisplayCount(int servers) => servers == 1 ? "1 server" : string.Create(CultureInfo.InvariantCulture, $"{servers} servers");

    /// <summary>
    /// An Admin accepts the agreements (licence terms) of a package once (Marc, 2026-11-08); from then on its versions can
    /// start automatically and the agent installs them accepting the agreements. Audited.
    /// </summary>
    public async Task<Outcome> AcceptAgreementsAsync(string packageId, string actor, CancellationToken cancellationToken)
    {
        var package = await db.Packages.SingleOrDefaultAsync(p => p.PackageId == packageId, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return new Outcome("The package is not in the catalog.");
        }

        if (!package.HasAgreements)
        {
            return new Outcome("The package has no agreements to accept.");
        }

        if (package.AgreementsAcceptedAtUtc is not null)
        {
            return Outcome.Ok;
        }

        package.AgreementsAcceptedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        package.AgreementsAcceptedBy = actor;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await audit.WriteAsync(actor, "Package.AgreementsAccepted", package.PackageId, package.Name, cancellationToken).ConfigureAwait(false);
        return Outcome.Ok;
    }


    /// <summary>Longest chain of dependencies the catalog follows (a package needing a package needing a package).</summary>
    private const int MaxDependencyDepth = 3;

    /// <summary>Packages currently being added through dependencies, against loops between packages.</summary>
    private readonly HashSet<string> _addingDependencies = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds the packages the installers depend on to the catalog (<see cref="SoftwareDependencies"/>), as added by
    /// "dependency of {package}". A dependency that cannot be added is logged; the package itself stays.
    /// </summary>
    private async Task AddDependenciesAsync(IEnumerable<System.Text.Json.Nodes.JsonObject> installers, string packageId, string actor, CancellationToken cancellationToken)
    {
        if (_addingDependencies.Count >= MaxDependencyDepth || !_addingDependencies.Add(packageId))
        {
            return;
        }

        try
        {
            foreach (var dependency in SoftwareDependencies.Of(installers))
            {
                if (await db.Packages.AnyAsync(p => p.PackageId == dependency.PackageId, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                var outcome = await AddPackageAsync(dependency.PackageId, $"dependency of {packageId}", cancellationToken).ConfigureAwait(false);
                if (!outcome.Succeeded)
                {
                    LogDependencyFailed(packageId, dependency.PackageId, outcome.Error ?? string.Empty);
                }
            }
        }
        finally
        {
            _addingDependencies.Remove(packageId);
        }
    }

    /// <summary>Adds the missing dependencies of the newest version of every package (versions found by the daily check).</summary>
    public async Task<int> AddMissingDependenciesAsync(CancellationToken cancellationToken)
    {
        var known = (await db.Packages.Select(p => p.PackageId).ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newest = (await db.PackageVersions.AsNoTracking().Where(v => v.Manifest != null).Select(v => new { v.PackageId, v.Version, v.Manifest }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(v => v.PackageId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(v => v.Version, VersionComparer.Instance)!);
        var added = 0;
        foreach (var version in newest)
        {
            foreach (var dependency in SoftwareDependencies.Of(version.Manifest).Where(d => !known.Contains(d.PackageId)))
            {
                var outcome = await AddPackageAsync(dependency.PackageId, $"dependency of {version.PackageId}", cancellationToken).ConfigureAwait(false);
                if (outcome.Succeeded)
                {
                    known.Add(dependency.PackageId);
                    added++;
                }
                else
                {
                    LogDependencyFailed(version.PackageId, dependency.PackageId, outcome.Error ?? string.Empty);
                }
            }
        }

        return added;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Software catalog: {PackageId} needs {Dependency}, which could not be added ({Reason}); installing it may fail.")]
    private partial void LogDependencyFailed(string packageId, string dependency, string reason);
    /// <summary>Adds the newest version of every package when the index names one the catalog does not know yet.</summary>
    public async Task<(int Added, int Failures)> CheckVersionsAsync(CancellationToken cancellationToken)
    {
        if (source.Index is not { } index)
        {
            return (0, 0);
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        int added = 0, failures = 0;
        foreach (var package in await db.Packages.ToListAsync(cancellationToken).ConfigureAwait(false))
        {
            package.CheckedAtUtc = now;
            if (index.Find(package.PackageId) is not { } found
                || await db.PackageVersions.AnyAsync(v => v.PackageId == package.PackageId && v.Version == found.LatestVersion, cancellationToken).ConfigureAwait(false))
            {
                continue;
            }

            try
            {
                var manifest = await source.ReadManifestAsync(found.Id, found.LatestVersion, cancellationToken).ConfigureAwait(false);
                Describe(package, manifest.DefaultLocale);
                await FetchLogoAsync(package, manifest.DefaultLocale, cancellationToken).ConfigureAwait(false);
                AddVersion(package, manifest, now);
                added++;
                LogVersionFound(package.PackageId, found.LatestVersion);
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or ArgumentException or JsonException or TaskCanceledException)
            {
                failures++;
                LogPackageFailed(package.PackageId, exception.Message);
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (added, failures);
    }

    /// <summary>At most this many older versions are read per package when looking for one that fits.</summary>
    internal const int MaxFittingReads = 10;

    /// <summary>
    /// Older versions that fit (Marc, 2026-12-11: "dann auch LTS mit aufnehmen"): where no version of the catalog fits a
    /// server that needs the package (PowerShell 7.7 comes only as MSIX, which Windows Server 2019 cannot install), the
    /// catalog takes the newest older version of the community repository that the server can install and that is newer
    /// than the one it has (PowerShell 7.6 LTS as MSI). Each package and set of Windows versions is looked up at most once a
    /// day (<see cref="SoftwareFittingAttempts"/>), so GitHub is not asked again and again for a package that has no such version.
    /// </summary>
    public async Task<int> AddFittingVersionsAsync(CancellationToken cancellationToken)
    {
        var unsupported = await SoftwareNeeds.UnsupportedAsync(db, null, cancellationToken).ConfigureAwait(false);
        if (unsupported.Count == 0)
        {
            return 0;
        }

        var needed = (await SoftwareNeeds.LoadAsync(db, null, cancellationToken).ConfigureAwait(false)).Needed;
        var updateIds = unsupported.Select(u => u.Need.UpdateId).Concat(needed.Select(n => n.UpdateId)).Distinct().ToList();
        var packageOf = await db.PackageVersions.AsNoTracking().Where(v => updateIds.Contains(v.UpdateId)).ToDictionaryAsync(v => v.UpdateId, v => v.PackageId, cancellationToken).ConfigureAwait(false);
        var served = needed.Where(n => packageOf.ContainsKey(n.UpdateId)).Select(n => (n.ClientId, packageOf[n.UpdateId].ToUpperInvariant())).ToHashSet();
        var waiting = unsupported
            .Where(u => packageOf.ContainsKey(u.Need.UpdateId))
            .Select(u => (u.Need.ClientId, PackageId: packageOf[u.Need.UpdateId]))
            .Where(w => !served.Contains((w.ClientId, w.PackageId.ToUpperInvariant())))
            .Distinct()
            .GroupBy(w => w.PackageId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var added = 0;
        foreach (var package in waiting)
        {
            added += await AddFittingVersionAsync(package.Key, [.. package.Select(w => w.ClientId).Distinct()], cancellationToken).ConfigureAwait(false);
        }

        return added;
    }

    private async Task<int> AddFittingVersionAsync(string packageId, List<Guid> clientIds, CancellationToken cancellationToken)
    {
        var package = await db.Packages.SingleOrDefaultAsync(p => p.PackageId == packageId, cancellationToken).ConfigureAwait(false);
        if (package is null)
        {
            return 0;
        }

        var known = (await db.PackageVersions.AsNoTracking().Where(v => v.PackageId == packageId).Select(v => v.Version).ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var servers = await db.Clients.AsNoTracking().Where(c => clientIds.Contains(c.Id)).Select(c => new { c.Id, c.OsVersion }).ToListAsync(cancellationToken).ConfigureAwait(false);
        var installed = (await db.ClientSoftware.AsNoTracking().Where(s => clientIds.Contains(s.ClientId) && s.PackageId == packageId && s.InstalledVersion != null).Select(s => new { s.ClientId, s.InstalledVersion }).ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(s => s.ClientId)
            .ToDictionary(g => g.Key, g => g.Select(s => s.InstalledVersion!).Max(VersionComparer.Instance)!);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var attempt = $"{packageId.ToUpperInvariant()}|{string.Join(",", servers.Select(s => s.OsVersion).Distinct().Order(StringComparer.Ordinal))}|{string.Join(",", known.Order(StringComparer.OrdinalIgnoreCase))}";
        if (!attempts.ShouldTry(attempt, now))
        {
            return 0;
        }

        IReadOnlyList<string> versions;
        try
        {
            versions = await source.ListVersionsAsync(packageId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or ArgumentException or TaskCanceledException)
        {
            LogPackageFailed(packageId, exception.Message);
            return 0;
        }

        var newestKnown = known.Max(VersionComparer.Instance);
        var open = servers.ToList();
        var added = 0;
        foreach (var version in versions
            .Where(v => !known.Contains(v) && (newestKnown is null || VersionComparer.Instance.Compare(v, newestKnown) < 0))
            .OrderByDescending(v => v, VersionComparer.Instance)
            .Take(MaxFittingReads))
        {
            CachedVersion manifest;
            try
            {
                manifest = await source.ReadManifestAsync(packageId, version, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or ArgumentException or JsonException or TaskCanceledException)
            {
                LogPackageFailed(packageId, exception.Message);
                continue;
            }

            var json = ManifestJson(package.PackageId, manifest);
            var fits = open.Where(s => SoftwareApplicability.WhyNot(json, s.OsVersion) is null
                && (!installed.TryGetValue(s.Id, out var has) || VersionComparer.Instance.Compare(manifest.PackageVersion, has) > 0)).ToList();
            if (fits.Count == 0)
            {
                continue;
            }

            AddVersion(package, manifest, now);
            LogFittingVersionAdded(package.PackageId, manifest.PackageVersion, fits.Count);
            added++;
            open.RemoveAll(fits.Contains);
            if (open.Count == 0)
            {
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return added;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Software catalog: older version {Version} of {PackageId} added for {Servers} servers that cannot install a newer one.")]
    private partial void LogFittingVersionAdded(string packageId, string version, int servers);

    private Task FetchLogoAsync(PackageEntity package, JsonObject locale, CancellationToken cancellationToken) =>
        logos is null ? Task.CompletedTask : logos.FetchAsync(package, locale, cancellationToken);

    /// <summary>The manifest as the catalog stores it, and as <see cref="SoftwareApplicability"/> reads it.</summary>
    internal static string ManifestJson(string packageId, CachedVersion manifest) =>
        JsonSerializer.Serialize(new JsonObject
        {
            ["PackageIdentifier"] = packageId,
            ["PackageVersion"] = manifest.PackageVersion,
            ["ManifestVersion"] = manifest.ManifestVersion,
            ["DefaultLocale"] = manifest.DefaultLocale.DeepClone(),
            ["Installers"] = new JsonArray([.. manifest.Installers.Select(i => (JsonNode)i.DeepClone())]),
        });

    /// <summary>The version and its entry in the update catalog (revision 1, title "name version"). Does not save.</summary>
    private void AddVersion(PackageEntity package, CachedVersion manifest, DateTime now)
    {
        var updateId = SoftwarePackages.SoftwareUpdateId(package.PackageId, manifest.PackageVersion);
        var json = ManifestJson(package.PackageId, manifest);
        db.PackageVersions.Add(new PackageVersionEntity
        {
            PackageId = package.PackageId,
            Version = manifest.PackageVersion,
            UpdateId = updateId,
            ReleaseDate = manifest.Installers.Select(i => DateOnly.TryParse(i["ReleaseDate"]?.ToString(), CultureInfo.InvariantCulture, out var date) ? date : (DateOnly?)null).FirstOrDefault(d => d is not null),
            Manifest = json.Length <= MaxManifestLength ? json : null,
        });
        db.Updates.Add(new UpdateEntity
        {
            UpdateId = updateId,
            Revision = SoftwarePackages.SoftwareRevision,
            Title = Text(SoftwarePackages.Title(package.Name, manifest.PackageVersion), 512)!,
            Kind = UpdateKind.Software,
            PackageId = package.PackageId,
            PackageVersion = manifest.PackageVersion,
            FirstSeenAtUtc = now,
        });
    }

    /// <summary>Takes name, publisher, texts and links from the default locale of the newest manifest.</summary>
    internal static void Describe(PackageEntity package, JsonObject locale)
    {
        package.Name = Text(Value(locale, "PackageName"), PackageEntity.MaxNameLength) ?? package.Name;
        package.Publisher = Text(Value(locale, "Publisher"), PackageEntity.MaxNameLength);
        package.ShortDescription = Text(Value(locale, "ShortDescription"), 512);
        package.Description = Text(Value(locale, "Description"), 10_000, keepLines: true);
        package.Moniker = Text(Value(locale, "Moniker"), 64);
        package.Tags = Text(locale["Tags"] is JsonArray tags ? string.Join(", ", tags.Select(t => t?.ToString()).OfType<string>()) : null, 1024);
        package.License = Text(Value(locale, "License"), 512);
        package.LicenseUrl = Https(Value(locale, "LicenseUrl"));
        package.PackageUrl = Https(Value(locale, "PackageUrl"));
        package.PublisherUrl = Https(Value(locale, "PublisherUrl"));
        package.ReleaseNotesUrl = Https(Value(locale, "ReleaseNotesUrl"));
        var agreements = locale["Agreements"] is JsonArray { Count: > 0 };
        if (agreements && !package.HasAgreements)
        {
            // New agreements need a new acceptance.
            package.AgreementsAcceptedAtUtc = null;
            package.AgreementsAcceptedBy = null;
        }

        package.HasAgreements = agreements;
    }

    private static string? Value(JsonObject locale, string name) => locale[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    /// <summary>Text without control characters (line breaks kept where asked), trimmed and cut to the length; null when empty.</summary>
    internal static string? Text(string? value, int maxLength, bool keepLines = false)
    {
        if (value is null)
        {
            return null;
        }

        var cleaned = new string([.. value.Where(c => !char.IsControl(c) || (keepLines && c == '\n'))]).Trim();
        return cleaned.Length == 0 ? null : cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }

    /// <summary>Only absolute https addresses are kept: the dashboard links them.</summary>
    internal static string? Https(string? value) =>
        Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.AbsoluteUri.Length <= PackageEntity.MaxUrlLength ? uri.AbsoluteUri : null;

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ProductCodeRegex();

    [LoggerMessage(Level = LogLevel.Information, Message = "Software catalog: new version {Version} of {PackageId}.")]
    private partial void LogVersionFound(string packageId, string version);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Software catalog: package {PackageId} could not be added or checked ({Reason}).")]
    private partial void LogPackageFailed(string packageId, string reason);
}

/// <summary>Refreshes the software catalog periodically (<see cref="SoftwareOptions.CheckInterval"/>) and looks for older versions that fit every hour; a failure waits for the next run.</summary>
internal sealed partial class SoftwareCatalogWorker(
    IServiceScopeFactory scopes,
    IOptionsMonitor<SoftwareOptions> options,
    TimeProvider timeProvider,
    ILogger<SoftwareCatalogWorker> logger) : BackgroundService
{
    /// <summary>The first check waits a little, so the start of the central server is not slowed down.</summary>
    internal static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(2);

    /// <summary>Between the full checks, older versions that fit are looked for this often (<see cref="SoftwareCatalog.AddFittingVersionsAsync"/>).</summary>
    internal static readonly TimeSpan FittingInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = StartDelay;
        DateTimeOffset? lastFull = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var interval = options.CurrentValue.CheckInterval;
            var full = lastFull is null || timeProvider.GetUtcNow() - lastFull >= interval - FittingInterval / 2;
            delay = interval < FittingInterval ? interval : FittingInterval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (!await SoftwareFeature.IsEnabledAsync(scope.ServiceProvider.GetRequiredService<ServerDbContext>(), stoppingToken).ConfigureAwait(false))
                {
                    continue;
                }

                var catalog = scope.ServiceProvider.GetRequiredService<SoftwareCatalog>();
                if (full)
                {
                    lastFull = timeProvider.GetUtcNow();
                    var result = await catalog.CheckAsync(stoppingToken).ConfigureAwait(false);
                    LogChecked(result.MatchedPrograms, result.AddedPackages, result.NewVersions, result.Failures);
                }
                else if (options.CurrentValue.CheckEnabled)
                {
                    // Between the daily checks: an older version that fits, soon after a server turned out to need one.
                    await catalog.AddFittingVersionsAsync(stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogFailed(ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Software catalog checked: {Matched} programs matched by product code or package family name, {Added} packages added, {Versions} new versions, {Failures} failures.")]
    private partial void LogChecked(int matched, int added, int versions, int failures);

    [LoggerMessage(Level = LogLevel.Error, Message = "The software catalog check failed; it runs again later.")]
    private partial void LogFailed(Exception exception);
}

/// <summary>
/// When the catalog last looked for an older version that fits (<see cref="SoftwareCatalog.AddFittingVersionsAsync"/>), by
/// package, Windows versions of the servers and versions of the catalog: the same question is asked at most once a day.
/// </summary>
internal sealed class SoftwareFittingAttempts
{
    /// <summary>The same lookup is repeated after this long.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromDays(1);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, DateTime> _tried = new(StringComparer.Ordinal);

    /// <summary>True (and remembered) when the lookup was not tried within <see cref="RetryAfter"/>.</summary>
    public bool ShouldTry(string key, DateTime nowUtc)
    {
        lock (_lock)
        {
            foreach (var stale in _tried.Where(t => nowUtc - t.Value >= RetryAfter).Select(t => t.Key).ToList())
            {
                _tried.Remove(stale);
            }

            if (_tried.ContainsKey(key))
            {
                return false;
            }

            _tried[key] = nowUtc;
            return true;
        }
    }
}
